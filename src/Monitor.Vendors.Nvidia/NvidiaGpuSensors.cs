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
public sealed class NvidiaGpuSensors : IDisposable
{
    private readonly NvApi.NvPhysicalGpuHandle[] _handles;
    private readonly string?[] _names;
    private readonly ulong?[] _dedicatedTotalBytes;

    /// <summary>Clock-frequency struct version (1-3) that this driver accepted, discovered once on
    /// first successful read and reused afterwards. -1 until discovered.</summary>
    private int _clockVersion = -1;

    /// <summary>NVML のデバイスハンドル（NVAPI の GPU の添字ごと。0 は対応する NVML のデバイスなし）。
    /// NVML と NVAPI はデバイスの列挙順が独立なので、PCI のバス番号で対応付ける（B-32、<see cref="PairByPciBus"/>）。
    /// 識別子が取れないときだけ、両方のデバイス数が一致する場合に列挙順で対応付ける（不一致は恒久的に NVML 未使用）。
    /// 初期化に成功して参照を 1 つ持っている間だけ非 null。バックグラウンドの再初期化が公開する。</summary>
    private volatile NvmlState? _nvml;

    private sealed class NvmlState(nint[] handles)
    {
        public readonly nint[] Handles = handles;
    }

    /// <summary>NVAPI 側の PCI バス番号（GPU の添字ごと）。全 GPU で取れて重複がないときだけ非 null。起動時に 1 回だけ読み、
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

    // ---- 値の妥当性の範囲と単位換算（ドライバーの異常値を表示に出さないための上限）----

    /// <summary>ファンの回転数として妥当な上限（RPM）。超える値は読み取り異常として捨てる。</summary>
    private const int MaxPlausibleFanRpm = 20000;

    /// <summary>ファンの回転率の上限（%）。</summary>
    private const int MaxFanPercent = 100;

    /// <summary>温度として妥当な範囲の開区間（℃）。範囲外（0 以下・150 以上）はセンサー無効値として捨てる。</summary>
    private const double MinPlausibleCelsius = 0.0;
    private const double MaxPlausibleCelsius = 150.0;

    /// <summary>NVAPI の温度は 8.8 固定小数点（生の値 / 256 = ℃）。</summary>
    private const double TemperatureFixedPointScale = 256.0;

    /// <summary>NVML の電力はミリワット、NVAPI のクロックは kHz。</summary>
    private const double MilliwattsPerWatt = 1000.0;
    private const double KilohertzPerMegahertz = 1000.0;

    /// <summary>NVAPI のドライバーバージョンは "581.29" を 58129 と符号化する（下 2 桁が小数部）。</summary>
    private const uint DriverVersionMinorDivisor = 100;

    /// <summary>nvml.dll / 機能が無いことを示すステータス（恒久）。NVML_ERROR_DRIVER_NOT_LOADED (9) は
    /// 含めない: NVIDIA の定義（NVML Initialization and Cleanup / nvmlReturn_t）は「NVIDIA ドライバーが
    /// 動作していない」状態であり、ドライバーの再ロード後に回復しうるため、一時的な失敗として再試行する。
    /// LIBRARY_NOT_FOUND / NOT_SUPPORTED / FUNCTION_NOT_FOUND は構成が変わらない限り回復しない。
    /// それ以外の失敗も一時的として扱う。</summary>
    internal static bool IsNvmlUnsupported(Nvml.NvmlReturn status) =>
        status is Nvml.NvmlReturn.LibraryNotFound
            or Nvml.NvmlReturn.NotSupported or Nvml.NvmlReturn.FunctionNotFound;

    private static NvmlOutcome FromNvmlStatus(Nvml.NvmlReturn status) =>
        IsNvmlUnsupported(status) ? NvmlOutcome.Unsupported : NvmlOutcome.Transient;

    /// <summary>One NVML attempt. Never throws. Ready: handles filled and one nvmlInit reference is owned
    /// (released by Dispose). Every other exit has released the reference it took (exactly one
    /// nvmlShutdown per successful nvmlInit). Missing nvml.dll / entry point is unsupported; a device-count
    /// mismatch with NVAPI is permanent (pairing cannot be trusted); other failures are transient.</summary>
    private static NvmlOutcome TryInitNvml(INvmlApi api, int nvApiGpuCount, uint[]? nvApiBusIds, ref bool shutdownFailed, out nint[]? handles)
    {
        handles = null;
        bool initialized = false;
        try
        {
            if (shutdownFailed)
            {
                // A previous attempt could not release its reference: release it first and do not
                // take another one until that succeeds, so the reference count cannot drift upward.
                if (!TryShutdown(api))
                {
                    return NvmlOutcome.Transient;
                }

                shutdownFailed = false;
            }

            Nvml.NvmlReturn status = api.Init();
            if (status != Nvml.NvmlReturn.Success)
            {
                return FromNvmlStatus(status);
            }

            initialized = true;
            status = api.GetCount(out uint nvmlCount);
            if (status != Nvml.NvmlReturn.Success)
            {
                return FromNvmlStatus(status);
            }

            // 識別子（PCI のバス番号）がなければ、従来どおりデバイス数が一致するときだけ列挙順で対応付ける。
            if (nvmlCount != (uint)nvApiGpuCount && nvApiBusIds is null)
            {
                return NvmlOutcome.Unsupported;
            }

            var result = new nint[nvmlCount];
            for (uint i = 0; i < nvmlCount; i++)
            {
                status = api.GetHandleByIndex(i, out result[i]);
                if (status != Nvml.NvmlReturn.Success)
                {
                    return FromNvmlStatus(status);
                }
            }

            // 両方が 1 台のときは対応付けに迷いがないので、識別子を見ない。
            if (nvApiBusIds is not null && !(nvApiGpuCount == 1 && nvmlCount == 1)
                && PairByPciBus(api, nvApiBusIds, result, out nint[]? paired, out int matched))
            {
                if (matched == 0)
                {
                    return NvmlOutcome.Unsupported; // どの GPU とも一致しない: 対応付けを信頼できない
                }

                handles = paired;
                initialized = false; // ownership handed to the caller
                return NvmlOutcome.Ready;
            }

            if (nvmlCount != (uint)nvApiGpuCount)
            {
                return NvmlOutcome.Unsupported;
            }

            handles = result;
            initialized = false; // ownership handed to the caller
            return NvmlOutcome.Ready;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return NvmlOutcome.Unsupported;
        }
        catch
        {
            return NvmlOutcome.Transient;
        }
        finally
        {
            if (initialized && !TryShutdown(api))
            {
                shutdownFailed = true;
            }
        }
    }

    /// <summary>NVAPI の各 GPU の PCI バス番号と同じバス番号を持つ NVML のデバイスを探して、NVAPI の添字の順に並べる（B-32）。
    /// NVML の列挙順は NVAPI と対応しない（NVIDIA が明記している）ため、列挙順では別の GPU の電力を拾いうる。
    /// 一致が 1 つに定まらない GPU（同じバス番号のデバイスが複数。ドメイン違い）と、一致しない GPU は 0（電力なし）にする。
    /// NVML の全デバイスで PCI 情報が取れなかったとき（識別子なし）は false を返し、呼び出し側が従来の対応付けへ戻す。</summary>
    internal static bool PairByPciBus(INvmlApi api, uint[] nvApiBusIds, nint[] nvmlHandles, out nint[]? paired, out int matched)
    {
        paired = null;
        matched = 0;
        var buses = new uint[nvmlHandles.Length];
        for (int j = 0; j < nvmlHandles.Length; j++)
        {
            if (api.GetPciBus(nvmlHandles[j], out _, out buses[j]) != Nvml.NvmlReturn.Success)
            {
                return false;
            }
        }

        var result = new nint[nvApiBusIds.Length];
        for (int i = 0; i < nvApiBusIds.Length; i++)
        {
            int found = -1;
            int hits = 0;
            for (int j = 0; j < buses.Length; j++)
            {
                if (buses[j] == nvApiBusIds[i])
                {
                    found = j;
                    hits++;
                }
            }

            if (hits == 1)
            {
                result[i] = nvmlHandles[found];
                matched++;
            }
        }

        paired = result;
        return true;
    }

    /// <summary>NVAPI の各 GPU の PCI バス番号を読む。1 台でも取れない、または重複があるときは null（NVML との照合には使えない）。</summary>
    private static uint[]? ReadBusIds(INvApiSession session, NvApi.NvPhysicalGpuHandle[] handles)
    {
        try
        {
            var ids = new uint[handles.Length];
            for (int i = 0; i < handles.Length; i++)
            {
                if (!session.TryGetBusId(i, handles[i], out ids[i]))
                {
                    return null;
                }

                for (int k = 0; k < i; k++)
                {
                    if (ids[k] == ids[i]) return null;
                }
            }

            return ids;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>One nvmlShutdown. False if it threw or did not return Success (the reference may remain).</summary>
    private static bool TryShutdown(INvmlApi api)
    {
        try
        {
            return api.Shutdown() == Nvml.NvmlReturn.Success;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Called from Read(): starts the background NVML re-initialization when it is due. No
    /// allocation unless a retry actually starts, and never waits for one.</summary>
    private void TickNvmlRetry()
    {
        if (!_nvmlPending || Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _nvmlStopped) != 0
            || _time.GetElapsedTime(Volatile.Read(ref _nvmlFailedAt)) < TimeSpan.FromSeconds(Volatile.Read(ref _nvmlDelaySeconds))
            || Interlocked.CompareExchange(ref _nvmlQueued, 1, 0) != 0)
        {
            return;
        }

        NvmlRetryWorker = Task.Run(RetryNvml);
    }

    /// <summary>終了開始時に呼ぶ。以後は新しい NVML の再初期化を始めない（実行中のものは Dispose まで所有する）。</summary>
    public void StopRetries() => Interlocked.Exchange(ref _nvmlStopped, 1);

    private void RetryNvml()
    {
        try
        {
            lock (_nvmlGate)
            {
                if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _nvmlStopped) != 0 || _nvmlApi is null || !_nvmlPending)
                {
                    return;
                }

                // A Read may have passed the due check with the previous deadline just before the
                // previous attempt recorded its failure; re-check the current deadline so the backoff
                // is never skipped.
                if (_time.GetElapsedTime(Volatile.Read(ref _nvmlFailedAt)) < TimeSpan.FromSeconds(Volatile.Read(ref _nvmlDelaySeconds)))
                {
                    return;
                }

                NvmlOutcome outcome = TryInitNvml(_nvmlApi, _handles.Length, _busIds, ref _nvmlShutdownFailed, out nint[]? handles);
                if (outcome == NvmlOutcome.Ready)
                {
                    _nvml = new NvmlState(handles!);
                    _nvmlPending = false;
                }
                else if (outcome == NvmlOutcome.Unsupported)
                {
                    _nvmlPending = false;
                }
                else
                {
                    _nvmlDelaySeconds = Math.Min(_nvmlDelaySeconds * 2, NvmlRetryMaxSeconds);
                    Volatile.Write(ref _nvmlFailedAt, _time.GetTimestamp());
                }
            }
        }
        catch
        {
            // TryInitNvml does not throw; nothing may escape the worker.
        }
        finally
        {
            Volatile.Write(ref _nvmlQueued, 0);
        }
    }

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

    private static string? TryGetName(NvApi.NvPhysicalGpuHandle handle)
    {
        if (NvApi.GpuGetFullName is null)
        {
            return null;
        }

        try
        {
            var builder = new StringBuilder(NvApi.ShortStringMax);
            return NvApi.GpuGetFullName(handle, builder) == NvApi.NvStatus.Ok ? builder.ToString().Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryGetDriverVersion()
    {
        if (NvApi.SysGetDriverAndBranchVersion is null)
        {
            return null;
        }

        try
        {
            var branch = new StringBuilder(NvApi.ShortStringMax);
            if (NvApi.SysGetDriverAndBranchVersion(out uint rawVersion, branch) != NvApi.NvStatus.Ok)
            {
                return null;
            }

            // NVAPI encodes e.g. "581.29" as 58129.
            uint major = rawVersion / DriverVersionMinorDivisor;
            uint minor = rawVersion % DriverVersionMinorDivisor;
            return string.Create(CultureInfo.InvariantCulture, $"{major}.{minor:00}");
        }
        catch
        {
            return null;
        }
    }

    private static double? TryGetCoreTemperature(NvApi.NvPhysicalGpuHandle handle)
    {
        if (NvApi.GpuGetThermalSettings is null)
        {
            return null;
        }

        try
        {
            var settings = new NvApi.NvThermalSettings
            {
                Version = NvApi.MakeVersion<NvApi.NvThermalSettings>(2),
                Count = NvApi.MaxThermalSensorsPerGpu,
            };

            if (NvApi.GpuGetThermalSettings(handle, (int)NvApi.NvThermalTarget.All, ref settings) != NvApi.NvStatus.Ok
                || settings.Sensor is null || settings.Count == 0)
            {
                return null;
            }

            int count = Math.Min((int)settings.Count, settings.Sensor.Length);

            // Prefer the sensor explicitly targeting the GPU core; fall back to the first sensor.
            for (int i = 0; i < count; i++)
            {
                if (settings.Sensor[i].Target == (int)NvApi.NvThermalTarget.Gpu)
                {
                    return SanitizeTemperature(settings.Sensor[i].CurrentTemp);
                }
            }

            return count > 0 ? SanitizeTemperature(settings.Sensor[0].CurrentTemp) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Hotspot / memory-junction temperature via the undocumented GetThermalSensors call.
    /// See the class remarks: best-effort, range-checked, null on anything implausible.</summary>
    private static (double? Hotspot, double? Memory) TryGetExtraTemperatures(NvApi.NvPhysicalGpuHandle handle, string name)
    {
        if (NvApi.GpuGetThermalSensors is null)
        {
            return (null, null);
        }

        try
        {
            // Index-to-sensor mapping differs by GPU generation (reverse-engineered; see remarks).
            int hotspotIndex;
            int memoryIndex;
            if (name.StartsWith("NVIDIA GeForce RTX 50", StringComparison.OrdinalIgnoreCase))
            {
                hotspotIndex = 1;
                memoryIndex = 2;
            }
            else if (name.StartsWith("NVIDIA GeForce RTX 40", StringComparison.OrdinalIgnoreCase))
            {
                hotspotIndex = 1;
                memoryIndex = 7;
            }
            else
            {
                hotspotIndex = 1;
                memoryIndex = 9;
            }

            // Empirically, Mask must be exactly the bits for the slots being requested - 0xFFFFFFFF
            // (or any bit beyond the sensor's populated range) makes the whole call fail with
            // NVAPI_DATA_NOT_FOUND, while requesting only valid individual bits (verified against
            // this project's reference RTX 3070 Ti for indices 0-9) succeeds and returns exactly
            // those slots.
            uint mask = (1u << hotspotIndex) | (1u << memoryIndex);

            var sensors = new NvApi.NvThermalSensorsEx
            {
                Version = NvApi.MakeVersion<NvApi.NvThermalSensorsEx>(2),
                Mask = mask,
            };

            if (NvApi.GpuGetThermalSensors(handle, ref sensors) != NvApi.NvStatus.Ok || sensors.Temperatures is null)
            {
                return (null, null);
            }

            double? hotspot = ReadFixedPointTemperature(sensors.Temperatures, hotspotIndex);
            double? memory = ReadFixedPointTemperature(sensors.Temperatures, memoryIndex);
            return (hotspot, memory);
        }
        catch
        {
            return (null, null);
        }
    }

    private static double? ReadFixedPointTemperature(int[] temperatures, int index)
    {
        if (index < 0 || index >= temperatures.Length)
        {
            return null;
        }

        return SanitizeTemperature(temperatures[index] / TemperatureFixedPointScale);
    }

    private static double? SanitizeTemperature(double celsius)
        => celsius is > MinPlausibleCelsius and < MaxPlausibleCelsius ? celsius : null;

    private static (double? Percent, int? Rpm) TryGetFan(NvApi.NvPhysicalGpuHandle handle)
    {
        double? percent = null;
        int? rpm = null;

        if (NvApi.GpuClientFanCoolersGetStatus is not null)
        {
            try
            {
                var status = new NvApi.NvFanCoolersStatus
                {
                    Version = NvApi.MakeVersion<NvApi.NvFanCoolersStatus>(1),
                    Items = new NvApi.NvFanCoolersStatusItem[NvApi.MaxFanCoolersStatusItems],
                };

                if (NvApi.GpuClientFanCoolersGetStatus(handle, ref status) == NvApi.NvStatus.Ok
                    && status.Count > 0 && status.Items is { Length: > 0 })
                {
                    NvApi.NvFanCoolersStatusItem first = status.Items[0];
                    rpm = first.CurrentRpm <= MaxPlausibleFanRpm ? (int)first.CurrentRpm : null;
                    percent = first.CurrentLevel <= MaxFanPercent ? first.CurrentLevel : null;
                }
            }
            catch
            {
                // Fall through to the legacy calls below.
            }
        }

        if (rpm is null && NvApi.GpuGetTachReading is not null)
        {
            try
            {
                if (NvApi.GpuGetTachReading(handle, out int valueRpm) == NvApi.NvStatus.Ok && valueRpm is >= 0 and <= MaxPlausibleFanRpm)
                {
                    rpm = valueRpm;
                }
            }
            catch
            {
                // Leave rpm null.
            }
        }

        if (percent is null && NvApi.GpuGetCoolerSettings is not null)
        {
            try
            {
                var settings = new NvApi.NvCoolerSettings
                {
                    Version = NvApi.MakeVersion<NvApi.NvCoolerSettings>(2),
                    Cooler = new NvApi.NvCooler[NvApi.MaxCoolersPerGpu],
                };

                if (NvApi.GpuGetCoolerSettings(handle, NvApi.NvCoolerTarget.All, ref settings) == NvApi.NvStatus.Ok
                    && settings.Count > 0 && settings.Cooler is { Length: > 0 })
                {
                    int level = settings.Cooler[0].CurrentLevel;
                    percent = level is >= 0 and <= MaxFanPercent ? level : null;
                }
            }
            catch
            {
                // Leave percent null.
            }
        }

        return (percent, rpm);
    }

    /// <summary>
    /// Absolute GPU power draw / power limit in watts, sourced from NVML (nvml.dll) rather than
    /// NVAPI - see <see cref="Native.Nvml"/>'s remarks for why. NVAPI_GPU_ClientPowerTopologyGetStatus
    /// was implemented and cross-checked against nvidia-smi (see the detailed derivation on
    /// <see cref="NvApi.NvPowerTopologyEntry"/>): its result is per-cent-mille of the GPU's
    /// *currently configured* power limit, not absolute milliwatts, and NVAPI exposes no verified
    /// call for the absolute-watt baseline that percentage is relative to. NVML's
    /// nvmlDeviceGetPowerUsage / nvmlDeviceGetPowerManagementLimit are documented, stable calls that
    /// return milliwatts directly - the same quantities nvidia-smi's power.draw/power.limit report -
    /// so this project uses NVML for this one metric instead of guessing at NVAPI's baseline. Null
    /// (both values) if NVML failed to initialize, the device-count pairing with NVAPI didn't line
    /// up (PCI バス番号 or デバイス数による対応付け。see <see cref="TryInitNvml"/>), or the call itself fails.
    /// </summary>
    private (double? Watts, double? LimitWatts) TryGetPowerWatts(int index)
    {
        NvmlState? state = _nvml;
        if (state is null || _nvmlApi is null || index < 0 || index >= state.Handles.Length)
        {
            return (null, null);
        }

        try
        {
            nint device = state.Handles[index];
            if (device == 0)
            {
                return (null, null); // この GPU に対応する NVML のデバイスがない（B-32）
            }

            double? watts = null;
            if (_nvmlApi.GetPowerUsage(device, out uint usageMw) == Native.Nvml.NvmlReturn.Success)
            {
                watts = usageMw / MilliwattsPerWatt;
            }

            double? limitWatts = null;
            if (_nvmlApi.GetPowerManagementLimit(device, out uint limitMw) == Native.Nvml.NvmlReturn.Success)
            {
                limitWatts = limitMw / MilliwattsPerWatt;
            }

            return (watts, limitWatts);
        }
        catch
        {
            return (null, null);
        }
    }

    private (double? CoreMhz, double? MemoryMhz) TryGetClocksMhz(NvApi.NvPhysicalGpuHandle handle)
    {
        if (NvApi.GpuGetAllClockFrequencies is null)
        {
            return (null, null);
        }

        // Try the version this driver already told us it accepts; otherwise probe 3 -> 1 once and
        // remember whichever succeeds first (mirrors LibreHardwareMonitor's approach).
        int[] versionsToTry = _clockVersion > 0 ? [_clockVersion] : [3, 2, 1];

        foreach (int version in versionsToTry)
        {
            try
            {
                var clocks = new NvApi.NvGpuClockFrequencies
                {
                    Version = NvApi.MakeVersion<NvApi.NvGpuClockFrequencies>(version),
                };

                NvApi.NvStatus status = NvApi.GpuGetAllClockFrequencies(handle, ref clocks);
                if (status != NvApi.NvStatus.Ok || clocks.Clocks is null)
                {
                    continue;
                }

                _clockVersion = version;

                double? core = ReadClockMhz(clocks.Clocks, (int)NvApi.NvGpuPublicClockId.Graphics);
                double? memory = ReadClockMhz(clocks.Clocks, (int)NvApi.NvGpuPublicClockId.Memory);
                return (core, memory);
            }
            catch
            {
                // Try the next version.
            }
        }

        return (null, null);
    }

    private static double? ReadClockMhz(NvApi.NvClockDomainInfo[] clocks, int index)
    {
        if (index < 0 || index >= clocks.Length || !clocks[index].IsPresent)
        {
            return null;
        }

        double mhz = clocks[index].Frequency / KilohertzPerMegahertz;
        return mhz > 0.0 ? mhz : null;
    }

    private static ulong? TryGetDedicatedTotalBytes(NvApi.NvPhysicalGpuHandle handle)
    {
        if (NvApi.GpuGetMemoryInfoEx is null)
        {
            return null;
        }

        try
        {
            var info = new NvApi.NvMemoryInfoEx
            {
                Version = NvApi.MakeVersion<NvApi.NvMemoryInfoEx>(1),
            };

            if (NvApi.GpuGetMemoryInfoEx(handle, ref info) != NvApi.NvStatus.Ok || info.DedicatedVideoMemoryBytes == 0)
            {
                return null;
            }

            return info.DedicatedVideoMemoryBytes;
        }
        catch
        {
            return null;
        }
    }
}
