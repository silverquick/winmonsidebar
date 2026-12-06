using System.Runtime.InteropServices;

namespace Monitor.Vendors.Nvidia.Native;

/// <summary>
/// P/Invoke layer over nvml.dll (NVIDIA Management Library).
///
/// Unlike nvapi64.dll (<see cref="NvApi"/>), NVML exports its entry points directly by name -
/// this is the same public, documented, stable ABI that nvidia-smi.exe itself is built on, so no
/// QueryInterface-style resolution is needed. The NVIDIA driver installs nvml.dll into
/// %SystemRoot%\System32 (confirmed present there on this project's reference machine alongside
/// nvapi64.dll), so a plain DllImport-style name lookup resolves it via the normal Windows DLL
/// search order without any explicit path.
///
/// This project uses NVML for exactly one purpose NVAPI cannot honestly provide: absolute GPU
/// power draw / power limit in watts (see remarks on <see cref="NvApi.NvPowerTopologyEntry"/> for
/// why NVAPI's power topology call is unusable for this). <see cref="NvmlDeviceGetPowerUsage"/> and
/// <see cref="NvmlDeviceGetPowerManagementLimit"/> are documented NVML calls returning milliwatts
/// directly - the exact quantities nvidia-smi's <c>power.draw</c> / <c>power.limit</c> report.
/// </summary>
internal static partial class Nvml
{
    private const string Dll = "nvml.dll";

    /// <summary>nvml.h の nvmlReturn_t のうち、初期化結果の分類に使うものだけを名前付きにする。</summary>
    public enum NvmlReturn : int
    {
        Success = 0,
        Uninitialized = 1,
        NotSupported = 3,
        DriverNotLoaded = 9,
        LibraryNotFound = 12,
        FunctionNotFound = 13,
    }

    [LibraryImport(Dll, EntryPoint = "nvmlInit_v2")]
    public static partial NvmlReturn NvmlInit();

    [LibraryImport(Dll, EntryPoint = "nvmlShutdown")]
    public static partial NvmlReturn NvmlShutdown();

    [LibraryImport(Dll, EntryPoint = "nvmlDeviceGetCount_v2")]
    public static partial NvmlReturn NvmlDeviceGetCount(out uint deviceCount);

    [LibraryImport(Dll, EntryPoint = "nvmlDeviceGetHandleByIndex_v2")]
    public static partial NvmlReturn NvmlDeviceGetHandleByIndex(uint index, out nint device);

    /// <summary>nvml.h の nvmlPciInfo_t（nvmlDeviceGetPciInfo_v3 の構造体）。PCI の識別に使うのは Bus だけだが、
    /// 書き込まれる領域の大きさを合わせるため全体を定義する。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct NvmlPciInfo
    {
        public fixed byte BusIdLegacy[16];
        public uint Domain;
        public uint Bus;
        public uint Device;
        public uint PciDeviceId;
        public uint PciSubSystemId;
        public fixed byte BusId[32];
    }

    [LibraryImport(Dll, EntryPoint = "nvmlDeviceGetPciInfo_v3")]
    public static partial NvmlReturn NvmlDeviceGetPciInfo(nint device, out NvmlPciInfo pci);

    [LibraryImport(Dll, EntryPoint = "nvmlDeviceGetPowerUsage")]
    public static partial NvmlReturn NvmlDeviceGetPowerUsage(nint device, out uint milliwatts);

    [LibraryImport(Dll, EntryPoint = "nvmlDeviceGetPowerManagementLimit")]
    public static partial NvmlReturn NvmlDeviceGetPowerManagementLimit(nint device, out uint milliwatts);
}

/// <summary>NVML 呼び出しの差し替え口。<see cref="NvidiaGpuSensors"/> の初期化・再初期化・解放の対応を
/// ドライバなしでテストするために使う。</summary>
internal interface INvmlApi
{
    Nvml.NvmlReturn Init();
    Nvml.NvmlReturn Shutdown();
    Nvml.NvmlReturn GetCount(out uint count);
    Nvml.NvmlReturn GetHandleByIndex(uint index, out nint device);
    Nvml.NvmlReturn GetPowerUsage(nint device, out uint milliwatts);
    Nvml.NvmlReturn GetPowerManagementLimit(nint device, out uint milliwatts);

    /// <summary>デバイスの PCI のドメインとバス番号（B-32）。NVAPI のバス番号との照合に使う。
    /// 既定は未対応（識別子なし）で、そのときは従来どおりデバイス数が一致するときだけ列挙順で対応付ける。</summary>
    Nvml.NvmlReturn GetPciBus(nint device, out uint domain, out uint bus)
    {
        domain = 0;
        bus = 0;
        return Nvml.NvmlReturn.NotSupported;
    }
}

/// <summary>nvml.dll を直接呼ぶ実装。</summary>
internal sealed class NativeNvmlApi : INvmlApi
{
    public static NativeNvmlApi Instance { get; } = new();

    public Nvml.NvmlReturn Init() => Nvml.NvmlInit();
    public Nvml.NvmlReturn Shutdown() => Nvml.NvmlShutdown();
    public Nvml.NvmlReturn GetCount(out uint count) => Nvml.NvmlDeviceGetCount(out count);
    public Nvml.NvmlReturn GetHandleByIndex(uint index, out nint device) => Nvml.NvmlDeviceGetHandleByIndex(index, out device);
    public Nvml.NvmlReturn GetPowerUsage(nint device, out uint milliwatts) => Nvml.NvmlDeviceGetPowerUsage(device, out milliwatts);
    public Nvml.NvmlReturn GetPowerManagementLimit(nint device, out uint milliwatts) => Nvml.NvmlDeviceGetPowerManagementLimit(device, out milliwatts);

    public Nvml.NvmlReturn GetPciBus(nint device, out uint domain, out uint bus)
    {
        Nvml.NvmlReturn status = Nvml.NvmlDeviceGetPciInfo(device, out Nvml.NvmlPciInfo info);
        domain = info.Domain;
        bus = info.Bus;
        return status;
    }
}
