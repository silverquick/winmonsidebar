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

    /// <summary>予約した反映（UI スレッドに積んだ合図のメッセージ）を実行させる。</summary>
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

    /// <summary>予約済みの間の公開では、購読側（Hub のスレッド）は確保しない。</summary>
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

    /// <summary>
    /// 公開のたびに予約して反映する通常の経路（別スレッドから公開し、UI スレッドが 1 件ずつ反映する）で、1 回あたりの確保を
    /// 公開側と UI 側で合わせて測る（B-14 のレビュー指摘）。公開側は、購読なしの Hub と同じ（予約の <c>PostMessage</c> は確保しない。
    /// 以前の <c>Dispatcher.BeginInvoke</c> は 1 回 約 360 B）。UI 側は、合図の受け取り・時計の文字列・値の変わらない反映だけで、
    /// 以前の 1 秒ごとのタイマーの発火（約 540〜580 B）より小さい。
    /// </summary>
    [STATestMethod]
    public void ScheduledPublish_PublishAndUiSides_AllocateLessThanTheOldTimerTick()
    {
        const int warm = MetricsHistory.DefaultCapacity + 10, measured = 30; // 履歴を満たしてから測る（スパークラインの配列が満杯の長さになる）
        static MetricsSnapshot Same(int i) => Snapshot(i) with { Cpu = CpuSnapshot.Empty with { TotalUsagePercent = 10 } };

        long alonePublish = 0;
        var alone = MetricsHub.CreateForTest();
        var aloneThread = new Thread(() =>
        {
            for (int i = 0; i < warm + measured; i++)
            {
                long a = GC.GetAllocatedBytesForCurrentThread();
                alone.PublishSnapshotForTest(Same(i));
                if (i >= warm) alonePublish += GC.GetAllocatedBytesForCurrentThread() - a;
            }
        });
        aloneThread.Start();
        aloneThread.Join();

        (MetricsHub hub, SidebarViewModel vm, List<MetricsSnapshot> applied) = Create();
        using (vm)
        {
            var appliedSignal = new SemaphoreSlim(0);
            long uiStart = 0, uiEnd = 0;
            vm.SnapshotAppliedForTest = s =>
            {
                applied.Add(s);
                if (applied.Count == warm) uiStart = GC.GetAllocatedBytesForCurrentThread();
                if (applied.Count == warm + measured) uiEnd = GC.GetAllocatedBytesForCurrentThread();
                appliedSignal.Release();
            };

            long publish = 0;
            bool timedOut = false;
            var frame = new DispatcherFrame();
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            var thread = new Thread(() =>
            {
                for (int i = 0; i < warm + measured && !timedOut; i++)
                {
                    long a = GC.GetAllocatedBytesForCurrentThread();
                    hub.PublishSnapshotForTest(Same(i));
                    if (i >= warm) publish += GC.GetAllocatedBytesForCurrentThread() - a;
                    timedOut = !appliedSignal.Wait(TimeSpan.FromSeconds(5)); // UI が 1 件ずつ反映してから次を公開する
                }

                dispatcher.BeginInvoke(() => frame.Continue = false);
            });
            thread.Start();
            Dispatcher.PushFrame(frame);
            thread.Join();

            Assert.IsFalse(timedOut, "予約した反映が実行されなかった");
            Assert.AreEqual(warm + measured, applied.Count);
            long publishPerCycle = publish / measured;
            long alonePerCycle = alonePublish / measured;
            long uiPerCycle = (uiEnd - uiStart) / measured; // 開始（warm 回目の反映）と終了（warm + measured 回目）の間は measured 回
            Assert.IsTrue(publishPerCycle <= alonePerCycle + 8, $"公開側: 購読ありで {publishPerCycle} B/回、購読なしで {alonePerCycle} B/回");
            Assert.IsTrue(uiPerCycle < 400, $"UI 側: {uiPerCycle} B/回（上限 400 B）");
        }
    }

    /// <summary>UI スレッドの合図を送れない（破棄後に購読デリゲートが呼ばれた）とき、予約中のフラグを残さない。</summary>
    [STATestMethod]
    public void HistoryAppended_AfterDispose_DoesNotLeaveThePendingFlag()
    {
        (MetricsHub hub, SidebarViewModel vm, List<MetricsSnapshot> applied) = Create();
        var handler = (Action)typeof(SidebarViewModel)
            .GetField("_historyAppendedHandler", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(vm)!;
        vm.Dispose();

        handler(); // 破棄の前に取り出された購読デリゲートが、破棄の直後に呼ばれた
        int pending = (int)typeof(SidebarViewModel)
            .GetField("_applyPending", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(vm)!;

        Assert.AreEqual(0, pending);
        RunScheduled();
        Assert.AreEqual(0, applied.Count);
    }

    /// <summary><see cref="MetricsHub.HistoryAppended"/> は、履歴を進めた公開（fast レーン）でだけ、その公開のあとに出る。
    /// ほかのレーンの公開が、fast の公開の代わりに予約を取ることはない（B-14 のレビュー指摘）。</summary>
    [TestMethod]
    public void HistoryAppended_FiresOnlyForPublishesThatAdvanceTheHistory()
    {
        var hub = MetricsHub.CreateForTest();
        var order = new List<string>();
        hub.SnapshotAvailable += _ => order.Add("snapshot");
        hub.HistoryAppended += () => order.Add("history");

        hub.PublishSnapshotForTest(Snapshot(1), appendHistory: false);
        hub.PublishSnapshotForTest(Snapshot(2));
        hub.PublishSnapshotForTest(Snapshot(3), appendHistory: false);

        CollectionAssert.AreEqual(new[] { "snapshot", "snapshot", "history", "snapshot" }, order);
    }

    private static int PendingFlag(SidebarViewModel vm) => (int)typeof(SidebarViewModel)
        .GetField("_applyPending", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
        .GetValue(vm)!;

    private static UiThreadSignal Signal(SidebarViewModel vm) => (UiThreadSignal)typeof(SidebarViewModel)
        .GetField("_applySignal", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
        .GetValue(vm)!;

    /// <summary>合図を積んだあと、受け取る前に破棄しても、予約中のフラグを残さない（積んだ合図はウィンドウと一緒に捨てられる）。</summary>
    [STATestMethod]
    public void Dispose_WithASignalAlreadyPosted_ClearsThePendingFlag()
    {
        (MetricsHub hub, SidebarViewModel vm, List<MetricsSnapshot> applied) = Create();
        hub.PublishSnapshotForTest(Snapshot(1));
        Assert.AreEqual(1, PendingFlag(vm), "合図を積んで予約中");

        vm.Dispose();

        Assert.AreEqual(0, PendingFlag(vm));
        Assert.IsFalse(Signal(vm).IsValid);
        RunScheduled();
        Assert.AreEqual(0, applied.Count);
    }

    /// <summary>
    /// VM を破棄する前に Dispatcher が終了しても、終了の開始でハンドルを無効にし、破棄済みの（再利用されうる）ハンドルへは送らない。
    /// 積んであった合図の予約中のフラグも下ろす。終了のあとの公開は送らずに戻る（B-14 の再レビュー指摘）。
    /// </summary>
    [TestMethod]
    public void DispatcherShutdown_InvalidatesTheHandle_AndLaterPublishesDoNotPost()
    {
        var hub = MetricsHub.CreateForTest();
        SidebarViewModel? vm = null;
        Exception? failure = null;
        int pendingAfterShutdown = -1;
        bool validAfterShutdown = true;
        var thread = new Thread(() =>
        {
            try
            {
                vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, new AppSettings(), _ => { });
                hub.PublishSnapshotForTest(Snapshot(1)); // 合図を積んだまま終了する
                Dispatcher.CurrentDispatcher.InvokeShutdown();
                pendingAfterShutdown = PendingFlag(vm);
                validAfterShutdown = Signal(vm).IsValid;
                hub.PublishSnapshotForTest(Snapshot(2)); // 終了のあと、破棄の前の公開
                pendingAfterShutdown |= PendingFlag(vm);
                vm.Dispose(); // 終了のあとの破棄でも例外を出さない
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.IsNull(failure, failure?.ToString());
        Assert.AreEqual(0, pendingAfterShutdown, "終了で捨てられた合図の予約中のフラグを下ろす");
        Assert.IsFalse(validAfterShutdown, "終了の開始でハンドルを無効にする");

        // ハンドルが無効なので、どのスレッドからでも PostMessage を呼ばずに false を返す。
        Assert.IsFalse(Signal(vm!).Post());
    }
}
