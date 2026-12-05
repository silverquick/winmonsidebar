using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Core.Alerts;

namespace Monitor.Core.Tests;

[TestClass]
public sealed class AlertTransitionLogTests
{
    [TestMethod]
    public void Observe_WritesOneLineOnlyWhenTheLevelChanges()
    {
        var lines = new List<string>();
        var log = new AlertTransitionLog(lines.Add);

        log.Observe(AlertSource.Cpu, 0, null, AlertLevel.None, 50, "°C");
        Assert.IsEmpty(lines, "最初から正常なら記録しない");

        log.Observe(AlertSource.Cpu, 0, null, AlertLevel.Caution, 86, "°C");
        log.Observe(AlertSource.Cpu, 0, null, AlertLevel.Caution, 87, "°C");
        Assert.HasCount(1, lines, "同じレベルの間は記録しない");
        StringAssert.Contains(lines[0], "発報");
        StringAssert.Contains(lines[0], "CPU");
        StringAssert.Contains(lines[0], "None→Caution");
        StringAssert.Contains(lines[0], "value=86°C");

        log.Observe(AlertSource.Cpu, 0, null, AlertLevel.Critical, 95.25, "°C");
        StringAssert.Contains(lines[1], "昇格");
        StringAssert.Contains(lines[1], "Caution→Critical");

        log.Observe(AlertSource.Cpu, 0, null, AlertLevel.Caution, 88, "°C");
        StringAssert.Contains(lines[2], "降格");
        StringAssert.Contains(lines[2], "Critical→Caution");

        log.Observe(AlertSource.Cpu, 0, null, AlertLevel.None, 60, "°C");
        StringAssert.Contains(lines[3], "解除");
        StringAssert.Contains(lines[3], "Caution→None");
        Assert.HasCount(4, lines);
    }

    [TestMethod]
    public void Observe_TracksEachTargetSeparately_AndNamesIt()
    {
        var lines = new List<string>();
        var log = new AlertTransitionLog(lines.Add);

        log.Observe(AlertSource.DiskBusy, 0, null, AlertLevel.Critical, 100, "%", "WDC WD40EZAX");
        log.Observe(AlertSource.DiskBusy, 1, null, AlertLevel.Critical, 99, "%", "Other");
        log.Observe(AlertSource.DiskTemperature, 0, null, AlertLevel.Caution, 61.5, "°C", "WDC WD40EZAX");
        log.Observe(AlertSource.VolumeCapacity, 0, "C:", AlertLevel.Caution, 91.04, "%");
        log.Observe(AlertSource.NetworkDrive, 0, "Z:", AlertLevel.Critical, double.NaN, "");

        Assert.HasCount(5, lines);
        StringAssert.Contains(lines[0], "disk #0 busy (WDC WD40EZAX)");
        StringAssert.Contains(lines[1], "disk #1 busy (Other)");
        StringAssert.Contains(lines[2], "disk #0 temperature");
        StringAssert.Contains(lines[2], "value=61.5°C");
        StringAssert.Contains(lines[3], "volume C: capacity");
        StringAssert.Contains(lines[3], "value=91%");
        StringAssert.Contains(lines[4], "network drive Z:");
        StringAssert.Contains(lines[4], "value=n/a");
    }

    [TestMethod]
    public void Observe_DoesNotThrowWhenTheSinkThrows()
    {
        var log = new AlertTransitionLog(static _ => throw new InvalidOperationException());
        log.Observe(AlertSource.Memory, 0, null, AlertLevel.Critical, 96, "%");
        log.Observe(AlertSource.Memory, 0, null, AlertLevel.None, 10, "%");
    }
}
