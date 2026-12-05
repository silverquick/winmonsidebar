using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Core.Alerts;

namespace Monitor.Core.Tests;

[TestClass]
public sealed class AlertTransitionLogTests
{
    private static AlertCause Cpu(double value) => new(AlertCauseKind.CpuTemperature, 0, null, value);

    [TestMethod]
    public void Update_ReturnsALineOnlyWhenTheSectionLevelChanges()
    {
        var log = new AlertTransitionLog();
        Assert.IsNull(log.Update(AlertSection.Cpu, AlertLevel.None, true, Cpu(50)), "最初から正常なら記録しない");

        string? raised = log.Update(AlertSection.Cpu, AlertLevel.Caution, true, Cpu(86));
        Assert.IsNull(log.Update(AlertSection.Cpu, AlertLevel.Caution, true, Cpu(87)), "同じレベルの間は記録しない");
        StringAssert.Contains(raised, "発報 CPU None→Caution");
        StringAssert.Contains(raised, "cause=CPU temperature 86°C");

        StringAssert.Contains(log.Update(AlertSection.Cpu, AlertLevel.Critical, true, Cpu(95.25)), "昇格 CPU Caution→Critical");
        StringAssert.Contains(log.Update(AlertSection.Cpu, AlertLevel.Caution, true, Cpu(88)), "降格 CPU Critical→Caution");
        string? cleared = log.Update(AlertSection.Cpu, AlertLevel.None, true, default);
        StringAssert.Contains(cleared, "解除 CPU Caution→None");
        StringAssert.Contains(cleared, "cause=CPU temperature 88°C");
    }

    [TestMethod]
    public void Update_TracksEachSectionSeparately_AndNamesTheCause()
    {
        var log = new AlertTransitionLog();
        StringAssert.Contains(log.Update(AlertSection.Storage, AlertLevel.Critical, true,
            new AlertCause(AlertCauseKind.DiskBusy, 1, "WDC WD40EZAX", 100)), "disk #1 busy (WDC WD40EZAX) 100%");
        Assert.IsNull(log.Update(AlertSection.Storage, AlertLevel.Critical, true,
            new AlertCause(AlertCauseKind.DiskBusy, 1, "WDC WD40EZAX", 100)));
        StringAssert.Contains(log.Update(AlertSection.Memory, AlertLevel.Caution, true,
            new AlertCause(AlertCauseKind.MemoryCommit, 0, null, 91.04)), "memory commit 91%");
        StringAssert.Contains(log.Update(AlertSection.Thermal, AlertLevel.Caution, true,
            new AlertCause(AlertCauseKind.CoolingFaultMotherboard, 0, null, 90)), "motherboard 90°C");
    }

    [TestMethod]
    public void Incomplete_CanRaiseButNeverLower()
    {
        var log = new AlertTransitionLog();
        Assert.IsNotNull(log.Update(AlertSection.Cpu, AlertLevel.Critical, true, Cpu(96)));
        Assert.IsNull(log.Update(AlertSection.Cpu, AlertLevel.None, false, default), "取得不能の間は解除しない");
        Assert.IsNull(log.Update(AlertSection.Cpu, AlertLevel.Caution, false, Cpu(90)), "取得不能の間は降格しない");
        Assert.IsNull(log.Update(AlertSection.Cpu, AlertLevel.Critical, true, Cpu(96)), "復帰して同じレベルなら再発報しない");
        Assert.AreEqual(AlertLevel.Critical, log.LevelOf(AlertSection.Cpu));

        Assert.IsNotNull(log.Update(AlertSection.Storage, AlertLevel.Caution, false, new AlertCause(AlertCauseKind.VolumeCapacity, 0, "C:", 91)), "取れている値での昇格は確定する");
        Assert.IsNotNull(log.Update(AlertSection.Cpu, AlertLevel.None, true, default));
    }
}
