using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Core.Alerts;
using Monitor.Core.Models;

namespace Monitor.Core.Tests;

/// <summary>B-12: ネットワークとプロセスの警告の遷移も、B-13 のセクション単位の記録に入る。</summary>
[TestClass]
public sealed class NetworkProcessAlertLogTests
{
    private static MetricsSnapshot Snapshot(
        AlertLevel link = AlertLevel.None, string? lost = null, ProcessAlert alert = default, MetricSources unavailable = MetricSources.None) =>
        MetricsSnapshot.Empty with
        {
            Network = NetworkSnapshot.Empty with { LinkAlertLevel = link, LinkLostName = lost },
            Processes = ProcessSnapshot.Empty with { Alert = alert },
            UnavailableSources = unavailable,
        };

    private static List<string> Run(params MetricsSnapshot[] snapshots)
    {
        var observer = new AlertSnapshotObserver();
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
        List<string> lines = Run(
            Snapshot(),
            Snapshot(AlertLevel.Caution, "Ethernet"),
            Snapshot(AlertLevel.Caution, "Ethernet"),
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
        var alert = new ProcessAlert(AlertLevel.Caution, 4242, "stuck", 99.04);
        List<string> lines = Run(Snapshot(), Snapshot(alert: alert), Snapshot(alert: alert), Snapshot());
        Assert.HasCount(2, lines);
        StringAssert.Contains(lines[0], "alert: 発報 Process None→Caution");
        StringAssert.Contains(lines[0], "cause=process stuck (pid 4242) sustained CPU 99% of one core");
        StringAssert.Contains(lines[1], "alert: 解除 Process Caution→None");
    }

    [TestMethod]
    public void UnavailableSources_KeepThePreviousLevel()
    {
        var alert = new ProcessAlert(AlertLevel.Caution, 1, "p", 99);
        List<string> lines = Run(
            Snapshot(AlertLevel.Caution, "Wi-Fi", alert),
            Snapshot(unavailable: MetricSources.Network | MetricSources.Processes),
            Snapshot(AlertLevel.Caution, "Wi-Fi", alert));
        Assert.HasCount(2, lines, "取得不能のあいだは解除せず、復帰して同じレベルなら再発報もしない");
        StringAssert.Contains(lines[0], "Network");
        StringAssert.Contains(lines[1], "Process");
    }

    [TestMethod]
    public void OtherSectionsAreUnaffected()
    {
        // 既存の 5 セクションの記録は変わらない（CPU の発報はこれまでどおり）。
        var observer = new AlertSnapshotObserver();
        string[]? lines = observer.Observe(MetricsSnapshot.Empty with { Cpu = CpuSnapshot.Empty with { PackageTemperatureC = 99 } });
        Assert.IsNotNull(lines);
        Assert.HasCount(1, lines);
        StringAssert.Contains(lines[0], "発報 CPU");
    }
}
