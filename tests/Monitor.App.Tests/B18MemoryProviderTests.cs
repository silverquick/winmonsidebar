using System.Collections.Concurrent;
using System.Reflection;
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
        public MemorySnapshot Sample() => Provider.Sample(TimeSpan.FromSeconds(1));
        public void Dispose() => Provider.Dispose();
    }
}
