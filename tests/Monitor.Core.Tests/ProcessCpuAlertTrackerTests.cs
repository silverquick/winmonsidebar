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

    private static readonly AlertThresholdSet Enabled = AlertThresholdSet.FromOverrides(
        new AlertThresholdOverrides { ProcessCpu = new ProcessCpuOverride { Enabled = true } });

    private static ProcessCpuAlertTracker Tracker(AlertThresholdSet? t = null) => new(t ?? Enabled, Cores);

    private static AlertLevel Run(ProcessCpuAlertTracker tracker, ProcessInfo[] top, int samples, ProcessInfo[]? extra = null)
    {
        AlertLevel level = AlertLevel.None;
        for (int i = 0; i < samples; i++)
        {
            level = tracker.Update(top, extra, Interval);
        }

        return level;
    }

    private static ProcessInfo[] L(params ProcessInfo[] processes) => processes;

    [TestMethod]
    public void DisabledByDefault()
    {
        Assert.IsFalse(AlertThresholdSet.Default.ProcessCpuAlertEnabled, "既定は無効（折りたたみ中の計測を増やさない）");
        Assert.AreEqual(0.0, AlertThresholdSet.Default.ProcessCpuReleaseTotalPercent(16), "無効ならプロバイダは候補を集めない");
        Assert.AreEqual(AlertLevel.None, Run(new ProcessCpuAlertTracker(null, Cores), L(P(1, "a", 99)), 100));
    }

    [TestMethod]
    public void OneCorePegged_For30Seconds_RaisesCaution()
    {
        ProcessCpuAlertTracker tracker = Tracker();
        ProcessInfo[] busy = L(P(10, "stuck", 99), P(11, "idle", 1));
        Assert.AreEqual(AlertLevel.None, Run(tracker, busy, 14), "28 秒");
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, busy, 1), "30 秒");
        Assert.AreEqual(10, tracker.Current!.Pid);
        Assert.AreEqual("stuck", tracker.Current.Name);
        Assert.AreEqual(99.0, tracker.Current.CorePercent, 1e-9);
    }

    [TestMethod]
    public void Threshold_IsInclusive_AndLowerUseDoesNotCount()
    {
        Assert.AreEqual(AlertLevel.Caution, Run(Tracker(), L(P(1, "a", 95)), 15));
        Assert.AreEqual(AlertLevel.None, Run(Tracker(), L(P(1, "a", 94.9)), 60));
    }

    [TestMethod]
    public void MultiThreadedLoad_AboveOneCore_Counts()
    {
        Assert.AreEqual(AlertLevel.Caution, Run(Tracker(), L(P(1, "build", 1440)), 15), "全体の 90% も 1 コア分の基準に含まれる");
    }

    [TestMethod]
    public void ADipBelowThreshold_BeforeAlerting_RestartsTheCount()
    {
        ProcessCpuAlertTracker tracker = Tracker();
        Run(tracker, L(P(1, "a", 99)), 14);
        Assert.AreEqual(AlertLevel.None, Run(tracker, L(P(1, "a", 50)), 1));
        Assert.AreEqual(AlertLevel.None, Run(tracker, L(P(1, "a", 99)), 14), "数え直し");
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, L(P(1, "a", 99)), 1));
    }

    [TestMethod]
    public void OnceAlerting_HoldsUntilBelowEightyPercentOfTheThreshold()
    {
        ProcessCpuAlertTracker tracker = Tracker();
        Run(tracker, L(P(1, "a", 99)), 15);
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, L(P(1, "a", 80)), 3), "閾値の 80%（76）以上なら維持する");
        Assert.AreEqual(AlertLevel.None, Run(tracker, L(P(1, "a", 75)), 1), "76 未満で解除");
        Assert.AreEqual(AlertLevel.None, Run(tracker, L(P(1, "a", 99)), 14), "解除後は 30 秒数え直す");
        Assert.IsNull(tracker.Current);
    }

    [TestMethod]
    public void ProcessExits_Clears_AndPidReuseDoesNotInheritTheCount()
    {
        ProcessCpuAlertTracker tracker = Tracker();
        Run(tracker, L(P(1, "a", 99)), 15);
        Assert.AreEqual(AlertLevel.None, Run(tracker, L(P(2, "b", 3)), 1), "どこにも見えなくなったら解除");

        tracker = Tracker();
        Run(tracker, L(P(1, "a", 99)), 14);
        Assert.AreEqual(AlertLevel.None, Run(tracker, L(P(1, "other", 99)), 1), "同じ PID の別の名前は継続を引き継がない");
    }

    [TestMethod]
    public void ProcessOutsideTheTopK_IsStillTracked()
    {
        // 回帰: 表示の上位 K 件（K=1）から外れた張り付きのプロセスを見失い、継続も警告も消えていた。
        ProcessCpuAlertTracker tracker = Tracker();
        ProcessInfo loop = P(1, "loop", 99);
        ProcessInfo build = P(2, "build", 1200);
        Run(tracker, L(loop), 14);
        // 並列ビルドが上位になり、loop は K の外（extra）に出る。解除の下限以上を使い続けている。
        Assert.AreEqual(AlertLevel.Caution, tracker.Update(L(build), L(loop), Interval), "28 + 2 秒で loop は発報する");
        Assert.AreEqual(1, tracker.Current!.Pid);
        // 発報済みの loop が K の外にいる間も解除しない。
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, L(build), 5, L(loop)));
        // 候補からも消えたら解除する。
        Assert.AreEqual(AlertLevel.None, Run(tracker, L(build), 1));
    }

    [TestMethod]
    public void ReportsTheLongestPeggedProcess()
    {
        ProcessCpuAlertTracker tracker = Tracker();
        Run(tracker, L(P(1, "first", 99)), 8);
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, L(P(1, "first", 99), P(2, "second", 99)), 8));
        Assert.AreEqual(1, tracker.Current!.Pid);
    }

    [TestMethod]
    public void Invalidate_DropsTheUnalertedCount_ButKeepsAnAlert()
    {
        // 回帰: 取得失敗をはさんで高負荷を継続と数えていた。
        ProcessCpuAlertTracker tracker = Tracker();
        Run(tracker, L(P(1, "a", 99)), 14);
        tracker.Invalidate();
        Assert.AreEqual(AlertLevel.None, Run(tracker, L(P(1, "a", 99)), 15), "失敗の前の 28 秒は引き継がず、回復の最初の 1 回は数えない");
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, L(P(1, "a", 99)), 1));
        tracker.Invalidate();
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, L(P(1, "a", 99)), 1), "発報済みは保つ");
    }

    [TestMethod]
    public void LongGap_DropsTheCount()
    {
        ProcessCpuAlertTracker tracker = Tracker();
        Run(tracker, L(P(1, "a", 99)), 14);
        Assert.AreEqual(AlertLevel.None, tracker.Update(L(P(1, "a", 99)), null, TimeSpan.FromMinutes(10)));
        Assert.AreEqual(AlertLevel.None, Run(tracker, L(P(1, "a", 99)), 14));
    }

    [TestMethod]
    public void Settings_ChangeThresholdAndDuration_AndAreRounded()
    {
        AlertThresholdSet t = AlertThresholdSet.FromOverrides(new AlertThresholdOverrides
        {
            ProcessCpu = new ProcessCpuOverride { Enabled = true, CorePercent = 200, Seconds = 10 },
        });
        Assert.AreEqual(200.0, t.ProcessCpuCorePercent);
        Assert.AreEqual(TimeSpan.FromSeconds(10), t.ProcessCpuDuration);
        Assert.AreEqual(200.0 * 0.8 / 16, t.ProcessCpuReleaseTotalPercent(16), 1e-9);

        ProcessCpuAlertTracker tracker = Tracker(t);
        Assert.AreEqual(AlertLevel.None, Run(tracker, L(P(1, "a", 150)), 30), "1 コア分の 150% は 200% 未満");
        Assert.AreEqual(AlertLevel.None, Run(tracker, L(P(2, "b", 250)), 4));
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, L(P(2, "b", 250)), 1), "10 秒");

        t = AlertThresholdSet.FromOverrides(new AlertThresholdOverrides { ProcessCpu = new ProcessCpuOverride { CorePercent = 1, Seconds = 1 } });
        Assert.AreEqual(10.0, t.ProcessCpuCorePercent);
        Assert.AreEqual(TimeSpan.FromSeconds(5), t.ProcessCpuDuration);
        t = AlertThresholdSet.FromOverrides(new AlertThresholdOverrides { ProcessCpu = new ProcessCpuOverride { CorePercent = double.NaN, Seconds = 99999 } });
        Assert.AreEqual(95.0, t.ProcessCpuCorePercent);
        Assert.AreEqual(TimeSpan.FromSeconds(3600), t.ProcessCpuDuration);
        Assert.IsTrue(AlertThresholdSet.Default.NetworkLinkAlertEnabled);
    }

    [TestMethod]
    public void SteadyState_DoesNotAllocate()
    {
        ProcessCpuAlertTracker tracker = Tracker();
        ProcessInfo[] busy = L(P(10, "stuck", 99), P(11, "idle", 1), P(12, "x", 30));
        ProcessInfo[] extra = L(P(13, "loop", 99));
        for (int i = 0; i < 40; i++)
        {
            tracker.Update(busy, extra, Interval);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++)
        {
            tracker.Update(busy, extra, Interval);
        }

        Assert.AreEqual(0, GC.GetAllocatedBytesForCurrentThread() - before, "張り付き中の定常の更新で確保しない");

        ProcessInfo[] idle = L(P(11, "idle", 1));
        for (int i = 0; i < 10; i++)
        {
            tracker.Update(idle, null, Interval);
        }

        before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++)
        {
            tracker.Update(idle, null, Interval);
        }

        Assert.AreEqual(0, GC.GetAllocatedBytesForCurrentThread() - before, "正常のときも確保しない");
    }

    [TestMethod]
    public void FirstSampleAfterAGap_IsAnAverageOverTheGap_AndDoesNotStartANewCount()
    {
        // 回帰: 欠測をはさんだ最初の平均（直前の区間を単独では判定できない）を、新しい継続に足して 28 秒で発報していた。
        ProcessCpuAlertTracker tracker = Tracker();
        tracker.Invalidate();
        Assert.AreEqual(AlertLevel.None, Run(tracker, L(P(1, "a", 99)), 15), "回復の平均 + 続く 28 秒でも発報しない");
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, L(P(1, "a", 99)), 1), "両端がそろった区間から 30 秒");
    }

    [TestMethod]
    public void FirstSampleAfterAGap_DoesNotDisturbAnAlertingProcess()
    {
        ProcessCpuAlertTracker tracker = Tracker();
        Run(tracker, L(P(1, "a", 99)), 15);
        tracker.Invalidate();
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, L(P(1, "a", 99)), 1));
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, L(P(1, "a", 99)), 3));
    }

    [TestMethod]
    public void Current_IsAnImmutableValue_ReplacedOnlyWhenTheTargetOrUsageMoves()
    {
        ProcessCpuAlertTracker tracker = Tracker();
        Run(tracker, L(P(1, "a", 99)), 15);
        ProcessAlertInfo first = tracker.Current!;
        Run(tracker, L(P(1, "a", 99)), 3);
        Assert.AreSame(first, tracker.Current, "同じ対象・同じ使用率なら作り直さない");
        Run(tracker, L(P(1, "a", 90)), 1);
        Assert.AreNotSame(first, tracker.Current);
        Assert.AreEqual(99.0, first.CorePercent, 1e-9, "渡した値は後から変わらない");
    }
}
