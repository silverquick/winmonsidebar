using System.Runtime.InteropServices;
using Monitor.Core.Models;
using Monitor.Windows.Native;

namespace Monitor.Windows.Providers;

/// <summary>MemoryProvider のページファイル一覧の取得（NtQuerySystemInformation と、失敗時の PDH + FindFirstFileW のフォールバック）。B-10 でファイルを分けた。</summary>
public sealed partial class MemoryProvider
{
    private static bool SamePageFiles(IReadOnlyList<PageFileInfo> previous, IReadOnlyList<PageFileInfo> current)
    {
        if (previous.Count != current.Count)
        {
            return false;
        }

        for (int i = 0; i < previous.Count; i++)
        {
            if (!previous[i].Equals(current[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>"Memory Compression" システムプロセスのワーキングセットを読む。メモリ圧縮が無効な
    /// 環境（プロセスが存在しない）では 0 を返す。<c>Process.GetProcessesByName</c> は呼び出しのたびに
    /// プロセスとスレッドのマネージドオブジェクトを作るので、全プロセスの一覧を使い回しのネイティブの
    /// バッファに読んで探す（B-07）。</summary>
    private ulong ReadCompressedBytes()
    {
        SystemProcessTable table = _processTable;
        if (!table.Refresh())
        {
            return 0;
        }

        for (int offset = table.First; offset >= 0; offset = table.Next(offset))
        {
            if (table.ShortName(offset).Equals(MemoryCompressionProcessName, StringComparison.OrdinalIgnoreCase))
            {
                return table.WorkingSetBytes(offset);
            }
        }

        return 0;
    }

    private IReadOnlyList<PageFileInfo> ReadPageFiles(ulong pageSize)
    {
        try
        {
            IReadOnlyList<PageFileInfo> native = ReadPageFilesNativeForTest is { } read
                ? read(pageSize) : ReadPageFilesNative(pageSize);
            if (native.Count > 0)
            {
                return native;
            }
        }
        catch
        {
            // フォールバックへ。
        }

        try
        {
            return ReadPageFilesFallback();
        }
        catch
        {
            return Array.Empty<PageFileInfo>();
        }
    }

    /// <summary>NtQuerySystemInformation の情報クラス SystemPagefileInformation。</summary>
    private const int SystemPagefileInformation = 18;

    /// <summary>STATUS_INFO_LENGTH_MISMATCH。バッファを広げて再試行する。</summary>
    private const uint StatusInfoLengthMismatch = 0xC0000004;

    /// <summary>ページファイル一覧を読むバッファの初期サイズと、広げて再試行する最大回数。</summary>
    private const int PagefileInitialBufferBytes = 4096;
    private const int PagefileQueryMaxAttempts = 6;

    /// <summary>GetPerformanceInfo が失敗したときに使うページサイズ（x64 Windows は 4 KB）。</summary>
    private const ulong DefaultPageSizeBytes = 4096UL;

    // SYSTEM_PAGEFILE_INFORMATION (x64) の各フィールドの先頭からのオフセット（バイト）。
    private const int PagefileOffsetTotalSize = 4;
    private const int PagefileOffsetTotalInUse = 8;
    private const int PagefileOffsetPeakUsage = 12;
    private const int PagefileOffsetNameLength = 16;   // UNICODE_STRING.Length (u16)
    private const int PagefileOffsetNameBuffer = 24;   // UNICODE_STRING.Buffer (パディング後)

    /// <summary>NtQuerySystemInformation(SystemPagefileInformation) で連結リストを読む。2パス呼び出し
    /// (STATUS_INFO_LENGTH_MISMATCH でバッファを広げる)。失敗したら空リストを返す（呼び出し側が
    /// フォールバックする）。</summary>
    private static IReadOnlyList<PageFileInfo> ReadPageFilesNative(ulong pageSize)
    {
        int bufferSize = PagefileInitialBufferBytes;

        for (int attempt = 0; attempt < PagefileQueryMaxAttempts; attempt++)
        {
            IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
            try
            {
                int status = Ntdll.NtQuerySystemInformation(SystemPagefileInformation, buffer, bufferSize, out int returnLength);
                uint unsignedStatus = unchecked((uint)status);

                if (unsignedStatus == StatusInfoLengthMismatch)
                {
                    bufferSize = returnLength > bufferSize ? returnLength : bufferSize * 2;
                    continue;
                }

                if (status != 0)
                {
                    return Array.Empty<PageFileInfo>();
                }

                return ParsePagefileBuffer(buffer, pageSize);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        return Array.Empty<PageFileInfo>();
    }

    private static IReadOnlyList<PageFileInfo> ParsePagefileBuffer(IntPtr buffer, ulong pageSize)
    {
        var results = new List<PageFileInfo>();
        int offset = 0;

        // SYSTEM_PAGEFILE_INFORMATION (x64): +0 NextEntryOffset, +4 TotalSize, +8 TotalInUse,
        // +12 PeakUsage, +16 UNICODE_STRING PageFileName (Length:u16 @16, [pad], Buffer:IntPtr @24).
        while (true)
        {
            uint nextEntryOffset = (uint)Marshal.ReadInt32(buffer, offset);
            uint totalPages = (uint)Marshal.ReadInt32(buffer, offset + PagefileOffsetTotalSize);
            uint inUsePages = (uint)Marshal.ReadInt32(buffer, offset + PagefileOffsetTotalInUse);
            uint peakPages = (uint)Marshal.ReadInt32(buffer, offset + PagefileOffsetPeakUsage);
            short nameLengthBytes = Marshal.ReadInt16(buffer, offset + PagefileOffsetNameLength);
            IntPtr namePtr = Marshal.ReadIntPtr(buffer, offset + PagefileOffsetNameBuffer);

            string rawName = nameLengthBytes > 0 && namePtr != IntPtr.Zero
                ? Marshal.PtrToStringUni(namePtr, nameLengthBytes / 2) ?? string.Empty
                : string.Empty;
            string path = NormalizeNativePath(rawName);

            if (!string.IsNullOrEmpty(path))
            {
                ulong totalBytes = totalPages * pageSize;
                ulong usedBytes = inUsePages * pageSize;
                ulong peakBytes = peakPages * pageSize;
                double usagePercent = totalBytes > 0 ? Percent.Max * usedBytes / totalBytes : 0.0;

                results.Add(new PageFileInfo
                {
                    Path = path,
                    TotalBytes = totalBytes,
                    UsedBytes = usedBytes,
                    PeakBytes = peakBytes,
                    UsagePercent = Percent.Clamp(usagePercent),
                });
            }

            if (nextEntryOffset == 0)
            {
                break;
            }

            offset += (int)nextEntryOffset;
        }

        return results;
    }

    private static string NormalizeNativePath(string raw)
    {
        const string nativePrefix = @"\??\";
        return raw.StartsWith(nativePrefix, StringComparison.Ordinal) ? raw[nativePrefix.Length..] : raw;
    }

    /// <summary>NtQuerySystemInformation が使えない場合のフォールバック。使用率は PDH
    /// \Paging File(*)\% Usage (+ Peak) から、サイズは FindFirstFileW のディレクトリ列挙から得る
    /// (pagefile.sys は開けないが列挙ならサイズが読める)。</summary>
    private IReadOnlyList<PageFileInfo> ReadPageFilesFallback()
    {
        if (_lastCollectionFailed || _pagingFileUsageMultiCounter is null)
        {
            return Array.Empty<PageFileInfo>();
        }

        IReadOnlyList<PdhCounterItem> usageItems = _pagingFileUsageMultiCounter.GetValues();
        if (usageItems.Count == 0)
        {
            return Array.Empty<PageFileInfo>();
        }

        var peakLookup = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (_pagingFileUsagePeakMultiCounter is not null)
        {
            foreach (PdhCounterItem item in _pagingFileUsagePeakMultiCounter.GetValues())
            {
                peakLookup[item.InstanceName] = item.Value;
            }
        }

        var results = new List<PageFileInfo>();

        foreach (PdhCounterItem item in usageItems)
        {
            if (string.Equals(item.InstanceName, "_Total", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string path = NormalizeInstancePath(item.InstanceName);
            ulong totalBytes = TryGetFileSize(path);
            double usagePercent = Percent.Clamp(item.Value);
            double peakPercent = Percent.Clamp(peakLookup.GetValueOrDefault(item.InstanceName, usagePercent));

            ulong usedBytes = totalBytes > 0 ? (ulong)(totalBytes * (usagePercent / Percent.Max)) : 0;
            ulong peakBytes = totalBytes > 0 ? (ulong)(totalBytes * (peakPercent / Percent.Max)) : 0;

            results.Add(new PageFileInfo
            {
                Path = path,
                TotalBytes = totalBytes,
                UsedBytes = usedBytes,
                PeakBytes = peakBytes,
                UsagePercent = usagePercent,
            });
        }

        return results;
    }

    /// <summary>PDH のインスタンス名 (例 "c:\pagefile.sys") をドライブ文字大文字の表示用パスに直す。</summary>
    private static string NormalizeInstancePath(string instanceName)
    {
        if (instanceName.Length >= 2 && instanceName[1] == ':')
        {
            return char.ToUpperInvariant(instanceName[0]) + instanceName[1..];
        }

        return instanceName;
    }

    private static ulong TryGetFileSize(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return 0;
        }

        try
        {
            IntPtr handle = Kernel32Ext.FindFirstFileW(path, out WIN32_FIND_DATA data);
            if (handle == Kernel32Ext.InvalidHandleValue)
            {
                return 0;
            }

            try
            {
                return ((ulong)data.nFileSizeHigh << 32) | data.nFileSizeLow;
            }
            finally
            {
                Kernel32Ext.FindClose(handle);
            }
        }
        catch
        {
            return 0;
        }
    }
}
