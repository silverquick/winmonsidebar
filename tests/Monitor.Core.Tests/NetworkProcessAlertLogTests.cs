using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Core.Alerts;
using Monitor.Core.Models;

namespace Monitor.Core.Tests;

/// <summary>B-12: ネットワークとプロセスの警告の遷移も、B-13 のセクション単位の記録に入る。</summary>
[TestClass]
public sealed class NetworkProcessAlertLogTests
{
    private static readonly AlertThresholdSet Enabled = AlertThresholdSet.FromOverrides(
        new AlertThresholdOverrides { ProcessCpu = new ProcessCpuOverride { Enabled = true } });

    private static MetricsSnapshot Snapshot(
        AlertLevel link = AlertLevel.None, AlertLevel process = AlertLevel.None, MetricSources unavailable = MetricSources.None) =>
        MetricsSnapshot.Empty with { NetworkAlertLevel = link, ProcessAlertLevel = process, UnavailableSources = unavailable };

    private static AlertDetails Details(string? network = null, ProcessAlertInfo? process = null) => new(network, process);

    private static ProcessAlertInfo Info(int pid, string name, double corePercent)
    {
        var tracker = new ProcessCpuAlertTracker(Enabled, 16);
        ProcessInfo[] top = [new ProcessInfo(pid, name, corePercent / 16, 1)];
        for (int i = 0; i < 16; i++)
        {
            tracker.Update(top, null, TimeSpan.FromSeconds(2));
        }

        return tracker.Current!;
    }

    private static List<string> Run(params (MetricsSnapshot Snapshot, AlertDetails Details)[] steps)
    {
        var observer = new AlertSnapshotObserver(Enabled);
        var lines = new List<string>();
        foreach ((MetricsSnapshot s, AlertDetails d) in steps)
        {
            lines.AddRange(observer.Observe(s, d) ?? []);
        }

        return lines;
    }

    [TestMethod]
    public void NetworkLinkDown_IsRecordedOnTransitionsOnly()
    {
        List<string> lines = Run(
            (Snapshot(), Details()),
            (Snapshot(link: AlertLevel.Caution), Details("Ethernet")),
            (Snapshot(link: AlertLevel.Caution), Details("Ethernet")),
            (Snapshot(), Details("Ethernet")));
        Assert.HasCount(2, lines);
        StringAssert.Contains(lines[0], "alert: 発報 Network None→Caution");
        StringAssert.Contains(lines[0], "cause=network link down (last in use: Ethernet)");
        StringAssert.Contains(lines[1], "alert: 解除 Network Caution→None");
        StringAssert.Contains(lines[1], "Ethernet", "解除でも、最後の警告の原因を残す");
    }

    [TestMethod]
    public void NetworkRelease_KeepsTheAlertedAdapter_EvenWhenTheClearingPublishCarriesAnotherOne()
    {
        // 回帰: Ethernet の切断を解除する公開に、切り替わった先の Wi-Fi が原因として記録されていた。
        List<string> lines = Run(
            (Snapshot(link: AlertLevel.Caution), Details("Ethernet")),
            (Snapshot(link: AlertLevel.None), Details("Wi-Fi")));
        Assert.HasCount(2, lines);
        StringAssert.Contains(lines[1], "解除 Network");
        StringAssert.Contains(lines[1], "last in use: Ethernet");
        Assert.IsFalse(lines[1].Contains("Wi-Fi", StringComparison.Ordinal));
    }

    [TestMethod]
    public void ProcessCpu_IsRecordedWithTheProcess()
    {
        ProcessAlertInfo stuck = Info(4242, "stuck", 99);
        List<string> lines = Run(
            (Snapshot(), Details()), (Snapshot(process: AlertLevel.Caution), Details(null, stuck)),
            (Snapshot(process: AlertLevel.Caution), Details(null, stuck)), (Snapshot(), Details()));
        Assert.HasCount(2, lines);
        StringAssert.Contains(lines[0], "alert: 発報 Process None→Caution");
        StringAssert.Contains(lines[0], "cause=process stuck (pid 4242) sustained CPU 99% of one core");
        StringAssert.Contains(lines[1], "alert: 解除 Process Caution→None");
        StringAssert.Contains(lines[1], "stuck", "解除の公開で対象が失われても、発報の対象を記録する（回帰: cause=n/a になっていた）");
        Assert.IsFalse(lines[1].Contains("n/a", StringComparison.Ordinal));
    }

    [TestMethod]
    public void UnavailableSources_KeepThePreviousLevel()
    {
        ProcessAlertInfo p = Info(1, "p", 99);
        List<string> lines = Run(
            (Snapshot(AlertLevel.Caution, AlertLevel.Caution), Details("Wi-Fi", p)),
            (Snapshot(unavailable: MetricSources.Network | MetricSources.Processes), Details()),
            (Snapshot(AlertLevel.Caution, AlertLevel.Caution), Details("Wi-Fi", p)));
        Assert.HasCount(2, lines, "取得不能のあいだは解除せず、復帰して同じレベルなら再発報もしない");
        StringAssert.Contains(lines[0], "Network");
        StringAssert.Contains(lines[1], "Process");
    }

    [TestMethod]
    public void OtherSectionsAreUnaffected()
    {
        var observer = new AlertSnapshotObserver();
        string[]? lines = observer.Observe(MetricsSnapshot.Empty with { Cpu = CpuSnapshot.Empty with { PackageTemperatureC = 99 } });
        Assert.IsNotNull(lines);
        Assert.HasCount(1, lines);
        StringAssert.Contains(lines[0], "発報 CPU");
    }
}
