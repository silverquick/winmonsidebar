using System.ComponentModel;
using System.Globalization;
using System.IO.Pipes;
using Monitor.Core.Abstractions;
using Monitor.Core.Models;
using Monitor.Core.SensorHost;

namespace Monitor.App.SensorHost;

/// <summary>センサー ホストとの接続の状態（B-19、§4.4）。温度欄の説明とボタンを切り替える。</summary>
internal enum SensorHostState
{
    /// <summary>未起動（ボタンを押していない、UAC を拒否した）。</summary>
    NotStarted,

    /// <summary>起動中（UAC の応答待ち、接続待ち）。</summary>
    Starting,

    /// <summary>接続済み（照合と <c>Hello</c> が済んだ）。</summary>
    Connected,

    /// <summary>止まった（パイプが切れた、ホストが終了した、接続を待ちきれなかった）。ボタンで再開する。</summary>
    Stopped,

    /// <summary>UI とホストのバージョンが合わない。アプリを再起動するまでボタンは押せない（§4.5）。</summary>
    VersionMismatch,
}

/// <summary>
/// 非昇格の UI で温度を出すプロバイダ（B-19、§4.3・§4.4）。<see cref="TryStart"/> でセンサー ホストを昇格して起動し、
/// 名前付きパイプで受け取った値を返す。受信は専用の非同期のループで行い、届いたフレームから <see cref="ThermalSnapshot"/> を
/// 組み立てて受信時刻と一緒に公開する。<see cref="Sample"/> は最新の値を読んで返すだけで、待たず、確保しない。
/// <para>
/// <c>MetricsHub.SampleSafe</c> への見せ方は §4.4 の表のとおり。未起動は <see cref="IsAvailable"/> = false、それ以外は true。
/// 未接続でも true のまま「未接続」の空のスナップショット（<c>IsElevated = false</c>）を返し、前回の正常値を出し続けない。
/// ホストの中の失敗・初期化の再試行待ち（B-17）・10 秒を超えて届かないときは <see cref="LastSampleFailed"/> で B-02 の失敗に数える。
/// 自動では起動し直さない（UAC が予期せず出るため。決定事項 6）。
/// </para>
/// </summary>
internal sealed class RemoteThermalProvider : IThermalProvider, IThermalProviderStatus
{
    internal sealed class Options
    {
        public TimeProvider Time { get; init; } = TimeProvider.System;

        /// <summary><c>Process.Start</c> が戻ってから接続を待つ上限。接続してから <c>Hello</c> が届くまでの上限にも使う。</summary>
        public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(30);

        /// <summary>接続済みで、新しいフレームがこの時間を超えて届かなければ失敗に数える。</summary>
        public TimeSpan StaleAfter { get; init; } = TimeSpan.FromSeconds(10);

        /// <summary>切断のあと、ホストの終了コードを待つ上限。</summary>
        public TimeSpan ExitCodeWait { get; init; } = TimeSpan.FromSeconds(10);

        public int ParentProcessId { get; init; } = Environment.ProcessId;

        public ulong ParentStartTime { get; init; } = SensorHostNative.GetCurrentProcessStartTime();

        public Guid BuildId { get; init; } = SensorHostPipe.BuildId;

        public string Version { get; init; } = SensorHostPipe.Version;

        public Func<string, NamedPipeServerStream> CreateServer { get; init; } = SensorHostPipe.CreateServer;

        public Func<PipeStream, int> GetClientProcessId { get; init; } = SensorHostNative.GetClientProcessId;

        /// <summary>接続のたびに、最初に届いた値で 1 回呼ぶ（起動時の温度のログと同じ形式で残すため）。受信のスレッドから呼ばれる。</summary>
        public Action<ThermalSnapshot, string>? FirstSampleReceived { get; init; }
    }

    internal const string PendingReason = "LHM initialization pending retry (sensor host)";
    internal const string SampleFailedReason = "LHM sensor sample failed (sensor host)";
    internal const string StaleReason = "sensor host not responding";

    /// <summary>未接続のときに返す値。<see cref="ThermalSnapshot.Empty"/> と同じ中身の別のインスタンス（起動時のログで「取得済み」と扱う）。</summary>
    internal static readonly ThermalSnapshot NotConnectedSnapshot = new() { Source = "none" };

    private static readonly ThermalSnapshot PendingSnapshot = new() { IsElevated = true, IsAvailable = false, Source = ThermalWire.RemoteSource };

    private readonly ISensorHostLauncher _launcher;
    private readonly IReadOnlyDictionary<string, string>? _aliases;
    private readonly IReadOnlyList<string>? _hiddenSensors;
    private readonly Action<string> _log;
    private readonly Options _options;
    private readonly object _gate = new();

    // _gate の下で読み書きする。
    private Session? _session;
    private SensorHostState _state = SensorHostState.NotStarted;
    private bool _hadSession;
    private ThermalSnapshot? _latest;
    private ThermalSampleFlags _latestFlags;
    private long _latestTimestamp;
    private bool _disposed;
    private string _pawnIoStatus = "not-started";
    private bool _initializationPending;

    private int _available;
    private bool _lastSampleFailed;
    private string? _lastFailureReason;
    private int _nextSessionId;

    public RemoteThermalProvider(
        ISensorHostLauncher launcher,
        IReadOnlyDictionary<string, string>? sensorAliases,
        IReadOnlyList<string>? hiddenSensors,
        Action<string> log,
        Options? options = null)
    {
        _launcher = launcher;
        _aliases = sensorAliases;
        _hiddenSensors = hiddenSensors;
        _log = log;
        _options = options ?? new Options();
    }

    /// <summary>状態が変わった。どのスレッドからも呼ばれる。ハンドラーは <see cref="State"/> を読み直す（順序が入れ替わっても最新を見る）。</summary>
    public event Action? StateChanged;

    public SensorHostState State
    {
        get { lock (_gate) { return _state; } }
    }

    public string Name => "LibreHardwareMonitor (sensor host)";

    public bool RequiresElevation => true;

    /// <summary>未起動のあいだだけ false（Hub は前回値 = <see cref="ThermalSnapshot.Empty"/> を使う）。一度起動したら true のまま。</summary>
    public bool IsAvailable => Volatile.Read(ref _available) != 0;

    public bool LastSampleFailed
    {
        get { lock (_gate) { return _lastSampleFailed; } }
    }

    public string? LastFailureReason
    {
        get { lock (_gate) { return _lastFailureReason; } }
    }

    /// <summary>ホストから受け取った PawnIO の状態（<c>Status</c>）。未起動は "not-started"。</summary>
    public string PawnIoStatus
    {
        get { lock (_gate) { return _pawnIoStatus; } }
    }

    public bool InitializationPending
    {
        get { lock (_gate) { return _initializationPending; } }
    }

    public void Initialize()
    {
        // 起動はユーザーがボタンを押したときだけ（決定事項 2）。
    }

    /// <summary>
    /// センサー ホストを起動する（温度欄のボタン）。起動中・接続済み・バージョン不一致のときは何もせず false。
    /// UI スレッドから呼んでよい（UAC の応答はバックグラウンドで待つ）。
    /// </summary>
    public bool TryStart()
    {
        Session session;
        lock (_gate)
        {
            if (_disposed || _state is SensorHostState.Starting or SensorHostState.Connected or SensorHostState.VersionMismatch)
            {
                return false;
            }

            string pipeName = SensorHostArguments.NewPipeName();
            NamedPipeServerStream server;
            try
            {
                server = _options.CreateServer(pipeName);
            }
            catch (Exception ex)
            {
                LogSafe($"sensor-host: パイプを作れないため起動しない exception={ex.GetType().Name}");
                return false;
            }

            session = new Session(this, ++_nextSessionId, pipeName, server);
            _session = session;
            _state = SensorHostState.Starting;
            _latest = null;
        }

        RaiseStateChanged();
        _ = Task.Run(() => RunSessionAsync(session));
        return true;
    }

    public ThermalSnapshot Sample(TimeSpan elapsed)
    {
        lock (_gate)
        {
            if (_state != SensorHostState.Connected || _latest is null)
            {
                _lastSampleFailed = false;
                return NotConnectedSnapshot;
            }

            if (_options.Time.GetElapsedTime(_latestTimestamp) > _options.StaleAfter)
            {
                _lastSampleFailed = true;
                _lastFailureReason = StaleReason;
                return _latest;
            }

            if ((_latestFlags & ThermalSampleFlags.InitializationPending) != 0)
            {
                _lastSampleFailed = true;
                _lastFailureReason = PendingReason;
                return PendingSnapshot;
            }

            _lastSampleFailed = (_latestFlags & ThermalSampleFlags.LastSampleFailed) != 0;
            _lastFailureReason = SampleFailedReason;
            return _latest;
        }
    }

    /// <summary>UI の終了時。<c>Shutdown</c> を送ってパイプを閉じるだけで、ホストの終了は待たない（B-15）。</summary>
    public void Dispose()
    {
        Session? session;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            session = _session;
            _session = null;
            _latest = null;
        }

        if (session is not null)
        {
            Span<byte> frame = stackalloc byte[ThermalWire.HeaderSize];
            ThermalWire.EncodeShutdown(frame);
            session.Channel.WriteFrame(frame);
            session.Channel.Dispose();
        }
    }

    // ================= セッション =================

    private sealed class Session(RemoteThermalProvider owner, int id, string pipeName, NamedPipeServerStream server) : IFrameHandler
    {
        public bool OnFrame(WireMessageType type, ReadOnlySpan<byte> payload) => owner.HandleFrame(this, type, payload);

        public int Id { get; } = id;
        public string PipeName { get; } = pipeName;
        public NamedPipeServerStream Server { get; } = server;
        public FrameChannel Channel { get; } = new(server);
        public SensorNameList Names { get; } = new();
        public ISensorHostProcess? Process { get; set; }
        public bool Launched { get; set; }
        private volatile bool _helloReceived;
        public bool HelloReceived { get => _helloReceived; set => _helloReceived = value; }
        public volatile bool HelloTimedOut;
        public bool Mismatch { get; set; }
        public bool FirstSampleLogged { get; set; }
        public SensorHostExitCode? Goodbye { get; set; }
    }

    private async Task RunSessionAsync(Session session)
    {
        try
        {
            string arguments = new SensorHostArguments(session.PipeName, _options.ParentProcessId, _options.ParentStartTime).Format();
            ISensorHostProcess process;
            try
            {
                process = _launcher.Launch(arguments);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ISensorHostLauncher.ErrorCancelled)
            {
                LogSafe("sensor-host: UAC が拒否されたため起動しない");
                EndSession(session);
                return;
            }
            catch (Exception ex)
            {
                LogSafe($"sensor-host: 起動に失敗した exception={ex.GetType().Name}");
                EndSession(session);
                return;
            }

            session.Process = process;
            session.Launched = true;
            Volatile.Write(ref _available, 1);
            int expectedPid = SafeId(process);
            LogSafe(string.Create(CultureInfo.InvariantCulture, $"sensor-host: 起動した pid={expectedPid}"));

            try
            {
                using var timeout = new CancellationTokenSource(_options.ConnectTimeout, _options.Time);
                await session.Server.WaitForConnectionAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (!session.Channel.IsDisposed)
                {
                    LogSafe(string.Create(CultureInfo.InvariantCulture,
                        $"sensor-host: {_options.ConnectTimeout.TotalSeconds:0} 秒以内に接続されないため待つのをやめる exception={ex.GetType().Name}"));
                }

                EndSession(session);
                return;
            }

            int clientPid = _options.GetClientProcessId(session.Server);
            if (clientPid == 0 || clientPid != expectedPid)
            {
                LogSafe(string.Create(CultureInfo.InvariantCulture, $"sensor-host: 接続の照合に失敗したため切断する client={clientPid} expected={expectedPid}"));
                EndSession(session);
                return;
            }

            // 接続しても Hello が届かなければ（相手が黙っている）、上限で切断する。起動中のまま止まらないようにする。
            FrameReadStatus result;
            using (_options.Time.CreateTimer(static state =>
                   {
                       var s = (Session)state!;
                       if (!s.HelloReceived)
                       {
                           s.HelloTimedOut = true;
                           s.Channel.Dispose();
                       }
                   }, session, _options.ConnectTimeout, Timeout.InfiniteTimeSpan))
            {
                result = await session.Channel.RunReceiveLoopAsync(session).ConfigureAwait(false);
            }

            if (session.HelloTimedOut)
            {
                LogSafe(string.Create(CultureInfo.InvariantCulture,
                    $"sensor-host: 接続してから {_options.ConnectTimeout.TotalSeconds:0} 秒以内に Hello が届かないため切断する"));
            }
            else if (result == FrameReadStatus.Invalid)
            {
                LogSafe("sensor-host: 壊れたフレームを受け取ったため切断する");
            }
            else if (result == FrameReadStatus.Rejected)
            {
                LogSafe("sensor-host: 想定外のメッセージを受け取ったため切断する type=" + session.Channel.LastType.ToString());
            }

            EndSession(session);
        }
        catch (Exception ex)
        {
            LogSafe($"sensor-host: 受信のループで例外が発生したため切断する exception={ex.GetType().Name}");
            EndSession(session);
        }
    }

    /// <summary>届いたフレームを 1 つ処理する。想定外なら false（切断する）。受信のループから呼ぶ。</summary>
    private bool HandleFrame(Session session, WireMessageType type, ReadOnlySpan<byte> payload)
    {
        switch (type)
        {
            case WireMessageType.Hello:
                return HandleHello(session, payload);

            case WireMessageType.Names:
                return session.HelloReceived && !session.Mismatch && session.Names.TryApply(payload);

            case WireMessageType.ThermalSample:
                return session.HelloReceived && !session.Mismatch && HandleSample(session, payload);

            case WireMessageType.Status:
                return session.HelloReceived && HandleStatus(payload);

            case WireMessageType.Log:
                if (!session.HelloReceived || !ThermalWire.TryDecodeLog(payload, out SensorHostLogLevel level, out string message))
                {
                    return false;
                }

                message = SanitizeHostLog(message);
                LogSafe(level switch
                {
                    SensorHostLogLevel.Warning => "sensor-host: [warning] " + message,
                    SensorHostLogLevel.Error => "sensor-host: [error] " + message,
                    _ => "sensor-host: " + message,
                });
                return true;

            case WireMessageType.Goodbye:
                if (!ThermalWire.TryDecodeGoodbye(payload, out SensorHostExitCode reason, out string detail))
                {
                    return false;
                }

                session.Goodbye = reason;
                if (reason == SensorHostExitCode.VersionMismatch)
                {
                    session.Mismatch = true;
                }

                LogSafe(string.Create(CultureInfo.InvariantCulture,
                    $"sensor-host: 終了の通知を受け取った reason={ExitCodeName((int)reason)}{(detail.Length == 0 ? "" : " detail=" + detail)}"));
                return true;

            default:
                // Configure と Shutdown は UI からホストへの向きだけ。
                return false;
        }
    }

    private bool HandleHello(Session session, ReadOnlySpan<byte> payload)
    {
        if (session.HelloReceived || !ThermalWire.TryDecodeHello(payload, out HelloMessage hello) || hello.Role != WireRole.SensorHost)
        {
            return false;
        }

        session.HelloReceived = true;
        FrameChannel channel = session.Channel;
        int length = ThermalWire.EncodeHello(channel.SendBuffer, WireRole.Ui, _options.ParentProcessId, _options.BuildId, _options.Version);
        var expected = new HelloMessage(ThermalWire.Magic, ThermalWire.ProtocolVersion, WireRole.Ui, _options.ParentProcessId, _options.BuildId, _options.Version);
        if (!hello.Matches(expected))
        {
            // 自分の Hello は送る。ホストが不一致を判断して Goodbye を送り、終了コード 3 で終わる。
            session.Mismatch = true;
            LogSafe($"sensor-host: バージョンが合わないため温度を取得しない ui={_options.Version} host={hello.Version}");
            channel.WriteFrame(channel.SendBuffer.AsSpan(0, length));
            SetState(session, SensorHostState.VersionMismatch);
            return true;
        }

        if (!channel.WriteFrame(channel.SendBuffer.AsSpan(0, length)))
        {
            return false;
        }

        length = ThermalWire.EncodeConfigure(channel.SendBuffer, _aliases, _hiddenSensors, out int dropped);
        if (length <= 0)
        {
            LogSafe("sensor-host: Configure を符号化できないため切断する");
            return false;
        }

        if (dropped > 0)
        {
            LogSafe(string.Create(CultureInfo.InvariantCulture, $"sensor-host: 上限を超える別名・非表示の設定 {dropped} 件を送らない"));
        }

        if (!channel.WriteFrame(channel.SendBuffer.AsSpan(0, length)))
        {
            return false;
        }

        LogSafe(string.Create(CultureInfo.InvariantCulture, $"sensor-host: 接続した pid={hello.ProcessId} version={hello.Version}"));
        SetState(session, SensorHostState.Connected);
        return true;
    }

    private bool HandleSample(Session session, ReadOnlySpan<byte> payload)
    {
        if (!ThermalWire.TryDecodeThermalSample(payload, session.Names, out ThermalSampleHeader header, out ThermalSnapshot? snapshot))
        {
            return false;
        }

        string pawnIo;
        lock (_gate)
        {
            if (_session != session)
            {
                return true;
            }

            _latest = snapshot;
            _latestFlags = header.Flags;
            _latestTimestamp = _options.Time.GetTimestamp();
            pawnIo = _pawnIoStatus;
        }

        if (!session.FirstSampleLogged)
        {
            session.FirstSampleLogged = true;
            try
            {
                _options.FirstSampleReceived?.Invoke(snapshot, pawnIo);
            }
            catch
            {
                // ログの失敗で受信を止めない。
            }
        }

        return true;
    }

    private bool HandleStatus(ReadOnlySpan<byte> payload)
    {
        if (!ThermalWire.TryDecodeStatus(payload, out SensorHostInitState state, out string pawnIo))
        {
            return false;
        }

        lock (_gate)
        {
            _pawnIoStatus = pawnIo;
            _initializationPending = state == SensorHostInitState.RetryPending;
        }

        LogSafe($"sensor-host: status state={state} pawnio={pawnIo}");
        return true;
    }

    private void SetState(Session session, SensorHostState state)
    {
        lock (_gate)
        {
            if (_session != session || _state == state)
            {
                return;
            }

            _state = state;
        }

        RaiseStateChanged();
    }

    /// <summary>セッションを終える。パイプを閉じ、状態を戻し、ホストの終了コードをログに残す（待つのはバックグラウンド）。</summary>
    private void EndSession(Session session)
    {
        bool raise = false;
        bool disposed;
        lock (_gate)
        {
            disposed = _disposed;
            if (_session == session)
            {
                _latest = null;
                _hadSession |= session.Launched;
                _state = session.Mismatch ? SensorHostState.VersionMismatch :
                         _hadSession ? SensorHostState.Stopped :
                         SensorHostState.NotStarted;
                raise = true;
            }
        }

        session.Channel.Dispose();
        if (raise)
        {
            if (session.Launched && !session.Mismatch)
            {
                LogSafe("sensor-host: 温度の取得が止まった（自動では起動し直さない。ボタンで再開する）");
            }

            RaiseStateChanged();
        }

        ISensorHostProcess? process = session.Process;
        if (process is null)
        {
            return;
        }

        if (disposed)
        {
            process.Dispose();
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                int pid = SafeId(process);
                string code = process.TryGetExitCode(_options.ExitCodeWait, out int exitCode)
                    ? string.Create(CultureInfo.InvariantCulture, $"{exitCode} ({ExitCodeName(exitCode)})")
                    : "unknown";
                LogSafe(string.Create(CultureInfo.InvariantCulture, $"sensor-host: 終了した pid={pid} exitCode={code}"));
            }
            catch
            {
                // 終了コードのログの失敗は無視する。
            }
            finally
            {
                process.Dispose();
            }
        });
    }

    private static int SafeId(ISensorHostProcess process)
    {
        try
        {
            return process.Id;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>終了コードの名前（ログ用）。</summary>
    internal static string ExitCodeName(int exitCode) => (SensorHostExitCode)exitCode switch
    {
        SensorHostExitCode.Normal => "normal",
        SensorHostExitCode.InvalidArguments => "invalid-arguments",
        SensorHostExitCode.VersionMismatch => "version-mismatch",
        SensorHostExitCode.NotElevated => "not-elevated",
        SensorHostExitCode.ConnectionFailed => "connection-failed",
        SensorHostExitCode.ParentExited => "parent-exited",
        SensorHostExitCode.Watchdog => "watchdog",
        SensorHostExitCode.Unexpected => "unexpected",
        _ => "other",
    };

    private void RaiseStateChanged()
    {
        try
        {
            StateChanged?.Invoke();
        }
        catch
        {
            // 購読側の例外で受信を止めない。
        }
    }

    /// <summary>ホストから届いたログの制御文字（CR・LF など）を空白に置き換える（ログの行の偽装を防ぐ）。ログは稀なので確保してよい。</summary>
    internal static string SanitizeHostLog(string message)
    {
        int i = 0;
        while (i < message.Length && !char.IsControl(message[i]))
        {
            i++;
        }

        if (i == message.Length)
        {
            return message;
        }

        return string.Create(message.Length, message, static (span, m) =>
        {
            for (int j = 0; j < span.Length; j++)
            {
                span[j] = char.IsControl(m[j]) ? ' ' : m[j];
            }
        });
    }

    private void LogSafe(string message)
    {
        try
        {
            _log(message);
        }
        catch
        {
            // ログの失敗は無視する。
        }
    }
}
