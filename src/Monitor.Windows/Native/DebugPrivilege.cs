using System.Runtime.InteropServices;

namespace Monitor.Windows.Native;

/// <summary>
/// 昇格して動いているときに <c>SeDebugPrivilege</c> を有効にする（B-07）。<c>Process.GetProcesses()</c> を使っていた
/// 変更前は、.NET の <c>ProcessManager</c> が初回の利用で暗黙にこれを行っていた。トークンに特権がある（昇格した管理者の）
/// ときだけ有効になり、DACL が厳しいサービスなどのプロセスにも <c>OpenProcess</c> が通る。非昇格では何もしない。
/// プロセス全体に効く設定で、解除はしない（変更前と同じ）。
/// </summary>
internal static partial class DebugPrivilege
{
    private const uint TokenAdjustPrivileges = 0x0020;
    private const uint TokenQuery = 0x0008;
    private const uint SePrivilegeEnabled = 0x00000002;
    private const int ErrorNotAllAssigned = 1300;

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public uint PrivilegeCount;
        public Luid Luid;
        public uint Attributes;
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [LibraryImport("advapi32.dll", EntryPoint = "LookupPrivilegeValueW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LookupPrivilegeValue(string? systemName, string name, out Luid luid);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AdjustTokenPrivileges(
        nint tokenHandle, [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges, ref TokenPrivileges newState, uint bufferLength, nint previousState, nint returnLength);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    /// <summary>このプロセスが昇格している（管理者として実行されている）か。例外は投げない。</summary>
    public static bool IsProcessElevated()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(identity)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>プロセスのトークンで <c>SeDebugPrivilege</c> を有効にする。有効になったら <c>true</c>。
    /// トークンに特権がないとき（非昇格）や失敗したときは <c>false</c>。例外は投げない。</summary>
    public static bool TryEnable()
    {
        nint token = 0;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out token))
            {
                return false;
            }

            if (!LookupPrivilegeValue(null, "SeDebugPrivilege", out Luid luid))
            {
                return false;
            }

            var state = new TokenPrivileges { PrivilegeCount = 1, Luid = luid, Attributes = SePrivilegeEnabled };
            if (!AdjustTokenPrivileges(token, false, ref state, 0, 0, 0))
            {
                return false;
            }

            // 特権がトークンに無いと、呼び出しは成功を返すが ERROR_NOT_ALL_ASSIGNED が残る。
            return Marshal.GetLastWin32Error() != ErrorNotAllAssigned;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (token != 0)
            {
                CloseHandle(token);
            }
        }
    }
}
