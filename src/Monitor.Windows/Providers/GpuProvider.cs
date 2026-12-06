using System.Globalization;
using Monitor.Core;
using Monitor.Core.Abstractions;
using Monitor.Core.Models;
using Monitor.Windows.Native;

namespace Monitor.Windows.Providers;

/// <summary>
/// GPU 使用率 (PDH "\GPU Engine(*)\Utilization Percentage") と VRAM
/// (PDH "\GPU Adapter Memory(*)\Dedicated Usage" + DXGI の総容量) を供給する。
/// PDH の GPU カウンターが存在しない環境 (古い Windows / RDP セッションなど) では
/// IsAvailable=false のまま GpuSnapshot.Empty を返し続ける。
/// </summary>
public sealed partial class GpuProvider : IMetricProvider<GpuSnapshot>, IInitializationRetryProvider
{
    // PDH のカウンター追加の結果のうち、「そのオブジェクト / カウンターが存在しない」ことを示す明示的なステータス
    // （PDH_CSTATUS_NO_OBJECT / PDH_CSTATUS_NO_COUNTER）。これだけを恒久的な未対応として扱う。
    private const uint PdhCStatusNoObject = 0xC0000BB8;
    private const uint PdhCStatusNoCounter = 0xC0000BB9;

    private readonly Func<GpuVendorSensorsResult>? _vendorSensorsFactory;
    private readonly Action<string>? _log;

    // 追加センサーの初期化は PDH 本体とは別の InitializationRetry（別の Gate）で行う。追加センサーの
    // 初期化中も Sample() は PDH の Gate だけで進められ、待たされない。ロック順は常に
    // PDH の Gate → 追加センサーの Gate（逆順に取る経路はない）。
    private readonly InitializationRetry? _vendorInitialization;

    // 追加センサーの Gate 下で書き、Sample()（PDH の Gate 下）から volatile で読む。null → インスタンスの
    // 一方向にしか変わらず、破棄は両方の Gate を取った DisposeCore だけが行う。
    private volatile IGpuVendorSensors? _vendorSensors;

    // 以下 2 つは追加センサーの Gate 下でだけ読み書きする（ログを失敗開始・回復時だけに絞るため）。
    private bool _vendorFailing;
    private int _vendorFailedAttempts;

    // Gate 内で組み立て、Gate の外で FlushVendorLog が出力するログ（失敗開始・回復の各 1 行）。
    private string? _pendingVendorFailureLog;
    private string? _pendingVendorRecoveryLog;

    // テスト専用: PDH の代わりにアダプタ一覧を供給し、追加センサーの突き合わせ結果を観測できるようにする。
    private readonly Func<List<GpuAdapterSnapshot>>? _testAdapters;

    private PdhQuery? _query;
    private PdhMultiCounter? _engineCounter;
    private PdhMultiCounter? _dedicatedMemoryCounter;
    private IReadOnlyList<DxgiAdapterInfo> _adapters = Array.Empty<DxgiAdapterInfo>();
    private bool _disposed;
    private readonly InitializationRetry _initialization;
    private GpuSnapshot _lastSuccessfulSnapshot = GpuSnapshot.Empty;
    private long _failedAdapterLuid;
    private string? _failedAdapterCounter;

    // Sample() で毎秒使い回すバッファ。アダプタ数は起動後変化しないのが通常のため、
    // AdapterAccumulator インスタンス自体も LUID をキーに使い回し、サンプルの先頭で Reset() する。
    private readonly Dictionary<long, AdapterAccumulator> _perAdapterBuffer = new();
    private readonly HashSet<long> _touchedAdapterLuidsBuffer = new();
    private readonly List<long> _staleAdapterLuidsBuffer = new();
    private readonly List<string> _fallbackAdapterNames = new();

    // MergeVendorSensors() で毎秒使い回すバッファ。サイズはアダプタ数/ベンダーセンサー数に依存し
    // 通常は起動後不変だが、変化した場合は安全側に倒して作り直す。
    private bool[] _usedVendorBuffer = Array.Empty<bool>();
    private GpuVendorReading?[] _matchedVendorBuffer = Array.Empty<GpuVendorReading?>();

    /// <summary>
    /// <paramref name="vendorSensorsFactory"/> はベンダー固有 API（NVAPI 等）由来の追加センサー（温度/ファン/
    /// 電力/クロック）を遅延生成するファクトリ。層を逆転させないため、この層は具体的なベンダー実装を知らない。
    /// 初期化は <see cref="Initialize"/> 時にバックグラウンドで実行される。
    /// null なら該当項目は常に null のままになる（NVIDIA 以外の GPU / ドライバ無し等）。
    /// ファクトリが <see cref="GpuVendorSensorsStatus.TransientFailure"/> を返した場合だけ、PDH 本体が使える
    /// 状態のまま追加センサーの初期化だけを 30 秒→60 秒→最大 120 秒間隔でバックグラウンド再試行する。
    /// <paramref name="log"/> には、その一時的な失敗の開始時と回復時にだけ 1 行ずつ書く。
    /// <para>契約: <paramref name="vendorSensorsFactory"/> は追加センサーの排他（Gate）を保持したまま呼ばれるため、
    /// このプロバイダに再入してはならない（Initialize / Sample / Dispose / StopInitializationRetries を呼ばない）。
    /// 例外は捕捉して一時的な失敗として扱う。<paramref name="log"/> はどの排他も持たない状態で呼ばれる。</para>
    /// </summary>
    public GpuProvider(Func<GpuVendorSensorsResult>? vendorSensorsFactory = null, Action<string>? log = null)
        : this(null, null, vendorSensorsFactory, log)
    {
    }

    public string Name => "GPU";

    public bool IsAvailable { get; private set; }

    public bool LastSampleFailed { get; private set; }

    public string? LastFailureReason => _initialization.Pending ? "GPU initialization pending retry" : _failedAdapterCounter is not null ? $"{_failedAdapterCounter}: LUID=0x{_failedAdapterLuid:X16}, no valid adapter items" :
        _query is { LastCollectionStatus: not 0 } ? $"PdhCollectQueryData: 0x{_query.LastCollectionStatus:X8}" :
        _engineCounter?.LastReadFailed == true ? $"{_engineCounter.Path}: 0x{_engineCounter.LastNativeStatus:X8}" :
        _dedicatedMemoryCounter?.LastReadFailed == true ? $"{_dedicatedMemoryCounter.Path}: 0x{_dedicatedMemoryCounter.LastNativeStatus:X8}" :
        "PDH collect / GPU sample failed";

    /// <summary>テスト用。<paramref name="initialize"/> が非 null なら PDH 本体の初期化をそれに置き換え、
    /// <paramref name="testAdapters"/> が非 null なら PDH の読み取りの代わりにそのアダプタ一覧を使う。</summary>
    internal GpuProvider(
        Func<InitializationResult>? initialize,
        TimeProvider? time,
        Func<GpuVendorSensorsResult>? vendorSensorsFactory = null,
        Action<string>? log = null,
        Func<List<GpuAdapterSnapshot>>? testAdapters = null)
    {
        _vendorSensorsFactory = vendorSensorsFactory;
        _log = log;
        _testAdapters = testAdapters;
        if (vendorSensorsFactory is not null)
        {
            _vendorInitialization = new(InitializeVendorSensors, time, FlushVendorLog);
        }

        _initialization = initialize is null
            ? new(InitializeCore, time)
            : new(() =>
            {
                if (_disposed) return InitializationResult.Unsupported;
                _vendorInitialization?.Initialize();
                InitializationResult result;
                try { result = initialize(); }
                catch { result = InitializationResult.Retry; }
                IsAvailable = result != InitializationResult.Unsupported;
                return result;
            }, time);
    }

    public void Initialize()
    {
        _initialization.Initialize();
        FlushVendorLog();
    }

    public void StopInitializationRetries()
    {
        _initialization.Stop();
        _vendorInitialization?.Stop();
        Volatile.Write(ref _retriesStopped, 1);
        (_vendorSensors as IInitializationRetryProvider)?.StopInitializationRetries();
    }

    private int _retriesStopped;

    private InitializationResult InitializeCore()
    {
        if (_disposed)
        {
            return InitializationResult.Unsupported;
        }

        try
        {
            _adapters = Dxgi.EnumerateAdapters();
        }
        catch
        {
            _adapters = Array.Empty<DxgiAdapterInfo>();
        }

        // 追加センサーの初回の初期化は一度だけ（InitializationRetry.Initialize は冪等）。PDH 本体の
        // 再試行でここに戻っても追加センサーの初期化は繰り返さない。追加センサーの再試行は PDH 本体が
        // Ready になってから Sample() でだけ予約されるため、PDH 本体の再試行と重ならない。
        _vendorInitialization?.Initialize();

        try
        {
            _query = PdhQuery.TryCreate();
            if (_query is null)
            {
                IsAvailable = true;
                return InitializationResult.Retry;
            }

            // "GPU Engine" is the counter that must exist for GPU usage reporting to make sense at
            // all; "GPU Adapter Memory" is nice-to-have (VRAM totals still work without it, just as
            // zero) so its absence does not affect IsAvailable.
            _engineCounter = _query.AddMultiCounter(@"\GPU Engine(*)\Utilization Percentage");
            uint engineStatus = _query.LastAddStatus;
            _dedicatedMemoryCounter = _query.AddMultiCounter(@"\GPU Adapter Memory(*)\Dedicated Usage");

            if (_engineCounter is null)
            {
                _query.Dispose();
                _query = null;
                // Only explicit missing object/counter statuses mean permanent unsupported.
                bool unsupported = engineStatus is PdhCStatusNoObject or PdhCStatusNoCounter;
                IsAvailable = !unsupported;
                return unsupported ? InitializationResult.Unsupported : InitializationResult.Retry;
            }
            IsAvailable = true;

            if (IsAvailable)
            {
                // Prime the query so the first real Sample() call already has a collected sample to
                // format instead of hitting PDH's "not enough data yet" on every counter.
                _query.Collect();
            }
        }
        catch
        {
            _query?.Dispose();
            _query = null;
            _engineCounter = _dedicatedMemoryCounter = null;
            IsAvailable = true;
            return InitializationResult.Retry;
        }
        return InitializationResult.Ready;
    }

    public GpuSnapshot Sample(TimeSpan elapsed)
    {
        if (!System.Threading.Monitor.TryEnter(_initialization.Gate))
        {
            LastSampleFailed = true;
            return GpuSnapshot.Empty;
        }
        try
        {
            if (_disposed) return GpuSnapshot.Empty;
            _initialization.Tick();
            if (_initialization.Pending)
            {
                LastSampleFailed = true;
                return GpuSnapshot.Empty;
            }
            // PDH 本体が Unsupported（IsAvailable=false）なら追加センサーの値は使われないので予約しない。
            if (IsAvailable) TickVendorRetry();
            return SampleCore(elapsed);
        }
        finally { System.Threading.Monitor.Exit(_initialization.Gate); }
    }

    private GpuSnapshot SampleCore(TimeSpan elapsed)
    {
        LastSampleFailed = false;
        if (!IsAvailable)
        {
            return GpuSnapshot.Empty;
        }

        if (_testAdapters is not null)
        {
            List<GpuAdapterSnapshot> testAdapters = _testAdapters();
            MergeVendorSensors(testAdapters);
            return new GpuSnapshot { Adapters = testAdapters };
        }

        if (_query is null || _engineCounter is null)
        {
            return GpuSnapshot.Empty;
        }

        _failedAdapterCounter = null;
        try
        {
            if (!_query.Collect())
            {
                LastSampleFailed = true;
                return GpuSnapshot.Empty;
            }

            // 前回サンプルの値を持ち越さないよう、既知アダプタの集計値をこのサンプルの先頭で
            // 全てゼロへ戻す（Dictionary/AdapterAccumulator インスタンス自体は使い回す）。
            foreach (AdapterAccumulator acc in _perAdapterBuffer.Values)
            {
                acc.Reset();
            }

            Dictionary<long, AdapterAccumulator> perAdapter = _perAdapterBuffer;
            _touchedAdapterLuidsBuffer.Clear();

            _engineCounter.TolerateInstanceChurn = true;
            foreach (PdhItemSpan item in _engineCounter.Enumerate())
            {
                if (!TryParseEngineInstance(item.InstanceName, out long luid, out ReadOnlySpan<char> engineType))
                {
                    continue;
                }

                AdapterAccumulator acc = GetOrAddAccumulator(luid);
                if (item.ReadStatus == PdhReadStatus.Success)
                {
                    acc.HasValidEngine = true;
                    acc.AddEngine(engineType, item.Value);
                }
            }

            LastSampleFailed |= _engineCounter.LastReadFailed;
            if (_dedicatedMemoryCounter is not null)
            {
                _dedicatedMemoryCounter.TolerateInstanceChurn = true;
                foreach (PdhItemSpan item in _dedicatedMemoryCounter.Enumerate())
                {
                    if (!TryParseMemoryInstance(item.InstanceName, out long luid))
                    {
                        continue;
                    }

                    AdapterAccumulator acc = GetOrAddAccumulator(luid);
                    if (item.ReadStatus == PdhReadStatus.Success)
                    {
                        acc.HasValidMemory = true;
                        acc.HadMemory = true;
                        acc.DedicatedUsedBytes += ClampToBytes(item.Value);
                    }
                }
            }

            LastSampleFailed |= _dedicatedMemoryCounter?.LastReadFailed == true;

            if (_query.CollectionCount > 1)
            {
                foreach (long luid in _touchedAdapterLuidsBuffer)
                {
                    AdapterAccumulator acc = perAdapter[luid];
                    if (!acc.HasValidEngine || (acc.HadMemory && !acc.HasValidMemory))
                    {
                        LastSampleFailed = true;
                        _failedAdapterLuid = luid;
                        _failedAdapterCounter = !acc.HasValidEngine ? _engineCounter.Path : _dedicatedMemoryCounter?.Path;
                        break;
                    }
                }
            }

            // Failed observations are not evidence of removal, nor fresh zero measurements.
            // Keep accumulators and the last output until a complete sample succeeds.
            if (LastSampleFailed) return _lastSuccessfulSnapshot;

            // このサンプルで見えなかった（脱着等で消えた）アダプタの残骸を除去する。
            // こうしないと、次回以降そのアダプタが再度見えるまでゼロ値のまま出力に残り続けてしまう。
            if (_touchedAdapterLuidsBuffer.Count != perAdapter.Count)
            {
                _staleAdapterLuidsBuffer.Clear();
                foreach (long luid in perAdapter.Keys)
                {
                    if (!_touchedAdapterLuidsBuffer.Contains(luid))
                    {
                        _staleAdapterLuidsBuffer.Add(luid);
                    }
                }

                foreach (long luid in _staleAdapterLuidsBuffer)
                {
                    perAdapter.Remove(luid);
                }
            }

            if (perAdapter.Count == 0)
            {
                // Nothing recognizable in this sample (e.g. transient PDH hiccup); avoid reporting a
                // phantom zero-adapter snapshot vs. genuinely no adapters by falling back to Empty.
                return GpuSnapshot.Empty;
            }

            var adapters = new List<GpuAdapterSnapshot>(perAdapter.Count);
            double totalUsage = 0.0;
            int fallbackIndex = 0;

            foreach (KeyValuePair<long, AdapterAccumulator> kvp in perAdapter)
            {
                long luid = kvp.Key;
                AdapterAccumulator acc = kvp.Value;

                string? name = null;
                ulong dedicatedTotal = 0;

                foreach (DxgiAdapterInfo info in _adapters)
                {
                    if (info.Luid == luid)
                    {
                        if (!string.IsNullOrEmpty(info.Description))
                        {
                            name = info.Description;
                        }

                        dedicatedTotal = info.DedicatedVideoMemory;
                        break;
                    }
                }

                name ??= GetFallbackAdapterName(fallbackIndex);

                double usage = Percent.Clamp(acc.MaxCategoryTotal());
                totalUsage = Math.Max(totalUsage, usage);

                adapters.Add(new GpuAdapterSnapshot
                {
                    Name = name,
                    Luid = luid,
                    UsagePercent = usage,
                    Engine3DPercent = Percent.Clamp(acc.Engine3D),
                    EngineCopyPercent = Percent.Clamp(acc.EngineCopy),
                    EngineVideoPercent = Percent.Clamp(acc.MaxVideoTotal()),
                    EngineComputePercent = Percent.Clamp(acc.EngineCompute),
                    DedicatedUsedBytes = acc.DedicatedUsedBytes,
                    DedicatedTotalBytes = dedicatedTotal,
                });

                fallbackIndex++;
            }

            MergeVendorSensors(adapters);

            _lastSuccessfulSnapshot = new GpuSnapshot
            {
                Adapters = adapters,
                TotalUsagePercent = Percent.Clamp(totalUsage),
            };
            return _lastSuccessfulSnapshot;
        }
        catch
        {
            LastSampleFailed = true;
            return GpuSnapshot.Empty;
        }
    }

    private string GetFallbackAdapterName(int index)
    {
        while (_fallbackAdapterNames.Count <= index)
        {
            _fallbackAdapterNames.Add($"GPU {_fallbackAdapterNames.Count}");
        }

        return _fallbackAdapterNames[index];
    }

    public void Dispose()
    {
        StopInitializationRetries();
        lock (_initialization.Gate)
        {
            InitializationRetry? vendor = _vendorInitialization;
            if (vendor is null)
            {
                DisposeCore();
                return;
            }

            // 実行中の追加センサーの初期化を待ってから閉じる（そこで作られたインスタンスも破棄対象にする）。
            lock (vendor.Gate) DisposeCore();
        }
    }

    private void DisposeCore()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        IsAvailable = false;
        _query?.Dispose();

        IGpuVendorSensors? vendorSensors = _vendorSensors;
        _vendorSensors = null;
        if (vendorSensors is not null)
        {
            DisposeQuietly(vendorSensors);
        }
    }

    private AdapterAccumulator GetOrAddAccumulator(long luid)
    {
        _touchedAdapterLuidsBuffer.Add(luid);

        if (!_perAdapterBuffer.TryGetValue(luid, out AdapterAccumulator? acc))
        {
            acc = new AdapterAccumulator();
            _perAdapterBuffer[luid] = acc;
        }

        return acc;
    }

}
