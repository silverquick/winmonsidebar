using System.ComponentModel;
using System.Windows.Threading;
using Monitor.App.Settings;
using Monitor.Core;
using Monitor.Core.Alerts;
using Monitor.Core.Models;

namespace Monitor.App.ViewModels;

/// <summary>
/// サイドバー全体の表示状態。セクションごとの表示は <see cref="SectionViewModel"/> の派生（B-09）が持ち、
/// ここは最新のスナップショットを各セクションへ配ることと、取得不能の情報源の管理、ヘッダーの時刻を受け持つ。
/// <para>
/// 画面の更新は Hub の公開に合わせる（B-14）。履歴を進めた公開（fast レーン、1 秒ごと。<see cref="MetricsHub.HistoryAppended"/>）
/// のたびに、UI スレッドへの反映を 1 回だけ予約する（<see cref="UiThreadSignal"/>。送る側で確保しない）。予約が済んでいる間
/// （UI が追いついていない間）に届いた公開は合体させ、反映するときに最新のスナップショットだけを読むので、UI が一時的に詰まっても
/// 古い更新がキューに溜まらない。ほかのレーン（2 秒ごとのプロセス、
/// 5 秒ごとの温度・ボリューム）の値は合成済みの最新のスナップショットに入っているので、次の fast の公開で一緒に反映する
/// （以前の 1 秒ごとのタイマーと同じく、画面の更新は 1 秒に 1 回）。時計のタイマーは見張りとして残し、公開が途切れたとき
/// （起動直後・fast レーンの停止）だけ時計を進めて最新のスナップショットを反映する。
/// </para>
/// </summary>
public sealed class SidebarViewModel : INotifyPropertyChanged, IDisposable
{
    /// <summary>公開が届いている間は鳴らない見張りの間隔。fast の公開の間隔（1 秒）の揺れより長くする。</summary>
    private static readonly TimeSpan WatchdogInterval = TimeSpan.FromMilliseconds(1250);

    /// <summary>公開が途切れている間に時計を進める間隔。</summary>
    private static readonly TimeSpan StalledClockInterval = TimeSpan.FromSeconds(1);

    private readonly MetricsHub _hub;
    private readonly DispatcherTimer _clockTimer;
    private readonly SidebarContext _context;
    private readonly UiThreadSignal _applySignal;
    private readonly Action _historyAppendedHandler;
    private volatile bool _disposed;
    private DateTimeOffset _lastAppliedSnapshotTimestamp = DateTimeOffset.UnixEpoch;
    private int _applyPending;

    /// <summary>スナップショットを反映したときに呼ぶ（テスト用）。</summary>
    internal Action<MetricsSnapshot>? SnapshotAppliedForTest { get; set; }

    public SidebarViewModel(MetricsHub hub, Dispatcher dispatcher, AppSettings settings)
        : this(hub, dispatcher, settings, SettingsStore.SaveDebounced)
    {
    }

    /// <param name="dispatcher">UI スレッドの Dispatcher。このスレッドで作り、このスレッドで破棄する。</param>
    /// <param name="saveSettings">展開状態の変更時に呼ぶ保存処理。テストではファイルへ書かない処理に差し替える。</param>
    internal SidebarViewModel(MetricsHub hub, Dispatcher dispatcher, AppSettings settings, Action<AppSettings> saveSettings)
    {
        dispatcher.VerifyAccess();
        _hub = hub;
        _context = new SidebarContext(hub, settings, saveSettings);

        // 展開状態は各セクションが設定から復元する（CPU とプロセスは Hub の計測の切り替えも行う）。
        Cpu = new CpuSectionViewModel(_context);
        Gpu = new GpuSectionViewModel(_context);
        Memory = new MemorySectionViewModel(_context);
        Storage = new StorageSectionViewModel(_context);
        Network = new NetworkSectionViewModel(_context);
        Thermal = new ThermalSectionViewModel(_context);
        Process = new ProcessSectionViewModel(_context, Math.Max(1, settings.TopProcessCount));
        _context.AvailabilityChanged = OnAvailabilityChanged;

        // Dispatcher の終了でハンドルが無効になると、積んだ合図は届かない。予約中のフラグを下ろしておく。
        _applySignal = new UiThreadSignal(ApplyScheduled, ClearPendingApply);
        _historyAppendedHandler = OnHistoryAppended;
        _clockTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = WatchdogInterval,
        };
        _clockTimer.Tick += OnClockTimerTick;
        _clockTimer.Start();
        HeaderTime = DateTime.Now.ToString("HH:mm:ss");

        // 最初の反映より先に購読する（間に入った公開も、予約した反映で拾う）。
        _hub.HistoryAppended += _historyAppendedHandler;

        if (_hub.TryGetLatest(out MetricsSnapshot latest, out AlertDetails details))
        {
            Apply(latest, details);
            _lastAppliedSnapshotTimestamp = latest.Timestamp;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public CpuSectionViewModel Cpu { get; }

    public GpuSectionViewModel Gpu { get; }

    public MemorySectionViewModel Memory { get; }

    /// <summary>メモリセクションの中の「メモリモジュール」（<see cref="MemorySectionViewModel.Modules"/> と同じ）。</summary>
    public MemoryModulesSectionViewModel MemoryModules => Memory.Modules;

    public StorageSectionViewModel Storage { get; }

    public NetworkSectionViewModel Network { get; }

    public ThermalSectionViewModel Thermal { get; }

    public ProcessSectionViewModel Process { get; }

    // ----- ヘッダー -----
    private string _headerTime = string.Empty;
    public string HeaderTime
    {
        get => _headerTime;
        private set
        {
            if (_headerTime == value)
            {
                return;
            }

            _headerTime = value;
            PropertyChanged?.Invoke(this, PropertyChangedEventArgsCache.Get(nameof(HeaderTime)));
        }
    }

    internal void ApplyLatestSnapshot()
    {
        if (_hub.TryGetLatest(out MetricsSnapshot latest, out AlertDetails details) && latest.Timestamp != _lastAppliedSnapshotTimestamp)
        {
            Apply(latest, details);
            _lastAppliedSnapshotTimestamp = latest.Timestamp;
            SnapshotAppliedForTest?.Invoke(latest);
        }
    }

    /// <summary>履歴を進めた公開（fast レーンのバックグラウンドのスレッド）。UI スレッドへの反映を 1 回予約する。予約が済んでいれば
    /// 何もしない（合体）。履歴を進めない公開（プロセス・温度・ボリューム）はこのイベントを出さないので、次の fast の公開で一緒に反映する。
    /// 送る側では確保しない（Dispatcher.BeginInvoke は 1 回 約 360 B を確保していた）。</summary>
    private void OnHistoryAppended()
    {
        if (_disposed || Interlocked.Exchange(ref _applyPending, 1) != 0)
        {
            return;
        }

        if (!_applySignal.Post())
        {
            // 積めなかった（破棄済み・UI スレッドの終了）。予約中のまま残さない。
            Volatile.Write(ref _applyPending, 0);
        }
    }

    /// <summary>予約した反映（UI スレッド）。先に予約を解くので、反映中に届いた公開は次の 1 回として予約される。</summary>
    private void ApplyScheduled()
    {
        Volatile.Write(ref _applyPending, 0);
        if (_disposed)
        {
            return;
        }

        HeaderTime = DateTime.Now.ToString("HH:mm:ss");
        ApplyLatestSnapshot();

        // 公開が届いている間は見張りを延ばし、鳴らさない。動作中のタイマーの Interval を設定すると、期限が今から数え直される
        // （Stop/Start と違って確保しない。Stop/Start は 1 回 約 440 B）。
        _clockTimer.Interval = WatchdogInterval;
    }

    /// <summary>時計のタイマー。公開が途切れたときだけ鳴り、時計を進めて最新のスナップショット（ほかのレーンの公開を含む）を反映する。</summary>
    private void OnClockTimerTick(object? sender, EventArgs e)
    {
        HeaderTime = DateTime.Now.ToString("HH:mm:ss");
        ApplyLatestSnapshot();
        if (_clockTimer.Interval != StalledClockInterval)
        {
            _clockTimer.Interval = StalledClockInterval;
        }
    }

    private void OnAvailabilityChanged(MetricSources changed)
    {
        Memory.OnAvailabilityChanged(changed);
        MemoryModules.OnAvailabilityChanged(changed);
        Thermal.OnAvailabilityChanged(changed);
        Process.OnAvailabilityChanged(changed);
    }

    private void Apply(MetricsSnapshot s, AlertDetails details)
    {
        _context.UpdateAvailability(s);
        Cpu.Apply(s.Cpu, s.Thermal);
        Gpu.Apply(s.Gpu);
        Memory.Apply(s.Memory);
        Storage.Apply(s.Disk, s.Volumes, s.Thermal);
        Network.Apply(s.Network, s.NetworkAlertLevel);
        Process.ApplyAlert(s.ProcessAlertLevel, details.Process);

        // モジュール、ページファイル、温度、プロセスは低頻度プロバイダが返す同じリスト/インスタンスを
        // fast tick にそのまま載せている。参照が変わった時だけ行 VM を作り直す。
        MemoryModules.ApplyIfChanged(s.Memory);
        Memory.ApplyPageFilesIfChanged(s.Memory.PageFiles);
        Thermal.ApplyIfChanged(s.Thermal);
        Process.ApplyIfChanged(s.Processes.Processes);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _hub.HistoryAppended -= _historyAppendedHandler;
        _clockTimer.Stop();
        _applySignal.Dispose();
        // 積んであった合図はウィンドウと一緒に捨てられ、ApplyScheduled は呼ばれない。予約中のフラグを残さない。
        ClearPendingApply();
    }

    private void ClearPendingApply() => Volatile.Write(ref _applyPending, 0);
}
