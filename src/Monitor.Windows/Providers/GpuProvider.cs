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
public sealed class GpuProvider : IMetricProvider<GpuSnapshot>, IInitializationRetryProvider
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

    /// <summary>追加センサーを 1 回初期化する。<see cref="_vendorInitialization"/> の Gate 下で呼ばれる
    /// （初回は PDH の初期化から、再試行はバックグラウンドの InitializationRetry から）。
    /// DisposeCore も同じ Gate を取るため、ここで作ったインスタンスは公開されて DisposeCore に破棄されるか、
    /// 破棄済みならここで破棄されるかのどちらか一方になる。</summary>
    private InitializationResult InitializeVendorSensors()
    {
        if (_disposed || _vendorSensorsFactory is null)
        {
            return InitializationResult.Unsupported;
        }

        GpuVendorSensorsResult result;
        try
        {
            result = _vendorSensorsFactory();
        }
        catch
        {
            result = GpuVendorSensorsResult.TransientFailure("vendor sensor factory exception");
        }

        IGpuVendorSensors? sensors = result.Status == GpuVendorSensorsStatus.Available ? result.Sensors : null;
        if (sensors is not null)
        {
            if (_disposed || _vendorSensors is not null)
            {
                DisposeQuietly(sensors);
                return InitializationResult.Unsupported;
            }

            _vendorSensors = sensors;
            if (Volatile.Read(ref _retriesStopped) != 0)
            {
                // 作成中に停止通知が入った場合も、追加センサー内の再初期化を始めさせない。
                (sensors as IInitializationRetryProvider)?.StopInitializationRetries();
            }

            if (_vendorFailing)
            {
                _vendorFailing = false;
                // 組み立ては Gate 内、出力は Gate を手放してから（FlushVendorLog）。
                _pendingVendorRecoveryLog = ($"GpuProvider: GPU 追加センサー（温度・ファン・クロック等）の初期化が回復しました（一時的な失敗 {_vendorFailedAttempts} 回）");
            }

            return InitializationResult.Ready;
        }

        if (result.Status == GpuVendorSensorsStatus.TransientFailure)
        {
            _vendorFailedAttempts++;
            if (!_vendorFailing)
            {
                _vendorFailing = true;
                _pendingVendorFailureLog = ($"GpuProvider: GPU 追加センサー（温度・ファン・クロック等）の初期化に一時的に失敗しました [{result.FailureStage}: {result.FailureCode}]（GPU 使用率・VRAM は継続。30 秒→60 秒→最大 120 秒間隔で再試行し、回復するまで以降の失敗は記録しません）");
            }

            return InitializationResult.Retry;
        }

        // 未対応・非搭載（または Available なのにインスタンスがない契約違反）は再試行しない。
        return InitializationResult.Unsupported;
    }

    /// <summary>Gate 内で組み立てた追加センサーのログを、どの Gate も持たない状態で出力する
    /// （Initialize の末尾と、再試行ワーカーが Gate を手放した直後に呼ぶ）。ログの購読側が同期的に
    /// このプロバイダへ再入しても、ロック順の逆転は起きない。</summary>
    private void FlushVendorLog()
    {
        string? failure = Interlocked.Exchange(ref _pendingVendorFailureLog, null);
        string? recovery = Interlocked.Exchange(ref _pendingVendorRecoveryLog, null);
        if (failure is not null) Log(failure);
        if (recovery is not null) Log(recovery);
    }

    private void Log(string message)
    {
        try
        {
            _log?.Invoke(message);
        }
        catch
        {
            // ログ出力先の例外でプロバイダを止めない。
        }
    }

    private static void DisposeQuietly(IGpuVendorSensors sensors)
    {
        try
        {
            sensors.Dispose();
        }
        catch
        {
            // Dispose 中の例外は無視する。
        }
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

    /// <summary>PDH 本体が使える状態で、追加センサーが一時的な失敗のときだけ再試行を予約する。
    /// 追加センサーの初期化が実行中（Gate が取れない）なら待たずに次のサンプルへ回す。予約時以外は確保しない。</summary>
    private void TickVendorRetry()
    {
        InitializationRetry? vendor = _vendorInitialization;
        if (vendor is null || !vendor.Pending || !System.Threading.Monitor.TryEnter(vendor.Gate))
        {
            return;
        }

        try
        {
            vendor.Tick();
        }
        finally
        {
            System.Threading.Monitor.Exit(vendor.Gate);
        }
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

    /// <summary>
    /// PDH/DXGI から組み立てた各アダプタへ、ベンダーセンサー（温度/ファン/電力/クロック等）を
    /// 突き合わせて上書きする。突き合わせは LUID 一致を最優先、駄目なら名前の部分一致、
    /// それも駄目なら列挙順で対応付ける。1件も突き合わせられなくても例外は投げない
    /// （このメソッド自体が失敗しても Sample() 全体を失敗させてはならない）。
    /// </summary>
    private void MergeVendorSensors(List<GpuAdapterSnapshot> adapters)
    {
        IGpuVendorSensors? vendorSensors = _vendorSensors;
        if (vendorSensors is null || adapters.Count == 0)
        {
            return;
        }

        IReadOnlyList<GpuVendorReading> vendorReadings;
        try
        {
            vendorReadings = vendorSensors.Read();
        }
        catch
        {
            return;
        }

        if (vendorReadings.Count == 0)
        {
            return;
        }

        // サイズはアダプタ数/ベンダーセンサー数に依存し通常は起動後不変なので、既存バッファを
        // Clear() して使い回す。サイズが変わった場合のみ安全側に倒して作り直す。
        if (_usedVendorBuffer.Length != vendorReadings.Count)
        {
            _usedVendorBuffer = new bool[vendorReadings.Count];
        }
        else
        {
            Array.Clear(_usedVendorBuffer);
        }

        if (_matchedVendorBuffer.Length != adapters.Count)
        {
            _matchedVendorBuffer = new GpuVendorReading?[adapters.Count];
        }
        else
        {
            Array.Clear(_matchedVendorBuffer);
        }

        bool[] usedVendor = _usedVendorBuffer;
        GpuVendorReading?[] matched = _matchedVendorBuffer;

        // Pass 1: LUID 一致（最も信頼できる）。
        for (int i = 0; i < adapters.Count; i++)
        {
            for (int j = 0; j < vendorReadings.Count; j++)
            {
                if (usedVendor[j] || vendorReadings[j].Luid is not long vLuid || vLuid != adapters[i].Luid)
                {
                    continue;
                }

                matched[i] = vendorReadings[j];
                usedVendor[j] = true;
                break;
            }
        }

        // Pass 2: アダプタ名の部分一致（LUID を提供できないベンダー実装 [NVAPI 等] 向け）。
        for (int i = 0; i < adapters.Count; i++)
        {
            if (matched[i] is not null)
            {
                continue;
            }

            for (int j = 0; j < vendorReadings.Count; j++)
            {
                if (usedVendor[j])
                {
                    continue;
                }

                string vName = vendorReadings[j].Name;
                string aName = adapters[i].Name;
                if (string.IsNullOrEmpty(vName) || string.IsNullOrEmpty(aName))
                {
                    continue;
                }

                if (aName.Contains(vName, StringComparison.OrdinalIgnoreCase)
                    || vName.Contains(aName, StringComparison.OrdinalIgnoreCase))
                {
                    matched[i] = vendorReadings[j];
                    usedVendor[j] = true;
                    break;
                }
            }
        }

        // Pass 3: 残りは列挙順で対応付ける（GPU が1台だけの構成が大半のため、これで十分実用的）。
        int vendorIndex = 0;
        for (int i = 0; i < adapters.Count; i++)
        {
            if (matched[i] is not null)
            {
                continue;
            }

            while (vendorIndex < vendorReadings.Count && usedVendor[vendorIndex])
            {
                vendorIndex++;
            }

            if (vendorIndex >= vendorReadings.Count)
            {
                break;
            }

            matched[i] = vendorReadings[vendorIndex];
            usedVendor[vendorIndex] = true;
            vendorIndex++;
        }

        for (int i = 0; i < adapters.Count; i++)
        {
            if (matched[i] is not GpuVendorReading v)
            {
                continue;
            }

            // VRAM 総容量は NVAPI のほうが正確なので、値が取れていれば DXGI 由来の値より優先する。
            ulong dedicatedTotal = v.DedicatedTotalBytes is ulong vendorTotal && vendorTotal > 0
                ? vendorTotal
                : adapters[i].DedicatedTotalBytes;

            adapters[i] = adapters[i] with
            {
                TemperatureC = v.TemperatureC,
                HotspotTemperatureC = v.HotspotTemperatureC,
                MemoryTemperatureC = v.MemoryTemperatureC,
                FanPercent = v.FanPercent,
                FanRpm = v.FanRpm,
                PowerWatts = v.PowerWatts,
                PowerLimitWatts = v.PowerLimitWatts,
                CoreClockMhz = v.CoreClockMhz,
                MemoryClockMhz = v.MemoryClockMhz,
                DriverVersion = v.DriverVersion,
                DedicatedTotalBytes = dedicatedTotal,
            };
        }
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

    private static ulong ClampToBytes(double value)
        => value <= 0.0 ? 0UL : (ulong)value;

    /// <summary>
    /// Parses a "\GPU Engine(*)" instance name of the form
    /// "pid_1234_luid_0x00000000_0x0000ABCD_phys_0_eng_0_engtype_3D", extracting the adapter LUID
    /// and the engtype suffix (e.g. "3D", "Copy", "VideoDecode", ...). Span-based: no substrings are
    /// allocated for the (very hot, up to hundreds-per-second) common engine-type comparisons.
    /// </summary>
    internal static bool TryParseEngineInstance(ReadOnlySpan<char> instanceName, out long luid, out ReadOnlySpan<char> engineType)
    {
        engineType = default;

        if (!TryParseLuid(instanceName, out luid, out int afterLuid))
        {
            return false;
        }

        const string marker = "engtype_";
        int relativeIdx = instanceName[afterLuid..].LastIndexOf(marker);
        if (relativeIdx < 0)
        {
            return false;
        }

        int start = afterLuid + relativeIdx + marker.Length;
        engineType = instanceName[start..];
        return !engineType.IsEmpty;
    }

    /// <summary>
    /// Parses a "\GPU Adapter Memory(*)" instance name of the form
    /// "luid_0x00000000_0x0000ABCD_phys_0", extracting only the adapter LUID.
    /// </summary>
    internal static bool TryParseMemoryInstance(ReadOnlySpan<char> instanceName, out long luid)
        => TryParseLuid(instanceName, out luid, out _);

    /// <summary>
    /// Parses the "luid_0xHHHHHHHH_0xLLLLLLLL" segment common to both counter families. The first hex
    /// group is HighPart, the second is LowPart (matches Windows' own LUID field order). Combines them
    /// exactly the way Dxgi.EnumerateAdapters() does, so the two can be matched by equality.
    /// </summary>
    internal static bool TryParseLuid(ReadOnlySpan<char> instanceName, out long luid, out int afterIndex)
    {
        luid = 0;
        afterIndex = -1;

        const string marker = "luid_0x";
        int idx = instanceName.IndexOf(marker);
        if (idx < 0)
        {
            return false;
        }

        int pos = idx + marker.Length;

        if (!TryReadHex(instanceName, ref pos, out uint high))
        {
            return false;
        }

        if (pos + 3 > instanceName.Length || instanceName[pos] != '_' || instanceName[pos + 1] != '0' || instanceName[pos + 2] != 'x')
        {
            return false;
        }

        pos += 3;

        if (!TryReadHex(instanceName, ref pos, out uint low))
        {
            return false;
        }

        // Matches Dxgi.EnumerateAdapters(): ((long)HighPart << 32) | (uint)LowPart, where HighPart is
        // a signed 32-bit field reinterpreted from the same hex bit pattern PDH prints.
        luid = ((long)unchecked((int)high) << 32) | low;
        afterIndex = pos;
        return true;
    }

    private static bool TryReadHex(ReadOnlySpan<char> s, ref int pos, out uint value)
    {
        int start = pos;
        while (pos < s.Length && Uri.IsHexDigit(s[pos]))
        {
            pos++;
        }

        if (pos == start)
        {
            value = 0;
            return false;
        }

        return uint.TryParse(s[start..pos], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>
    /// Per-adapter accumulator for one Sample() pass. Named engine-type totals (3D/Copy/VideoDecode/
    /// VideoEncode/VideoProcessing/Compute) are summed in fixed fields to avoid any dictionary/string
    /// allocation on the hot path; any other engtype (Security, Sc, Crypto, ...) falls back to a
    /// lazily-created dictionary since it is only needed to compute the overall max-category total.
    /// </summary>
    internal sealed class AdapterAccumulator
    {
        public bool HasValidEngine;
        public bool HasValidMemory;
        public bool HadMemory;
        public double Engine3D;
        public double EngineCopy;
        public double VideoDecode;
        public double VideoEncode;
        public double VideoProcessing;
        public double EngineCompute;
        public ulong DedicatedUsedBytes;
        private Dictionary<string, double>? _otherEngines;

        public void AddEngine(ReadOnlySpan<char> engineType, double value)
        {
            if (value < 0.0)
            {
                value = 0.0;
            }

            if (engineType.SequenceEqual("3D"))
            {
                Engine3D += value;
            }
            else if (engineType.SequenceEqual("Copy"))
            {
                EngineCopy += value;
            }
            else if (engineType.SequenceEqual("VideoDecode"))
            {
                VideoDecode += value;
            }
            else if (engineType.SequenceEqual("VideoEncode"))
            {
                VideoEncode += value;
            }
            else if (engineType.SequenceEqual("VideoProcessing"))
            {
                VideoProcessing += value;
            }
            else if (engineType.SequenceEqual("Compute"))
            {
                EngineCompute += value;
            }
            else
            {
                _otherEngines ??= new Dictionary<string, double>();
                string? key = null;
                foreach (string cachedKey in _otherEngines.Keys)
                {
                    if (engineType.SequenceEqual(cachedKey))
                    {
                        key = cachedKey;
                        break;
                    }
                }

                key ??= engineType.ToString();
                _otherEngines[key] = _otherEngines.TryGetValue(key, out double existing) ? existing + value : value;
            }
        }

        /// <summary>次のサンプルで使い回す前に集計値を全てゼロへ戻す。<c>_otherEngines</c> は
        /// 辞書と文字列キーを再利用するため、エントリは残したまま値だけをゼロへ戻す。</summary>
        public void Reset()
        {
            HasValidEngine = false;
            HasValidMemory = false;
            Engine3D = 0.0;
            EngineCopy = 0.0;
            VideoDecode = 0.0;
            VideoEncode = 0.0;
            VideoProcessing = 0.0;
            EngineCompute = 0.0;
            DedicatedUsedBytes = 0;
            if (_otherEngines is not null)
            {
                foreach (string key in _otherEngines.Keys)
                {
                    _otherEngines[key] = 0.0;
                }
            }
        }

        public double MaxVideoTotal() => Math.Max(VideoDecode, Math.Max(VideoEncode, VideoProcessing));

        /// <summary>Max across every distinct engtype category summed for this adapter (Task Manager's
        /// definition of overall GPU usage), not just the four broken out on GpuAdapterSnapshot.</summary>
        public double MaxCategoryTotal()
        {
            double max = Math.Max(Engine3D, Math.Max(EngineCopy, Math.Max(VideoDecode, Math.Max(VideoEncode, Math.Max(VideoProcessing, EngineCompute)))));

            if (_otherEngines is not null)
            {
                foreach (double v in _otherEngines.Values)
                {
                    if (v > max)
                    {
                        max = v;
                    }
                }
            }

            return max;
        }
    }
}
