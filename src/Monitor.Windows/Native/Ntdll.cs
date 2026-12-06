using System.Runtime.InteropServices;

namespace Monitor.Windows.Native;

/// <summary>ntdll.dll の undocumented だが広く使われる NtQuerySystemInformation。
/// SystemPagefileInformation(18) と SystemProcessInformation(5) に使用する。</summary>
internal static partial class Ntdll
{
    [LibraryImport("ntdll.dll")]
    public static partial int NtQuerySystemInformation(int systemInformationClass, IntPtr systemInformation, int systemInformationLength, out int returnLength);
}
