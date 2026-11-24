using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using WinRT;
using Windows.Foundation.Metadata;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace WindowCapture;

[ComImport]
[System.Runtime.InteropServices.Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IGraphicsCaptureItemInterop
{
    [PreserveSig]
    int CreateForWindow(
        IntPtr appWindow,
        [In] ref Guid riid,
        out IntPtr result);

    [PreserveSig]
    int CreateForMonitor(
        IntPtr monitor,
        [In] ref Guid riid,
        out IntPtr result);
}

[ComImport]
[System.Runtime.InteropServices.Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDirect3DDxgiInterfaceAccess
{
    IntPtr GetInterface([In] ref Guid riid);
}

[StructLayout(LayoutKind.Sequential)]
public struct D3D11_TEXTURE2D_DESC
{
    public uint Width;
    public uint Height;
    public uint MipLevels;
    public uint ArraySize;
    public int Format;
    public uint SampleDescCount;
    public uint SampleDescQuality;
    public int Usage;
    public uint BindFlags;
    public uint CPUAccessFlags;
    public uint MiscFlags;
}

[StructLayout(LayoutKind.Sequential)]
public struct D3D11_MAPPED_SUBRESOURCE
{
    public IntPtr pData;
    public uint RowPitch;
    public uint DepthPitch;
}

[StructLayout(LayoutKind.Sequential)]
public struct RECT
{
    public int Left;
    public int Top;
    public int Right;
    public int Bottom;
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
public struct MONITORINFOEX
{
    public int cbSize;
    public RECT rcMonitor;
    public RECT rcWork;
    public int dwFlags;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
    public string szDevice;
}

internal class Program
{
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SetProcessDpiAwarenessContext(IntPtr dpiFlag);

    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr OpenWindowStation(string lpszWinSta, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SetProcessWindowStation(IntPtr hWinSta);

    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr OpenDesktop(string lpszDesktop, uint dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SetThreadDesktop(IntPtr hDesktop);

    [DllImport("user32.dll")]
    static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("dwmapi.dll")]
    static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("user32.dll")]
    static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    [DllImport("d3d11.dll", PreserveSig = false)]
    static extern void D3D11CreateDevice(
        IntPtr pAdapter,
        int driverType,
        IntPtr software,
        uint flags,
        [In] int[]? pFeatureLevels,
        uint featureLevels,
        uint sdkVersion,
        out IntPtr ppDevice,
        out int pFeatureLevel,
        out IntPtr ppImmediateContext);

    [DllImport("d3d11.dll", PreserveSig = false)]
    static extern void CreateDirect3D11DeviceFromDXGIDevice(
        IntPtr dxgiDevice,
        out IntPtr graphicsDevice);

    const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    const uint MONITOR_DEFAULTTONEAREST = 2;
    const int D3D_DRIVER_TYPE_HARDWARE = 1;
    const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    const uint D3D11_SDK_VERSION = 7;

    static Guid IID_IGraphicsCaptureItem = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    static Guid IID_ID3D11Texture2D = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    static unsafe void GetDesc(IntPtr pTexture, out D3D11_TEXTURE2D_DESC desc)
    {
        void** vtable = *(void***)pTexture;
        delegate* unmanaged[Stdcall]<IntPtr, out D3D11_TEXTURE2D_DESC, void> func =
            (delegate* unmanaged[Stdcall]<IntPtr, out D3D11_TEXTURE2D_DESC, void>)vtable[10];
        func(pTexture, out desc);
    }

    static unsafe int CreateTexture2D(IntPtr pDevice, in D3D11_TEXTURE2D_DESC desc, out IntPtr pTexture)
    {
        void** vtable = *(void***)pDevice;
        delegate* unmanaged[Stdcall]<IntPtr, in D3D11_TEXTURE2D_DESC, IntPtr, out IntPtr, int> func =
            (delegate* unmanaged[Stdcall]<IntPtr, in D3D11_TEXTURE2D_DESC, IntPtr, out IntPtr, int>)vtable[5];
        return func(pDevice, in desc, IntPtr.Zero, out pTexture);
    }

    static unsafe void CopyResource(IntPtr pContext, IntPtr pDst, IntPtr pSrc)
    {
        void** vtable = *(void***)pContext;
        delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void> func =
            (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>)vtable[47];
        func(pContext, pDst, pSrc);
    }

    static unsafe int Map(IntPtr pContext, IntPtr pResource, uint subresource, int mapType, uint mapFlags, out D3D11_MAPPED_SUBRESOURCE mapped)
    {
        void** vtable = *(void***)pContext;
        delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int, uint, out D3D11_MAPPED_SUBRESOURCE, int> func =
            (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int, uint, out D3D11_MAPPED_SUBRESOURCE, int>)vtable[14];
        return func(pContext, pResource, subresource, mapType, mapFlags, out mapped);
    }

    static unsafe void Unmap(IntPtr pContext, IntPtr pResource, uint subresource)
    {
        void** vtable = *(void***)pContext;
        delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void> func =
            (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)vtable[15];
        func(pContext, pResource, subresource);
    }

    static void EnsureInteractiveDesktop()
    {
        try
        {
            IntPtr hWinSta0 = OpenWindowStation("WinSta0", false, 0x10000000);
            if (hWinSta0 != IntPtr.Zero)
            {
                SetProcessWindowStation(hWinSta0);
            }

            IntPtr hDefaultDesk = OpenDesktop("default", 0, false, 0x10000000);
            if (hDefaultDesk != IntPtr.Zero)
            {
                SetThreadDesktop(hDefaultDesk);
            }
        }
        catch
        {
            // Ignore desktop switch failures if already on interactive desktop
        }
    }

    static async Task<int> Main(string[] args)
    {
        // Set Per-Monitor V2 DPI awareness
        SetProcessDpiAwarenessContext((IntPtr)(-4));

        string processName = "Monitor.App";
        IntPtr explicitHwnd = IntPtr.Zero;
        string? outPath = null;
        (int x, int y, int w, int h)? subCrop = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg.Equals("--process", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                processName = args[++i];
            }
            else if (arg.StartsWith("--process=", StringComparison.OrdinalIgnoreCase))
            {
                processName = arg["--process=".Length..];
            }
            else if (arg.Equals("--hwnd", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                string val = args[++i];
                if (!TryParseHwnd(val, out explicitHwnd))
                {
                    Console.Error.WriteLine($"Error: Invalid HWND format: '{val}'. Expected hex (e.g. 0x1234 or 1234).");
                    return 1;
                }
            }
            else if (arg.StartsWith("--hwnd=", StringComparison.OrdinalIgnoreCase))
            {
                string val = arg["--hwnd=".Length..];
                if (!TryParseHwnd(val, out explicitHwnd))
                {
                    Console.Error.WriteLine($"Error: Invalid HWND format: '{val}'. Expected hex (e.g. 0x1234 or 1234).");
                    return 1;
                }
            }
            else if (arg.Equals("--out", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                outPath = args[++i];
            }
            else if (arg.StartsWith("--out=", StringComparison.OrdinalIgnoreCase))
            {
                outPath = arg["--out=".Length..];
            }
            else if (arg.Equals("--crop", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                string val = args[++i];
                if (!TryParseCrop(val, out var crop))
                {
                    Console.Error.WriteLine($"Error: Invalid crop format: '{val}'. Expected 'x,y,w,h'.");
                    return 1;
                }
                subCrop = crop;
            }
            else if (arg.StartsWith("--crop=", StringComparison.OrdinalIgnoreCase))
            {
                string val = arg["--crop=".Length..];
                if (!TryParseCrop(val, out var crop))
                {
                    Console.Error.WriteLine($"Error: Invalid crop format: '{val}'. Expected 'x,y,w,h'.");
                    return 1;
                }
                subCrop = crop;
            }
            else if (arg.Equals("--nologo", StringComparison.OrdinalIgnoreCase))
            {
                // Ignore dotnet --nologo if forwarded
            }
            else if (arg.Equals("-h", StringComparison.OrdinalIgnoreCase) || arg.Equals("--help", StringComparison.OrdinalIgnoreCase))
            {
                PrintHelp();
                return 0;
            }
            else
            {
                Console.Error.WriteLine($"Error: Unknown argument '{arg}'.");
                PrintHelp();
                return 1;
            }
        }

        if (string.IsNullOrWhiteSpace(outPath))
        {
            string timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            outPath = Path.Combine("obj", "shots", $"sidebar-{timestamp}.png");
        }

        EnsureInteractiveDesktop();

        IntPtr targetHwnd = explicitHwnd;
        RECT windowRect = default;

        if (targetHwnd != IntPtr.Zero)
        {
            if (!IsWindow(targetHwnd))
            {
                Console.Error.WriteLine($"Error: HWND 0x{targetHwnd.ToInt64():X} is not a valid window.");
                return 1;
            }

            if (!IsWindowVisible(targetHwnd))
            {
                Console.Error.WriteLine($"Error: Window 0x{targetHwnd.ToInt64():X} is not visible.");
                return 1;
            }

            if (IsIconic(targetHwnd))
            {
                Console.Error.WriteLine($"Error: Window 0x{targetHwnd.ToInt64():X} is minimized.");
                return 1;
            }

            int hr = DwmGetWindowAttribute(targetHwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out windowRect, Marshal.SizeOf<RECT>());
            if (hr != 0 || windowRect.Width <= 0 || windowRect.Height <= 0)
            {
                GetWindowRect(targetHwnd, out windowRect);
            }
        }
        else
        {
            if (processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                processName = Path.GetFileNameWithoutExtension(processName);
            }

            var processes = Process.GetProcessesByName(processName);
            if (processes.Length == 0)
            {
                Console.Error.WriteLine($"Error: No running process named '{processName}' found.");
                return 1;
            }

            var pids = new HashSet<uint>(processes.Select(p => (uint)p.Id));
            long maxArea = -1;

            EnumWindows((hwnd, lParam) =>
            {
                GetWindowThreadProcessId(hwnd, out uint pid);
                if (!pids.Contains(pid)) return true;

                if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;

                int hr = DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT rect, Marshal.SizeOf<RECT>());
                if (hr != 0 || rect.Width <= 0 || rect.Height <= 0)
                {
                    GetWindowRect(hwnd, out rect);
                }

                long area = (long)rect.Width * rect.Height;
                if (area > maxArea)
                {
                    maxArea = area;
                    targetHwnd = hwnd;
                    windowRect = rect;
                }
                return true;
            }, IntPtr.Zero);

            if (targetHwnd == IntPtr.Zero || windowRect.Width <= 0 || windowRect.Height <= 0)
            {
                Console.Error.WriteLine($"Error: No visible top-level window found for process '{processName}'.");
                return 1;
            }
        }

        IntPtr hMonitor = MonitorFromWindow(targetHwnd, MONITOR_DEFAULTTONEAREST);
        if (hMonitor == IntPtr.Zero)
        {
            Console.Error.WriteLine("Error: Could not determine monitor for target window.");
            return 1;
        }

        var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
        if (!GetMonitorInfo(hMonitor, ref mi))
        {
            Console.Error.WriteLine("Error: GetMonitorInfo failed.");
            return 1;
        }

        int cropX = windowRect.Left - mi.rcMonitor.Left;
        int cropY = windowRect.Top - mi.rcMonitor.Top;
        int cropW = windowRect.Width;
        int cropH = windowRect.Height;

        if (subCrop.HasValue)
        {
            var (sx, sy, sw, sh) = subCrop.Value;
            cropX += sx;
            cropY += sy;
            cropW = sw;
            cropH = sh;
        }

        int monW = mi.rcMonitor.Width;
        int monH = mi.rcMonitor.Height;

        if (cropX < 0) { cropW += cropX; cropX = 0; }
        if (cropY < 0) { cropH += cropY; cropY = 0; }
        if (cropX + cropW > monW) cropW = monW - cropX;
        if (cropY + cropH > monH) cropH = monH - cropY;

        if (cropW <= 0 || cropH <= 0)
        {
            Console.Error.WriteLine($"Error: Calculated crop rectangle is empty: ({cropX},{cropY},{cropW}x{cropH}).");
            return 1;
        }

        IntPtr pDevice = IntPtr.Zero;
        IntPtr pContext = IntPtr.Zero;
        IntPtr pDirect3DDevice = IntPtr.Zero;
        IntPtr itemPtr = IntPtr.Zero;
        IntPtr pTexture = IntPtr.Zero;
        IntPtr pStagingTexture = IntPtr.Zero;

        try
        {
            D3D11CreateDevice(
                IntPtr.Zero,
                D3D_DRIVER_TYPE_HARDWARE,
                IntPtr.Zero,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                null,
                0,
                D3D11_SDK_VERSION,
                out pDevice,
                out _,
                out pContext);

            CreateDirect3D11DeviceFromDXGIDevice(pDevice, out pDirect3DDevice);
            IDirect3DDevice d3dDevice = WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(pDirect3DDevice);

            var interop = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
            Guid iidItem = IID_IGraphicsCaptureItem;
            int hrItem = interop.CreateForMonitor(hMonitor, ref iidItem, out itemPtr);
            if (hrItem != 0 || itemPtr == IntPtr.Zero)
            {
                Console.Error.WriteLine($"Error: CreateForMonitor failed with hr=0x{hrItem:X8}.");
                return 1;
            }

            var item = GraphicsCaptureItem.FromAbi(itemPtr);

            using var framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                d3dDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                1,
                item.Size);

            using var session = framePool.CreateCaptureSession(item);

            if (ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsBorderRequired"))
            {
                session.IsBorderRequired = false;
            }
            if (ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsCursorCaptureEnabled"))
            {
                session.IsCursorCaptureEnabled = false;
            }

            var tcs = new TaskCompletionSource<Direct3D11CaptureFrame>();
            framePool.FrameArrived += (s, e) =>
            {
                var frame = s.TryGetNextFrame();
                if (frame != null)
                {
                    tcs.TrySetResult(frame);
                }
            };

            session.StartCapture();

            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(5000));
            if (completedTask != tcs.Task)
            {
                Console.Error.WriteLine("Error: Timeout waiting for capture frame (~5 s).");
                return 1;
            }

            using var capturedFrame = await tcs.Task;
            var access = capturedFrame.Surface.As<IDirect3DDxgiInterfaceAccess>();
            Guid iidTex = IID_ID3D11Texture2D;
            pTexture = access.GetInterface(ref iidTex);
            if (pTexture == IntPtr.Zero)
            {
                Console.Error.WriteLine("Error: Failed to obtain ID3D11Texture2D from captured surface.");
                return 1;
            }

            GetDesc(pTexture, out var desc);

            var stagingDesc = desc;
            stagingDesc.Usage = 3; // D3D11_USAGE_STAGING
            stagingDesc.CPUAccessFlags = 0x20000; // D3D11_CPU_ACCESS_READ
            stagingDesc.BindFlags = 0;
            stagingDesc.MiscFlags = 0;
            stagingDesc.MipLevels = 1;
            stagingDesc.ArraySize = 1;

            int hrStaging = CreateTexture2D(pDevice, in stagingDesc, out pStagingTexture);
            if (hrStaging != 0 || pStagingTexture == IntPtr.Zero)
            {
                Console.Error.WriteLine($"Error: Failed to create staging texture: hr=0x{hrStaging:X8}.");
                return 1;
            }

            byte[] croppedBytes = new byte[cropW * cropH * 4];
            unsafe
            {
                CopyResource(pContext, pStagingTexture, pTexture);

                int hrMap = Map(pContext, pStagingTexture, 0, 1 /* D3D11_MAP_READ */, 0, out var mapped);
                if (hrMap != 0 || mapped.pData == IntPtr.Zero)
                {
                    Console.Error.WriteLine($"Error: Failed to map staging texture: hr=0x{hrMap:X8}.");
                    return 1;
                }

                try
                {
                    byte* src = (byte*)mapped.pData;
                    fixed (byte* dst = croppedBytes)
                    {
                        for (int y = 0; y < cropH; y++)
                        {
                            byte* srcRow = src + (cropY + y) * mapped.RowPitch + (cropX * 4);
                            byte* dstRow = dst + y * cropW * 4;
                            System.Buffer.MemoryCopy(srcRow, dstRow, cropW * 4, cropW * 4);
                        }
                    }
                }
                finally
                {
                    Unmap(pContext, pStagingTexture, 0);
                }
            }

            string? dir = Path.GetDirectoryName(outPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using (var memStream = new InMemoryRandomAccessStream())
            {
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, memStream);
                encoder.SetPixelData(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied,
                    (uint)cropW,
                    (uint)cropH,
                    96, 96,
                    croppedBytes);
                await encoder.FlushAsync();

                using var fileStream = File.Create(outPath);
                memStream.Seek(0);
                using var netStream = memStream.AsStreamForRead();
                await netStream.CopyToAsync(fileStream);
            }

            string fullPath = Path.GetFullPath(outPath);
            Console.WriteLine($"Saved capture to: {fullPath} ({cropW}x{cropH})");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: Capture failed: {ex.Message}");
            return 1;
        }
        finally
        {
            if (pStagingTexture != IntPtr.Zero) Marshal.Release(pStagingTexture);
            if (pTexture != IntPtr.Zero) Marshal.Release(pTexture);
            if (itemPtr != IntPtr.Zero) Marshal.Release(itemPtr);
            if (pDirect3DDevice != IntPtr.Zero) Marshal.Release(pDirect3DDevice);
            if (pContext != IntPtr.Zero) Marshal.Release(pContext);
            if (pDevice != IntPtr.Zero) Marshal.Release(pDevice);
        }
    }

    static bool TryParseHwnd(string input, out IntPtr hwnd)
    {
        hwnd = IntPtr.Zero;
        if (string.IsNullOrWhiteSpace(input)) return false;

        string s = input.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            s = s[2..];
        }

        if (long.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long val))
        {
            hwnd = new IntPtr(val);
            return true;
        }

        if (long.TryParse(input, NumberStyles.Integer, CultureInfo.InvariantCulture, out long decVal))
        {
            hwnd = new IntPtr(decVal);
            return true;
        }

        return false;
    }

    static bool TryParseCrop(string input, out (int x, int y, int w, int h) crop)
    {
        crop = default;
        if (string.IsNullOrWhiteSpace(input)) return false;

        string[] parts = input.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 4) return false;

        if (int.TryParse(parts[0], out int x) &&
            int.TryParse(parts[1], out int y) &&
            int.TryParse(parts[2], out int w) &&
            int.TryParse(parts[3], out int h) &&
            w > 0 && h > 0)
        {
            crop = (x, y, w, h);
            return true;
        }

        return false;
    }

    static void PrintHelp()
    {
        Console.WriteLine("WindowCapture - Captures a window/monitor using Windows.Graphics.Capture and Direct3D11.");
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  WindowCapture [options]");
        Console.WriteLine();
        Console.WriteLine("Options:");
        Console.WriteLine("  --process <name>     Target process name (default: Monitor.App). Picks largest visible window.");
        Console.WriteLine("  --hwnd <hex>         Target window handle in hex (e.g. 0x1A2B or 1A2B). Bypasses process lookup.");
        Console.WriteLine("  --out <path>         Output PNG file path (default: obj/shots/sidebar-<yyyyMMdd-HHmmss>.png).");
        Console.WriteLine("  --crop <x,y,w,h>     Sub-rectangle relative to window to capture.");
        Console.WriteLine("  -h, --help           Show this help message.");
    }
}
