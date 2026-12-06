using System.Diagnostics;
using Monitor.Core.Abstractions;
using Monitor.Core.Alerts;
using Monitor.Core.Models;

namespace Monitor.Core;

public sealed class MetricsHubOptions
{
    /// <summary>CPU/Mem/Disk/Net/GPU をサンプリングする間隔。</summary>
    public TimeSpan FastInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>プロセス一覧をサンプリングする間隔。</summary>
    public TimeSpan ProcessInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>温度・ファンをサンプリングする間隔。ハードウェア走査の負荷を抑える。</summary>
    public TimeSpan ThermalInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>ボリュームのキャッシュを読み取る間隔。</summary>
    public TimeSpan VolumeInterval { get; init; } = TimeSpan.FromSeconds(5);

    public int TopProcessCount { get; init; } = 8;

    /// <summary>ループ停止と破棄を待つ合計の最大時間。期限後も後片付けはバックグラウンドで続ける。</summary>
    public TimeSpan DisposeTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// 診断ログの出力先（メッセージ, 例外）。バックグラウンドスレッドから呼ばれるため、実装はスレッドセーフであること。
    /// 同じ失敗が続く間は連打せず、失敗開始時と回復時にだけ呼ばれる。sink 自体の例外は hub 内で握りつぶす。
    /// </summary>
    public Action<string, Exception?>? Log { get; init; }

    /// <summary>警告の遷移（発報・昇格・降格・解除）を 1 行ずつ書く先（B-13）。null なら記録しない。サンプルを公開する経路
    /// （バックグラウンドのスレッド）から呼ばれるため、実装はスレッドセーフであること。</summary>
    public Action<string>? AlertLog { get; init; }

    /// <summary>警告の閾値（B-06）。起動時に設定から 1 回だけ解決したものを渡す。未指定なら既定値。
    /// Hub の警告トラッカー・遷移の記録と、<see cref="MetricsHub.Thresholds"/> を通じて ViewModel が使う。</summary>
    public AlertThresholdSet Thresholds { get; init; } = AlertThresholdSet.Default;
}

/// <summary>
/// サンプリングの司令塔。バックグラウンドスレッドで1本のループを回し、各 <see cref="IMetricProvider{T}"/> を
/// 定期的に呼び出して <see cref="MetricsSnapshot"/> を組み立てる。
/// </summary>
public sealed class MetricsHub : IAsyncDisposable
{
    public const int UnavailableAfterConsecutiveFailures = 3;

    private MetricSources _unavailableSources;
    private readonly MetricsHubOptions _options;
    private readonly IMetricProvider<CpuSnapshot> _cpu;
    private readonly IMetricProvider<MemorySnapshot> _memory;
    private readonly IMetricProvider<DiskSnapshot> _disk;
    private readonly IMetricProvider<NetworkSnapshot> _network;
    private readonly IMetricProvider<GpuSnapshot> _gpu;
    private readonly IMetricProvider<ProcessSnapshot> _processes;
    private readonly IThermalProvider _thermal;
    private readonly IMetricProvider<IReadOnlyList<VolumeSnapshot>> _volumes;

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private readonly object _lifecycleGate = new();
    private Task? _disposeTask;
    private volatile MetricsSnapshot? _latest;
    private int _processSamplingEnabled = 1;
    private readonly IDetailSamplingProvider? _cpuDetails;
    private readonly object _snapshotLock = new();
    private readonly DiskBusyAlertTracker _diskAlertTracker;
    private readonly AlertSnapshotObserver? _alertObserver;
    private readonly NetworkLinkAlertTracker _networkAlertTracker;
    private readonly ProcessCpuAlertTracker _processAlertTracker;
    private readonly object _alertWriteGate = new();
    private readonly FailureTracker _alertObserverFailures;
    private TimeSpan _diskElapsedSinceSuccess;
    private DiskSnapshot _lastSuccessfulDisk = DiskSnapshot.Empty;
    private CpuSnapshot _lastCpu = CpuSnapshot.Empty;
    private MemorySnapshot _lastMemory = MemorySnapshot.Empty;
    private DiskSnapshot _lastDisk = DiskSnapshot.Empty;
    private NetworkSnapshot _lastNetwork = NetworkSnapshot.Empty;
    private AlertLevel _lastNetworkAlert;
    private AlertLevel _lastProcessAlert;
    private string? _lastNetworkName;
    private ProcessAlertInfo? _lastProcessInfo;
    private AlertDetails _details = AlertDetails.None;
    private GpuSnapshot _lastGpu = GpuSnapshot.Empty;
    private ProcessSnapshot _lastProcesses = ProcessSnapshot.Empty;
    private ThermalSnapshot _lastThermal = ThermalSnapshot.Empty;
    private IReadOnlyList<VolumeSnapshot> _lastVolumes = Array.Empty<VolumeSnapshot>();

    // 失敗の連続状態。ログを「失敗開始時 1 回・回復時 1 回」に絞るために使う。
    // プロバイダ単位のものは担当レーンからしか触らないが、Publish の購読者用は全レーンから触るため、
    // FailureTracker 自体を lock で保護して一律にスレッドセーフにしている。
    private readonly FailureTracker _cpuFailures;
    private readonly FailureTracker _memoryFailures;
    private readonly FailureTracker _diskFailures;
    private readonly FailureTracker _networkFailures;
    private readonly FailureTracker _gpuFailures;
    private readonly FailureTracker _processFailures;
    private readonly FailureTracker _thermalFailures;
    private readonly FailureTracker _volumeFailures;
    private readonly FailureTracker _diskAlertFailures;
    private readonly FailureTracker _networkAlertFailures;
    private readonly FailureTracker _processAlertFailures;
    private readonly FailureTracker _subscriberFailures;
    private readonly FailureTracker _fastLaneFailures;
    private readonly FailureTracker _processLaneFailures;
    private readonly FailureTracker _thermalLaneFailures;
    private readonly FailureTracker _volumeLaneFailures;

    /// <summary>テスト用の seam。各レーンの 1 周の先頭（try の内側）でレーン名を渡して呼ばれる。</summary>
    internal Action<string>? LaneIterationHookForTest { get; set; }

    public MetricsHub(
        MetricsHubOptions options,
        IMetricProvider<CpuSnapshot> cpu,
        IMetricProvider<MemorySnapshot> memory,
        IMetricProvider<DiskSnapshot> disk,
        IMetricProvider<NetworkSnapshot> network,
        IMetricProvider<GpuSnapshot> gpu,
        IMetricProvider<ProcessSnapshot> processes,
        IThermalProvider thermal,
        IMetricProvider<IReadOnlyList<VolumeSnapshot>> volumes)
    {
        _options = options;
        // B-28: Busy% の分布（1 時間ごと・終了時）を診断ログへ出す。出力先が無ければ採取しない。
        _diskAlertTracker = new DiskBusyAlertTracker(
            distributionLog: options.Log is null ? null : message => LogSafe(message, null),
            thresholds: options.Thresholds);
        _networkAlertTracker = new NetworkLinkAlertTracker(options.Thresholds);
        _processAlertTracker = new ProcessCpuAlertTracker(options.Thresholds);
        _alertObserver = options.AlertLog is null
            ? null
            : new AlertSnapshotObserver(options.Thresholds);
        _cpu = cpu;
        _memory = memory;
        _disk = disk;
        _network = network;
        _gpu = gpu;
        _processes = processes;
        _thermal = thermal;
        _volumes = volumes;
        _cpuDetails = cpu as IDetailSamplingProvider;

        // ログ用デリゲートは 1 度だけ生成し、毎秒のサンプリングで割り当てを発生させない。
        Action<string, Exception?> log = LogSafe;
        _cpuFailures = new FailureTracker(ProviderLabel(cpu), log);
        _memoryFailures = new FailureTracker(ProviderLabel(memory), log);
        _diskFailures = new FailureTracker(ProviderLabel(disk), log);
        _networkFailures = new FailureTracker(ProviderLabel(network), log);
        _gpuFailures = new FailureTracker(ProviderLabel(gpu), log);
        _processFailures = new FailureTracker(ProviderLabel(processes), log);
        _thermalFailures = new FailureTracker(ProviderLabel(thermal), log);
        _volumeFailures = new FailureTracker(ProviderLabel(volumes), log);
        _alertObserverFailures = new FailureTracker("警告遷移の記録", log);
        _diskAlertFailures = new FailureTracker("DiskBusyAlertTracker の更新", log);
        _networkAlertFailures = new FailureTracker("NetworkLinkAlertTracker の更新", log);
        _processAlertFailures = new FailureTracker("ProcessCpuAlertTracker の更新", log);
        _subscriberFailures = new FailureTracker("SnapshotAvailable 購読者", log);
        _fastLaneFailures = new FailureTracker("fast レーン", log);
        _processLaneFailures = new FailureTracker("process レーン", log);
        _thermalLaneFailures = new FailureTracker("thermal レーン", log);
        _volumeLaneFailures = new FailureTracker("volume レーン", log);

        History = new MetricsHistory();
    }

    /// <summary>
    /// バックグラウンドスレッド上で発火する。購読側が UI へのマーシャリング責任を持つ。
    /// </summary>
    public event Action<MetricsSnapshot>? SnapshotAvailable;

    /// <summary>
    /// 履歴を進めた公開（fast レーン）のあと、<see cref="SnapshotAvailable"/> に続けてバックグラウンドスレッドで発火する（B-14）。
    /// 公開したレーン自身が発火するので、ほかのレーン（プロセス・温度・ボリューム）の公開と取り違えない。引数を持たず確保しない。
    /// </summary>
    public event Action? HistoryAppended;

    public MetricsSnapshot? Latest => _latest;

    public MetricsHistory History { get; }

    /// <summary>プロセス一覧の需要を通知する。非表示時は全プロセス走査を止める。</summary>
    /// <summary>警告の閾値（B-06）。ViewModel が表示側の判定に使う。</summary>
    public AlertThresholdSet Thresholds => _options.Thresholds;

    /// <summary>最新のスナップショットと、それと同じ公開で確定した警告の原因の組（B-12）。警告レベルと原因が食い違わない。</summary>
    public bool TryGetLatest(out MetricsSnapshot snapshot, out AlertDetails details)
    {
        lock (_snapshotLock)
        {
            details = _details;
            if (_latest is MetricsSnapshot latest)
            {
                snapshot = latest;
                return true;
            }

            snapshot = null!;
            return false;
        }
    }

    /// <summary>最新の公開で確定した警告の原因（B-12）。</summary>
    public AlertDetails LatestAlertDetails
    {
        get
        {
            lock (_snapshotLock)
            {
                return _details;
            }
        }
    }

    internal ProcessCpuAlertTracker ProcessAlertTrackerForTest => _processAlertTracker;

    public void SetProcessSamplingEnabled(bool enabled) =>
        Volatile.Write(ref _processSamplingEnabled, enabled ? 1 : 0);

    /// <summary>CPU コア別値の需要を通知する。概要値の取得は継続する。</summary>
    public void SetCpuDetailSamplingEnabled(bool enabled) =>
        _cpuDetails?.SetDetailSamplingEnabled(enabled);

    public void Start()
    {
        lock (_lifecycleGate)
        {
            if (_cts is not null || _disposeTask is not null) return;
            var cts = new CancellationTokenSource();
            _cts = cts;
            _loopTask = Task.Run(() => RunLoopAsync(cts.Token));
        }
    }

    private async Task RunLoopAsync(CancellationToken token)
    {
        // PDH の初期化などは遅い可能性があるため、UI スレッドをブロックしないようここで行う。
        InitializeAll(token);
        if (token.IsCancellationRequested)
        {
            return;
        }

        try
        {
            await Task.WhenAll(
                RunFastLaneAsync(token),
                RunProcessLaneAsync(token),
                RunThermalLaneAsync(token),
                RunVolumeLaneAsync(token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Dispose による正常終了。
        }
    }

    private async Task RunFastLaneAsync(CancellationToken token)
    {
        var stopwatch = Stopwatch.StartNew();
        using var timer = new PeriodicTimer(_options.FastInterval);

        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                // ループ本体の例外でレーンが静かに止まらないよう、待機以外はすべて try の内側で行う。
                try
                {
                    LaneIterationHookForTest?.Invoke("fast");

                    TimeSpan elapsed = stopwatch.Elapsed;
                    stopwatch.Restart();

                    CpuSnapshot cpu = SampleSafe(_cpu, _cpuFailures, elapsed, _lastCpu);
                    MemorySnapshot memory = SampleSafe(_memory, _memoryFailures, elapsed, _lastMemory);
                    DiskSnapshot disk = SampleDisk(elapsed);
                    NetworkSnapshot network = SampleSafe(_network, _networkFailures, elapsed, _lastNetwork);
                    // 取得成功時だけリンク切断の警告を更新する。失敗時は前回のレベルを保ち、切断の観測時間は数え直す（B-12）。
                    AlertLevel? networkAlert = null;
                    string? networkName = null;
                    if (!_networkFailures.HasFailures)
                    {
                        networkAlert = UpdateNetworkAlertSafe(network, elapsed);
                        networkName = _networkAlertTracker.LastInUse; // レベルと同じレーンの同じ時点で読み、同じ公開で確定させる
                    }
                    else _networkAlertTracker.Invalidate();
                    GpuSnapshot gpu = SampleSafe(_gpu, _gpuFailures, elapsed, _lastGpu);

                    Publish(cpu: cpu, memory: memory, disk: disk, network: network, gpu: gpu, appendHistory: true, networkAlert: networkAlert, networkName: networkName,
                        updatedSources: MetricSources.Fast,
                        unavailableSources: Unavailable(_cpuFailures, MetricSources.Cpu)
                            | Unavailable(_memoryFailures, MetricSources.Memory)
                            | Unavailable(_diskFailures, MetricSources.Disk)
                            | Unavailable(_networkFailures, MetricSources.Network)
                            | Unavailable(_gpuFailures, MetricSources.Gpu));
                    _fastLaneFailures.RecordSuccess();
                }
                catch (Exception ex) when (!IsCancellation(ex, token))
                {
                    _fastLaneFailures.RecordFailure(ex);
                }
            }
        }
        finally
        {
            // 終了時: このレーンの最後のサンプルを取り込んだあとで、Busy% の分布を書き出す（B-28）。
            // 他のレーンの終了は待たない。
            try { _diskAlertTracker.FlushDistribution(); }
            catch (Exception ex) { LogSafe("MetricsHub: Busy の分布の書き出しに失敗しました", ex); }
        }
    }

    /// <summary>
    /// 取得成功時だけ高 Busy 警告を更新する。失敗時は前回の装飾済みスナップショットを保持する。
    /// </summary>
    internal DiskSnapshot SampleDisk(TimeSpan elapsed)
    {
        _diskElapsedSinceSuccess += elapsed;
        DiskSnapshot raw = SampleSafe(_disk, _diskFailures, elapsed, _lastSuccessfulDisk);
        if (_diskFailures.HasFailures) return _lastSuccessfulDisk;

        // 失敗中は警告の時計を進めず、成功時には実際の取得間隔を渡す。
        _lastSuccessfulDisk = UpdateDiskAlertsSafe(raw, _diskElapsedSinceSuccess, elapsed);
        _diskElapsedSinceSuccess = TimeSpan.Zero;
        return _lastSuccessfulDisk;
    }

    /// <summary>リンク切断のトラッカー自身の失敗では、警告なしとして公開を続ける。</summary>
    private AlertLevel UpdateNetworkAlertSafe(NetworkSnapshot raw, TimeSpan elapsed)
    {
        try
        {
            AlertLevel level = _networkAlertTracker.Update(raw, elapsed);
            _networkAlertFailures.RecordSuccess();
            return level;
        }
        catch (Exception ex)
        {
            _networkAlertFailures.RecordFailure(ex);
            return AlertLevel.None;
        }
    }

    /// <summary>CPU 張り付きのトラッカー自身の失敗では、警告なしとして公開を続ける。</summary>
    private AlertLevel UpdateProcessAlertSafe(ProcessSnapshot raw, TimeSpan elapsed)
    {
        try
        {
            AlertLevel level = _processAlertTracker.Update(
                raw.Processes, (_processes as IProcessAlertCandidateSource)?.AlertCandidates, elapsed);
            _processAlertFailures.RecordSuccess();
            return level;
        }
        catch (Exception ex)
        {
            _processAlertFailures.RecordFailure(ex);
            return AlertLevel.None;
        }
    }

    /// <summary>警告トラッカー自身の失敗では、警告なしの生値で公開を続ける。</summary>
    private DiskSnapshot UpdateDiskAlertsSafe(DiskSnapshot rawDisk, TimeSpan elapsed, TimeSpan measuredInterval)
    {
        try
        {
            DiskSnapshot disk = _diskAlertTracker.Update(rawDisk, elapsed, measuredInterval);
            _diskAlertFailures.RecordSuccess();
            return disk;
        }
        catch (Exception ex)
        {
            _diskAlertFailures.RecordFailure(ex);
            return rawDisk;
        }
    }

    private async Task RunProcessLaneAsync(CancellationToken token)
    {
        var stopwatch = Stopwatch.StartNew();
        ProcessSnapshot last = ProcessSnapshot.Empty;
        using var timer = new PeriodicTimer(_options.ProcessInterval);

        while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
        {
            try
            {
                LaneIterationHookForTest?.Invoke("process");

                TimeSpan elapsed = stopwatch.Elapsed;
                stopwatch.Restart();
                // 折りたたんだ間は計測を止める。CPU 張り付きの警告（B-12。既定は無効）を有効にしたときだけ、見出しに出すため
                // 折りたたんでも計測する。
                bool enabled = Volatile.Read(ref _processSamplingEnabled) != 0 || _options.Thresholds.ProcessCpuAlertEnabled;
                AlertLevel? processAlert = AlertLevel.None;
                ProcessAlertInfo? processInfo = null;
                if (enabled)
                {
                    last = SampleSafe(_processes, _processFailures, elapsed, last);
                    if (!_processFailures.HasFailures)
                    {
                        processAlert = UpdateProcessAlertSafe(last, elapsed);
                        processInfo = processAlert == AlertLevel.None ? null : _processAlertTracker.Current;
                    }
                    else
                    {
                        processAlert = null;
                        _processAlertTracker.Invalidate();
                    }
                }

                Publish(processes: enabled ? last : ProcessSnapshot.Empty, updatedSources: MetricSources.Processes, unavailableSources: Unavailable(_processFailures, MetricSources.Processes), processAlert: processAlert, processInfo: processInfo);
                _processLaneFailures.RecordSuccess();
            }
            catch (Exception ex) when (!IsCancellation(ex, token))
            {
                _processLaneFailures.RecordFailure(ex);
            }
        }
    }

    private async Task RunThermalLaneAsync(CancellationToken token)
    {
        var stopwatch = Stopwatch.StartNew();
        ThermalSnapshot last = ThermalSnapshot.Empty;
        using var timer = new PeriodicTimer(_options.ThermalInterval);

        while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
        {
            try
            {
                LaneIterationHookForTest?.Invoke("thermal");

                TimeSpan elapsed = stopwatch.Elapsed;
                stopwatch.Restart();
                last = SampleSafe(_thermal, _thermalFailures, elapsed, last);
                Publish(thermal: last, updatedSources: MetricSources.Thermal, unavailableSources: Unavailable(_thermalFailures, MetricSources.Thermal));
                _thermalLaneFailures.RecordSuccess();
            }
            catch (Exception ex) when (!IsCancellation(ex, token))
            {
                _thermalLaneFailures.RecordFailure(ex);
            }
        }
    }

    private async Task RunVolumeLaneAsync(CancellationToken token)
    {
        var stopwatch = Stopwatch.StartNew();
        IReadOnlyList<VolumeSnapshot> last = Array.Empty<VolumeSnapshot>();
        using var timer = new PeriodicTimer(_options.VolumeInterval);

        while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
        {
            try
            {
                LaneIterationHookForTest?.Invoke("volume");

                TimeSpan elapsed = stopwatch.Elapsed;
                stopwatch.Restart();
                // VolumeProvider already preserves each failed drive's cache and prunes disconnected drives.
                last = SampleSafe(_volumes, _volumeFailures, elapsed, last, useValueOnFailure: _volumes.PreservesPartialSamplesOnFailure);
                Publish(volumes: last, updatedSources: MetricSources.Volumes, unavailableSources: Unavailable(_volumeFailures, MetricSources.Volumes));
                _volumeLaneFailures.RecordSuccess();
            }
            catch (Exception ex) when (!IsCancellation(ex, token))
            {
                _volumeLaneFailures.RecordFailure(ex);
            }
        }
    }

    /// <summary>Dispose による正常なキャンセルかどうか。それ以外の OperationCanceledException は失敗として扱う。</summary>
    private static bool IsCancellation(Exception ex, CancellationToken token) =>
        ex is OperationCanceledException && token.IsCancellationRequested;

    /// <summary>1つのレーンで更新された値を反映し、他レーンの直近値と合成して公開する。</summary>
    private void Publish(
        CpuSnapshot? cpu = null,
        MemorySnapshot? memory = null,
        DiskSnapshot? disk = null,
        NetworkSnapshot? network = null,
        GpuSnapshot? gpu = null,
        ProcessSnapshot? processes = null,
        ThermalSnapshot? thermal = null,
        IReadOnlyList<VolumeSnapshot>? volumes = null,
        bool appendHistory = false,
        MetricSources updatedSources = MetricSources.None,
        MetricSources unavailableSources = MetricSources.None,
        AlertLevel? networkAlert = null,
        AlertLevel? processAlert = null,
        string? networkName = null,
        ProcessAlertInfo? processInfo = null)
    {
        MetricsSnapshot snapshot;
        string[]? alertLines = null;
        bool alertGateTaken = false;
        lock (_snapshotLock)
        {
            _unavailableSources = (_unavailableSources & ~updatedSources) | unavailableSources;
            _lastCpu = cpu ?? _lastCpu;
            _lastMemory = memory ?? _lastMemory;
            _lastDisk = disk ?? _lastDisk;
            _lastNetwork = network ?? _lastNetwork;
            _lastGpu = gpu ?? _lastGpu;
            _lastProcesses = processes ?? _lastProcesses;
            _lastThermal = thermal ?? _lastThermal;
            _lastVolumes = volumes ?? _lastVolumes;
            _lastNetworkAlert = networkAlert ?? _lastNetworkAlert;
            _lastProcessAlert = processAlert ?? _lastProcessAlert;
            // 原因はレベルと同じ公開で確定させる（レベルを更新したレーンが、そのときの対象を一緒に渡す）。別のレーンの公開が
            // 間に入っても、古いレベルと新しい対象の組にならない（B-13 の解除の原因がずれない）。
            if (networkAlert is not null) _lastNetworkName = networkName;
            if (processAlert is not null) _lastProcessInfo = processInfo;
            if (!string.Equals(_details.NetworkLinkName, _lastNetworkName, StringComparison.Ordinal)
                || !ReferenceEquals(_details.Process, _lastProcessInfo))
            {
                _details = new AlertDetails(_lastNetworkName, _lastProcessInfo);
            }

            snapshot = new MetricsSnapshot(
                Timestamp: DateTimeOffset.UtcNow,
                Cpu: _lastCpu,
                Memory: _lastMemory,
                Disk: _lastDisk,
                Network: _lastNetwork,
                Gpu: _lastGpu,
                Processes: _lastProcesses,
                Thermal: _lastThermal,
                Volumes: _lastVolumes) { UnavailableSources = _unavailableSources, NetworkAlertLevel = _lastNetworkAlert, ProcessAlertLevel = _lastProcessAlert };

            _latest = snapshot;
            if (appendHistory)
            {
                History.Append(snapshot);
            }

            if (_alertObserver is not null)
            {
                // 警告の遷移は、公開を確定するこのロックの中で、合成した結果から判定する（B-13）。複数のレーンが
                // 並行して公開しても、判定は公開の順に 1 つずつ行われる。ログの書き込み（I/O）はロックの外で行うが、
                // 書き込みの順も判定の順に揃えるため、書き込み用のロックはここで先に取ってから受け渡す。
                try
                {
                    alertLines = _alertObserver.Observe(snapshot, _details);
                    _alertObserverFailures.RecordSuccess();
                }
                catch (Exception ex)
                {
                    _alertObserverFailures.RecordFailure(ex);
                }

                if (alertLines is not null)
                {
                    System.Threading.Monitor.Enter(_alertWriteGate, ref alertGateTaken);
                }
            }
        }

        if (alertGateTaken)
        {
            try
            {
                foreach (string line in alertLines!)
                {
                    try { _options.AlertLog!(line); }
                    catch { /* ログの失敗でサンプリングを止めない。 */ }
                }
            }
            finally
            {
                System.Threading.Monitor.Exit(_alertWriteGate);
            }
        }

        try
        {
            SnapshotAvailable?.Invoke(snapshot);
            _subscriberFailures.RecordSuccess();
        }
        catch (Exception ex)
        {
            // 購読側の例外でサンプリングループを止めない。記録は失敗開始時と回復時だけ。
            _subscriberFailures.RecordFailure(ex);
        }

        if (appendHistory)
        {
            try
            {
                HistoryAppended?.Invoke();
            }
            catch (Exception ex)
            {
                _subscriberFailures.RecordFailure(ex);
            }
        }
    }

    private T SampleSafe<T>(IMetricProvider<T> provider, FailureTracker failures, TimeSpan elapsed, T fallback, bool useValueOnFailure = false)
    {
        try
        {
            if (!provider.IsAvailable)
            {
                failures.RecordSuccess();
                return fallback;
            }

            T value = provider.Sample(elapsed);
            if (provider.LastSampleFailed)
            {
                failures.RecordFailure(reasonProvider: provider);
                return useValueOnFailure ? value : fallback;
            }
            failures.RecordSuccess();
            return value;
        }
        catch (Exception ex)
        {
            failures.RecordFailure(ex);
            return fallback;
        }
    }

    private static MetricSources Unavailable(FailureTracker failures, MetricSources source) =>
        failures.IsUnavailable ? source : MetricSources.None;

    private void InitializeAll(CancellationToken token)
    {
        if (token.IsCancellationRequested) return;
        TryInitialize(_cpu);
        if (token.IsCancellationRequested) return;
        TryInitialize(_memory);
        if (token.IsCancellationRequested) return;
        TryInitialize(_disk);
        if (token.IsCancellationRequested) return;
        TryInitialize(_network);
        if (token.IsCancellationRequested) return;
        TryInitialize(_gpu);
        if (token.IsCancellationRequested) return;
        TryInitialize(_processes);
        if (token.IsCancellationRequested) return;
        TryInitialize(_thermal);
        if (token.IsCancellationRequested) return;
        TryInitialize(_volumes);
    }

    private void TryInitialize<T>(IMetricProvider<T> provider)
    {
        try
        {
            provider.Initialize();
        }
        catch (Exception ex)
        {
            // Provider の契約上ここには到達しないはずだが、防御的に握りつぶし、原因だけは記録する。
            LogSafe($"MetricsHub: {ProviderLabel(provider)} の初期化に失敗しました", ex);
        }
    }

    /// <summary>ログ sink を呼ぶ。sink 自体の例外はサンプリングに影響させない。</summary>
    private void LogSafe(string message, Exception? exception)
    {
        try
        {
            _options.Log?.Invoke(message, exception);
        }
        catch
        {
            // ログ出力の失敗でサンプリングを止めない。
        }
    }

    private static string ProviderLabel(object provider) => provider.GetType().Name;

    public ValueTask DisposeAsync()
    {
        lock (_lifecycleGate)
        {
            return new ValueTask(_disposeTask ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        // Fence queued retries before waiting for any lane / deferred provider teardown.
        (_gpu as IInitializationRetryProvider)?.StopInitializationRetries();
        (_thermal as IInitializationRetryProvider)?.StopInitializationRetries();
        var deadline = Stopwatch.StartNew();
        CancellationTokenSource? cts = _cts;
        Task? loopTask = _loopTask;
        Task cancellation = cts?.CancelAsync() ?? Task.CompletedTask;
        // A single background owner waits for initialization and all lanes before teardown.
        // Timing out stops only the caller's wait and never transfers resource ownership.
        Task teardown = Task.Run(async () =>
        {
            // Busy% の分布は、他のレーンの終了を待たずに最初に書き出す（B-28）。集計の排他とログの書き込みは別。
            try { _diskAlertTracker.FlushDistribution(); }
            catch (Exception ex) { LogSafe("MetricsHub: Busy の分布の書き出しに失敗しました", ex); }
            try
            {
                await cancellation.ConfigureAwait(false);
            }
            catch (Exception ex) { LogSafe("MetricsHub: キャンセルに失敗しました", ex); }
            try
            {
                if (loopTask is not null) await loopTask.ConfigureAwait(false);
            }
            catch (Exception ex) { LogSafe("MetricsHub: 終了時にループが失敗しました", ex); }
            try
            {
                DisposeProvider(_cpu);
                DisposeProvider(_memory);
                DisposeProvider(_disk);
                DisposeProvider(_network);
                DisposeProvider(_gpu);
                DisposeProvider(_processes);
                DisposeProvider(_thermal);
                DisposeProvider(_volumes);
            }
            finally
            {
                try { cts?.Dispose(); }
                catch (Exception ex) { LogSafe("MetricsHub: CTS の破棄に失敗しました", ex); }
            }
        });
        // Also observe failures if the caller's deadline expires first.
        _ = teardown.ContinueWith(t => LogSafe("MetricsHub: 後片付けに失敗しました", t.Exception),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        TimeSpan remaining = _options.DisposeTimeout - deadline.Elapsed;
        try
        {
            if (remaining > TimeSpan.Zero) await teardown.WaitAsync(remaining).ConfigureAwait(false);
        }
        catch (TimeoutException) { /* The single teardown owner continues in the background. */ }
    }

    /// <summary>テスト用の MetricsHub を生成する。指定しなかったプロバイダは固定値を返すダミーになる。</summary>
    internal static MetricsHub CreateForTest(
        MetricsHubOptions? options = null,
        IMetricProvider<CpuSnapshot>? cpu = null,
        IMetricProvider<DiskSnapshot>? disk = null,
        IMetricProvider<MemorySnapshot>? memory = null,
        IMetricProvider<IReadOnlyList<VolumeSnapshot>>? volumes = null) =>
        new(
            options ?? new MetricsHubOptions(),
            cpu ?? new NullMetricProvider<CpuSnapshot>(CpuSnapshot.Empty),
            memory ?? new NullMetricProvider<MemorySnapshot>(MemorySnapshot.Empty),
            disk ?? new NullMetricProvider<DiskSnapshot>(DiskSnapshot.Empty),
            new NullMetricProvider<NetworkSnapshot>(NetworkSnapshot.Empty),
            new NullMetricProvider<GpuSnapshot>(GpuSnapshot.Empty),
            new NullMetricProvider<ProcessSnapshot>(ProcessSnapshot.Empty),
            new NullThermalProvider(),
            volumes ?? new NullMetricProvider<IReadOnlyList<VolumeSnapshot>>(Array.Empty<VolumeSnapshot>()));

    /// <summary>テスト用にスナップショットを直接発行・履歴追加する。</summary>
    internal void PublishSnapshotForTest(MetricsSnapshot snapshot, bool appendHistory = true, string? networkName = null, ProcessAlertInfo? processInfo = null)
    {
        Publish(
            cpu: snapshot.Cpu,
            memory: snapshot.Memory,
            disk: snapshot.Disk,
            network: snapshot.Network,
            gpu: snapshot.Gpu,
            processes: snapshot.Processes,
            thermal: snapshot.Thermal,
            volumes: snapshot.Volumes,
            appendHistory: appendHistory,
            updatedSources: MetricSources.All, unavailableSources: snapshot.UnavailableSources,
            networkAlert: snapshot.NetworkAlertLevel, processAlert: snapshot.ProcessAlertLevel,
            networkName: networkName, processInfo: processInfo);
    }

    private void DisposeProvider<T>(IMetricProvider<T> provider)
    {
        try
        {
            provider.Dispose();
        }
        catch (Exception ex)
        {
            LogSafe($"MetricsHub: {ProviderLabel(provider)} の破棄に失敗しました", ex);
        }
    }

    private sealed class NullMetricProvider<T>(T defaultValue) : IMetricProvider<T>
    {
        public string Name => "Null";
        public bool IsAvailable => true;
        public void Initialize() { }
        public T Sample(TimeSpan elapsed) => defaultValue;
        public void Dispose() { }
    }

    private sealed class NullThermalProvider : IThermalProvider
    {
        public string Name => "NullThermal";
        public bool IsAvailable => true;
        public bool RequiresElevation => false;
        public void Initialize() { }
        public ThermalSnapshot Sample(TimeSpan elapsed) => ThermalSnapshot.Empty;
        public void Dispose() { }
    }

    /// <summary>
    /// 1 つの失敗源（プロバイダ・購読者・レーン）の連続失敗状態を持ち、ログを
    /// 「失敗開始時に 1 回（例外付き）」と「回復時に 1 回（連続失敗回数）」だけに絞る。
    /// 購読者用は複数レーンから同時に触られるため、lock で保護する。
    /// </summary>
    private sealed class FailureTracker(string subject, Action<string, Exception?> log)
    {
        private readonly object _gate = new();
        private int _consecutiveFailures;

        public bool HasFailures
        {
            get { lock (_gate) { return _consecutiveFailures > 0; } }
        }

        public bool IsUnavailable
        {
            get { lock (_gate) { return _consecutiveFailures >= UnavailableAfterConsecutiveFailures; } }
        }

        public void RecordFailure(Exception? exception = null, IMetricFailureDiagnostics? reasonProvider = null)
        {
            bool isFirst;
            lock (_gate)
            {
                isFirst = ++_consecutiveFailures == 1;
            }

            if (isFirst)
            {
                string? reason = reasonProvider?.LastFailureReason;
                log(exception is null
                    ? $"MetricsHub: {subject} が取得失敗を通知しました{(reason is null ? "" : $" [{reason}]")}（既定値・キャッシュへ退避、回復するまで以降の同種の失敗は記録しません）"
                    : $"MetricsHub: {subject} で例外が発生しました（回復するまで以降の同種の失敗は記録しません）", exception);
            }
        }

        public void RecordSuccess()
        {
            int failures;
            lock (_gate)
            {
                failures = _consecutiveFailures;
                _consecutiveFailures = 0;
            }

            if (failures > 0)
            {
                log($"MetricsHub: {subject} が回復しました（連続失敗 {failures} 回）", null);
            }
        }
    }
}
