using System.Globalization;
using System.IO;
using Monitor.Core.Abstractions;
using Monitor.Core.Models;
using Monitor.Core.SensorHost;

namespace Monitor.App.SensorHost;

/// <summary>
/// センサー ホスト（昇格したプロセス）の中のループ（B-19、§4.6）。接続と照合が済んだパイプを受け取り、
/// <c>Hello</c> → UI の <c>Hello</c> の照合 → <c>Configure</c> の受け取り → プロバイダの初期化 → 一定間隔で <c>Sample</c> して
/// <c>ThermalSample</c> を送る。<c>Status</c> と <c>Log</c> は変わったときだけ送る。
/// <para>
/// ファイルを読まず書かず、UI から受け取ったパスを使わない。UI からの入力（<c>Hello</c>・<c>Configure</c>・<c>Shutdown</c>）は
/// 長さと件数を検査し、ほかの種別や壊れたフレームが届いたら切断して終わる（UI は乗っ取られうる前提で信頼しない）。
/// </para>
/// </summary>
internal sealed class SensorHostLoop
{
    internal sealed class Options
    {
        public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(5);

        public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(10);

        public TimeProvider Time { get; init; } = TimeProvider.System;

        public int ProcessId { get; init; } = Environment.ProcessId;

        public Guid BuildId { get; init; } = SensorHostPipe.BuildId;

        public string Version { get; init; } = SensorHostPipe.Version;

        /// <summary>UI へ送るログの 1 分あたりの上限（§4.2）。</summary>
        public int MaxLogsPerMinute { get; init; } = 20;
    }

    private const string InitializeCall = "initialize";
    private const string SampleCall = "sample";
    private const string DisposeCall = "dispose";

    private readonly FrameChannel _channel;
    private readonly Func<IReadOnlyDictionary<string, string>, IReadOnlyList<string>, IThermalProvider> _createProvider;
    private readonly Options _options;
    private readonly SensorHostWatchdog? _watchdog;
    private readonly SensorNameTable _names = new();
    private readonly Queue<long> _logTimes = new();
    private int _droppedLogs;
    private int _shutdownRequested;
    private int _peerClosed;
    private int _protocolError;
    private uint _sequence;
    private bool _failing;
    private int _consecutiveFailures;
    private SensorHostInitState _sentState = (SensorHostInitState)ushort.MaxValue;
    private string? _sentPawnIo;

    /// <param name="pipe">接続と照合が済んだパイプ。このループが閉じる。</param>
    /// <param name="createProvider">UI から受け取った別名と非表示の一覧で、温度のプロバイダを作る（本番は <c>LhmThermalProvider</c>）。</param>
    public SensorHostLoop(
        Stream pipe,
        Func<IReadOnlyDictionary<string, string>, IReadOnlyList<string>, IThermalProvider> createProvider,
        Options? options = null,
        SensorHostWatchdog? watchdog = null)
    {
        _channel = new FrameChannel(pipe);
        _createProvider = createProvider;
        _options = options ?? new Options();
        _watchdog = watchdog;
    }

    /// <summary>UI から <c>Shutdown</c> を受け取ったか。</summary>
    public bool ShutdownRequested => Volatile.Read(ref _shutdownRequested) != 0;

    /// <summary>
    /// ループを回し、終了コードを返す。<paramref name="stop"/> は親のプロセスの終了など、外からの停止。
    /// 例外は投げない（想定外の例外は <see cref="SensorHostExitCode.Unexpected"/>）。
    /// </summary>
    public async Task<SensorHostExitCode> RunAsync(CancellationToken stop = default)
    {
        try
        {
            return await RunCoreAsync(stop).ConfigureAwait(false);
        }
        catch
        {
            await TrySendGoodbyeAsync(SensorHostExitCode.Unexpected, "unexpected exception").ConfigureAwait(false);
            return SensorHostExitCode.Unexpected;
        }
        finally
        {
            _channel.Dispose();
        }
    }

    private async Task<SensorHostExitCode> RunCoreAsync(CancellationToken stop)
    {
        int length = ThermalWire.EncodeHello(_channel.SendBuffer, WireRole.SensorHost, _options.ProcessId, _options.BuildId, _options.Version);
        if (!await _channel.WriteFrameAsync(length).ConfigureAwait(false))
        {
            return SensorHostExitCode.ConnectionFailed;
        }

        IReadOnlyDictionary<string, string> aliases;
        IReadOnlyList<string> hidden;
        using (var timeout = new CancellationTokenSource(_options.HandshakeTimeout, _options.Time))
        using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(stop, timeout.Token))
        {
            if (await _channel.ReadFrameAsync(handshake.Token).ConfigureAwait(false) != FrameReadStatus.Frame ||
                _channel.LastType != WireMessageType.Hello ||
                !ThermalWire.TryDecodeHello(_channel.LastPayload, out HelloMessage ui) ||
                ui.Role != WireRole.Ui)
            {
                return await FailAsync(stop, "handshake").ConfigureAwait(false);
            }

            var expected = new HelloMessage(ThermalWire.Magic, ThermalWire.ProtocolVersion, WireRole.SensorHost, _options.ProcessId, _options.BuildId, _options.Version);
            if (!ui.Matches(expected))
            {
                await TrySendGoodbyeAsync(SensorHostExitCode.VersionMismatch,
                    string.Create(CultureInfo.InvariantCulture, $"ui={ui.Version} host={_options.Version}")).ConfigureAwait(false);
                return SensorHostExitCode.VersionMismatch;
            }

            if (await _channel.ReadFrameAsync(handshake.Token).ConfigureAwait(false) != FrameReadStatus.Frame ||
                _channel.LastType != WireMessageType.Configure ||
                !ThermalWire.TryDecodeConfigure(_channel.LastPayload, out Dictionary<string, string> a, out List<string> h))
            {
                return await FailAsync(stop, "configure").ConfigureAwait(false);
            }

            aliases = a;
            hidden = h;
        }

        IThermalProvider provider = _createProvider(aliases, hidden);
        using var loop = CancellationTokenSource.CreateLinkedTokenSource(stop);
        Task reader = ReadUiAsync(loop);
        try
        {
            await LogAsync(SensorHostLogLevel.Info, string.Create(CultureInfo.InvariantCulture,
                $"started pid={_options.ProcessId} version={_options.Version} aliases={aliases.Count} hidden={hidden.Count}")).ConfigureAwait(false);

            _watchdog?.Enter(InitializeCall);
            try
            {
                provider.Initialize();
            }
            catch
            {
                // 契約上は投げない。投げても以降のサンプルで失敗として伝わる。
            }
            finally
            {
                _watchdog?.Exit();
            }

            IThermalProviderStatus? status = provider as IThermalProviderStatus;
            await SendStatusIfChangedAsync(provider, status).ConfigureAwait(false);
            await LogAsync(SensorHostLogLevel.Info, string.Create(CultureInfo.InvariantCulture,
                $"initialized available={provider.IsAvailable} state={StateOf(provider, status)} pawnio={status?.PawnIoStatus ?? "n/a"}")).ConfigureAwait(false);

            long last = _options.Time.GetTimestamp();
            using var timer = new PeriodicTimer(_options.Interval, _options.Time);
            // 最初のサンプルは初期化の直後に送り、UI に早く値を出す。
            do
            {
                long now = _options.Time.GetTimestamp();
                TimeSpan elapsed = _options.Time.GetElapsedTime(last, now);
                last = now;
                if (!await SampleAndSendAsync(provider, status, elapsed).ConfigureAwait(false))
                {
                    Interlocked.Exchange(ref _peerClosed, 1);
                    break;
                }
            }
            while (await WaitAsync(timer, loop.Token).ConfigureAwait(false));
        }
        finally
        {
            loop.Cancel();
            _watchdog?.Enter(DisposeCall);
            try
            {
                provider.Dispose();
            }
            catch
            {
                // 破棄の失敗は無視する。
            }
            finally
            {
                _watchdog?.Exit();
            }
        }

        SensorHostExitCode code =
            ShutdownRequested ? SensorHostExitCode.Normal :
            stop.IsCancellationRequested ? SensorHostExitCode.ParentExited :
            SensorHostExitCode.ConnectionFailed;
        if (Volatile.Read(ref _peerClosed) == 0)
        {
            await TrySendGoodbyeAsync(code, Volatile.Read(ref _protocolError) != 0 ? "protocol error" : "").ConfigureAwait(false);
        }

        // 読み手は、パイプを閉じると終わる（RunAsync の finally）。ここでは待たない。
        _ = reader;
        return code;
    }

    private static async ValueTask<bool> WaitAsync(PeriodicTimer timer, CancellationToken token)
    {
        try
        {
            return await timer.WaitForNextTickAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async ValueTask<SensorHostExitCode> FailAsync(CancellationToken stop, string what)
    {
        if (stop.IsCancellationRequested)
        {
            return SensorHostExitCode.ParentExited;
        }

        await TrySendGoodbyeAsync(SensorHostExitCode.ConnectionFailed, what).ConfigureAwait(false);
        return SensorHostExitCode.ConnectionFailed;
    }

    /// <summary>UI からのフレームを読む。<c>Shutdown</c> で正常に、閉じた・ほかの種別・壊れたフレームで異常として、ループを止める。</summary>
    private async Task ReadUiAsync(CancellationTokenSource loop)
    {
        while (true)
        {
            FrameReadStatus result = await _channel.ReadFrameAsync().ConfigureAwait(false);
            if (result == FrameReadStatus.Frame && _channel.LastType == WireMessageType.Shutdown && _channel.LastPayloadLength == 0)
            {
                Interlocked.Exchange(ref _shutdownRequested, 1);
            }
            else if (result == FrameReadStatus.Closed)
            {
                Interlocked.Exchange(ref _peerClosed, 1);
            }
            else
            {
                Interlocked.Exchange(ref _protocolError, 1);
            }

            try
            {
                loop.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // ループはすでに終わっている。
            }

            return;
        }
    }

    private async ValueTask<bool> SampleAndSendAsync(IThermalProvider provider, IThermalProviderStatus? status, TimeSpan elapsed)
    {
        ThermalSnapshot snapshot;
        bool failed;
        _watchdog?.Enter(SampleCall);
        try
        {
            snapshot = provider.Sample(elapsed);
            failed = provider.LastSampleFailed;
        }
        catch
        {
            snapshot = ThermalSnapshot.Empty;
            failed = true;
        }
        finally
        {
            _watchdog?.Exit();
        }

        if (!await SendStatusIfChangedAsync(provider, status).ConfigureAwait(false))
        {
            return false;
        }

        if (!await LogFailureTransitionAsync(provider, failed).ConfigureAwait(false))
        {
            return false;
        }

        ThermalSampleFlags flags = ThermalSampleFlags.None;
        if (snapshot.IsAvailable) flags |= ThermalSampleFlags.IsAvailable;
        if (snapshot.IsElevated) flags |= ThermalSampleFlags.IsElevated;
        if (failed) flags |= ThermalSampleFlags.LastSampleFailed;
        if (status?.InitializationPending == true) flags |= ThermalSampleFlags.InitializationPending;

        _names.Register(snapshot);
        while (_names.HasPending)
        {
            int namesLength = ThermalWire.EncodeNames(_channel.SendBuffer, _names.Version, _names.Names, _names.PendingStart, out int encoded);
            if (encoded == 0 || !await _channel.WriteFrameAsync(namesLength).ConfigureAwait(false))
            {
                return false;
            }

            _names.MarkSent(encoded);
        }

        int length = ThermalWire.EncodeThermalSample(_channel.SendBuffer, ++_sequence, flags, snapshot, _names);
        return await _channel.WriteFrameAsync(length).ConfigureAwait(false);
    }

    private async ValueTask<bool> LogFailureTransitionAsync(IThermalProvider provider, bool failed)
    {
        if (failed)
        {
            _consecutiveFailures++;
            if (!_failing)
            {
                _failing = true;
                return await LogAsync(SensorHostLogLevel.Warning, "温度の取得に失敗した [" + (provider.LastFailureReason ?? "unknown") + "]").ConfigureAwait(false);
            }
        }
        else if (_failing)
        {
            _failing = false;
            int failures = _consecutiveFailures;
            _consecutiveFailures = 0;
            return await LogAsync(SensorHostLogLevel.Info, string.Create(CultureInfo.InvariantCulture, $"温度の取得が回復した（連続失敗 {failures} 回）")).ConfigureAwait(false);
        }
        else
        {
            _consecutiveFailures = 0;
        }

        return true;
    }

    private static SensorHostInitState StateOf(IThermalProvider provider, IThermalProviderStatus? status) =>
        status?.InitializationPending == true ? SensorHostInitState.RetryPending :
        provider.IsAvailable ? SensorHostInitState.Ready :
        SensorHostInitState.Unsupported;

    private async ValueTask<bool> SendStatusIfChangedAsync(IThermalProvider provider, IThermalProviderStatus? status)
    {
        SensorHostInitState state = StateOf(provider, status);
        string pawnIo = status?.PawnIoStatus ?? "n/a";
        if (state == _sentState && string.Equals(pawnIo, _sentPawnIo, StringComparison.Ordinal))
        {
            return true;
        }

        _sentState = state;
        _sentPawnIo = pawnIo;
        int length = ThermalWire.EncodeStatus(_channel.SendBuffer, state, pawnIo);
        return await _channel.WriteFrameAsync(length).ConfigureAwait(false);
    }

    /// <summary>UI にログを送る。1 分あたり <see cref="Options.MaxLogsPerMinute"/> 行を超えた分は捨て、次に送れる行に捨てた行数を添える。</summary>
    private async ValueTask<bool> LogAsync(SensorHostLogLevel level, string message)
    {
        long now = _options.Time.GetTimestamp();
        while (_logTimes.Count > 0 && _options.Time.GetElapsedTime(_logTimes.Peek(), now) >= TimeSpan.FromMinutes(1))
        {
            _logTimes.Dequeue();
        }

        if (_logTimes.Count >= _options.MaxLogsPerMinute)
        {
            _droppedLogs++;
            return true;
        }

        _logTimes.Enqueue(now);
        if (_droppedLogs > 0)
        {
            message = string.Create(CultureInfo.InvariantCulture, $"{message}（ログの上限で {_droppedLogs} 行を省略）");
            _droppedLogs = 0;
        }

        int length = ThermalWire.EncodeLog(_channel.SendBuffer, level, message);
        return await _channel.WriteFrameAsync(length).ConfigureAwait(false);
    }

    private async ValueTask TrySendGoodbyeAsync(SensorHostExitCode reason, string detail)
    {
        if (_channel.IsDisposed)
        {
            return;
        }

        int length = ThermalWire.EncodeGoodbye(_channel.SendBuffer, reason, detail);
        await _channel.WriteFrameAsync(length).ConfigureAwait(false);
    }
}
