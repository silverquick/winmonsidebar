using System.Runtime.InteropServices.ComTypes;
using System.Runtime.InteropServices;

namespace Monitor.Windows.Providers;

// ---- P/Invoke 宣言 ----------------------------------------------------------------------
// このプロバイダ専用のネイティブ宣言。既存の Native フォルダ (Kernel32.cs / Psapi.cs) は別担当と
// 競合する制約のため触らず、ここに閉じ込める。

[StructLayout(LayoutKind.Sequential)]
internal struct PERFORMANCE_INFORMATION
{
    public uint cb;
    public nuint CommitTotal;
    public nuint CommitLimit;
    public nuint CommitPeak;
    public nuint PhysicalTotal;
    public nuint PhysicalAvailable;
    public nuint SystemCache;
    public nuint KernelTotal;
    public nuint KernelPaged;
    public nuint KernelNonpaged;
    public nuint PageSize;
    public uint HandleCount;
    public uint ProcessCount;
    public uint ThreadCount;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal struct WIN32_FIND_DATA
{
    public uint dwFileAttributes;
    public FILETIME ftCreationTime;
    public FILETIME ftLastAccessTime;
    public FILETIME ftLastWriteTime;
    public uint nFileSizeHigh;
    public uint nFileSizeLow;
    public uint dwReserved0;
    public uint dwReserved1;

    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = MaxPath)]
    public string cFileName;

    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = AlternateNameChars)]
    public string cAlternateFileName;

    /// <summary>MAX_PATH。</summary>
    private const int MaxPath = 260;

    /// <summary>8.3 形式の短い名前（"12345678.123" + NUL）の文字数。</summary>
    private const int AlternateNameChars = 14;
}

/// <summary>この Provider が必要とする追加の kernel32/psapi 宣言。GetPerformanceInfo と
/// GetPhysicallyInstalledSystemMemory は LibraryImport (blittable のみ)、FindFirstFileW は
/// WIN32_FIND_DATA が固定長文字列マーシャリングを要求するため DllImport を使う
/// (プロジェクトの「マーシャリング制約に合わない箇所だけ DllImport」規則に従う)。</summary>
internal static partial class Kernel32Ext
{
    public static readonly IntPtr InvalidHandleValue = new(-1);

    [LibraryImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetPerformanceInfo(out PERFORMANCE_INFORMATION pPerformanceInformation, uint cb);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetPhysicallyInstalledSystemMemory(out ulong totalMemoryInKilobytes);

    [DllImport("kernel32.dll", EntryPoint = "FindFirstFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr FindFirstFileW(string lpFileName, out WIN32_FIND_DATA lpFindFileData);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool FindClose(IntPtr hFindFile);
}
