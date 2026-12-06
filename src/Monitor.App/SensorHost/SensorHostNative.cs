using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Monitor.App.SensorHost;

/// <summary>センサー ホストとの接続の照合に使う Win32 API（B-19、§4.1）。例外は投げない。</summary>
internal static partial class SensorHostNative
{
    private const uint Synchronize = 0x00100000;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    /// <summary>パイプの相手（クライアント）のプロセス ID。取れなければ 0。</summary>
    public static int GetClientProcessId(PipeStream pipe)
    {
        try
        {
            return GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid) ? (int)pid : 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>パイプの相手（サーバー）のプロセス ID。取れなければ 0。</summary>
    public static int GetServerProcessId(PipeStream pipe)
    {
        try
        {
            return GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid) ? (int)pid : 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>現在のプロセスの作成時刻（FILETIME の 100ns 単位）。取れなければ 0。</summary>
    public static ulong GetCurrentProcessStartTime()
    {
        try
        {
            return GetProcessTimes(GetCurrentProcess(), out long creation, out _, out _, out _) ? (ulong)creation : 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// <paramref name="pid"/> のプロセスを <c>SYNCHRONIZE</c> で開き、作成時刻が <paramref name="expectedStartTime"/> と一致すれば
    /// その終了を待てるハンドルを返す（PID の再利用対策）。開けない・一致しなければ null。
    /// </summary>
    public static SafeWaitHandle? OpenProcessForExitWait(int pid, ulong expectedStartTime)
    {
        try
        {
            nint handle = OpenProcess(Synchronize | ProcessQueryLimitedInformation, false, pid);
            if (handle == 0)
            {
                return null;
            }

            var safe = new SafeWaitHandle(handle, ownsHandle: true);
            if (!GetProcessTimes(handle, out long creation, out _, out _, out _) || (ulong)creation != expectedStartTime)
            {
                safe.Dispose();
                return null;
            }

            return safe;
        }
        catch
        {
            return null;
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessTimes(nint process, out long creationTime, out long exitTime, out long kernelTime, out long userTime);
}
