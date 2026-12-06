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
            level = tracker.Update(snapshot, Second).LinkAlertLevel;
        }

        return level;
    }

    [TestMethod]
    public void PhysicalAdapterLost_RaisesCautionAfterThreeSamples_AndClearsWhenItReturns()
    {
        var tracker = new NetworkLinkAlertTracker();
        Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(Nic("Ethernet", true, 100, 100)), 5));

        Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(), 2), "一瞬の切れ（2 サンプル）では警告しない");
        NetworkSnapshot warned = tracker.Update(Snapshot(), Second);
        Assert.AreEqual(AlertLevel.Caution, warned.LinkAlertLevel);
        Assert.AreEqual("Ethernet", warned.LinkLostName);
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, Snapshot(), 30), "切断中は警告を保つ");

        NetworkSnapshot back = tracker.Update(Snapshot(Nic("Ethernet", true)), Second);
        Assert.AreEqual(AlertLevel.None, back.LinkAlertLevel);
        Assert.IsNull(back.LinkLostName);
    }

    [TestMethod]
    public void ShortGlitch_DoesNotWarn()
    {
        var tracker = new NetworkLinkAlertTracker();
        Run(tracker, Snapshot(Nic("Wi-Fi", true)));
        for (int round = 0; round < 5; round++)
        {
            Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(), 2));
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
        // VPN だけが落ちても、物理のアダプターが残っている。
        Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(Nic("Ethernet", true, 50)), 10));
        // 物理のアダプターが落ちて、仮想のアダプターだけが残った（Hyper-V のスイッチなど）: 通信できないので警告する。
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, Snapshot(Nic("vEthernet", false, 10)), 3));
    }

    [TestMethod]
    public void FailoverToAnotherPhysicalAdapter_DoesNotWarn()
    {
        var tracker = new NetworkLinkAlertTracker();
        Run(tracker, Snapshot(Nic("Ethernet", true, 1000), Nic("Wi-Fi", true, 10)), 3);
        Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(Nic("Wi-Fi", true, 10)), 10), "使っていた有線が落ちても Wi-Fi が残る");
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, Snapshot(), 3), "最後の物理アダプターが落ちたら警告する");
        Assert.AreEqual("Wi-Fi", tracker.Update(Snapshot(), Second).LinkLostName, "最後に使っていたアダプターを示す");
    }

    [TestMethod]
    public void LongGap_ResetsTheBaseline()
    {
        var tracker = new NetworkLinkAlertTracker();
        Run(tracker, Snapshot(Nic("Ethernet", true)), 3);
        // スリープ復帰: 間隔が許容を超えたので、復帰直後の切断は警告せず、次に Up になったアダプターから数え直す。
        Assert.AreEqual(AlertLevel.None, tracker.Update(Snapshot(), TimeSpan.FromMinutes(30)).LinkAlertLevel);
        Assert.AreEqual(AlertLevel.None, Run(tracker, Snapshot(), 20));
        Run(tracker, Snapshot(Nic("Ethernet", true)), 2);
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, Snapshot(), 3));
    }

    [TestMethod]
    public void Gap_WhileWarning_ClearsTheWarning()
    {
        var tracker = new NetworkLinkAlertTracker();
        Run(tracker, Snapshot(Nic("Ethernet", true)), 2);
        Assert.AreEqual(AlertLevel.Caution, Run(tracker, Snapshot(), 3));
        Assert.AreEqual(AlertLevel.None, tracker.Update(Snapshot(), TimeSpan.FromMinutes(5)).LinkAlertLevel);
    }

    [TestMethod]
    public void Disabled_NeverWarns_AndReturnsTheSameSnapshot()
    {
        AlertThresholdSet t = AlertThresholdSet.FromOverrides(new AlertThresholdOverrides { NetworkLink = new NetworkLinkOverride { Enabled = false } });
        var tracker = new NetworkLinkAlertTracker(t);
        Run(tracker, Snapshot(Nic("Ethernet", true)), 3);
        NetworkSnapshot down = Snapshot();
        Assert.AreEqual(down, tracker.Update(down, Second));
        Assert.AreEqual(AlertLevel.None, Run(tracker, down, 10));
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
