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
    private readonly Func<IGpuVendorSensors?>? _vendorSensorsFactory;
    private IGpuVendorSensors? _vendorSensors;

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
    /// </summary>
    public GpuProvider(Func<IGpuVendorSensors?>? vendorSensorsFactory = null)
    {
        _vendorSensorsFactory = vendorSensorsFactory;
        _initialization = new(InitializeCore);
    }

    public string Name => "GPU";

    public bool IsAvailable { get; private set; }

    public bool LastSampleFailed { get; private set; }

    public string? LastFailureReason => _initialization.Pending ? "GPU initialization pending retry" : _failedAdapterCounter is not null ? $"{_failedAdapterCounter}: LUID=0x{_failedAdapterLuid:X16}, no valid adapter items" :
        _query is { LastCollectionStatus: not 0 } ? $"PdhCollectQueryData: 0x{_query.LastCollectionStatus:X8}" :
        _engineCounter?.LastReadFailed == true ? $"{_engineCounter.Path}: 0x{_engineCounter.LastNativeStatus:X8}" :
        _dedicatedMemoryCounter?.LastReadFailed == true ? $"{_dedicatedMemoryCounter.Path}: 0x{_dedicatedMemoryCounter.LastNativeStatus:X8}" :
        "PDH collect / GPU sample failed";

    internal GpuProvider(Func<InitializationResult> initialize, TimeProvider time) : this()
    {
        _initialization = new(() =>
        {
            InitializationResult result;
            try { result = initialize(); }
            catch { result = InitializationResult.Retry; }
            IsAvailable = result != InitializationResult.Unsupported;
            return result;
        }, time);
    }

    public void Initialize() => _initialization.Initialize();
    public void StopInitializationRetries() => _initialization.Stop();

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

        if (_vendorSensors is null && _vendorSensorsFactory is not null)
        {
            try
            {
                _vendorSensors = _vendorSensorsFactory();
            }
            catch
            {
                _vendorSensors = null;
            }
        }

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
                bool unsupported = engineStatus is 0xC0000BB8 or 0xC0000BB9;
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
            return SampleCore(elapsed);
        }
        finally { System.Threading.Monitor.Exit(_initialization.Gate); }
    }

    private GpuSnapshot SampleCore(TimeSpan elapsed)
    {
        LastSampleFailed = false;
        if (!IsAvailable || _query is null || _engineCounter is null)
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

                double usage = Math.Clamp(acc.MaxCategoryTotal(), 0.0, 100.0);
                totalUsage = Math.Max(totalUsage, usage);

                adapters.Add(new GpuAdapterSnapshot
                {
                    Name = name,
                    Luid = luid,
                    UsagePercent = usage,
                    Engine3DPercent = Math.Clamp(acc.Engine3D, 0.0, 100.0),
                    EngineCopyPercent = Math.Clamp(acc.EngineCopy, 0.0, 100.0),
                    EngineVideoPercent = Math.Clamp(acc.MaxVideoTotal(), 0.0, 100.0),
                    EngineComputePercent = Math.Clamp(acc.EngineCompute, 0.0, 100.0),
                    DedicatedUsedBytes = acc.DedicatedUsedBytes,
                    DedicatedTotalBytes = dedicatedTotal,
                });

                fallbackIndex++;
            }

            MergeVendorSensors(adapters);

            _lastSuccessfulSnapshot = new GpuSnapshot
            {
                Adapters = adapters,
                TotalUsagePercent = Math.Clamp(totalUsage, 0.0, 100.0),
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
        if (_vendorSensors is null || adapters.Count == 0)
        {
            return;
        }

        IReadOnlyList<GpuVendorReading> vendorReadings;
        try
        {
            vendorReadings = _vendorSensors.Read();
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
        _initialization.Stop();
        lock (_initialization.Gate) DisposeCore();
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

        try
        {
            _vendorSensors?.Dispose();
        }
        catch
        {
            // Dispose 中の例外は無視する。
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
