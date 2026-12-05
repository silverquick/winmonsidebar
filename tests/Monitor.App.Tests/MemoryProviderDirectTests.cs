using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Core.Models;
using Monitor.Windows.Native;
using Monitor.Windows.Providers;

namespace Monitor.App.Tests;

/// <summary>B-04: MemoryProvider の直接テスト。物理メモリ・GetPerformanceInfo・ページファイルの取得経路は
/// 注入で差し替え、PDH を持たない構成（フォールバック経路）で値と失敗の扱いを確かめる。</summary>
[TestClass]
public sealed class MemoryProviderDirectTests
{
    private const ulong PageSize = 4096;

    [TestMethod]
    public void NotInitialized_IsUnavailableAndReturnsEmpty()
    {
        using var provider = new MemoryProvider();
        Assert.IsFalse(provider.IsAvailable);
        Assert.AreSame(MemorySnapshot.Empty, provider.Sample(TimeSpan.FromSeconds(1)));
        Assert.IsFalse(provider.LastSampleFailed);
        Assert.IsNull(provider.LastFailureReason);
    }

    [TestMethod]
    public void Sample_ComputesUsageCommitFallbackAndPerformanceInfoFields()
    {
        using MemoryProvider provider = NewProvider();

        MemorySnapshot s = provider.Sample(TimeSpan.FromSeconds(1));

        Assert.IsFalse(provider.LastSampleFailed);
        Assert.IsNull(provider.LastFailureReason);
        Assert.AreEqual(2000UL, s.TotalBytes);
        Assert.AreEqual(500UL, s.AvailableBytes);
        Assert.AreEqual(1500UL, s.UsedBytes);
        Assert.AreEqual(75.0, s.UsedPercent, 1e-9);
        Assert.AreEqual(600UL, s.CommittedBytes, "PDH がなければ MEMORYSTATUSEX のページファイル情報から。");
        Assert.AreEqual(1000UL, s.CommitLimitBytes);
        Assert.AreEqual(3UL * PageSize, s.PoolPagedBytes);
        Assert.AreEqual(5UL * PageSize, s.PoolNonPagedBytes);
        Assert.AreEqual(7UL * PageSize, s.SystemCacheBytes);
        Assert.AreEqual(9UL * PageSize, s.CommitPeakBytes);
        Assert.AreEqual(111, s.HandleCount);
        Assert.AreEqual(22, s.ProcessCount);
        Assert.AreEqual(333, s.ThreadCount);
    }

    [TestMethod]
    public void UsedIsClampedToZero_WhenAvailableExceedsTotal_AndZeroTotalGivesZeroPercent()
    {
        using MemoryProvider provider = NewProvider((ref MEMORYSTATUSEX status) =>
        {
            status.ullTotalPhys = 100;
            status.ullAvailPhys = 200;
            return true;
        });
        MemorySnapshot over = provider.Sample(TimeSpan.FromSeconds(1));
        Assert.AreEqual(0UL, over.UsedBytes);
        Assert.AreEqual(0.0, over.UsedPercent);

        provider.ReadMemoryStatusForTest = (ref MEMORYSTATUSEX status) => true;
        MemorySnapshot zero = provider.Sample(TimeSpan.FromSeconds(1));
        Assert.AreEqual(0.0, zero.UsedPercent);
        Assert.IsFalse(double.IsNaN(zero.UsedPercent));
    }

    [TestMethod]
    public void PhysicalMemoryReadFailure_FailsTheSampleWithReason_ThenRecovers()
    {
        bool ok = false;
        using MemoryProvider provider = NewProvider();
        provider.ReadMemoryStatusForTest = (ref MEMORYSTATUSEX status) =>
        {
            status.ullTotalPhys = 2000;
            status.ullAvailPhys = 500;
            return ok;
        };

        MemorySnapshot failed = provider.Sample(TimeSpan.FromSeconds(1));
        Assert.AreSame(MemorySnapshot.Empty, failed);
        Assert.IsTrue(provider.LastSampleFailed);
        Assert.IsTrue(provider.IsAvailable, "一時的な取得失敗では無効化しない。");
        Assert.AreEqual("GlobalMemoryStatusEx failed", provider.LastFailureReason);

        ok = true;
        MemorySnapshot good = provider.Sample(TimeSpan.FromSeconds(1));
        Assert.IsFalse(provider.LastSampleFailed);
        Assert.IsNull(provider.LastFailureReason);
        Assert.AreEqual(2000UL, good.TotalBytes);
    }

    [TestMethod]
    public void ExceptionFromPhysicalMemoryRead_IsSwallowedAsFailedSample()
    {
        using MemoryProvider provider = NewProvider();
        provider.ReadMemoryStatusForTest = (ref MEMORYSTATUSEX status) => throw new InvalidOperationException("boom");

        MemorySnapshot snapshot = provider.Sample(TimeSpan.FromSeconds(1));

        Assert.AreSame(MemorySnapshot.Empty, snapshot);
        Assert.IsTrue(provider.LastSampleFailed);
        Assert.IsTrue(provider.IsAvailable);
    }

    [TestMethod]
    public void PerformanceInfoFailure_FailsTheSampleAndZeroesItsFields_ButKeepsPhysicalMemory()
    {
        bool perfOk = false;
        using MemoryProvider provider = NewProvider();
        provider.ReadPerformanceInfoForTest = () => (new PERFORMANCE_INFORMATION { KernelPaged = 3, SystemCache = 7 }, perfOk, PageSize);

        MemorySnapshot s = provider.Sample(TimeSpan.FromSeconds(1));
        Assert.IsTrue(provider.LastSampleFailed);
        Assert.AreEqual("GetPerformanceInfo failed", provider.LastFailureReason);
        Assert.AreEqual(2000UL, s.TotalBytes);
        Assert.AreEqual(0UL, s.PoolPagedBytes);
        Assert.AreEqual(0UL, s.SystemCacheBytes);
        Assert.AreEqual(0, s.HandleCount);

        perfOk = true;
        s = provider.Sample(TimeSpan.FromSeconds(1));
        Assert.IsFalse(provider.LastSampleFailed);
        Assert.AreEqual(3UL * PageSize, s.PoolPagedBytes);
    }

    [TestMethod]
    public void PageFiles_AreAggregatedAndUsagePercentIsComputedFromTotals()
    {
        using MemoryProvider provider = NewProvider();
        provider.ReadPageFilesNativeForTest = _ =>
        [
            new PageFileInfo { Path = @"C:\pagefile.sys", TotalBytes = 1000, UsedBytes = 100, PeakBytes = 300 },
            new PageFileInfo { Path = @"D:\pagefile.sys", TotalBytes = 3000, UsedBytes = 900, PeakBytes = 1000 },
        ];
        ForceSlowRefresh(provider);

        MemorySnapshot s = provider.Sample(TimeSpan.FromSeconds(1));

        Assert.AreEqual(2, s.PageFiles.Count);
        Assert.AreEqual(4000UL, s.PageFileTotalBytes);
        Assert.AreEqual(1000UL, s.PageFileUsedBytes);
        Assert.AreEqual(1300UL, s.PageFilePeakBytes);
        Assert.AreEqual(25.0, s.PageFileUsagePercent, 1e-9);
        Assert.IsFalse(provider.LastSampleFailed);
    }

    [TestMethod]
    public void PageFileUsage_IsClampedTo100()
    {
        using MemoryProvider provider = NewProvider();
        provider.ReadPageFilesNativeForTest = _ => [new PageFileInfo { Path = "x", TotalBytes = 10, UsedBytes = 50 }];
        ForceSlowRefresh(provider);

        Assert.AreEqual(100.0, provider.Sample(TimeSpan.FromSeconds(1)).PageFileUsagePercent);
    }

    [TestMethod]
    public void PageFileNativeFailure_FallsBackToEmptyWithoutFailingTheSample()
    {
        using MemoryProvider provider = NewProvider();
        int calls = 0;
        provider.ReadPageFilesNativeForTest = _ => { calls++; throw new InvalidOperationException("native"); };
        ForceSlowRefresh(provider);

        MemorySnapshot s = provider.Sample(TimeSpan.FromSeconds(1));

        Assert.AreEqual(1, calls);
        Assert.AreEqual(0, s.PageFiles.Count);
        Assert.AreEqual(0UL, s.PageFileTotalBytes);
        Assert.AreEqual(0.0, s.PageFileUsagePercent);
        Assert.IsFalse(provider.LastSampleFailed, "PDH のカウンターがなければページファイルの欠落は失敗にしない。");
    }

    [TestMethod]
    public void SlowRefresh_RunsOnlyOnceTheTwoSecondIntervalHasElapsed()
    {
        using MemoryProvider provider = NewProvider();
        int calls = 0;
        provider.ReadPageFilesNativeForTest = _ =>
        {
            calls++;
            return [new PageFileInfo { Path = "p", TotalBytes = 100, UsedBytes = 10 }];
        };

        // 前回の更新から 1 秒（2 秒の手前）: 更新しない。
        SetLastSlowRefresh(provider, DateTime.UtcNow - TimeSpan.FromSeconds(1));
        provider.Sample(TimeSpan.FromSeconds(1));
        Assert.AreEqual(0, calls);

        // 前回の更新から 2.5 秒（期限に到達）: 更新する。
        SetLastSlowRefresh(provider, DateTime.UtcNow - TimeSpan.FromSeconds(2.5));
        provider.Sample(TimeSpan.FromSeconds(1));
        Assert.AreEqual(1, calls);

        // 更新直後は再び更新しない。
        provider.Sample(TimeSpan.FromSeconds(1));
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public void Initialize_MissingNativeEntryPoint_MakesProviderUnavailable()
    {
        foreach (Exception ex in new Exception[] { new DllNotFoundException(), new EntryPointNotFoundException() })
        {
            using var provider = new MemoryProvider
            {
                ReadMemoryStatusForTest = (ref MEMORYSTATUSEX status) => throw ex,
            };
            provider.Initialize();
            Assert.IsFalse(provider.IsAvailable, ex.GetType().Name);
            Assert.AreSame(MemorySnapshot.Empty, provider.Sample(TimeSpan.FromSeconds(1)));
        }
    }

    [TestMethod]
    public void Initialize_TransientPhysicalMemoryFailure_StaysAvailableAndMarksFailure()
    {
        using var provider = new MemoryProvider
        {
            ReadMemoryStatusForTest = (ref MEMORYSTATUSEX status) => false,
        };
        provider.Initialize();
        Assert.IsTrue(provider.IsAvailable);
        Assert.IsTrue(provider.LastSampleFailed);
    }

    [TestMethod]
    public void Dispose_IsIdempotent_AndSampleStillNeverThrows()
    {
        MemoryProvider provider = NewProvider();
        provider.Dispose();
        provider.Dispose();
        Assert.IsNotNull(provider.Sample(TimeSpan.FromSeconds(1)));
    }

    // ---- helpers ----------------------------------------------------------------------------

    /// <summary>Initialize() を通さず（実機の PDH / SMBIOS に触れず）、物理メモリ取得 API が使える状態にする。</summary>
    private static MemoryProvider NewProvider(MemoryProvider.ReadMemoryStatusFunc? readStatus = null)
    {
        var provider = new MemoryProvider();
        typeof(MemoryProvider).GetField("<IsAvailable>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(provider, true);
        provider.ReadMemoryStatusForTest = readStatus ?? ((ref MEMORYSTATUSEX status) =>
        {
            status.ullTotalPhys = 2000;
            status.ullAvailPhys = 500;
            status.ullTotalPageFile = 1000;
            status.ullAvailPageFile = 400;
            return true;
        });
        provider.ReadPerformanceInfoForTest = () => (new PERFORMANCE_INFORMATION
        {
            KernelPaged = 3,
            KernelNonpaged = 5,
            SystemCache = 7,
            CommitPeak = 9,
            HandleCount = 111,
            ProcessCount = 22,
            ThreadCount = 333,
            PageSize = (nuint)PageSize,
        }, true, PageSize);
        ForceSlowRefresh(provider);
        return provider;
    }

    private static void ForceSlowRefresh(MemoryProvider provider) => SetLastSlowRefresh(provider, DateTime.MinValue);

    private static void SetLastSlowRefresh(MemoryProvider provider, DateTime value) =>
        typeof(MemoryProvider).GetField("_lastSlowRefreshUtc", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(provider, value);
}
