namespace Monitor.Vendors.Nvidia.Native;

/// <summary>
/// The NVAPI calls that decide whether an initialization attempt owns a reference. Separated from
/// <see cref="NvApi"/> so the pairing of NvAPI_Initialize and NvAPI_Unload in
/// <see cref="NvidiaGpuSensors.TryCreate(INvApiSession, bool, out Monitor.Core.Abstractions.GpuVendorSensorsResult)"/>
/// can be unit-tested without the driver.
/// </summary>
internal interface INvApiSession
{
    /// <summary>Calls NvAPI_Initialize. <see cref="NvApi.InitializeFailure.None"/> means one reference
    /// is now owned by the caller; anything else means none was taken.</summary>
    NvApi.InitializeFailure Initialize(out NvApi.NvStatus status);

    /// <summary>Resolves the remaining entry points. False if EnumPhysicalGPUs is missing. May throw.</summary>
    bool ResolveEntryPoints();

    /// <summary>Calls NvAPI_EnumPhysicalGPUs. May throw.</summary>
    NvApi.NvStatus EnumPhysicalGpus(NvApi.NvPhysicalGpuHandle[] handles, out int count);

    /// <summary>Releases one reference (NvAPI_Unload).</summary>
    void Unload();
}

/// <summary>The real driver-backed session.</summary>
internal sealed class NativeNvApiSession : INvApiSession
{
    public static NativeNvApiSession Instance { get; } = new();

    private NativeNvApiSession()
    {
    }

    public NvApi.InitializeFailure Initialize(out NvApi.NvStatus status) => NvApi.InitializeReference(out status);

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

    public void Unload() => NvApi.UnloadReference();
}
