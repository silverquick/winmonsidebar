using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.App.Settings;
using Monitor.App.ViewModels;
using Monitor.Core;
using Monitor.Core.Models;

namespace Monitor.App.Tests;

/// <summary>
/// B-14: 画面の更新を、1 秒ごとのタイマーでの確認から Hub の公開に合わせた予約に変えた。
/// 履歴を進めた公開（fast レーン）だけで UI スレッドへの反映を予約し、予約中の公開は合体させ、
/// ほかのレーンの公開は次の fast の公開で一緒に反映する。公開が途切れたときは時計のタイマーが見張りとして反映する。
/// </summary>
[TestClass]
public sealed class B14PublishDrivenUpdateTests
{
    private static MetricsSnapshot Snapshot(int second, double cpuUsage = 10.0) =>
        new(
            Timestamp: DateTimeOffset.UnixEpoch.AddSeconds(1_000 + second),
            Cpu: CpuSnapshot.Empty with { TotalUsagePercent = cpuUsage },
            Memory: MemorySnapshot.Empty,
            Disk: DiskSnapshot.Empty,
            Network: NetworkSnapshot.Empty,
            Gpu: GpuSnapshot.Empty,
            Processes: ProcessSnapshot.Empty,
            Thermal: ThermalSnapshot.Empty,
            Volumes: Array.Empty<VolumeSnapshot>());

    private static (MetricsHub Hub, SidebarViewModel Vm, List<MetricsSnapshot> Applied) Create()
    {
        var hub = MetricsHub.CreateForTest();
        var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, new AppSettings(), _ => { });
        var applied = new List<MetricsSnapshot>();
        vm.SnapshotAppliedForTest = applied.Add;
        return (hub, vm, applied);
    }

    /// <summary>予約した反映（Background）を実行させる。ContextIdle は Background より低いので、その前に予約が走る。</summary>
    private static void RunScheduled() => Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.ContextIdle);

    private static void Pump(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var stop = new DispatcherTimer(DispatcherPriority.Send) { Interval = duration };
        stop.Tick += (_, _) => { stop.Stop(); frame.Continue = false; };
        stop.Start();
        Dispatcher.PushFrame(frame);
    }

    [STATestMethod]
    public void FastPublish_IsAppliedWithoutWaitingForTheTimer()
    {
        (MetricsHub hub, SidebarViewModel vm, List<MetricsSnapshot> applied) = Create();
        using (vm)
        {
            hub.PublishSnapshotForTest(Snapshot(1, cpuUsage: 42));
            MetricsSnapshot published = hub.Latest!;
            Assert.AreEqual(0, applied.Count, "公開したスレッドでは反映せず、UI スレッドへ予約するだけ");

            RunScheduled();

            Assert.AreEqual(1, applied.Count);
            Assert.AreSame(published, applied[0]);
            Assert.AreEqual("42%", vm.Cpu.UsageText);
        }
    }

    [STATestMethod]
    public void PublishesWhileTheUiIsBusy_AreCoalescedIntoOneApplyOfTheLatest()
    {
        (MetricsHub hub, SidebarViewModel vm, List<MetricsSnapshot> applied) = Create();
        using (vm)
        {
            // UI が詰まって予約が実行されない間に、5 回公開する。キューに溜めず、最新の 1 回だけを反映する。
            for (int i = 1; i <= 5; i++)
            {
                hub.PublishSnapshotForTest(Snapshot(i, cpuUsage: i * 10));
            }

            RunScheduled();
            RunScheduled();

            Assert.AreEqual(1, applied.Count, "予約は 1 回だけ");
            Assert.AreSame(hub.Latest, applied[0]);
            Assert.AreEqual("50%", vm.Cpu.UsageText);

            // 反映のあとの公開は、次の 1 回として予約される。
            hub.PublishSnapshotForTest(Snapshot(6, cpuUsage: 60));
            RunScheduled();
            Assert.AreEqual(2, applied.Count);
            Assert.AreEqual("60%", vm.Cpu.UsageText);
        }
    }

    [STATestMethod]
    public void PublishesThatDoNotAdvanceTheHistory_AreAppliedWithTheNextFastPublish()
    {
        (MetricsHub hub, SidebarViewModel vm, List<MetricsSnapshot> applied) = Create();
        using (vm)
        {
            hub.PublishSnapshotForTest(Snapshot(1));
            RunScheduled();
            Assert.AreEqual(1, applied.Count);

            // プロセス（2 秒ごと）・温度・ボリュームのレーンの公開は履歴を進めない。単独では予約しない（タイマーのときと同じく、
            // 画面の更新は fast の公開に合わせて 1 秒に 1 回）。
            hub.PublishSnapshotForTest(Snapshot(2), appendHistory: false);
            RunScheduled();
            Assert.AreEqual(1, applied.Count);

            hub.PublishSnapshotForTest(Snapshot(3, cpuUsage: 30));
            RunScheduled();
            Assert.AreEqual(2, applied.Count);
            Assert.AreEqual("30%", vm.Cpu.UsageText);
        }
    }

    [STATestMethod]
    public void WhenFastPublishesStop_TheClockTimerAppliesTheLatestSnapshot()
    {
        (MetricsHub hub, SidebarViewModel vm, List<MetricsSnapshot> applied) = Create();
        using (vm)
        {
            hub.PublishSnapshotForTest(Snapshot(1));
            RunScheduled();
            Assert.AreEqual(1, applied.Count);

            // fast レーンが止まり、ほかのレーンだけが公開している。見張り（1.25 秒）が鳴って反映する。
            hub.PublishSnapshotForTest(Snapshot(2), appendHistory: false);
            MetricsSnapshot otherLane = hub.Latest!;
            Pump(TimeSpan.FromMilliseconds(1_600));

            Assert.AreEqual(2, applied.Count);
            Assert.AreSame(otherLane, applied[1]);
        }
    }

    [STATestMethod]
    public void WhileFastPublishesArrive_TheClockTimerDoesNotApply()
    {
        (MetricsHub hub, SidebarViewModel vm, List<MetricsSnapshot> applied) = Create();
        using (vm)
        {
            // 0.5 秒ごとに fast の公開が届く間は、見張りは延び続けて鳴らない（反映は公開の数だけ）。
            int published = 0;
            var feeder = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(500) };
            feeder.Tick += (_, _) => hub.PublishSnapshotForTest(Snapshot(++published));
            feeder.Start();
            Pump(TimeSpan.FromMilliseconds(2_700));
            feeder.Stop();
            RunScheduled();

            Assert.IsTrue(published >= 4, $"公開 {published} 回");
            Assert.AreEqual(published, applied.Count);
        }
    }

    [STATestMethod]
    public void Dispose_StopsListeningToThePublishes()
    {
        (MetricsHub hub, SidebarViewModel vm, List<MetricsSnapshot> applied) = Create();
        vm.Dispose();

        hub.PublishSnapshotForTest(Snapshot(1));
        RunScheduled();

        Assert.AreEqual(0, applied.Count);
    }

    /// <summary>予約済みの間の公開では、購読側（Hub のスレッド）は確保しない。予約するときの確保は Dispatcher の
    /// BeginInvoke と実行（約 500 B）で、以前の 1 秒ごとのタイマーの発火（約 540 B）と同程度（B-14 の計測）。</summary>
    [STATestMethod]
    public void CoalescedPublish_AddsNoAllocationToThePublishingThread()
    {
        static long PublishCost(MetricsHub hub, int startSecond)
        {
            for (int i = 0; i < 10; i++) hub.PublishSnapshotForTest(Snapshot(startSecond + i));
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 10; i < 60; i++) hub.PublishSnapshotForTest(Snapshot(startSecond + i));
            return (GC.GetAllocatedBytesForCurrentThread() - before) / 50;
        }

        var alone = MetricsHub.CreateForTest();
        long withoutSubscriber = PublishCost(alone, 0);

        (MetricsHub hub, SidebarViewModel vm, _) = Create();
        using (vm)
        {
            // 最初の公開で予約され、UI スレッドが実行しない間は予約済みのまま。
            long withSubscriber = PublishCost(hub, 0);
            Assert.IsTrue(withSubscriber <= withoutSubscriber + 8, $"購読ありで {withSubscriber} B/回、購読なしで {withoutSubscriber} B/回");
        }
    }
}
