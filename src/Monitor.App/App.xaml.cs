using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Monitor.App.Diagnostics;
using Monitor.App.Settings;
using Monitor.App.Views;
using Monitor.Core;
using Monitor.Core.Models;
using Monitor.Optional.Lhm;
using Monitor.Vendors.Nvidia;
using Monitor.Windows.Providers;

namespace Monitor.App;

/// <summary>
/// アプリのエントリポイント。単一インスタンス化、<see cref="MetricsHub"/> の起動/停止、
/// サイドバーウィンドウの生成を行う。<c>StartupUri</c> は使わず <see cref="OnStartup"/> で
/// すべて明示的に組み立てる。
/// </summary>
public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Global\WinMonSidebar_SingleInstance";

    /// <summary>単一インスタンスのミューテックスを待つ時間。「管理者で再起動」では旧プロセスの終了
    /// （Hub 2 秒 + 設定 2 秒 + ログ 1 秒が上限）より長くする。</summary>
    private static readonly TimeSpan MutexWait = TimeSpan.FromSeconds(15);

    /// <summary>終了時に設定の書き出しを待つ上限。</summary>
    internal static readonly TimeSpan SettingsFlushTimeout = TimeSpan.FromSeconds(2);

    /// <summary>終了時にログの書き出しを待つ上限。</summary>
    internal static readonly TimeSpan LogFlushTimeout = TimeSpan.FromSeconds(1);

    private Mutex? _singleInstanceMutex;
    private bool _ownsSingleInstanceMutex;
    private MetricsHub? _hub;
    private SidebarWindow? _window;
    private bool _startupCompleted;
    private Task? _hubDisposeTask;   // UI スレッドだけが触る
    private int _shutdownRequested;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;

        // Shutdown を経ずに終わる経路（Environment.Exit など）も残すため、ミューテックスの判定より前に登録する。
        // 強制終了（TerminateProcess）やネイティブのクラッシュでは呼ばれない。
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;

        // AppBar が二重登録されると作業領域が二重に削られるため、多重起動は許さない。
        //
        // ただし単純に「取れなければ即終了」にすると「管理者で再起動」が競合で失敗する。
        // 旧インスタンスは Process.Start(runas) の直後に Shutdown() するが、昇格した新プロセスの
        // .NET/WPF 起動には 1 秒近くかかる一方、Process.Start はプロセス生成時点で戻るため、
        // 新旧どちらが先にミューテックスへ到達するかはタイミング次第になる。新プロセスが先に
        // 見に行くと「既に起動中」と判断して即終了し、その後で旧プロセスも終了するので、
        // 「UAC を承認したのにアプリが消える（または昇格しないまま残る）」という結果になる。
        // そこで旧プロセスの終了の上限（Hub 2 秒 + 設定 2 秒 + ログ 1 秒）より長く待ってから諦める。真の多重起動ではこの待ち時間のあと終了する。
        try
        {
            _singleInstanceMutex = new Mutex(initiallyOwned: false, SingleInstanceMutexName);
            try
            {
                _ownsSingleInstanceMutex = _singleInstanceMutex.WaitOne(MutexWait);
            }
            catch (AbandonedMutexException)
            {
                // 前のインスタンスが解放せずに落ちた場合。所有権はこちらに移っている。
                _ownsSingleInstanceMutex = true;
            }
        }
        catch
        {
            // ミューテックス自体が作れない異常な環境では、多重起動チェックより起動を優先する。
            _singleInstanceMutex = null;
            _ownsSingleInstanceMutex = false;
        }

        if (_singleInstanceMutex is not null && !_ownsSingleInstanceMutex)
        {
            // startup: begin より前に抜けるが、「管理者で再起動」の競合で新旧どちらも消える場合を見分けられるよう残す。
            ShutdownTrace.Current.Log("startup: 既に起動中のインスタンスがミューテックスを保持しているため終了する（15 秒待機後）");
            ShutdownTrace.Current.TrySetReason(ShutdownReason.MutexNotAcquired);
            Shutdown();
            return;
        }

        bool isElevated = LhmThermalProvider.IsRunningElevated();
        AppLog.Write("startup: begin");
        AppLog.Write($"startup: elevated={isElevated}");

        AppSettings settings = SettingsStore.Load();

        var options = new MetricsHubOptions
        {
            TopProcessCount = settings.TopProcessCount,
            // サンプリング失敗の診断用。バックグラウンドスレッドから呼ばれるが、AppLog は内部で lock し例外も投げない。
            Log = static (message, exception) =>
            {
                if (exception is null)
                {
                    AppLog.Write(message);
                }
                else
                {
                    AppLog.Write(message, exception);
                }
            },
        };
        var thermalProvider = new LhmThermalProvider(settings.SensorAliases, settings.HiddenSensors);
        _hub = new MetricsHub(
            options,
            new CpuProvider(),
            new MemoryProvider(),
            new DiskProvider(),
            new NetworkProvider(),
            new GpuProvider(NvidiaVendorSensors.TryCreate, static message => AppLog.Write(message)),
            new ProcessProvider(options.TopProcessCount),
            thermalProvider,
            new VolumeProvider(static message => AppLog.Write(message)));

        // 温度・ファンは権限とハードウェアに強く依存し、取れないときの原因が画面からは分からない。
        // 「管理者で起動したのに温度が出ない」ときに、権限・プロバイダ・センサーのどこで
        // 止まっているのかをログだけで切り分けられるよう、最初の取得結果を 1 度だけ記録する。
        // Thermal レーンの初回サンプリング前の初期値を記録しないよう、判定は ThermalStartupLogGate に任せる。
        var thermalLogGate = new ThermalStartupLogGate();
        _hub.SnapshotAvailable += snapshot =>
        {
            ThermalSnapshot t = snapshot.Thermal;
            if (!thermalLogGate.ShouldLog(t, out bool sampled))
            {
                return;
            }

            AppLog.Write(
                $"thermal: sampled={sampled} available={t.IsAvailable} elevated={t.IsElevated} pawnio={thermalProvider.PawnIoStatus} source={t.Source} " +
                $"cpuPackage={Fmt(t.CpuPackageTemperatureC)} cpuCores={t.CpuCoreTemperatures.Count} " +
                $"cpuPower={Fmt(t.CpuPackagePowerWatts)} motherboard={Fmt(t.MotherboardTemperatureC)} " +
                $"vrm={Fmt(t.VrmTemperatureC)} fans={t.Fans.Count} " +
                $"otherTemps={t.OtherTemperatures.Count} storageTemps={t.StorageTemperatures.Count}");

            // センサー名はマザーボードごとに違い、VRM がどの名前で出てくるかは実機を見ないと分からない。
            // 振り分け（VrmTemperatureC か OtherTemperatures か）を調整できるよう名前も残す。
            if (t.IsAvailable)
            {
                AppLog.Write("thermal: cores    = " + Names(t.CpuCoreTemperatures));
                AppLog.Write("thermal: others   = " + Names(t.OtherTemperatures));
                AppLog.Write("thermal: fans     = " + Names(t.Fans));
                AppLog.Write("thermal: storage  = " + Names(t.StorageTemperatures));
            }

            static string Fmt(double? v) =>
                v?.ToString("F1", CultureInfo.InvariantCulture) ?? "null";

            static string Names(IReadOnlyList<SensorReading> readings) =>
                readings.Count == 0
                    ? "(なし)"
                    : string.Join(", ", readings.Select(r =>
                        string.Create(CultureInfo.InvariantCulture, $"{r.Name}={r.Value:F1}")));
        };

        _hub.Start();

        try
        {
            _window = new SidebarWindow(_hub, settings, isElevated);
            _window.Show();
            _startupCompleted = true;
            AppLog.Write("startup: window shown");
        }
        catch (Exception ex)
        {
            AppLog.Write("startup: window creation failed", ex);
            ShutdownTrace.Current.TrySetReason(ShutdownReason.StartupFailure);
            RequestShutdown(-1);
            return;
        }
    }

    /// <summary>アプリ自身が終了を始める入口。UI スレッドを同期で待たせずに、Hub の終了と設定の保存を済ませてから
    /// <see cref="Application.Shutdown(int)"/> を呼ぶ（ウィンドウを閉じる＝AppBar の解除はそのあと）。Hub の待機の上限は
    /// <see cref="MetricsHubOptions.DisposeTimeout"/> のまま。2 回目以降の呼び出しは何もしない。</summary>
    internal static void RequestShutdown(int exitCode = 0)
    {
        if (TryBeginShutdown())
        {
            CompleteShutdown(exitCode);
        }
    }

    /// <summary>終了の開始を一度だけ確保し、ウィンドウの入力を止める（設定がこれ以上変わらないように）。
    /// 確保できなければ false（すでに終了中。2 回目以降の呼び出しや別の入口からは何もしない）。
    /// 昇格プロセスの起動のように、成功するまで終了を確定できない処理は、この前に呼び、
    /// 失敗したら <see cref="CancelShutdown"/> で戻す。</summary>
    internal static bool TryBeginShutdown()
    {
        if (Current is not App app)
        {
            return true;
        }

        if (Interlocked.CompareExchange(ref app._shutdownRequested, 1, 0) != 0)
        {
            return false;
        }

        if (app._window is { } window)
        {
            window.IsEnabled = false;
        }

        return true;
    }

    /// <summary><see cref="TryBeginShutdown"/> で確保した終了を取り消し、入力を戻す（UAC のキャンセルなど）。</summary>
    internal static void CancelShutdown()
    {
        if (Current is App app)
        {
            if (app._window is { } window)
            {
                window.IsEnabled = true;
            }

            Interlocked.Exchange(ref app._shutdownRequested, 0);
        }
    }

    /// <summary><see cref="TryBeginShutdown"/> で確保したあと、終了を進める。</summary>
    internal static void CompleteShutdown(int exitCode = 0)
    {
        if (Current is App app)
        {
            _ = app.ShutdownAsync(exitCode);
        }
        else
        {
            Current?.Shutdown(exitCode);
        }
    }

    private async Task ShutdownAsync(int exitCode)
    {
        try
        {
            await StartHubDispose().ConfigureAwait(true);
        }
        catch
        {
            // 終了処理中の例外でプロセス終了を妨げない。
        }

        try
        {
            // 展開トグルなどで debounce 中の設定保存を取りこぼさないよう、ウィンドウを閉じる前に書き出す（UI スレッドは待たせない）。
            // 閉じるまでに来た保存要求は OnExit の最後の書き出しで拾う。
            // 上限（SettingsFlushTimeout）を超えたら、ログに残して終了に進む。書き込みは一時ファイル→置き換えで、途中で壊れない。
            Task flush = SettingsStore.FlushPendingSavesAsync();
            if (await Task.WhenAny(flush, Task.Delay(SettingsFlushTimeout)).ConfigureAwait(true) != flush)
            {
                // 保存を破棄の扱いにする（ミューテックスの解放後に、遅れた書き込みが新しいプロセスの設定を上書きしない）。
                // OnExit では再び待たない。
                SettingsStore.AbandonPendingSaves();
                AppLog.Write($"exit: 設定の保存が {SettingsFlushTimeout.TotalSeconds:0} 秒以内に終わらないため、待たずに終了する");
            }
        }
        catch
        {
            // 保存失敗でプロセス終了を妨げない。
        }

        Shutdown(exitCode);
    }

    /// <summary>Hub の終了を 1 回だけ始め、同じ Task を返す。UI スレッドで呼ぶ。</summary>
    private Task StartHubDispose()
    {
        if (_hubDisposeTask is null)
        {
            try
            {
                _hubDisposeTask = _hub is null ? Task.CompletedTask : _hub.DisposeAsync().AsTask();
            }
            catch (Exception ex)
            {
                _hubDisposeTask = Task.FromException(ex);
            }
        }

        return _hubDisposeTask;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        ShutdownTrace.Current.LogExit(e.ApplicationExitCode);
        DispatcherUnhandledException -= OnDispatcherUnhandledException;

        // RequestShutdown を通った終了では Hub は破棄済み（または破棄中）。最後のウィンドウが閉じた・セッション終了など
        // 通っていない経路でも、UI スレッドを同期で待たずに破棄を始めるだけにする（Hub 内の待機は DisposeTimeout が上限）。
        // 終了後の後片付けは保証しない。
        try
        {
            StartHubDispose().ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        catch
        {
            // 終了処理中の例外でプロセス終了を妨げない。
        }

        // 設定保存の最後の取りこぼし防止として、終了前に同期で書き出す（通常は RequestShutdown で書き出し済みで、保留はほぼ無い）。
        // ウィンドウはこの時点で閉じているため、以降に新しい保存要求は来ない。
        try
        {
            if (!SettingsStore.FlushPendingSaves(SettingsFlushTimeout))
            {
                SettingsStore.AbandonPendingSaves();
                AppLog.Write($"exit: 設定の保存が {SettingsFlushTimeout.TotalSeconds:0} 秒以内に終わらないため、待たずに終了する");
            }
        }
        catch
        {
            // 保存失敗でプロセス終了を妨げない（FlushPendingSaves 自体も例外を投げない想定）。
        }

        try
        {
            if (_ownsSingleInstanceMutex)
            {
                _singleInstanceMutex?.ReleaseMutex();
            }

            _singleInstanceMutex?.Dispose();
        }
        catch
        {
            // ミューテックス解放の失敗は無視する。
        }

        // ログは別スレッドが書く。残りを上限付きで書き出してから終わる。
        AppLog.Flush(LogFlushTimeout);
        base.OnExit(e);
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        // WPF はこのあと（キャンセルされなければ）Shutdown を呼ぶ。ログオフかシャットダウンかを残す。
        ShutdownTrace.Current.Log($"exit: SessionEnding reason={e.ReasonSessionEnding}");
        ShutdownTrace.Current.TrySetReason(ShutdownReason.SessionEnding);
        base.OnSessionEnding(e);
    }

    private static void OnProcessExit(object? sender, EventArgs e)
    {
        ShutdownTrace.Current.LogProcessExit();
        AppLog.Flush(LogFlushTimeout);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            Trace.TraceError("Unhandled UI exception: " + e.Exception);
            AppLog.Write("Unhandled UI exception", e.Exception);
        }
        catch
        {
            // ログ出力自体が失敗してもアプリを落とさない。
        }

        if (!_startupCompleted)
        {
            // 起動完了前の例外はウィンドウ無しでゾンビ化させず、OnExit 経由でクリーンアップして終了する。
            e.Handled = true;
            ShutdownTrace.Current.TrySetReason(ShutdownReason.StartupFailure);
            RequestShutdown(-1);
            return;
        }

        // ここでアプリを終了させると AppBar の解除処理が走らないまま落ちる恐れがあるため、
        // 例外を握りつぶしてアプリを継続させる。
        e.Handled = true;
    }
}
