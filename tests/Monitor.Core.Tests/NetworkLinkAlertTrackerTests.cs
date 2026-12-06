using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Core.Alerts;
using Monitor.Core.Models;

namespace Monitor.Core.Tests;

/// <summary>B-12: ネットワークのリンク切断。物理のアダプターが落ちたときだけ警告し、仮想・もともと切断・別の物理アダプターが残る場合は警告しない。</summary>
[TestClass]
public sealed class NetworkLinkAlertTrackerTests
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private static NetworkInterfaceSnapshot Nic(string name, bool physical, double rx = 0, double tx = 0) =>
        new(name, name, 1_000_000_000, rx, tx, true, physical);

    private static NetworkSnapshot Snapshot(params NetworkInterfaceSnapshot[] nics) =>
        NetworkSnapshot.Empty with { Interfaces = nics };

    private static AlertLevel Run(NetworkLinkAlertTracker tracker, NetworkSnapshot snapshot, int seconds = 1)
    {
        AlertLevel level = AlertLevel.None;
        for (int i = 0; i < seconds; i++)
        {
            level = tracker.Update(snapshot, Second);
        }

        return level;
    }

    [TestMethod]
    public void PhysicalAdapterLost_RaisesCautionOnlyAfterThreeSecondsOfObservedDowntime_AndClearsWhenItReturns()
    {
        var tracker = new NetworkLinkAlertTracker();
        Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(Nic("Ethernet", true, 100, 100)), 5));

        // 最初の切断の観測が起点（0 秒）。1 秒間隔で観測が 0・1・2 秒の 3 回ではまだ警告しない（回帰: 3 サンプルで発報していた）。
        Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(), 3), "切断を観測してから 2 秒");
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, Snapshot()), "3 秒");
        Assert.AreEqual("Ethernet", tracker.LastInUse);
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, Snapshot(), 30), "切断中は警告を保つ");

        Assert.AreEqual(AlertLevel.None, tracker.Update(Snapshot(Nic("Ethernet", true)), Second));
    }

    [TestMethod]
    public void UnevenSampleIntervals_AreCountedInElapsedTime_NotInSamples()
    {
        var tracker = new NetworkLinkAlertTracker();
        Run(tracker, Snapshot(Nic("Wi-Fi", true)));
        TimeSpan ms(int v) => TimeSpan.FromMilliseconds(v);
        Assert.AreEqual(AlertLevel.None, tracker.Update(Snapshot(), ms(100)), "起点");
        Assert.AreEqual(AlertLevel.None, tracker.Update(Snapshot(), ms(100)));
        Assert.AreEqual(AlertLevel.None, tracker.Update(Snapshot(), ms(100)));
        Assert.AreEqual(AlertLevel.None, tracker.Update(Snapshot(), ms(100)), "サンプル数が多くても 0.3 秒しか経っていない");
        Assert.AreEqual(AlertLevel.None, tracker.Update(Snapshot(), ms(2600)), "計 2.9 秒");
        Assert.AreEqual(AlertLevel.Caution, tracker.Update(Snapshot(), ms(100)), "計 3.0 秒");
    }

    [TestMethod]
    public void ShortGlitch_DoesNotWarn()
    {
        var tracker = new NetworkLinkAlertTracker();
        Run(tracker, Snapshot(Nic("Wi-Fi", true)));
        for (int round = 0; round < 5; round++)
        {
            Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(), 3));
            Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(Nic("Wi-Fi", true))));
        }
    }

    [TestMethod]
    public void NeverConnectedAdapters_AndEmptyStart_NeverWarn()
    {
        var tracker = new NetworkLinkAlertTracker();
        Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(), 60), "起動時から物理アダプターがなければ警告しない");
        Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(Nic("vEthernet", false)), 60));
    }

    [TestMethod]
    public void VirtualAdaptersComingAndGoing_DoNotWarn()
    {
        var tracker = new NetworkLinkAlertTracker();
        Run(tracker, Snapshot(Nic("Ethernet", true, 50), Nic("VPN", false, 10_000)), 3);
        Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(Nic("Ethernet", true, 50)), 10));
        // 物理のアダプターが落ちて、仮想のアダプターだけが残った（Hyper-V のスイッチなど）: 通信できないので警告する。
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, Snapshot(Nic("vEthernet", false, 10)), 4));
    }

    [TestMethod]
    public void FailoverToAnotherPhysicalAdapter_DoesNotWarn()
    {
        var tracker = new NetworkLinkAlertTracker();
        Run(tracker, Snapshot(Nic("Ethernet", true, 1000), Nic("Wi-Fi", true, 10)), 3);
        Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(Nic("Wi-Fi", true, 10)), 10), "使っていた有線が落ちても Wi-Fi が残る");
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, Snapshot(), 4), "最後の物理アダプターが落ちたら警告する");
        Assert.AreEqual("Wi-Fi", tracker.LastInUse, "最後に使っていたアダプターを示す");
    }

    [TestMethod]
    public void SleepWithTheCableUnplugged_WarnsAfterResume()
    {
        // 回帰: 長い空白で「使っていた物理アダプターがあった」事実まで捨てていたので、スリープ中の抜線を警告できなかった。
        var tracker = new NetworkLinkAlertTracker();
        Run(tracker, Snapshot(Nic("Ethernet", true)), 3);
        Assert.AreEqual(AlertLevel.None, tracker.Update(Snapshot(), TimeSpan.FromMinutes(30)), "復帰直後が観測の起点");
        Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(), 2));
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, Snapshot(), 1), "復帰してから 3 秒切断のまま");
    }

    [TestMethod]
    public void Gap_ResetsOnlyTheObservationTime()
    {
        var tracker = new NetworkLinkAlertTracker();
        Run(tracker, Snapshot(Nic("Ethernet", true)), 2);
        Run(tracker, Snapshot(), 2); // 1 秒だけ経過
        tracker.Update(Snapshot(), TimeSpan.FromMinutes(5)); // 空白: 数え直し
        Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(), 2), "空白の前の分は引き継がない");
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, Snapshot(), 1));
    }

    [TestMethod]
    public void Gap_WhileWarning_KeepsTheWarning_AndResumeWithTheLinkUpClearsIt()
    {
        var tracker = new NetworkLinkAlertTracker();
        Run(tracker, Snapshot(Nic("Ethernet", true)), 2);
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, Snapshot(), 4));
        Assert.AreEqual(AlertLevel.Caution, tracker.Update(Snapshot(), TimeSpan.FromMinutes(5)), "まだ切断のまま。解除として記録しない");
        Assert.AreEqual(AlertLevel.None, tracker.Update(Snapshot(Nic("Ethernet", true)), TimeSpan.FromMinutes(5)), "復帰後に Up なら解除する");
    }

    [TestMethod]
    public void Invalidate_AfterAFailedSample_RestartsTheObservation()
    {
        // 回帰: 取得失敗をはさんで切断を続けて数え、発報していた。
        var tracker = new NetworkLinkAlertTracker();
        Run(tracker, Snapshot(Nic("Ethernet", true)), 2);
        Run(tracker, Snapshot(), 3); // 2 秒観測
        tracker.Invalidate();
        Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(), 3), "失敗後の観測は新しく 3 秒数える");
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, Snapshot(), 1));

        tracker.Invalidate();
        Assert.AreEqual(AlertLevel.Caution, tracker.Level, "発報済みの警告は保つ");
    }

    [TestMethod]
    public void Disabled_NeverWarns()
    {
        AlertThresholdSet t = AlertThresholdSet.FromOverrides(new AlertThresholdOverrides { NetworkLink = new NetworkLinkOverride { Enabled = false } });
        var tracker = new NetworkLinkAlertTracker(t);
        Run(tracker, Snapshot(Nic("Ethernet", true)), 3);
        Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(), 10));
    }

    [TestMethod]
    public void Update_DoesNotAllocate()
    {
        var tracker = new NetworkLinkAlertTracker();
        NetworkSnapshot up = Snapshot(Nic("Ethernet", true, 5), Nic("VPN", false, 1), Nic("Wi-Fi", true, 1));
        NetworkSnapshot down = Snapshot();
        for (int i = 0; i < 10; i++)
        {
            tracker.Update(up, Second);
            tracker.Update(down, Second);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++)
        {
            tracker.Update(i % 7 < 5 ? up : down, Second);
        }

        Assert.AreEqual(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
