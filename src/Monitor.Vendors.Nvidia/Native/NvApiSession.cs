namespace Monitor.Vendors.Nvidia.Native;

/// <summary>
/// The NVAPI steps of one initialization attempt, separated from <see cref="NvApi"/> so that the
/// existence probe, the decision to call NvAPI_Initialize, and the pairing of NvAPI_Initialize with
/// NvAPI_Unload in
/// <see cref="NvidiaGpuSensors.TryCreate(INvApiSession, bool, out Monitor.Core.Abstractions.GpuVendorSensorsResult)"/>
/// can be unit-tested without the driver.
/// </summary>
internal interface INvApiSession
{
    /// <summary>Whether nvapi64.dll exists in the system directory. Must not throw.</summary>
    NvApi.LibraryPresence ProbeLibrary();

    /// <summary>Loads the DLL and resolves NvAPI_Initialize / NvAPI_Unload without calling them.
    /// <see cref="NvApi.InitializeFailure.None"/> may still come with null delegates.</summary>
    NvApi.InitializeFailure ResolveRequired(out NvApi.NvAPI_InitializeDelegate? initialize, out NvApi.NvAPI_UnloadDelegate? unload);

    /// <summary>Resolves the remaining entry points. False if EnumPhysicalGPUs is missing. May throw.</summary>
    bool ResolveEntryPoints();

    /// <summary>Calls NvAPI_EnumPhysicalGPUs. May throw.</summary>
    NvApi.NvStatus EnumPhysicalGpus(NvApi.NvPhysicalGpuHandle[] handles, out int count);

    /// <summary>GPU の PCI バス番号（NvAPI_GPU_GetBusId。B-32）。取れなければ false。NVML のデバイスとの対応付けに使う。
    /// 既定は取れない扱いで、そのときは従来どおり列挙順で対応付ける。</summary>
    bool TryGetBusId(int index, NvApi.NvPhysicalGpuHandle handle, out uint busId)
    {
        busId = 0;
        return false;
    }
}

/// <summary>The real driver-backed session.</summary>
internal sealed class NativeNvApiSession : INvApiSession
{
    private readonly Func<string, FileAttributes> _getAttributes;
    private readonly string _libraryPath;

    public static NativeNvApiSession Instance { get; } = new(File.GetAttributes, NvApi.SystemLibraryPath);

    /// <summary>Tests inject <paramref name="getAttributes"/> to drive the existence probe.</summary>
    internal NativeNvApiSession(Func<string, FileAttributes> getAttributes, string libraryPath)
    {
        _getAttributes = getAttributes;
        _libraryPath = libraryPath;
    }

    public NvApi.LibraryPresence ProbeLibrary() => NvApi.ProbeLibrary(_getAttributes, _libraryPath);

    public NvApi.InitializeFailure ResolveRequired(out NvApi.NvAPI_InitializeDelegate? initialize, out NvApi.NvAPI_UnloadDelegate? unload) =>
        NvApi.ResolveRequired(out initialize, out unload);

    public bool ResolveEntryPoints() => NvApi.ResolveEntryPoints();

    public NvApi.NvStatus EnumPhysicalGpus(NvApi.NvPhysicalGpuHandle[] handles, out int count)
    {
        NvApi.NvAPI_EnumPhysicalGPUsDelegate? enumPhysicalGpus = NvApi.EnumPhysicalGPUs;
        if (enumPhysicalGpus is null)
        {
            count = 0;
            return NvApi.NvStatus.Error;
        }

        return enumPhysicalGpus(handles, out count);
    }

    public bool TryGetBusId(int index, NvApi.NvPhysicalGpuHandle handle, out uint busId)
    {
        busId = 0;
        NvApi.NvAPI_GPU_GetBusIdDelegate? getBusId = NvApi.GpuGetBusId;
        return getBusId is not null && getBusId(handle, out busId) == NvApi.NvStatus.Ok;
    }
}
