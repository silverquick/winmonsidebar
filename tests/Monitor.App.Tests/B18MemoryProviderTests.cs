using System.Collections.Concurrent;
using System.Reflection;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Core;
using Monitor.Core.Abstractions;
using Monitor.Core.Models;
using Monitor.Windows.Native;
using Monitor.Windows.Providers;

namespace Monitor.App.Tests;

[TestClass]
public sealed class B18MemoryProviderTests
{
    [TestMethod]
    public void FailedCollectRejectsSuccessfulStaleScalarsAndUsesFreshWin32Alternatives()
    {
        using var rig = new MemoryRig();
        var good = rig.Sample();
        Assert.AreEqual(100UL, good.CommittedBytes);
        Assert.AreEqual(100UL, good.PoolPagedBytes);
        Assert.IsFalse(rig.Provider.LastSampleFailed);

        // The native scalar callback still succeeds and HasValue stays true after Collect fails.
        rig.Collected = false;
        int reads = rig.Reads;
        for (int i = 0; i < 3; i++)
        {
            var sample = rig.Sample();
            Assert.AreEqual(600UL, sample.CommittedBytes);
            Assert.AreEqual(1000UL, sample.CommitLimitBytes);
            Assert.AreEqual(3UL * 4096, sample.PoolPagedBytes);
            Assert.AreEqual(5UL * 4096, sample.PoolNonPagedBytes);
            Assert.IsFalse(rig.Provider.LastSampleFailed, "All present required metrics have fresh alternatives.");
            Assert.IsNull(rig.Provider.LastFailureReason);
        }
        Assert.AreEqual(reads, rig.Reads, "Do not read old formatted data after a failed collection.");
        Assert.IsTrue(rig.Counter.HasValue, "The stale native read really was successful.");
        rig.Collected = true;
        Assert.AreEqual(100UL, rig.Sample().CommittedBytes);
        Assert.IsFalse(rig.Provider.LastSampleFailed);
    }

    [TestMethod]
    [DataRow("_cacheBytesCounter")]
    [DataRow("_modifiedPageListCounter")]
    [DataRow("_freeZeroPageListCounter")]
    [DataRow("_standbyCoreCounter")]
    [DataRow("_standbyNormalCounter")]
    [DataRow("_standbyReserveCounter")]
    [DataRow("_pagingFileUsagePercentTotalCounter")]
    public void FailedCollectWithoutAlternativeFailsInsteadOfPublishingStaleScalar(string field)
    {
        using var rig = new MemoryRig();
        rig.Set(field, rig.Counter);
        rig.Sample();
        rig.Collected = false;
        var sample = rig.Sample();
        Assert.IsTrue(rig.Provider.LastSampleFailed);
        Assert.IsTrue(rig.Provider.IsAvailable);
        StringAssert.Contains(rig.Provider.LastFailureReason!, "PdhCollectQueryData");
        Assert.AreEqual(0UL, sample.CachedBytes);
        Assert.AreEqual(0UL, sample.ModifiedBytes);
        Assert.AreEqual(0UL, sample.FreeBytes);
        Assert.AreEqual(0UL, sample.StandbyBytes);
        Assert.AreEqual(0.0, sample.PageFileUsagePercent);
        rig.Collected = true;
        rig.Sample();
        Assert.IsFalse(rig.Provider.LastSampleFailed);
        Assert.IsNull(rig.Provider.LastFailureReason);
    }

    [TestMethod]
    public void FailedCollectCannotPopulatePageFilesFromStaleWildcardDuringSlowRefresh()
    {
        using var rig = new MemoryRig();
        string path = Path.GetTempFileName();
        IntPtr name = Marshal.StringToHGlobalUni(path);
        try
        {
            using (var file = File.OpenWrite(path)) file.SetLength(1000);
            int wildcardReads = 0;
            uint ReadArray(IntPtr handle, uint format, ref uint size, ref uint count, IntPtr buffer)
            {
                wildcardReads++;
                count = 1;
                uint required = (uint)Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM_W>();
                if (buffer == IntPtr.Zero || size < required) { size = required; return Pdh.PDH_MORE_DATA; }
                Marshal.StructureToPtr(new PDH_FMT_COUNTERVALUE_ITEM_W
                {
                    szName = name, FmtValue = new() { CStatus = 0, doubleValue = 40 },
                }, buffer, false);
                return 0; // Still returns the previous successful value after Collect fails.
            }
            using var wildcard = new PdhMultiCounter("pagefile-test", new IntPtr(1), ReadArray);
            rig.Set("_pagingFileUsageMultiCounter", wildcard);
            rig.Set("_pagingFileUsagePeakMultiCounter", wildcard);
            rig.Set("_pagingFileUsagePercentTotalCounter", rig.Counter);
            int nativeReads = 0;
            rig.Provider.ReadPageFilesNativeForTest = _ => { nativeReads++; return Array.Empty<PageFileInfo>(); };
            rig.Set("_lastSlowRefreshUtc", DateTime.MinValue);
            var good = rig.Sample();
            Assert.AreEqual(1, good.PageFiles.Count);
            Assert.AreEqual(1000UL, good.PageFileTotalBytes);
            Assert.AreEqual(400UL, good.PageFileUsedBytes);
            Assert.AreEqual(40.0, good.PageFileUsagePercent);
            Assert.IsFalse(rig.Provider.LastSampleFailed);
            int reads = wildcardReads;

            rig.Collected = false;
            rig.Set("_lastSlowRefreshUtc", DateTime.MinValue);
            var failed = rig.Sample();
            Assert.AreEqual(2, nativeReads, "Sample must execute the real slow refresh and native-to-PDH fallback decision.");
            Assert.AreEqual(reads, wildcardReads, "Failed Collect must prevent both wildcard reads.");
            Assert.AreEqual(0, failed.PageFiles.Count);
            Assert.AreEqual(0UL, failed.PageFileTotalBytes);
            Assert.AreEqual(0.0, failed.PageFileUsagePercent);
            Assert.IsTrue(rig.Provider.LastSampleFailed);

            rig.Collected = true;
            rig.Set("_lastSlowRefreshUtc", DateTime.MinValue);
            Assert.AreEqual(40.0, rig.Sample().PageFileUsagePercent);
            Assert.IsFalse(rig.Provider.LastSampleFailed);
        }
        finally { Marshal.FreeHGlobal(name); File.Delete(path); }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void PagingFileScalarFailureAfterWarmupRequiresCapacityAlternative(bool alternative)
    {
        using var rig = new MemoryRig();
        rig.Set("_pagingFileUsagePercentTotalCounter", rig.Scalar("paging-file-test"));
        if (alternative) rig.Set("_pageFiles", new PageFileInfo[]
        {
            new() { Path = "Z:\\pagefile.sys", TotalBytes = 1000, UsedBytes = 250 },
        });
        rig.ApiStatus = Pdh.PDH_NO_DATA;
        rig.Sample();
        Assert.IsFalse(rig.Provider.LastSampleFailed, "Initial PDH warm-up remains exempt.");
        var failed = rig.Sample();
        Assert.AreEqual(!alternative, rig.Provider.LastSampleFailed);
        Assert.AreEqual(alternative ? 25.0 : 0.0, failed.PageFileUsagePercent);
        if (!alternative)
        {
            StringAssert.Contains(rig.Provider.LastFailureReason!, "paging-file-test");
            StringAssert.Contains(rig.Provider.LastFailureReason!, $"0x{Pdh.PDH_NO_DATA:X8}");
        }
        rig.ApiStatus = 0;
        rig.Sample();
        Assert.IsFalse(rig.Provider.LastSampleFailed);
        Assert.IsNull(rig.Provider.LastFailureReason);
    }

    [TestMethod]
    [DataRow("_poolPagedCounter")]
    [DataRow("_poolNonPagedCounter")]
    public void PoolFailureDiagnosticsIncludeFreshScalarPathAndCode(string field)
    {
        using var rig = new MemoryRig();
        uint Read(IntPtr handle, uint format, out uint type, out PDH_FMT_COUNTERVALUE value)
        {
            type = 0;
            value = default;
            return Pdh.PDH_INVALID_DATA;
        }
        rig.Set(field, new PdhCounter(field, new IntPtr(2), Read) { Query = rig.Counter.Query });
        rig.Sample();
        Assert.IsFalse(rig.Provider.LastSampleFailed, "Fresh GetPerformanceInfo replaces the pool counter during warm-up.");
        rig.PerformanceOk = false;
        rig.Sample();
        Assert.IsTrue(rig.Provider.LastSampleFailed);
        StringAssert.Contains(rig.Provider.LastFailureReason!, field);
        StringAssert.Contains(rig.Provider.LastFailureReason!, $"0x{Pdh.PDH_INVALID_DATA:X8}");
        rig.Collected = false;
        rig.Sample();
        StringAssert.Contains(rig.Provider.LastFailureReason!, "PdhCollectQueryData");
        rig.Collected = true;
        rig.PerformanceOk = true;
        rig.Sample();
        Assert.IsFalse(rig.Provider.LastSampleFailed);
        Assert.IsNull(rig.Provider.LastFailureReason);
    }

    [TestMethod]
    public void FailedCollectCanUsePageFileListInsteadOfStaleUsageScalar()
    {
        using var rig = new MemoryRig();
        rig.Set("_pagingFileUsagePercentTotalCounter", rig.Counter);
        rig.Set("_pageFiles", new PageFileInfo[]
        {
            new() { Path = "Z:\\pagefile.sys", TotalBytes = 1000, UsedBytes = 250 },
        });
        rig.Collected = false;
        var sample = rig.Sample();
        Assert.AreEqual(25.0, sample.PageFileUsagePercent);
        Assert.IsFalse(rig.Provider.LastSampleFailed);
    }

    [TestMethod]
    public void FailedCollectAndFailedPerformanceInfoCannotKeepStalePoolsHealthy()
    {
        using var rig = new MemoryRig();
        rig.Sample();
        rig.Collected = false;
        rig.PerformanceOk = false;
        var sample = rig.Sample();
        Assert.AreEqual(0UL, sample.PoolPagedBytes);
        Assert.AreEqual(0UL, sample.PoolNonPagedBytes);
        Assert.IsTrue(rig.Provider.LastSampleFailed);
        rig.Collected = true;
        rig.Sample();
        StringAssert.Contains(rig.Provider.LastFailureReason!, "GetPerformanceInfo");
    }

    [TestMethod]
    public void ScalarWarmupIsExemptButRepeatedNoDataFailsAndRecoveryClearsDiagnostics()
    {
        using var rig = new MemoryRig();
        rig.Set("_cacheBytesCounter", rig.Counter);
        rig.ApiStatus = Pdh.PDH_NO_DATA;
        rig.Sample(); // CollectionCount == 1: initial no-data remains warmup.
        Assert.IsFalse(rig.Provider.LastSampleFailed);
        Assert.AreEqual(PdhReadStatus.WarmingUp, rig.Counter.LastReadStatus);
        rig.Sample();
        Assert.IsTrue(rig.Provider.LastSampleFailed);
        StringAssert.Contains(rig.Provider.LastFailureReason!, "memory-test");
        StringAssert.Contains(rig.Provider.LastFailureReason!, $"0x{Pdh.PDH_NO_DATA:X8}");
        rig.ApiStatus = 0;
        rig.Sample();
        Assert.IsFalse(rig.Provider.LastSampleFailed);
        Assert.IsNull(rig.Provider.LastFailureReason);
    }

    [TestMethod]
    public async Task RealMemoryFailuresAreHeldTwiceAndThirdFailureMarksMemoryUnavailable()
    {
        using var rig = new MemoryRig();
        rig.Set("_cacheBytesCounter", rig.Counter);
        var prepared = new PreparedMemory(rig);
        var results = new ConcurrentQueue<MetricsSnapshot>();
        var logs = new ConcurrentQueue<string>();
        using var reached = new ManualResetEventSlim();
        var hub = MetricsHub.CreateForTest(new MetricsHubOptions
        {
            FastInterval = TimeSpan.FromMilliseconds(5), ProcessInterval = TimeSpan.FromHours(1),
            ThermalInterval = TimeSpan.FromHours(1), VolumeInterval = TimeSpan.FromHours(1),
            Log = (message, _) => logs.Enqueue(message),
        }, memory: prepared);
        hub.SnapshotAvailable += s => { results.Enqueue(s); if (results.Count >= 5) reached.Set(); };
        hub.Start();
        try { Assert.IsTrue(reached.Wait(TimeSpan.FromSeconds(10))); }
        finally { await hub.DisposeAsync(); }
        var snapshots = results.ToArray();
        for (int i = 1; i <= 3; i++) Assert.AreSame(snapshots[0].Memory, snapshots[i].Memory);
        Assert.AreEqual(MetricSources.None, snapshots[2].UnavailableSources & MetricSources.Memory);
        Assert.AreEqual(MetricSources.Memory, snapshots[3].UnavailableSources & MetricSources.Memory);
        Assert.AreEqual(MetricSources.None, snapshots[4].UnavailableSources & MetricSources.Memory);
        Assert.AreNotSame(snapshots[0].Memory, snapshots[4].Memory);
        Assert.AreEqual(1, prepared.DiagnosticReads, "Failure reason is evaluated only when the streak starts.");
        Assert.AreEqual(1, logs.Count(s => s.Contains("PdhCollectQueryData")));
    }

    private sealed class PreparedMemory(MemoryRig rig) : IMetricProvider<MemorySnapshot>
    {
        private int _samples;
        public int DiagnosticReads { get; private set; }
        public string Name => "prepared Memory";
        public bool IsAvailable => rig.Provider.IsAvailable;
        public bool LastSampleFailed => rig.Provider.LastSampleFailed;
        public string? LastFailureReason { get { DiagnosticReads++; return rig.Provider.LastFailureReason; } }
        public void Initialize() { }
        public void Dispose() { }
        public MemorySnapshot Sample(TimeSpan elapsed)
        {
            rig.Collected = _samples is not (>= 1 and <= 3);
            _samples++;
            return rig.Provider.Sample(elapsed);
        }
    }

    private sealed class MemoryRig : IDisposable
    {
        private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;
        public MemoryProvider Provider { get; } = new();
        public PdhCounter Counter { get; }
        public bool Collected = true;
        public bool PerformanceOk = true;
        public uint ApiStatus;
        public int Reads;

        public MemoryRig()
        {
            var query = (PdhQuery)Activator.CreateInstance(typeof(PdhQuery), Fields, null,
                [new SafePdhQueryHandle(IntPtr.Zero)], null)!;
            query.CollectForTest = () => Collected;
            Counter = new PdhCounter("memory-test", new IntPtr(1), ReadScalar) { Query = query };
            Set("_pdhQuery", query);
            Set("_committedBytesCounter", Counter);
            Set("_commitLimitCounter", Counter);
            Set("_poolPagedCounter", Counter);
            Set("_poolNonPagedCounter", Counter);
            Set("<IsAvailable>k__BackingField", true);
            Set("_lastSlowRefreshUtc", DateTime.MaxValue); // Keep tests independent of real slow APIs.
            Provider.ReadMemoryStatusForTest = (ref MEMORYSTATUSEX status) =>
            {
                status.ullTotalPhys = 2000;
                status.ullAvailPhys = 500;
                status.ullTotalPageFile = 1000;
                status.ullAvailPageFile = 400;
                return true;
            };
            Provider.ReadPerformanceInfoForTest = () => (new PERFORMANCE_INFORMATION
            {
                KernelPaged = 3, KernelNonpaged = 5, PageSize = 4096,
            }, PerformanceOk, 4096);
        }

        private uint ReadScalar(IntPtr handle, uint format, out uint type, out PDH_FMT_COUNTERVALUE value)
        {
            Reads++;
            type = 0;
            value = new() { CStatus = 0, doubleValue = 100 };
            return ApiStatus;
        }

        public void Set(string field, object value) => typeof(MemoryProvider).GetField(field, Fields)!.SetValue(Provider, value);
        public PdhCounter Scalar(string path) => new(path, new IntPtr(1), ReadScalar) { Query = Counter.Query };
        public MemorySnapshot Sample() => Provider.Sample(TimeSpan.FromSeconds(1));
        public void Dispose() => Provider.Dispose();
    }
}
