using System.Globalization;
using System.Text;
using Monitor.Core.Abstractions;
using Monitor.Vendors.Nvidia.Native;

namespace Monitor.Vendors.Nvidia;

/// <summary>One physical NVIDIA GPU's sensor reading. Every field that NVAPI can plausibly fail to
/// provide (wrong driver, non-NVIDIA-owned metric, undocumented/blocked API) is nullable; a null
/// here always means "could not be read", never "read as zero/absent".</summary>
public sealed record NvidiaGpuReading
{
    public int Index { get; init; }
    public string Name { get; init; } = "";

    /// <summary>NVAPI has no public call that returns a Win32 LUID compatible with DXGI's. The
    /// closest thing, NvAPI_GetGPUIDfromPhysicalGPU, returns an NVAPI-internal 32-bit tag in a
    /// different ID space - matching it against a DXGI LUID would silently produce a wrong pairing,
    /// which is worse than not pairing at all, so this is always null. Callers with exactly one
    /// NVIDIA GPU (the overwhelmingly common case) can safely match NvidiaGpuReading.Index against
    /// DXGI adapter enumeration order instead.</summary>
    public long? Luid { get; init; }

    public double? TemperatureC { get; init; }
    public double? HotspotTemperatureC { get; init; }
    public double? MemoryTemperatureC { get; init; }
    public double? FanPercent { get; init; }
    public int? FanRpm { get; init; }
    public double? PowerWatts { get; init; }
    public double? PowerLimitWatts { get; init; }
    public double? CoreClockMhz { get; init; }
    public double? MemoryClockMhz { get; init; }
    public ulong? DedicatedTotalBytes { get; init; }
}

/// <summary>
/// Reads NVIDIA GPU sensors (temperature, fan, power, clocks, VRAM, utilization) via NVAPI.
/// Requires no elevation and works whenever an NVIDIA GPU + driver + nvapi64.dll are present.
///
/// Every public member is exception-safe: construction failure returns null from
/// <see cref="TryCreate"/> instead of throwing, and <see cref="Read"/> never throws - a failure on
/// one GPU or one metric degrades that value to null rather than losing the whole reading.
///
/// Hotspot/memory-junction temperature (<see cref="NvidiaGpuReading.HotspotTemperatureC"/> /
/// <see cref="NvidiaGpuReading.MemoryTemperatureC"/>) come from an undocumented NVAPI call
/// (NvAPI_GPU_GetThermalSensors) with no official struct documentation; the layout used here is
/// reverse-engineered by the community (see remarks on <see cref="NvApi.NvThermalSensorsEx"/>) and
/// NVIDIA has been observed locking this sensor out entirely on newer (Blackwell) GPUs. Values are
/// range-checked (0-150C) before being surfaced; anything implausible or any call failure yields
/// null rather than a fabricated number.
/// </summary>
public sealed partial class NvidiaGpuSensors : IDisposable
{
    private readonly NvApi.NvPhysicalGpuHandle[] _handles;
    private readonly string?[] _names;
    private readonly ulong?[] _dedicatedTotalBytes;

    /// <summary>Clock-frequency struct version (1-3) that this driver accepted, discovered once on
    /// first successful read and reused afterwards. -1 until discovered.</summary>
    private int _clockVersion = -1;

    /// <summary>NVML のデバイスハンドル（NVAPI の GPU の添字ごと。0 は対応する NVML のデバイスなし）。
    /// NVML と NVAPI はデバイスの列挙順が独立なので、PCI のバス番号で対応付ける（B-32、<see cref="PairByPciBus"/>）。
    /// PCI 情報の入口がない・NVAPI 側の番号が取れないときだけ、両方のデバイス数が一致する場合に列挙順で対応付ける（不一致は恒久的に NVML 未使用）。
    /// 初期化に成功して参照を 1 つ持っている間だけ非 null。バックグラウンドの再初期化が公開する。</summary>
    private volatile NvmlState? _nvml;

    private sealed class NvmlState(nint[] handles)
    {
        public readonly nint[] Handles = handles;
    }

    /// <summary>NVAPI 側の PCI バス番号（GPU の添字ごと）。全 GPU で取れたときだけ非 null（重複は照合側で曖昧として扱う）。起動時に 1 回だけ読み、
    /// NVML の再初期化（B-24）でも同じ値で対応付け直す。</summary>
    private readonly uint[]? _busIds;

    private readonly INvmlApi? _nvmlApi;
    private readonly TimeProvider _time;
    /// <summary>NVML の初期化・再初期化・解放を直列化する。Read() は取らない（サンプルを待たせない）。</summary>
    private readonly object _nvmlGate = new();
    private volatile bool _nvmlPending;
    private bool _nvmlShutdownFailed; // guarded by _nvmlGate (written once before publication)
    private int _nvmlStopped;
    private int _nvmlQueued;
    private long _nvmlFailedAt;
    private int _nvmlDelaySeconds = NvmlRetryInitialSeconds;
    private int _disposed;

    internal const int NvmlRetryInitialSeconds = 30;
    internal const int NvmlRetryMaxSeconds = 120;

    /// <summary>テスト用: 実行中または直近の NVML 再初期化タスク。</summary>
    internal Task? NvmlRetryWorker { get; private set; }

    /// <summary>テスト用: NVML の再初期化待ちか。</summary>
    internal bool NvmlRetryPending => _nvmlPending;

    /// <summary>テスト用: NVML が初期化済みか。</summary>
    internal bool NvmlReady => _nvml is not null;

    private NvidiaGpuSensors(NvApi.NvAPI_UnloadDelegate unload, NvApi.NvPhysicalGpuHandle[] handles, string?[] names, ulong?[] dedicatedTotalBytes, string? driverVersion,
        INvmlApi? nvmlApi, NvmlState? nvml, uint[]? busIds, bool nvmlPending, bool nvmlShutdownFailed, TimeProvider time)
    {
        _busIds = busIds;
        _unload = unload;
        _handles = handles;
        _names = names;
        _dedicatedTotalBytes = dedicatedTotalBytes;
        DriverVersion = driverVersion;
        _nvmlApi = nvmlApi;
        _nvml = nvml;
        _time = time;
        _nvmlPending = nvmlPending;
        _nvmlShutdownFailed = nvmlShutdownFailed;
        if (nvmlPending)
        {
            _nvmlFailedAt = time.GetTimestamp();
        }
    }

    /// <summary>The NvAPI_Unload entry resolved when this instance's reference was taken. Kept per
    /// instance so that a later attempt can never change where this reference is released.</summary>
    private readonly NvApi.NvAPI_UnloadDelegate _unload;

    /// <summary>e.g. "581.29". Null if the driver-version query is unsupported or failed.</summary>
    public string? DriverVersion { get; }

    /// <summary>Initializes NVAPI and enumerates physical GPUs. Returns null - never throws - if
    /// nvapi64.dll is missing, there is no NVIDIA GPU, or NvAPI_Initialize/EnumPhysicalGPUs fails;
    /// <paramref name="failure"/> then tells "unsupported" (never retry) apart from a transient
    /// failure (retry later). See <see cref="ClassifyNvApiStatus"/> for the rules.</summary>
    public static NvidiaGpuSensors? TryCreate(out GpuVendorSensorsResult failure) =>
        TryCreate(NativeNvApiSession.Instance, queryDeviceDetails: true, NativeNvmlApi.Instance, time: null, out failure);

    /// <summary>
    /// One attempt. NvAPI_Initialize is called only when the DLL is present and loadable and both
    /// NvAPI_Initialize and NvAPI_Unload resolve; then it is called every time (no cached
    /// "initialized" state). Without a resolvable NvAPI_Unload the reference could never be released,
    /// so that case is "unsupported" and NvAPI_Initialize is not called at all.
    /// Once NvAPI_Initialize returns OK the attempt owns one reference: it is handed to the returned
    /// instance (released by its Dispose), or - on every other exit (transient failure, unsupported
    /// -3 / -6 / -104 / zero GPUs, a missing EnumPhysicalGPUs entry, an exception) - released here
    /// with exactly one call to the same NvAPI_Unload, so repeated retries never accumulate references.
    /// A failure status returned by NvAPI_Unload itself (e.g. NVAPI_API_IN_USE) is not retried; that is
    /// out of scope for B-22.
    /// <paramref name="queryDeviceDetails"/> = false skips names / VRAM / driver version / NVML (tests).
    /// </summary>
    internal static NvidiaGpuSensors? TryCreate(INvApiSession session, bool queryDeviceDetails, out GpuVendorSensorsResult failure) =>
        TryCreate(session, queryDeviceDetails, nvmlApi: null, time: null, out failure);

    /// <summary>
    /// B-24: <paramref name="nvmlApi"/> が非 null のときだけ NVML を初期化する（null なら NVML なし）。
    /// NVML が一時的に失敗しても NVAPI のインスタンスは保ち、NVML だけを 30 秒→60 秒→最大 120 秒で
    /// バックグラウンド再初期化する。未対応（DLL なし・LIBRARY_NOT_FOUND・DRIVER_NOT_LOADED 等）と
    /// デバイス数の不一致は恒久的で再試行しない。
    /// </summary>
    internal static NvidiaGpuSensors? TryCreate(INvApiSession session, bool queryDeviceDetails, INvmlApi? nvmlApi, TimeProvider? time, out GpuVendorSensorsResult failure)
    {
        NvApi.NvAPI_UnloadDelegate? unload;
        NvApi.NvStatus initStatus;
        try
        {
            NvApi.LibraryPresence presence = session.ProbeLibrary();
            if (presence != NvApi.LibraryPresence.Present)
            {
                failure = ClassifyInitializeFailure(
                    presence == NvApi.LibraryPresence.Missing ? NvApi.InitializeFailure.LibraryMissing : NvApi.InitializeFailure.LibraryProbeFailed,
                    NvApi.NvStatus.Ok);
                return null;
            }

            NvApi.InitializeFailure resolveFailure = session.ResolveRequired(out NvApi.NvAPI_InitializeDelegate? initialize, out unload);
            if (resolveFailure == NvApi.InitializeFailure.None)
            {
                // Either required entry missing (or both) is permanent; NvAPI_Initialize is not called.
                resolveFailure = initialize is null ? NvApi.InitializeFailure.InitializeEntryMissing
                    : unload is null ? NvApi.InitializeFailure.UnloadEntryMissing
                    : NvApi.InitializeFailure.None;
            }

            if (resolveFailure != NvApi.InitializeFailure.None)
            {
                failure = ClassifyInitializeFailure(resolveFailure, NvApi.NvStatus.Ok);
                return null;
            }

            initStatus = initialize!();
        }
        catch
        {
            // No OK status was observed, so no reference is owned.
            failure = GpuVendorSensorsResult.TransientFailure(StageException);
            return null;
        }

        if (initStatus != NvApi.NvStatus.Ok)
        {
            failure = ClassifyInitializeFailure(NvApi.InitializeFailure.InitializeFailed, initStatus);
            return null;
        }

        bool ownsReference = true;
        bool nvmlOwned = false;
        bool nvmlShutdownFailed = false;
        try
        {
            if (!session.ResolveEntryPoints())
            {
                failure = ClassifyInitializeFailure(NvApi.InitializeFailure.EnumEntryMissing, NvApi.NvStatus.Ok);
                return null;
            }

            var handles = new NvApi.NvPhysicalGpuHandle[NvApi.MaxPhysicalGpus];
            NvApi.NvStatus status = session.EnumPhysicalGpus(handles, out int count);
            if (status != NvApi.NvStatus.Ok || count <= 0)
            {
                failure = ClassifyEnumeration(status, count);
                return null;
            }

            Array.Resize(ref handles, count);

            var names = new string?[count];
            var dedicatedTotalBytes = new ulong?[count];
            string? driverVersion = null;
            if (queryDeviceDetails)
            {
                for (int i = 0; i < count; i++)
                {
                    names[i] = TryGetName(handles[i]);
                    dedicatedTotalBytes[i] = TryGetDedicatedTotalBytes(handles[i]);
                }

                driverVersion = TryGetDriverVersion();
            }

            NvmlState? nvmlState = null;
            bool nvmlPending = false;
            nvmlShutdownFailed = false;
            uint[]? busIds = null;
            if (nvmlApi is not null)
            {
                busIds = ReadBusIds(session, handles);
                NvmlOutcome outcome = TryInitNvml(nvmlApi, count, busIds, ref nvmlShutdownFailed, out nint[]? nvmlHandles);
                nvmlState = outcome == NvmlOutcome.Ready ? new NvmlState(nvmlHandles!) : null;
                nvmlPending = outcome == NvmlOutcome.Transient;
                nvmlOwned = nvmlState is not null;
            }

            var sensors = new NvidiaGpuSensors(unload!, handles, names, dedicatedTotalBytes, driverVersion, nvmlApi, nvmlState, busIds, nvmlPending, nvmlShutdownFailed, time ?? TimeProvider.System);
            nvmlOwned = false;
            ownsReference = false;
            failure = default;
            return sensors;
        }
        catch
        {
            failure = GpuVendorSensorsResult.TransientFailure(StageException);
            return null;
        }
        finally
        {
            if (nvmlOwned && nvmlApi is not null)
            {
                // The sensors object was not published: release the NVML reference it would have owned.
                TryShutdown(nvmlApi);
            }

            if (ownsReference)
            {
                UnloadQuietly(unload!);
            }
        }
    }

    /// <summary>Releases one reference. The returned status (e.g. NVAPI_API_IN_USE) is not acted on:
    /// retrying a refused NvAPI_Unload is out of scope for B-22.</summary>
    private static void UnloadQuietly(NvApi.NvAPI_UnloadDelegate unload)
    {
        try
        {
            unload();
        }
        catch
        {
            // Best-effort cleanup only.
        }
    }

    internal const string StageLibrary = "nvapi64.dll";
    internal const string StageLibraryProbe = "GetFileAttributes(nvapi64.dll)";
    internal const string StageLibraryLoad = "LoadLibrary(nvapi64.dll)";
    internal const string StageInitializeEntry = "nvapi_QueryInterface(NvAPI_Initialize)";
    internal const string StageUnloadEntry = "nvapi_QueryInterface(NvAPI_Unload)";
    internal const string StageInitialize = "NvAPI_Initialize";
    internal const string StageEnumEntry = "nvapi_QueryInterface(NvAPI_EnumPhysicalGPUs)";
    internal const string StageEnumerate = "NvAPI_EnumPhysicalGPUs";
    internal const string StageException = "NVAPI initialization exception";

    /// <summary>
    /// Maps an NVAPI status from the required calls NvAPI_Initialize / NvAPI_EnumPhysicalGPUs to
    /// "unsupported" or "transient". Permanent (per NVIDIA's public header nvapi_lite_common.h, enum
    /// _NvAPI_Status) are the statuses that say a required component or capability is absent:
    ///   NVAPI_LIBRARY_NOT_FOUND (-2)       "NVAPI support library cannot be loaded."
    ///   NVAPI_NO_IMPLEMENTATION (-3)       "not implemented in current driver installation"
    ///   NVAPI_NVIDIA_DEVICE_NOT_FOUND (-6) "No NVIDIA display driver, or NVIDIA GPU driving a display, was found."
    ///   NVAPI_NOT_SUPPORTED (-104)         "Requested feature is not supported in the selected GPU"
    /// Everything else - NVAPI_ERROR (-1), NVAPI_API_NOT_INITIALIZED (-4), any status this project
    /// does not name - is treated as transient, so an unexpected driver state is retried at a low
    /// rate instead of hiding the sensors until the app restarts.
    /// </summary>
    internal static GpuVendorSensorsStatus ClassifyNvApiStatus(NvApi.NvStatus status) => status switch
    {
        NvApi.NvStatus.LibraryNotFound or NvApi.NvStatus.NoImplementation
            or NvApi.NvStatus.NvidiaDeviceNotFound or NvApi.NvStatus.NotSupported => GpuVendorSensorsStatus.Unsupported,
        _ => GpuVendorSensorsStatus.TransientFailure,
    };

    /// <summary>nvapi64.dll absent from the system directory (FileNotFound / DirectoryNotFound:
    /// non-NVIDIA PC), a bad image, one without the nvapi_QueryInterface export, or a driver for which
    /// QueryInterface returns NULL for either required entry (NvAPI_Initialize, NvAPI_Unload, or both -
    /// NvAPI_Initialize is then never called) is permanent. A DLL whose existence cannot be determined
    /// (access denied, I/O error), one that exists but fails to load (missing dependency, DllMain
    /// failure), a NULL QueryInterface result for EnumPhysicalGPUs, an unexpected exception,
    /// or any status that <see cref="ClassifyNvApiStatus"/> does not call permanent is transient.</summary>
    internal static GpuVendorSensorsResult ClassifyInitializeFailure(NvApi.InitializeFailure failure, NvApi.NvStatus status) => failure switch
    {
        NvApi.InitializeFailure.LibraryMissing or NvApi.InitializeFailure.LibraryUnusable => GpuVendorSensorsResult.Unsupported(StageLibrary),
        NvApi.InitializeFailure.UnloadEntryMissing => GpuVendorSensorsResult.Unsupported(StageUnloadEntry),
        NvApi.InitializeFailure.LibraryProbeFailed => GpuVendorSensorsResult.TransientFailure(StageLibraryProbe),
        NvApi.InitializeFailure.LibraryLoadFailed => GpuVendorSensorsResult.TransientFailure(StageLibraryLoad),
        NvApi.InitializeFailure.InitializeFailed => FromStatus(StageInitialize, status),
        NvApi.InitializeFailure.InitializeEntryMissing => GpuVendorSensorsResult.Unsupported(StageInitializeEntry),
        NvApi.InitializeFailure.EnumEntryMissing => GpuVendorSensorsResult.TransientFailure(StageEnumEntry),
        _ => GpuVendorSensorsResult.TransientFailure(StageException, (int)status),
    };

    /// <summary>A successful enumeration that found zero GPUs means "no NVIDIA GPU" (permanent); a
    /// failed enumeration follows <see cref="ClassifyNvApiStatus"/>; an OK status with a negative
    /// count is nonsensical and treated as transient.</summary>
    internal static GpuVendorSensorsResult ClassifyEnumeration(NvApi.NvStatus status, int count)
    {
        if (status != NvApi.NvStatus.Ok)
        {
            return FromStatus(StageEnumerate, status);
        }

        return count == 0
            ? GpuVendorSensorsResult.Unsupported(StageEnumerate)
            : GpuVendorSensorsResult.TransientFailure(StageEnumerate, count);
    }

    private static GpuVendorSensorsResult FromStatus(string stage, NvApi.NvStatus status) =>
        ClassifyNvApiStatus(status) == GpuVendorSensorsStatus.Unsupported
            ? GpuVendorSensorsResult.Unsupported(stage, (int)status)
            : GpuVendorSensorsResult.TransientFailure(stage, (int)status);

    internal enum NvmlOutcome { Ready, Unsupported, Transient }

    /// <summary>Reads every enumerated GPU. Never throws: a failure reading one GPU yields a
    /// near-empty reading for that index (name/index still populated) rather than aborting the
    /// whole call, so one bad sensor never hides the rest of the machine's readings.</summary>
    public IReadOnlyList<NvidiaGpuReading> Read()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Array.Empty<NvidiaGpuReading>();
        }

        TickNvmlRetry();

        var results = new List<NvidiaGpuReading>(_handles.Length);
        for (int i = 0; i < _handles.Length; i++)
        {
            try
            {
                results.Add(ReadOne(i, _handles[i], _names[i] ?? ""));
            }
            catch
            {
                results.Add(new NvidiaGpuReading { Index = i, Name = _names[i] ?? "" });
            }
        }

        return results;
    }

    public void Dispose()
    {
        // Exactly once even when called concurrently: never release this reference twice.
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        UnloadQuietly(_unload);

        // Waits for an in-flight NVML re-initialization, so its reference is released here.
        lock (_nvmlGate)
        {
            NvmlState? state = _nvml;
            _nvml = null;
            _nvmlPending = false;
            if (state is not null && _nvmlApi is not null)
            {
                try
                {
                    _nvmlApi.Shutdown();
                }
                catch
                {
                    // Best-effort cleanup only.
                }
            }
        }
    }

    private NvidiaGpuReading ReadOne(int index, NvApi.NvPhysicalGpuHandle handle, string name)
    {
        double? coreTemp = TryGetCoreTemperature(handle);
        (double? hotspot, double? memTemp) = TryGetExtraTemperatures(handle, name);
        (double? fanPercent, int? fanRpm) = TryGetFan(handle);
        (double? power, double? powerLimit) = TryGetPowerWatts(index);
        (double? coreClock, double? memClock) = TryGetClocksMhz(handle);
        ulong? dedicatedTotal = (uint)index < (uint)_dedicatedTotalBytes.Length ? _dedicatedTotalBytes[index] : null;

        return new NvidiaGpuReading
        {
            Index = index,
            Name = name,
            Luid = null,
            TemperatureC = coreTemp,
            HotspotTemperatureC = hotspot,
            MemoryTemperatureC = memTemp,
            FanPercent = fanPercent,
            FanRpm = fanRpm,
            PowerWatts = power,
            PowerLimitWatts = powerLimit,
            CoreClockMhz = coreClock,
            MemoryClockMhz = memClock,
            DedicatedTotalBytes = dedicatedTotal,
        };
    }

}
