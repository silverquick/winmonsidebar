using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Core.Alerts;
using Monitor.Core.Models;

namespace Monitor.Core.Tests;

/// <summary>B-12: 1 つのプロセスが CPU を張り付かせ続けたら注意（1 コア分の 95% 以上が 30 秒）。</summary>
[TestClass]
public sealed class ProcessCpuAlertTrackerTests
{
    private const int Cores = 16;
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    // 1 コア分を 100 とした値を、プロバイダの CPU%（全体を 100 とした値）に直す。
    private static ProcessInfo P(int pid, string name, double corePercent) => new(pid, name, corePercent / Cores, 1000);

    private static ProcessSnapshot Snapshot(params ProcessInfo[] processes) => new(processes);

    private static ProcessCpuAlertTracker Tracker(AlertThresholdSet? t = null) => new(t, Cores);

    private static ProcessAlert Run(ProcessCpuAlertTracker tracker, ProcessSnapshot snapshot, int samples) =>
        RunAll(tracker, snapshot, samples).Alert;

    private static ProcessSnapshot RunAll(ProcessCpuAlertTracker tracker, ProcessSnapshot snapshot, int samples)
    {
        ProcessSnapshot result = snapshot;
        for (int i = 0; i < samples; i++)
        {
            result = tracker.Update(snapshot, Interval);
        }

        return result;
    }

    [TestMethod]
    public void OneCorePegged_For30Seconds_RaisesCaution()
    {
        ProcessCpuAlertTracker tracker = Tracker();
        ProcessSnapshot busy = Snapshot(P(10, "stuck", 99), P(11, "idle", 1));
        Assert.AreEqual(AlertLevel.None, Run(tracker, busy, 14).Level, "28 秒");
        ProcessAlert alert = Run(tracker, busy, 1);
        Assert.AreEqual(AlertLevel.Caution, alert.Level, "30 秒");
        Assert.AreEqual(10, alert.Pid);
        Assert.AreEqual("stuck", alert.Name);
        Assert.AreEqual(99.0, alert.CorePercent, 1e-9);
    }

    [TestMethod]
    public void MeasurementJitterBelow100_StillCounts_ButLowerUseDoesNot()
    {
        ProcessCpuAlertTracker tracker = Tracker();
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, Snapshot(P(1, "a", 95)), 15).Level, "閾値ちょうどは含む");
        tracker = Tracker();
        Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(P(1, "a", 94.9)), 60).Level, "1 コア分の 95% 未満は張り付きとみなさない");
    }

    [TestMethod]
    public void MultiThreadedLoad_AboveOneCore_Counts_AndTotal90PercentIsCovered()
    {
        // 全体の 90% = 1 コア分の 1440%（16 スレッド）。1 コア分の基準を超えるので、当然警告になる。
        ProcessCpuAlertTracker tracker = Tracker();
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, Snapshot(P(1, "build", 1440)), 15).Level);
    }

    [TestMethod]
    public void ADipBelowThreshold_BeforeAlerting_RestartsTheCount()
    {
        ProcessCpuAlertTracker tracker = Tracker();
        Run(tracker, Snapshot(P(1, "a", 99)), 14);
        Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(P(1, "a", 50)), 1).Level);
        Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(P(1, "a", 99)), 14).Level, "数え直し");
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, Snapshot(P(1, "a", 99)), 1).Level);
    }

    [TestMethod]
    public void OnceAlerting_HoldsUntilBelowEightyPercentOfTheThreshold()
    {
        ProcessCpuAlertTracker tracker = Tracker();
        Run(tracker, Snapshot(P(1, "a", 99)), 15);
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, Snapshot(P(1, "a", 80)), 3).Level, "閾値の 80%（76）以上なら維持する");
        Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(P(1, "a", 75)), 1).Level, "76 未満で解除");
        Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(P(1, "a", 99)), 14).Level, "解除後は 30 秒数え直す");
    }

    [TestMethod]
    public void ProcessExitsOrLeavesTheTop_Clears_AndPidReuseDoesNotInheritTheCount()
    {
        ProcessCpuAlertTracker tracker = Tracker();
        Run(tracker, Snapshot(P(1, "a", 99)), 15);
        Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(P(2, "b", 3)), 1).Level, "上位から外れたら解除");

        tracker = Tracker();
        Run(tracker, Snapshot(P(1, "a", 99)), 14);
        // 同じ PID に別の名前のプロセス: 継続を引き継がない。
        Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(P(1, "other", 99)), 1).Level);
    }

    [TestMethod]
    public void ReportsTheLongestPeggedProcess()
    {
        ProcessCpuAlertTracker tracker = Tracker();
        Run(tracker, Snapshot(P(1, "first", 99)), 8);
        ProcessAlert alert = Run(tracker, Snapshot(P(1, "first", 99), P(2, "second", 99)), 8);
        Assert.AreEqual(AlertLevel.Caution, alert.Level);
        Assert.AreEqual(1, alert.Pid);
    }

    [TestMethod]
    public void LongGap_DropsTheCount()
    {
        ProcessCpuAlertTracker tracker = Tracker();
        Run(tracker, Snapshot(P(1, "a", 99)), 14);
        Assert.AreEqual(AlertLevel.None, tracker.Update(Snapshot(P(1, "a", 99)), TimeSpan.FromMinutes(10)).Alert.Level);
        Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(P(1, "a", 99)), 14).Level);
    }

    [TestMethod]
    public void Settings_ChangeThresholdAndDuration()
    {
        AlertThresholdSet t = AlertThresholdSet.FromOverrides(new AlertThresholdOverrides
        {
            ProcessCpu = new ProcessCpuOverride { CorePercent = 200, Seconds = 10 },
        });
        Assert.AreEqual(200.0, t.ProcessCpuCorePercent);
        Assert.AreEqual(TimeSpan.FromSeconds(10), t.ProcessCpuDuration);

        ProcessCpuAlertTracker tracker = Tracker(t);
        Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(P(1, "a", 150)), 30).Level, "1 コア分の 150% は 200% 未満");
        Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(P(2, "b", 250)), 4).Level);
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, Snapshot(P(2, "b", 250)), 1).Level, "10 秒");
    }

    [TestMethod]
    public void Disabled_NeverWarns_AndKeepsTheSnapshot()
    {
        AlertThresholdSet t = AlertThresholdSet.FromOverrides(new AlertThresholdOverrides { ProcessCpu = new ProcessCpuOverride { Enabled = false } });
        Assert.IsFalse(t.ProcessCpuAlertEnabled);
        ProcessCpuAlertTracker tracker = Tracker(t);
        ProcessSnapshot busy = Snapshot(P(1, "a", 99));
        Assert.AreEqual(busy, tracker.Update(busy, Interval));
        Assert.AreEqual(AlertLevel.None, Run(tracker, busy, 100).Level);
    }

    [TestMethod]
    public void SettingsAreRounded()
    {
        AlertThresholdSet t = AlertThresholdSet.FromOverrides(new AlertThresholdOverrides
        {
            ProcessCpu = new ProcessCpuOverride { CorePercent = 1, Seconds = 1 },
        });
        Assert.AreEqual(10.0, t.ProcessCpuCorePercent);
        Assert.AreEqual(TimeSpan.FromSeconds(5), t.ProcessCpuDuration);
        t = AlertThresholdSet.FromOverrides(new AlertThresholdOverrides
        {
            ProcessCpu = new ProcessCpuOverride { CorePercent = double.NaN, Seconds = 99999 },
        });
        Assert.AreEqual(95.0, t.ProcessCpuCorePercent);
        Assert.AreEqual(TimeSpan.FromSeconds(3600), t.ProcessCpuDuration);
        Assert.IsTrue(AlertThresholdSet.Default.ProcessCpuAlertEnabled);
        Assert.IsTrue(AlertThresholdSet.Default.NetworkLinkAlertEnabled);
    }

    [TestMethod]
    public void SteadyState_DoesNotAllocate()
    {
        ProcessCpuAlertTracker tracker = Tracker();
        ProcessSnapshot busy = Snapshot(P(10, "stuck", 99), P(11, "idle", 1), P(12, "x", 30));
        for (int i = 0; i < 40; i++)
        {
            tracker.Update(busy, Interval);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++)
        {
            tracker.Update(busy, Interval);
        }

        Assert.AreEqual(0, GC.GetAllocatedBytesForCurrentThread() - before, "張り付き中の定常の更新で確保しない");

        ProcessSnapshot idle = Snapshot(P(11, "idle", 1));
        for (int i = 0; i < 10; i++)
        {
            tracker.Update(idle, Interval);
        }

        before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++)
        {
            tracker.Update(idle, Interval);
        }

        Assert.AreEqual(0, GC.GetAllocatedBytesForCurrentThread() - before, "正常のときも確保しない");
    }
}
