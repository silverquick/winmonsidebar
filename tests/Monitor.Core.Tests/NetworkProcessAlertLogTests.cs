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

    private static NetworkLinkAlertTracker NetworkTracker(string name)
    {
        var tracker = new NetworkLinkAlertTracker();
        tracker.Update(NetworkSnapshot.Empty with { Interfaces = [new NetworkInterfaceSnapshot(name, name, 1, 0, 0, true, true)] }, TimeSpan.FromSeconds(1));
        return tracker;
    }

    private static ProcessCpuAlertTracker ProcessTracker(int pid, string name, double corePercent)
    {
        var tracker = new ProcessCpuAlertTracker(Enabled, 16);
        ProcessInfo[] top = [new ProcessInfo(pid, name, corePercent / 16, 1)];
        for (int i = 0; i < 16; i++)
        {
            tracker.Update(top, null, TimeSpan.FromSeconds(2));
        }

        return tracker;
    }

    private static List<string> Run(NetworkLinkAlertTracker? network, ProcessCpuAlertTracker? process, params MetricsSnapshot[] snapshots)
    {
        var observer = new AlertSnapshotObserver(Enabled, network, process);
        var lines = new List<string>();
        foreach (MetricsSnapshot s in snapshots)
        {
            lines.AddRange(observer.Observe(s) ?? []);
        }

        return lines;
    }

    [TestMethod]
    public void NetworkLinkDown_IsRecordedOnTransitionsOnly()
    {
        List<string> lines = Run(NetworkTracker("Ethernet"), null,
            Snapshot(),
            Snapshot(link: AlertLevel.Caution),
            Snapshot(link: AlertLevel.Caution),
            Snapshot());
        Assert.HasCount(2, lines);
        StringAssert.Contains(lines[0], "alert: 発報 Network None→Caution");
        StringAssert.Contains(lines[0], "cause=network link down (last in use: Ethernet)");
        StringAssert.Contains(lines[1], "alert: 解除 Network Caution→None");
        StringAssert.Contains(lines[1], "Ethernet", "解除でも、最後の警告の原因を残す");
    }

    [TestMethod]
    public void ProcessCpu_IsRecordedWithTheProcess()
    {
        List<string> lines = Run(null, ProcessTracker(4242, "stuck", 99),
            Snapshot(), Snapshot(process: AlertLevel.Caution), Snapshot(process: AlertLevel.Caution), Snapshot());
        Assert.HasCount(2, lines);
        StringAssert.Contains(lines[0], "alert: 発報 Process None→Caution");
        StringAssert.Contains(lines[0], "cause=process stuck (pid 4242) sustained CPU 99% of one core");
        StringAssert.Contains(lines[1], "alert: 解除 Process Caution→None");
    }

    [TestMethod]
    public void UnavailableSources_KeepThePreviousLevel()
    {
        List<string> lines = Run(NetworkTracker("Wi-Fi"), ProcessTracker(1, "p", 99),
            Snapshot(AlertLevel.Caution, AlertLevel.Caution),
            Snapshot(unavailable: MetricSources.Network | MetricSources.Processes),
            Snapshot(AlertLevel.Caution, AlertLevel.Caution));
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
