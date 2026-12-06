using System.Runtime.InteropServices;
using Monitor.Core.Abstractions;
using Monitor.Core.Models;
using Monitor.Windows.Native;

namespace Monitor.Windows.Providers;

/// <summary>
/// 物理メモリ・コミット量・内訳（キャッシュ/プール/圧縮メモリ等）・ページファイル・
/// 物理メモリモジュール(SPD)構成を供給する。
///
/// 物理メモリ本体は GlobalMemoryStatusEx から必ず取得する。コミット量は PDH の
/// \Memory\Committed Bytes / \Memory\Commit Limit を優先し、PDH が使えない場合は
/// MEMORYSTATUSEX のページファイル情報にフォールバックする。
/// 内訳(Cache/Pool/Standby/Modified/Free)は PDH の \Memory\* カウンターから、
/// システムキャッシュ・コミットピーク・ハンドル/プロセス/スレッド数は GetPerformanceInfo (psapi,
/// documented) から取る。Pool Paged/Nonpaged は PDH が失敗した場合 GetPerformanceInfo の
/// KernelPaged/KernelNonpaged にフォールバックする。
///
/// 圧縮メモリ("Memory Compression" プロセスのワーキングセット)とページファイル一覧
/// (NtQuerySystemInformation、失敗時は PDH \Paging File(*)\ + FindFirstFileW にフォールバック)は
/// 更新コストがあるため 2 秒に 1 回だけ再取得する。
///
/// メモリモジュール(SPD)は SMBIOS を Initialize() で 1 回だけ読み、以降はキャッシュを返す。
///
/// このプロバイダのどのメソッドも例外を外へ漏らさない。1つのセンサーが死んでも他は生き続ける。
/// </summary>
public sealed partial class MemoryProvider : IMetricProvider<MemorySnapshot>
{
    private static readonly TimeSpan SlowRefreshInterval = TimeSpan.FromSeconds(2);
    private const string MemoryCompressionProcessName = "Memory Compression";

    private PdhQuery? _pdhQuery;
    private PdhCounter? _committedBytesCounter;
    private PdhCounter? _commitLimitCounter;
    private PdhCounter? _cacheBytesCounter;
    private PdhCounter? _poolPagedCounter;
    private PdhCounter? _poolNonPagedCounter;
    private PdhCounter? _modifiedPageListCounter;
    private PdhCounter? _freeZeroPageListCounter;
    private PdhCounter? _standbyCoreCounter;
    private PdhCounter? _standbyNormalCounter;
    private PdhCounter? _standbyReserveCounter;
    private PdhCounter? _pagingFileUsagePercentTotalCounter;
    private PdhMultiCounter? _pagingFileUsageMultiCounter;
    private PdhMultiCounter? _pagingFileUsagePeakMultiCounter;

    // Initialize() 時に一度だけ読んでキャッシュする静的情報。
    private ulong _installedBytes;
    private IReadOnlyList<MemoryModuleInfo> _modules = Array.Empty<MemoryModuleInfo>();
    private int _slotsUsed;
    private int _slotsTotal;
    private int _representativeSpeedMhz;

    // 2秒に1回だけ更新する情報。
    private DateTime _lastSlowRefreshUtc = DateTime.MinValue;
    private ulong _compressedBytes;
    // 圧縮メモリを探すためのプロセス一覧。毎回作って捨てると、前回のバッファの容量を失って確保と再照会を繰り返すので、
    // プロバイダの寿命のあいだ使い回す（容量は初回の拡張のあと変わらない）。
    private readonly SystemProcessTable _processTable = new();
    private IReadOnlyList<PageFileInfo> _pageFiles = Array.Empty<PageFileInfo>();

    internal delegate bool ReadMemoryStatusFunc(ref MEMORYSTATUSEX status);
    internal ReadMemoryStatusFunc? ReadMemoryStatusForTest { get; set; }
    internal Func<(PERFORMANCE_INFORMATION Info, bool Ok, ulong PageSize)>? ReadPerformanceInfoForTest { get; set; }
    internal Func<ulong, IReadOnlyList<PageFileInfo>>? ReadPageFilesNativeForTest { get; set; }

    /// <summary>圧縮メモリの探索に使う一覧（容量と確保回数の確認用）。</summary>
    internal SystemProcessTable ProcessTableForTest => _processTable;

    private bool _lastCollectionFailed;
    private string? _nativeFailureReason;
    private bool _disposed;

    public string Name => "Memory";

    /// <summary>物理メモリ取得 API の対応状態。一時的な取得失敗では無効化しない。</summary>
    public bool IsAvailable { get; private set; }

    public bool LastSampleFailed { get; private set; }

    // MetricsHub evaluates this only when a failure streak starts.
    public string? LastFailureReason => !LastSampleFailed ? null :
        _lastCollectionFailed ? $"PdhCollectQueryData: 0x{_pdhQuery?.LastCollectionStatus ?? 0:X8}" :
        _nativeFailureReason == "GlobalMemoryStatusEx failed" ? _nativeFailureReason :
        CounterFailure(_cacheBytesCounter) ?? CounterFailure(_modifiedPageListCounter) ??
        CounterFailure(_freeZeroPageListCounter) ?? CounterFailure(_standbyCoreCounter) ??
        CounterFailure(_standbyNormalCounter) ?? CounterFailure(_standbyReserveCounter) ??
        (_nativeFailureReason == "GetPerformanceInfo failed"
            ? CounterFailure(_poolPagedCounter) ?? CounterFailure(_poolNonPagedCounter) : null) ??
        CounterFailure(_pagingFileUsagePercentTotalCounter) ?? _nativeFailureReason ?? "Memory sample failed";

    private static string? CounterFailure(PdhCounter? counter) => counter?.LastReadFailed == true
        ? $"{counter.Path}: 0x{counter.LastNativeStatus:X8}" : null;

    private bool ReadMemoryStatus(ref MEMORYSTATUSEX status) => ReadMemoryStatusForTest is { } read
        ? read(ref status) : Kernel32.GlobalMemoryStatusEx(ref status);

    public void Initialize()
    {
        try
        {
            // 初期取得の一時失敗でも Sample で再試行できるようにする。
            MEMORYSTATUSEX status = MEMORYSTATUSEX.Create();
            LastSampleFailed = !ReadMemoryStatus(ref status);
            IsAvailable = true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            IsAvailable = false;
        }
        catch
        {
            LastSampleFailed = true;
            IsAvailable = true;
        }

        // PDH によるコミット量・内訳の取得はベストエフォート。失敗してもフォールバックがあるので
        // IsAvailable には影響させない。
        try
        {
            _pdhQuery = PdhQuery.TryCreate();
            if (_pdhQuery is not null)
            {
                _committedBytesCounter = _pdhQuery.AddCounter(@"\Memory\Committed Bytes");
                _commitLimitCounter = _pdhQuery.AddCounter(@"\Memory\Commit Limit");
                _cacheBytesCounter = _pdhQuery.AddCounter(@"\Memory\Cache Bytes");
                _poolPagedCounter = _pdhQuery.AddCounter(@"\Memory\Pool Paged Bytes");
                _poolNonPagedCounter = _pdhQuery.AddCounter(@"\Memory\Pool Nonpaged Bytes");
                _modifiedPageListCounter = _pdhQuery.AddCounter(@"\Memory\Modified Page List Bytes");
                _freeZeroPageListCounter = _pdhQuery.AddCounter(@"\Memory\Free & Zero Page List Bytes");
                _standbyCoreCounter = _pdhQuery.AddCounter(@"\Memory\Standby Cache Core Bytes");
                _standbyNormalCounter = _pdhQuery.AddCounter(@"\Memory\Standby Cache Normal Priority Bytes");
                _standbyReserveCounter = _pdhQuery.AddCounter(@"\Memory\Standby Cache Reserve Bytes");
                _pagingFileUsagePercentTotalCounter = _pdhQuery.AddCounter(@"\Paging File(_Total)\% Usage");
                _pagingFileUsageMultiCounter = _pdhQuery.AddMultiCounter(@"\Paging File(*)\% Usage");
                _pagingFileUsagePeakMultiCounter = _pdhQuery.AddMultiCounter(@"\Paging File(*)\% Usage Peak");

                // レートカウンターではないが、最初の Collect をここで済ませておくことで最初の
                // Sample() から値が入っている状態にする。
                _lastCollectionFailed = !_pdhQuery.Collect();
            }
        }
        catch
        {
            _pdhQuery = null;
        }

        try
        {
            _installedBytes = Kernel32Ext.GetPhysicallyInstalledSystemMemory(out ulong installedKb) ? installedKb * 1024UL : 0;
        }
        catch
        {
            _installedBytes = 0;
        }

        try
        {
            _modules = Smbios.ReadMemoryModules(out _slotsTotal);
            _slotsUsed = _modules.Count;
            _representativeSpeedMhz = ComputeRepresentativeSpeedMhz(_modules);
        }
        catch
        {
            _modules = Array.Empty<MemoryModuleInfo>();
            _slotsUsed = 0;
            _slotsTotal = 0;
            _representativeSpeedMhz = 0;
        }

        (_, _, ulong initialPageSize) = ReadPerformanceInfo();
        RefreshSlowMetrics(initialPageSize);
    }

    public MemorySnapshot Sample(TimeSpan elapsed)
    {
        if (!IsAvailable)
        {
            return MemorySnapshot.Empty;
        }

        LastSampleFailed = false;
        _lastCollectionFailed = false;
        _nativeFailureReason = null;
        try
        {
            MEMORYSTATUSEX status = MEMORYSTATUSEX.Create();
            if (!ReadMemoryStatus(ref status))
            {
                LastSampleFailed = true;
                _nativeFailureReason = "GlobalMemoryStatusEx failed";
                return MemorySnapshot.Empty;
            }

            ulong total = status.ullTotalPhys;
            ulong available = status.ullAvailPhys;
            ulong used = total > available ? total - available : 0;
            double usedPercent = total > 0 ? (double)used / total * Percent.Max : 0.0;

            // 代替できない内訳カウンターがあるときだけ、収集自体の失敗もサンプル失敗にする。
            bool collected = _pdhQuery?.Collect() != false;
            _lastCollectionFailed = !collected;
            LastSampleFailed |= !collected && (_cacheBytesCounter is not null || _modifiedPageListCounter is not null ||
                _freeZeroPageListCounter is not null || _standbyCoreCounter is not null ||
                _standbyNormalCounter is not null || _standbyReserveCounter is not null);

            ulong committed = ReadCounterUlongOrZero(_committedBytesCounter, collected, out bool committedOk);
            ulong commitLimit = ReadCounterUlongOrZero(_commitLimitCounter, collected, out bool limitOk);
            if (!committedOk || !limitOk)
            {
                (committed, commitLimit) = CommitFallback(status);
            }

            ulong cache = ReadCounterUlongOrZero(_cacheBytesCounter, collected, out _);
            ulong poolPagedPdh = ReadCounterUlongOrZero(_poolPagedCounter, collected, out bool poolPagedOk);
            ulong poolNonPagedPdh = ReadCounterUlongOrZero(_poolNonPagedCounter, collected, out bool poolNonPagedOk);
            ulong modified = ReadCounterUlongOrZero(_modifiedPageListCounter, collected, out _);
            ulong free = ReadCounterUlongOrZero(_freeZeroPageListCounter, collected, out _);
            ulong standby = ReadCounterUlongOrZero(_standbyCoreCounter, collected, out _)
                + ReadCounterUlongOrZero(_standbyNormalCounter, collected, out _)
                + ReadCounterUlongOrZero(_standbyReserveCounter, collected, out _);
            double pdhPageFileUsagePercent = ReadCounterDoubleOrZero(_pagingFileUsagePercentTotalCounter, collected);

            (PERFORMANCE_INFORMATION perf, bool perfOk, ulong pageSize) = ReadPerformanceInfo();
            if (!perfOk) _nativeFailureReason = "GetPerformanceInfo failed";
            LastSampleFailed |= !perfOk || _cacheBytesCounter?.LastReadFailed == true ||
                _modifiedPageListCounter?.LastReadFailed == true || _freeZeroPageListCounter?.LastReadFailed == true ||
                _standbyCoreCounter?.LastReadFailed == true || _standbyNormalCounter?.LastReadFailed == true ||
                _standbyReserveCounter?.LastReadFailed == true;
            // コミットは GlobalMemoryStatusEx、プールは GetPerformanceInfo の成功値で代用できる。
            LastSampleFailed |= PdhReadHealth.RequiredFailed(_poolPagedCounter is not null,
                _poolPagedCounter?.LastReadStatus ?? PdhReadStatus.Success, perfOk);
            LastSampleFailed |= PdhReadHealth.RequiredFailed(_poolNonPagedCounter is not null,
                _poolNonPagedCounter?.LastReadStatus ?? PdhReadStatus.Success, perfOk);

            ulong systemCacheBytes = perfOk ? (ulong)perf.SystemCache * pageSize : 0;
            ulong commitPeakBytes = perfOk ? (ulong)perf.CommitPeak * pageSize : 0;
            int handleCount = perfOk ? (int)perf.HandleCount : 0;
            int processCount = perfOk ? (int)perf.ProcessCount : 0;
            int threadCount = perfOk ? (int)perf.ThreadCount : 0;

            ulong poolPaged = poolPagedOk ? poolPagedPdh : (perfOk ? (ulong)perf.KernelPaged * pageSize : 0);
            ulong poolNonPaged = poolNonPagedOk ? poolNonPagedPdh : (perfOk ? (ulong)perf.KernelNonpaged * pageSize : 0);

            if (DateTime.UtcNow - _lastSlowRefreshUtc >= SlowRefreshInterval)
            {
                RefreshSlowMetrics(pageSize);
            }

            ulong hardwareReserved = _installedBytes > total ? _installedBytes - total : 0;

            ulong pageFileTotal = 0, pageFileUsed = 0, pageFilePeak = 0;
            foreach (PageFileInfo pf in _pageFiles)
            {
                pageFileTotal += pf.TotalBytes;
                pageFileUsed += pf.UsedBytes;
                pageFilePeak += pf.PeakBytes;
            }

            LastSampleFailed |= pageFileTotal == 0 &&
                ((!collected && _pagingFileUsagePercentTotalCounter is not null) ||
                 _pagingFileUsagePercentTotalCounter?.LastReadFailed == true);
            double pageFileUsagePercent = pageFileTotal > 0
                ? Percent.Max * pageFileUsed / pageFileTotal
                : pdhPageFileUsagePercent;

            return new MemorySnapshot
            {
                TotalBytes = total,
                AvailableBytes = available,
                UsedBytes = used,
                UsedPercent = usedPercent,
                CommittedBytes = committed,
                CommitLimitBytes = commitLimit,
                CachedBytes = cache,
                StandbyBytes = standby,
                ModifiedBytes = modified,
                FreeBytes = free,
                CompressedBytes = _compressedBytes,
                PoolPagedBytes = poolPaged,
                PoolNonPagedBytes = poolNonPaged,
                SystemCacheBytes = systemCacheBytes,
                InstalledBytes = _installedBytes,
                HardwareReservedBytes = hardwareReserved,
                CommitPeakBytes = commitPeakBytes,
                HandleCount = handleCount,
                ProcessCount = processCount,
                ThreadCount = threadCount,
                PageFiles = _pageFiles,
                PageFileTotalBytes = pageFileTotal,
                PageFileUsedBytes = pageFileUsed,
                PageFilePeakBytes = pageFilePeak,
                PageFileUsagePercent = Percent.Clamp(pageFileUsagePercent),
                Modules = _modules,
                SlotsUsed = _slotsUsed,
                SlotsTotal = _slotsTotal,
                SpeedMhz = _representativeSpeedMhz,
            };
        }
        catch
        {
            LastSampleFailed = true;
            return MemorySnapshot.Empty;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _processTable.Dispose();
        _pdhQuery?.Dispose();
        _pdhQuery = null;
        _committedBytesCounter = null;
        _commitLimitCounter = null;
        _cacheBytesCounter = null;
        _poolPagedCounter = null;
        _poolNonPagedCounter = null;
        _modifiedPageListCounter = null;
        _freeZeroPageListCounter = null;
        _standbyCoreCounter = null;
        _standbyNormalCounter = null;
        _standbyReserveCounter = null;
        _pagingFileUsagePercentTotalCounter = null;
        _pagingFileUsageMultiCounter = null;
        _pagingFileUsagePeakMultiCounter = null;
    }

    // ---- コミット量 ----------------------------------------------------------------------

    private static (ulong Committed, ulong CommitLimit) CommitFallback(in MEMORYSTATUSEX status)
    {
        ulong totalPageFile = status.ullTotalPageFile;
        ulong availPageFile = status.ullAvailPageFile;
        ulong committed = totalPageFile > availPageFile ? totalPageFile - availPageFile : 0;
        return (committed, totalPageFile);
    }

    // ---- 2秒に1回だけ更新する情報 ---------------------------------------------------------

    /// <summary>圧縮メモリとページファイル一覧を再取得する。Sample() から SlowRefreshInterval おきに
    /// 呼ばれるほか、Initialize() でも一度呼んで初期値を埋める。例外を投げない。</summary>
    private void RefreshSlowMetrics(ulong pageSize)
    {
        _lastSlowRefreshUtc = DateTime.UtcNow;

        try
        {
            _compressedBytes = ReadCompressedBytes();
        }
        catch
        {
            _compressedBytes = 0;
        }

        try
        {
            IReadOnlyList<PageFileInfo> pageFiles = ReadPageFiles(pageSize);
            // 内容が前回と同じなら前回のリストをそのまま使う。ビューモデルは参照が変わったときだけ行を作り直す。
            _pageFiles = SamePageFiles(_pageFiles, pageFiles) ? _pageFiles : pageFiles;
        }
        catch
        {
            _pageFiles = Array.Empty<PageFileInfo>();
        }
    }


    // ---- GetPerformanceInfo ---------------------------------------------------------------

    private (PERFORMANCE_INFORMATION Info, bool Ok, ulong PageSize) ReadPerformanceInfo()
    {
        try
        {
            if (ReadPerformanceInfoForTest is { } read) return read();
            bool ok = Kernel32Ext.GetPerformanceInfo(out PERFORMANCE_INFORMATION info, (uint)Marshal.SizeOf<PERFORMANCE_INFORMATION>());
            ulong pageSize = ok && (ulong)info.PageSize > 0 ? (ulong)info.PageSize : DefaultPageSizeBytes;
            return (info, ok, pageSize);
        }
        catch
        {
            return (default, false, DefaultPageSizeBytes);
        }
    }

    // ---- PDH ヘルパー ----------------------------------------------------------------------

    private static ulong ReadCounterUlongOrZero(PdhCounter? counter, bool collected, out bool ok)
    {
        // A successful formatted read can still contain the previous collection's value.
        if (!collected || counter is null)
        {
            ok = false;
            return 0;
        }

        double value = counter.GetDouble();
        ok = counter.HasValue;
        return ok && value > 0 ? (ulong)value : 0;
    }

    private static double ReadCounterDoubleOrZero(PdhCounter? counter, bool collected)
    {
        if (!collected || counter is null)
        {
            return 0.0;
        }

        double value = counter.GetDouble();
        return counter.HasValue ? value : 0.0;
    }

    // ---- モジュール(SPD) --------------------------------------------------------------------

    /// <summary>各モジュールの ConfiguredSpeedMhz(実動作速度) の最頻値を代表値とする。SMBIOS が古く
    /// その値を持たない場合は SpeedMhz(定格速度) の最頻値にフォールバックする。</summary>
    private static int ComputeRepresentativeSpeedMhz(IReadOnlyList<MemoryModuleInfo> modules)
    {
        int configuredMode = ModeOfPositive(modules.Select(m => m.ConfiguredSpeedMhz));
        return configuredMode > 0 ? configuredMode : ModeOfPositive(modules.Select(m => m.SpeedMhz));
    }

    private static int ModeOfPositive(IEnumerable<int> values)
    {
        var positive = values.Where(v => v > 0).ToList();
        if (positive.Count == 0)
        {
            return 0;
        }

        return positive
            .GroupBy(v => v)
            .OrderByDescending(g => g.Count())
            .Select(g => g.Key)
            .First();
    }
}
