using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Core.Models;
using Monitor.Windows.Native;
using Monitor.Windows.Providers;

namespace Monitor.App.Tests;

/// <summary>B-12: CPU 張り付きの警告（既定で無効）を有効にしたときだけ増える確保を測る。無効の既定では B-07 の上限のまま。</summary>
[TestClass]
public sealed class B12ProcessAlertAllocationTests
{
    public TestContext TestContext { get; set; } = null!;

    private sealed class FakeList(int count) : IProcessList
    {
        public bool Refresh() => true;
        public int First => count > 0 ? 0 : -1;
        public int Next(int offset) => offset + 1 < count ? offset + 1 : -1;
        public int Pid(int offset) => 100 + offset * 4;
        public ulong CreateTime(int offset) => 1_000_000UL + (ulong)offset;
        public ulong WorkingSetBytes(int offset) => 1_048_576UL;
        public ReadOnlySpan<char> ShortName(int offset) => "proc";
    }

    private static long Measure(Action action, int warmup, int iterations)
    {
        for (int i = 0; i < warmup; i++) action();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++) action();
        return (GC.GetAllocatedBytesForCurrentThread() - before) / iterations;
    }

    private static ProcessProvider Fake(int count, double alertMin, int busyCount)
    {
        var cpuTimes = new Dictionary<int, ulong>();
        return new ProcessProvider(
            8, new FakeList(count),
            (int pid, out ulong creation, out ulong cpu) =>
            {
                int index = (pid - 100) / 4;
                creation = 1_000_000UL + (ulong)index;
                // 先頭の busyCount 個は、呼ばれるたびに CPU 時間が進む（2 秒の間隔で全体の数 % 以上）。
                cpuTimes.TryGetValue(pid, out ulong current);
                cpu = current + (index < busyCount ? 200_000_000UL : 0UL);
                cpuTimes[pid] = cpu;
                return true;
            },
            () => false, () => false, alertMin);
    }

    [TestMethod]
    public void Default_CollectsNothing_AndDoesNotAllocateMore()
    {
        using ProcessProvider provider = Fake(600, alertMin: 0, busyCount: 20);
        provider.Initialize();
        ProcessSnapshot snapshot = default;
        long average = Measure(() => snapshot = provider.Sample(TimeSpan.FromSeconds(2)), 6, 20);
        Assert.AreEqual(0, provider.AlertCandidates.Count);
        Assert.IsTrue(average < 2_000, $"既定（警告は無効）で {average} B/回");
    }

    [TestMethod]
    public void Enabled_ReturnsBusyProcessesOutsideTheTopK_AndMeasuresTheAddedAllocation()
    {
        using ProcessProvider off = Fake(600, 0, 20);
        using ProcessProvider on = Fake(600, 0.5, 20);
        off.Initialize();
        on.Initialize();
        long offAverage = Measure(() => off.Sample(TimeSpan.FromSeconds(2)), 6, 20);
        long onAverage = Measure(() => on.Sample(TimeSpan.FromSeconds(2)), 6, 20);

        Assert.IsFalse(on.LastSampleFailed);
        Assert.AreEqual(20 - 8, on.AlertCandidates.Count, "上位 8 件の外にいる使用中の 12 件");
        HashSet<int> top = on.Sample(TimeSpan.FromSeconds(2)).Processes.Select(p => p.Pid).ToHashSet();
        Assert.IsTrue(on.AlertCandidates.All(c => !top.Contains(c.Pid)), "上位 K 件と重複しない");
        TestContext.WriteLine($"固定の一覧 600 件・使用中 20 件: 無効 {offAverage} B/回、有効 {onAverage} B/回");
        Assert.IsTrue(onAverage - offAverage < 4_000, $"有効にしたときに増える確保: {onAverage - offAverage} B/回");
    }

    [TestMethod]
    public void Enabled_RealProcesses_AddedAllocationIsSmall()
    {
        using var off = new ProcessProvider(8);
        using var on = new ProcessProvider(8, alertMinCpuPercent: 0.5 / Environment.ProcessorCount);
        off.Initialize();
        on.Initialize();
        int processCount = Process.GetProcesses().Length;
        long offAverage = Measure(() => off.Sample(TimeSpan.FromSeconds(2)), 5, 20);
        long onAverage = Measure(() => on.Sample(TimeSpan.FromSeconds(2)), 5, 20);
        TestContext.WriteLine($"実機 {processCount} プロセス: 無効 {offAverage} B/回、有効 {onAverage} B/回、論理 {Environment.ProcessorCount} プロセッサ");
        Assert.IsTrue(onAverage - offAverage < 20_000);
    }
}
