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

        log.Observe(AlertSource.Cpu, 0, null, default, AlertLevel.None, true, 50, "°C");
        Assert.IsEmpty(lines, "最初から正常なら記録しない");

        log.Observe(AlertSource.Cpu, 0, null, default, AlertLevel.Caution, true, 86, "°C");
        log.Observe(AlertSource.Cpu, 0, null, default, AlertLevel.Caution, true, 87, "°C");
        Assert.HasCount(1, lines, "同じレベルの間は記録しない");
        StringAssert.Contains(lines[0], "発報");
        StringAssert.Contains(lines[0], "CPU");
        StringAssert.Contains(lines[0], "None→Caution");
        StringAssert.Contains(lines[0], "value=86°C");

        log.Observe(AlertSource.Cpu, 0, null, default, AlertLevel.Critical, true, 95.25, "°C");
        StringAssert.Contains(lines[1], "昇格");
        StringAssert.Contains(lines[1], "Caution→Critical");

        log.Observe(AlertSource.Cpu, 0, null, default, AlertLevel.Caution, true, 88, "°C");
        StringAssert.Contains(lines[2], "降格");
        StringAssert.Contains(lines[2], "Critical→Caution");

        log.Observe(AlertSource.Cpu, 0, null, default, AlertLevel.None, true, 60, "°C");
        StringAssert.Contains(lines[3], "解除");
        StringAssert.Contains(lines[3], "Caution→None");
        Assert.HasCount(4, lines);
    }

    [TestMethod]
    public void Observe_TracksEachTargetSeparately_AndNamesIt()
    {
        var lines = new List<string>();
        var log = new AlertTransitionLog(lines.Add);

        log.Observe(AlertSource.DiskBusy, 0, null, default, AlertLevel.Critical, true, 100, "%", "WDC WD40EZAX");
        log.Observe(AlertSource.DiskBusy, 1, null, default, AlertLevel.Critical, true, 99, "%", "Other");
        log.Observe(AlertSource.DiskTemperature, 0, null, default, AlertLevel.Caution, true, 61.5, "°C", "WDC WD40EZAX");
        log.Observe(AlertSource.VolumeCapacity, 0, "C:", default, AlertLevel.Caution, true, 91.04, "%");
        log.Observe(AlertSource.NetworkDrive, 0, "Z:", default, AlertLevel.Critical, true, double.NaN, "");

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
        log.Observe(AlertSource.Memory, 0, null, default, AlertLevel.Critical, true, 96, "%");
        log.Observe(AlertSource.Memory, 0, null, default, AlertLevel.None, true, 10, "%");
    }

    [TestMethod]
    public void Incomplete_ObservationCanRaiseButNeverClear()
    {
        var lines = new List<string>();
        var log = new AlertTransitionLog(lines.Add);
        log.Observe(AlertSource.Cpu, 0, null, default, AlertLevel.Critical, true, 96, "°C");
        // 計測が取れない（取得不能）間は None が渡されても、解除や降格を確定しない。
        log.Observe(AlertSource.Cpu, 0, null, default, AlertLevel.None, false, double.NaN, "°C");
        log.Observe(AlertSource.Cpu, 0, null, default, AlertLevel.Caution, false, 90, "°C");
        // 復帰して同じレベルなら、再発報も記録しない。
        log.Observe(AlertSource.Cpu, 0, null, default, AlertLevel.Critical, true, 96, "°C");
        Assert.HasCount(1, lines);
        // 一部の計測が取れない間でも、取れている値で昇格は確認できる。
        log.Observe(AlertSource.Gpu, 0, null, default, AlertLevel.Caution, false, 85, "°C");
        Assert.HasCount(2, lines);
        // 完全な観測で初めて降格・解除を記録する。
        log.Observe(AlertSource.Cpu, 0, null, default, AlertLevel.None, true, 50, "°C");
        StringAssert.Contains(lines[2], "解除 CPU");
    }

    [TestMethod]
    public void ReusedNumberWithDifferentIdentity_DropsThePreviousState()
    {
        var lines = new List<string>();
        var log = new AlertTransitionLog(lines.Add);
        var usbA = new AlertIdentity("USB A", "USB", 100);
        var usbB = new AlertIdentity("USB B", "USB", 200);
        log.Observe(AlertSource.DiskTemperature, 2, null, usbA, AlertLevel.Critical, true, 100, "°C", "USB A");
        // USB A が外れ、同じ番号に USB B が現れて同じレベル: 別の機器の発報として記録する。
        log.Observe(AlertSource.DiskTemperature, 2, null, usbB, AlertLevel.Critical, true, 100, "°C", "USB B");
        Assert.HasCount(2, lines);
        StringAssert.Contains(lines[1], "発報");
        StringAssert.Contains(lines[1], "None→Critical");
        // 別の機器が正常になっただけなら、解除は記録しない（前の機器の状態を捨てた）。
        log.Observe(AlertSource.DiskTemperature, 3, null, usbA, AlertLevel.Caution, true, 70, "°C");
        log.Observe(AlertSource.DiskTemperature, 3, null, usbB, AlertLevel.None, true, 30, "°C");
        Assert.HasCount(3, lines);
    }
}
