using System.Runtime.InteropServices;
using System.Text;

namespace Monitor.Vendors.Nvidia.Native;

/// <summary>
/// P/Invoke layer over nvapi64.dll.
///
/// nvapi64.dll exports essentially one function, <c>nvapi_QueryInterface</c>, which resolves an
/// opaque numeric "function ID" to a function pointer. All real entry points (Initialize, GetGPU*,
/// ...) are obtained through it and invoked via <see cref="Marshal.GetDelegateForFunctionPointer{T}"/>
/// using Cdecl delegates. The IDs below are NOT invented from memory: they were cross-checked against
/// three independent public sources that all agree exactly -
///   1. NVIDIA's own public header dump: https://github.com/NVIDIA/nvapi/blob/main/nvapi_interface.h
///      (documented/public function IDs only)
///   2. LibreHardwareMonitor's current NvApi.cs interop layer (actively maintained, MPL-2.0)
///   3. openhardwaremonitor's NVAPI.cs and falahati/NvAPIWrapper's FunctionId.cs (independent projects)
/// Every ID that appears in the official NVIDIA header matches the community sources bit-for-bit.
/// The only IDs NOT in NVIDIA's public header are the private/undocumented ones
/// (GetCoolerSettings, ClientFanCoolersGetStatus, ClientPowerTopologyGetStatus, GetThermalSensors) -
/// those are cross-checked between LibreHardwareMonitor and NvAPIWrapper only, and are treated as
/// best-effort: <see cref="TryInitialize"/> resolves each one independently via QueryInterface, and a
/// NULL function pointer (unsupported on this driver/GPU) simply leaves the corresponding delegate
/// property null, which callers must treat as "not available" rather than call into.
///
/// Struct "version" fields follow NVAPI's convention: version = sizeof(struct) | (versionNumber &lt;&lt; 16).
/// Getting this wrong is the most common NVAPI bug (-5 NVAPI_INCOMPATIBLE_STRUCT_VERSION), so it is
/// always computed from <c>Marshal.SizeOf</c> at runtime (<see cref="MakeVersion{T}"/>) rather than
/// hand-computed, mirroring how every reference implementation above does it.
/// </summary>
internal static partial class NvApi
{
    public const int MaxPhysicalGpus = 64;
    public const int ShortStringMax = 64;
    public const int MaxThermalSensorsPerGpu = 3;
    public const int MaxGpuPublicClocks = 32;
    public const int MaxGpuUtilizations = 8;
    public const int MaxCoolersPerGpu = 20;
    public const int MaxFanCoolersStatusItems = 32;
    public const int MaxPowerTopologyEntries = 4;
    public const int ThermalSensorReservedCount = 8;
    public const int ThermalSensorTemperatureCount = 32;

    private const string Dll64 = "nvapi64.dll";

    // ---- Function IDs (see class remarks for provenance) --------------------------------------

    private static class FunctionId
    {
        public const uint Initialize = 0x0150E828;
        public const uint Unload = 0xD22BDD7E;
        public const uint EnumPhysicalGPUs = 0xE5AC921F;
        public const uint GPU_GetFullName = 0xCEEE8E9F;
        public const uint SYS_GetDriverAndBranchVersion = 0x2926AAAD;
        public const uint GPU_GetThermalSettings = 0xE3640A56;
        public const uint GPU_GetTachReading = 0x5F608315;
        public const uint GPU_GetAllClockFrequencies = 0xDCB616C3;
        public const uint GPU_GetDynamicPstatesInfoEx = 0x60DED2ED;
        public const uint GPU_GetMemoryInfoEx = 0xC0599498;
        public const uint GPU_GetBusId = 0x1BE0B8E5; // nvapi_interface.h の NvAPI_GPU_GetBusId（PCI のバス番号。B-32）

        // Private/undocumented - not in NVIDIA's public nvapi_interface.h. Cross-checked between
        // LibreHardwareMonitor and falahati/NvAPIWrapper only. Resolved defensively at runtime.
        public const uint GPU_GetCoolerSettings = 0xDA141340;
        public const uint GPU_ClientFanCoolersGetStatus = 0x35AED5E8;
        public const uint GPU_ClientPowerTopologyGetStatus = 0xEDCF624E;
        public const uint GPU_GetThermalSensors = 0x65FE3AAD;
    }

    // ---- Handles / enums ------------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    public readonly struct NvPhysicalGpuHandle
    {
        private readonly nint _handle;
    }

    /// <summary>Subset of NvAPI_Status actually inspected by this project; every other nonzero value
    /// is still a failure, it just isn't named here. Values match NVIDIA's public header
    /// (https://github.com/NVIDIA/nvapi/blob/main/nvapi_lite_common.h, enum _NvAPI_Status:
    /// NVAPI_OK = 0, NVAPI_ERROR = -1, NVAPI_LIBRARY_NOT_FOUND = -2, NVAPI_NO_IMPLEMENTATION = -3,
    /// NVAPI_API_NOT_INITIALIZED = -4, NVAPI_INVALID_ARGUMENT = -5,
    /// NVAPI_NVIDIA_DEVICE_NOT_FOUND = -6, NVAPI_INCOMPATIBLE_STRUCT_VERSION = -9,
    /// NVAPI_NOT_SUPPORTED = -104).</summary>
    public enum NvStatus
    {
        Ok = 0,
        Error = -1,

        /// <summary>NVAPI_LIBRARY_NOT_FOUND: "NVAPI support library cannot be loaded."</summary>
        LibraryNotFound = -2,

        /// <summary>NVAPI_NO_IMPLEMENTATION: "not implemented in current driver installation"</summary>
        NoImplementation = -3,

        /// <summary>NVAPI_API_NOT_INITIALIZED: "NvAPI_Initialize has not been called (successfully)"</summary>
        ApiNotInitialized = -4,
        InvalidArgument = -5,

        /// <summary>NVAPI_NVIDIA_DEVICE_NOT_FOUND: "No NVIDIA display driver, or NVIDIA GPU driving a
        /// display, was found."</summary>
        NvidiaDeviceNotFound = -6,
        IncompatibleStructVersion = -9,
        NotSupported = -104,
        FunctionNotFound = -136,
    }

    public enum NvThermalTarget
    {
        None = 0,
        Gpu = 1,
        Memory = 2,
        PowerSupply = 4,
        Board = 8,
        All = 15,
    }

    public enum NvCoolerTarget
    {
        None = 0,
        Gpu = 1,
        Memory = 2,
        PowerSupply = 4,
        All = 7,
    }

    public enum NvPowerTopologyDomain : uint
    {
        Gpu = 0,
        Board = 1,
    }

    /// <summary>Indices into <see cref="NvGpuClockFrequencies.Clocks"/> for the clocks this project
    /// cares about (there are up to <see cref="MaxGpuPublicClocks"/> slots; most are unused/absent).</summary>
    public enum NvGpuPublicClockId
    {
        Graphics = 0,
        Memory = 4,
        Processor = 7,
        Video = 8,
    }

    // ---- Structs (all Pack = 8, matching every reference implementation on x64) ------------------

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct NvThermalSensor
    {
        public int Controller;
        public int DefaultMinTemp;
        public int DefaultMaxTemp;
        public int CurrentTemp;
        public int Target; // NvThermalTarget
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct NvThermalSettings
    {
        public uint Version;
        public uint Count;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MaxThermalSensorsPerGpu)]
        public NvThermalSensor[] Sensor;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct NvClockDomainInfo
    {
        public uint IsPresentRaw;
        public uint Frequency; // kHz

        public readonly bool IsPresent => (IsPresentRaw & 1) != 0;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct NvGpuClockFrequencies
    {
        public uint Version;
        public uint Reserved;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MaxGpuPublicClocks)]
        public NvClockDomainInfo[] Clocks;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct NvDynamicPState
    {
        public bool IsPresent;
        public int Percentage;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct NvDynamicPStatesInfo
    {
        public uint Version;
        public uint Flags;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MaxGpuUtilizations)]
        public NvDynamicPState[] Utilizations;
    }

    /// <summary>
    /// All memory fields are raw bytes, NOT kilobytes despite some community sources naming the
    /// corresponding fields "...InkB" - confirmed empirically on this project's reference machine
    /// (RTX 3070 Ti): DedicatedVideoMemoryBytes read back as exactly 8589934592 = 8192 MiB * 1024 *
    /// 1024, matching nvidia-smi's fixed 8192 MiB total to the byte. Using KB here (as the older,
    /// 32-bit-field NvMemoryInfo struct does) would have overshot by exactly 1024x, which is what a
    /// first pass at this struct did before being caught by that cross-check.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NvMemoryInfoEx
    {
        public uint Version;
        public ulong DedicatedVideoMemoryBytes;
        public ulong AvailableDedicatedVideoMemoryBytes;
        public ulong SystemVideoMemoryBytes;
        public ulong SharedSystemMemoryBytes;
        public ulong CurrentAvailableDedicatedVideoMemoryBytes;
        public ulong DedicatedVideoMemoryEvictionsSizeBytes;
        public ulong DedicatedVideoMemoryEvictionCount;
        public ulong DedicatedVideoMemoryPromotionsSizeBytes;
        public ulong DedicatedVideoMemoryPromotionCount;
    }

    /// <summary>
    /// The power field here is NOT absolute milliwatts despite that being how some community
    /// sources (LibreHardwareMonitor's interop layer) name/consume it. It is empirically confirmed
    /// on this project's reference machine (RTX 3070 Ti) to be per-cent-mille (raw/100000 = fraction)
    /// of the GPU's *currently configured* power limit (nvidia-smi's power.limit, itself a runtime
    /// value, not a fixed constant): across independent samples, (raw / 100000.0) * power.limit
    /// landed within 0.2% of nvidia-smi's simultaneous power.draw every time
    /// (e.g. raw=26940, power.limit=290.00W -> 78.13W computed vs. 78.30W measured). This matches
    /// falahati/NvAPIWrapper's independent documentation of the sibling PowerPolicies calls, which
    /// names the equivalent fields "...InPCM" (per cent mille) rather than watts.
    /// Since NVAPI itself exposes no verified call for the absolute-watt power-limit baseline this
    /// percentage is relative to, this project does not attempt that conversion from this struct and
    /// this field/struct is unused - <see cref="Monitor.Vendors.Nvidia.NvidiaGpuSensors"/>'s
    /// PowerWatts/PowerLimitWatts instead come from NVML (<see cref="Monitor.Vendors.Nvidia.Native.Nvml"/>),
    /// a separate driver component that exposes the absolute watt figures directly.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct NvPowerTopologyEntry
    {
        public NvPowerTopologyDomain Domain;
        public uint Reserved;
        public uint PowerUsagePerCentMille;
        public uint Reserved1;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct NvPowerTopology
    {
        public int Version;
        public uint Count;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MaxPowerTopologyEntries, ArraySubType = UnmanagedType.Struct)]
        public NvPowerTopologyEntry[] Entries;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct NvCooler
    {
        public int Type;
        public int Controller;
        public int DefaultMin;
        public int DefaultMax;
        public int CurrentMin;
        public int CurrentMax;
        public int CurrentLevel;
        public int DefaultPolicy;
        public int CurrentPolicy;
        public int Target;
        public int ControlType;
        public int Active;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct NvCoolerSettings
    {
        public uint Version;
        public uint Count;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MaxCoolersPerGpu)]
        public NvCooler[] Cooler;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct NvFanCoolersStatusItem
    {
        public uint CoolerId;
        public uint CurrentRpm;
        public uint CurrentMinLevel;
        public uint CurrentMaxLevel;
        public uint CurrentLevel;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8, ArraySubType = UnmanagedType.U4)]
        public uint[] Reserved;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct NvFanCoolersStatus
    {
        public uint Version;
        public uint Count;
        public ulong Reserved1;
        public ulong Reserved2;
        public ulong Reserved3;
        public ulong Reserved4;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MaxFanCoolersStatusItems)]
        public NvFanCoolersStatusItem[] Items;
    }

    /// <summary>Undocumented struct backing the private GetThermalSensors call (hotspot / memory
    /// junction temperature). Field layout and the per-GPU-generation Temperatures[] index meaning
    /// come from LibreHardwareMonitor's current (actively maintained) interop layer - there is no
    /// official NVIDIA documentation for this call. Best-effort only: see
    /// <see cref="NvidiaGpuSensors"/> remarks for how failures/implausible values are handled.</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct NvThermalSensorsEx
    {
        public uint Version;
        public uint Mask;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = ThermalSensorReservedCount)]
        public int[] Reserved;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = ThermalSensorTemperatureCount)]
        public int[] Temperatures;
    }

    // ---- Delegates (all Cdecl - this is the calling convention nvapi_QueryInterface's targets use) -

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate NvStatus NvAPI_InitializeDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate NvStatus NvAPI_UnloadDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate NvStatus NvAPI_EnumPhysicalGPUsDelegate([Out] NvPhysicalGpuHandle[] gpuHandles, out int gpuCount);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate NvStatus NvAPI_GPU_GetFullNameDelegate(NvPhysicalGpuHandle gpuHandle, StringBuilder name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate NvStatus NvAPI_SYS_GetDriverAndBranchVersionDelegate(out uint driverVersion, StringBuilder branchString);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate NvStatus NvAPI_GPU_GetThermalSettingsDelegate(NvPhysicalGpuHandle gpuHandle, int sensorIndex, ref NvThermalSettings settings);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate NvStatus NvAPI_GPU_GetTachReadingDelegate(NvPhysicalGpuHandle gpuHandle, out int valueRpm);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate NvStatus NvAPI_GPU_GetAllClockFrequenciesDelegate(NvPhysicalGpuHandle gpuHandle, ref NvGpuClockFrequencies frequencies);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate NvStatus NvAPI_GPU_GetDynamicPstatesInfoExDelegate(NvPhysicalGpuHandle gpuHandle, ref NvDynamicPStatesInfo info);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate NvStatus NvAPI_GPU_GetMemoryInfoExDelegate(NvPhysicalGpuHandle gpuHandle, ref NvMemoryInfoEx info);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate NvStatus NvAPI_GPU_GetBusIdDelegate(NvPhysicalGpuHandle gpuHandle, out uint busId);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate NvStatus NvAPI_GPU_GetCoolerSettingsDelegate(NvPhysicalGpuHandle gpuHandle, NvCoolerTarget target, ref NvCoolerSettings settings);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate NvStatus NvAPI_GPU_ClientFanCoolersGetStatusDelegate(NvPhysicalGpuHandle gpuHandle, ref NvFanCoolersStatus status);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate NvStatus NvAPI_GPU_ClientPowerTopologyGetStatusDelegate(NvPhysicalGpuHandle gpuHandle, ref NvPowerTopology topology);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate NvStatus NvAPI_GPU_GetThermalSensorsDelegate(NvPhysicalGpuHandle gpuHandle, ref NvThermalSensorsEx sensors);

    // ---- Resolved entry points (null = unsupported on this driver/GPU; callers must check) --------
    // Each pointer is written at most once (null -> value) by ResolveOnce and never cleared, so a live
    // instance's release / measurement entry points cannot be broken by a later attempt.

    private static NvAPI_InitializeDelegate? s_initialize;

    private static NvAPI_UnloadDelegate? s_unload;
    public static NvAPI_UnloadDelegate? Unload => Volatile.Read(ref s_unload);
    private static NvAPI_EnumPhysicalGPUsDelegate? s_enumPhysicalGpus;
    public static NvAPI_EnumPhysicalGPUsDelegate? EnumPhysicalGPUs => Volatile.Read(ref s_enumPhysicalGpus);
    private static NvAPI_GPU_GetFullNameDelegate? s_gpuGetFullName;
    public static NvAPI_GPU_GetFullNameDelegate? GpuGetFullName => Volatile.Read(ref s_gpuGetFullName);
    private static NvAPI_SYS_GetDriverAndBranchVersionDelegate? s_sysGetDriverAndBranchVersion;
    public static NvAPI_SYS_GetDriverAndBranchVersionDelegate? SysGetDriverAndBranchVersion => Volatile.Read(ref s_sysGetDriverAndBranchVersion);
    private static NvAPI_GPU_GetThermalSettingsDelegate? s_gpuGetThermalSettings;
    public static NvAPI_GPU_GetThermalSettingsDelegate? GpuGetThermalSettings => Volatile.Read(ref s_gpuGetThermalSettings);
    private static NvAPI_GPU_GetTachReadingDelegate? s_gpuGetTachReading;
    public static NvAPI_GPU_GetTachReadingDelegate? GpuGetTachReading => Volatile.Read(ref s_gpuGetTachReading);
    private static NvAPI_GPU_GetAllClockFrequenciesDelegate? s_gpuGetAllClockFrequencies;
    public static NvAPI_GPU_GetAllClockFrequenciesDelegate? GpuGetAllClockFrequencies => Volatile.Read(ref s_gpuGetAllClockFrequencies);
    private static NvAPI_GPU_GetDynamicPstatesInfoExDelegate? s_gpuGetDynamicPstatesInfoEx;
    public static NvAPI_GPU_GetDynamicPstatesInfoExDelegate? GpuGetDynamicPstatesInfoEx => Volatile.Read(ref s_gpuGetDynamicPstatesInfoEx);
    private static NvAPI_GPU_GetMemoryInfoExDelegate? s_gpuGetMemoryInfoEx;
    public static NvAPI_GPU_GetMemoryInfoExDelegate? GpuGetMemoryInfoEx => Volatile.Read(ref s_gpuGetMemoryInfoEx);
    private static NvAPI_GPU_GetBusIdDelegate? s_gpuGetBusId;
    public static NvAPI_GPU_GetBusIdDelegate? GpuGetBusId => Volatile.Read(ref s_gpuGetBusId);
    private static NvAPI_GPU_GetCoolerSettingsDelegate? s_gpuGetCoolerSettings;
    public static NvAPI_GPU_GetCoolerSettingsDelegate? GpuGetCoolerSettings => Volatile.Read(ref s_gpuGetCoolerSettings);
    private static NvAPI_GPU_ClientFanCoolersGetStatusDelegate? s_gpuClientFanCoolersGetStatus;
    public static NvAPI_GPU_ClientFanCoolersGetStatusDelegate? GpuClientFanCoolersGetStatus => Volatile.Read(ref s_gpuClientFanCoolersGetStatus);
    private static NvAPI_GPU_ClientPowerTopologyGetStatusDelegate? s_gpuClientPowerTopologyGetStatus;
    public static NvAPI_GPU_ClientPowerTopologyGetStatusDelegate? GpuClientPowerTopologyGetStatus => Volatile.Read(ref s_gpuClientPowerTopologyGetStatus);
    private static NvAPI_GPU_GetThermalSensorsDelegate? s_gpuGetThermalSensors;
    public static NvAPI_GPU_GetThermalSensorsDelegate? GpuGetThermalSensors => Volatile.Read(ref s_gpuGetThermalSensors);

    [LibraryImport(Dll64, EntryPoint = "nvapi_QueryInterface")]
    private static partial nint QueryInterfaceRaw(uint id);

    private enum LoadFailure
    {
        None,

        /// <summary>DllNotFoundException: the DLL or one of its dependencies could not be loaded, or
        /// its initialization failed (.NET reports most LoadLibrary failures this way).</summary>
        LoadFailed,

        /// <summary>Bad image or no nvapi_QueryInterface export: this binary can never work.</summary>
        Unusable,
    }

    /// <summary>Resolves a function ID to a typed delegate. Returns null (never throws for load
    /// failures) if the DLL cannot be loaded, the entry point is absent, or this driver/GPU does not
    /// implement the ID - the per-ID runtime check instead of trusting IDs blindly.</summary>
    private static T? GetDelegate<T>(uint id, out LoadFailure loadFailure) where T : Delegate
    {
        loadFailure = LoadFailure.None;
        nint ptr;
        try
        {
            ptr = QueryInterfaceRaw(id);
        }
        catch (DllNotFoundException)
        {
            loadFailure = LoadFailure.LoadFailed;
            return null;
        }
        catch (EntryPointNotFoundException)
        {
            loadFailure = LoadFailure.Unusable;
            return null;
        }
        catch (BadImageFormatException)
        {
            loadFailure = LoadFailure.Unusable;
            return null;
        }

        return ptr == 0 ? null : Marshal.GetDelegateForFunctionPointer<T>(ptr);
    }

    /// <summary>Encodes an NVAPI struct version: size (from the actual marshaled struct, not a
    /// hand-counted guess) packed with the version number NVIDIA assigns to that struct shape.</summary>
    public static uint MakeVersion<T>(int versionNumber) where T : struct
        => (uint)Marshal.SizeOf<T>() | ((uint)versionNumber << 16);

    /// <summary>Why an initialization attempt failed. See NvidiaGpuSensors.ClassifyInitializeFailure
    /// for which of these are "unsupported".</summary>
    public enum InitializeFailure
    {
        None,

        /// <summary>nvapi64.dll does not exist in the system directory (FileNotFound /
        /// DirectoryNotFound: non-NVIDIA PC). Permanent.</summary>
        LibraryMissing,

        /// <summary>The existence of nvapi64.dll could not be determined (access denied or another
        /// I/O error while reading its attributes). Transient.</summary>
        LibraryProbeFailed,

        /// <summary>nvapi64.dll exists but could not be loaded (DllNotFoundException: a dependency is
        /// missing, DllMain failed, ...). May succeed later, so transient.</summary>
        LibraryLoadFailed,

        /// <summary>nvapi64.dll is a bad image or lacks the nvapi_QueryInterface export. Permanent.</summary>
        LibraryUnusable,

        /// <summary>QueryInterface returned NULL for NvAPI_Initialize (with or without NvAPI_Unload).
        /// Permanent, like a missing required export.</summary>
        InitializeEntryMissing,

        /// <summary>QueryInterface returned NULL for NvAPI_Unload. NvAPI_Initialize is then never
        /// called, because the reference it takes could not be released. Permanent.</summary>
        UnloadEntryMissing,

        /// <summary>NvAPI_Initialize returned a non-OK status (see the status out-parameter).</summary>
        InitializeFailed,

        /// <summary>EnumPhysicalGPUs could not be resolved after a successful NvAPI_Initialize.</summary>
        EnumEntryMissing,

        /// <summary>An unexpected exception escaped the driver/interop layer.</summary>
        Exception,
    }

    /// <summary>Result of looking for nvapi64.dll before loading it.</summary>
    public enum LibraryPresence
    {
        Present,
        Missing,
        Unknown,
    }

    /// <summary>Full path the loader uses for nvapi64.dll (DllImport search is restricted to System32
    /// by AssemblyInfo.cs).</summary>
    internal static string SystemLibraryPath => Path.Combine(Environment.SystemDirectory, Dll64);

    /// <summary>
    /// Distinguishes "the file is not there" from "could not tell". Only FileNotFound /
    /// DirectoryNotFound mean <see cref="LibraryPresence.Missing"/>; access denied and other I/O
    /// errors are <see cref="LibraryPresence.Unknown"/> (File.Exists would fold both into false).
    /// </summary>
    internal static LibraryPresence ProbeLibrary(Func<string, FileAttributes> getAttributes, string path)
    {
        try
        {
            getAttributes(path);
            return LibraryPresence.Present;
        }
        catch (FileNotFoundException)
        {
            return LibraryPresence.Missing;
        }
        catch (DirectoryNotFoundException)
        {
            return LibraryPresence.Missing;
        }
        catch
        {
            return LibraryPresence.Unknown;
        }
    }

    /// <summary>
    /// Loads nvapi64.dll (if needed) and resolves NvAPI_Initialize and NvAPI_Unload without calling
    /// either. Returns a library failure, or <see cref="InitializeFailure.None"/> with the delegates
    /// (either may be null when QueryInterface returned NULL; the caller decides). Never throws.
    /// </summary>
    public static InitializeFailure ResolveRequired(out NvAPI_InitializeDelegate? initialize, out NvAPI_UnloadDelegate? unload)
    {
        initialize = null;
        unload = null;
        try
        {
            initialize = ResolveOnce(ref s_initialize, FunctionId.Initialize, out LoadFailure loadFailure);
            if (loadFailure != LoadFailure.None)
            {
                return loadFailure == LoadFailure.LoadFailed ? InitializeFailure.LibraryLoadFailed : InitializeFailure.LibraryUnusable;
            }

            unload = ResolveOnce(ref s_unload, FunctionId.Unload, out _);
            return InitializeFailure.None;
        }
        catch
        {
            // Never let a driver/version quirk escape into caller code - "no sensors" beats a crash.
            return InitializeFailure.Exception;
        }
    }

    /// <summary>Resolves every other entry point after a successful NvAPI_Initialize. Returns false if
    /// EnumPhysicalGPUs (the one entry point everything else is useless without) is missing. Entry
    /// points already resolved are kept as they are (see <see cref="ResolveOnce{T}"/>). May throw.</summary>
    public static bool ResolveEntryPoints()
    {
        ResolveOnce(ref s_enumPhysicalGpus, FunctionId.EnumPhysicalGPUs, out _);
        ResolveOnce(ref s_gpuGetFullName, FunctionId.GPU_GetFullName, out _);
        ResolveOnce(ref s_sysGetDriverAndBranchVersion, FunctionId.SYS_GetDriverAndBranchVersion, out _);
        ResolveOnce(ref s_gpuGetThermalSettings, FunctionId.GPU_GetThermalSettings, out _);
        ResolveOnce(ref s_gpuGetTachReading, FunctionId.GPU_GetTachReading, out _);
        ResolveOnce(ref s_gpuGetAllClockFrequencies, FunctionId.GPU_GetAllClockFrequencies, out _);
        ResolveOnce(ref s_gpuGetDynamicPstatesInfoEx, FunctionId.GPU_GetDynamicPstatesInfoEx, out _);
        ResolveOnce(ref s_gpuGetMemoryInfoEx, FunctionId.GPU_GetMemoryInfoEx, out _);
        ResolveOnce(ref s_gpuGetBusId, FunctionId.GPU_GetBusId, out _);
        ResolveOnce(ref s_gpuGetCoolerSettings, FunctionId.GPU_GetCoolerSettings, out _);
        ResolveOnce(ref s_gpuClientFanCoolersGetStatus, FunctionId.GPU_ClientFanCoolersGetStatus, out _);
        ResolveOnce(ref s_gpuClientPowerTopologyGetStatus, FunctionId.GPU_ClientPowerTopologyGetStatus, out _);
        ResolveOnce(ref s_gpuGetThermalSensors, FunctionId.GPU_GetThermalSensors, out _);
        return EnumPhysicalGPUs is not null;
    }

    /// <summary>
    /// Resolves a function pointer at most once per process: a non-null value, once published, is
    /// never replaced - in particular never by null from a later attempt - so instances that are still
    /// alive keep valid release and measurement entry points. A NULL result is not cached, so a later
    /// attempt may still resolve it.
    /// </summary>
    private static T? ResolveOnce<T>(ref T? field, uint id, out LoadFailure loadFailure) where T : Delegate
    {
        T? existing = Volatile.Read(ref field);
        if (existing is not null)
        {
            loadFailure = LoadFailure.None;
            return existing;
        }

        T? resolved = GetDelegate<T>(id, out loadFailure);
        if (resolved is null)
        {
            return null;
        }

        return Interlocked.CompareExchange(ref field, resolved, null) ?? resolved;
    }
}
