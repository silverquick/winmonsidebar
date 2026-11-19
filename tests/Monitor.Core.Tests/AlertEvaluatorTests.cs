using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Core.Alerts;
using Monitor.Core.Models;

namespace Monitor.Core.Tests;

[TestClass]
public sealed class AlertEvaluatorTests
{
    [TestMethod]
    [DataRow(89.99, 0L, AlertLevel.None)]
    [DataRow(90, 34359738368L, AlertLevel.None)] // 32 GiB: exclusive free-space threshold.
    [DataRow(90, 34359738367L, AlertLevel.Caution)]
    [DataRow(94.99, 0L, AlertLevel.Caution)]
    [DataRow(95, 10737418240L, AlertLevel.Caution)] // 10 GiB: still caution.
    [DataRow(95, 10737418239L, AlertLevel.Critical)]
    [DataRow(100, 34359738368L, AlertLevel.None)]
    public void DriveCapacity_RequiresBothInclusiveUsageAndExclusiveFreeSpace(double percent, long freeBytes, AlertLevel expected) =>
        Assert.AreEqual(expected, AlertEvaluator.DriveCapacity(percent, (ulong)freeBytes));

    [TestMethod]
    [DataRow(849L, 1000L, AlertLevel.None)]
    [DataRow(850L, 1000L, AlertLevel.Caution)]
    [DataRow(949L, 1000L, AlertLevel.Caution)]
    [DataRow(950L, 1000L, AlertLevel.Critical)]
    [DataRow(1001L, 1000L, AlertLevel.Critical)]
    [DataRow(100L, 0L, AlertLevel.None)]
    public void MemoryCommit_RatioBoundariesAndZeroLimit(long committed, long limit, AlertLevel expected) =>
        Assert.AreEqual(expected, AlertEvaluator.MemoryCommit((ulong)committed, (ulong)limit));

    [TestMethod]
    public void MemoryCommit_LargeByteCountsDoNotOverflow()
    {
        Assert.AreEqual(AlertLevel.Critical, AlertEvaluator.MemoryCommit(ulong.MaxValue, ulong.MaxValue));
    }

    [TestMethod]
    [DataRow("CPU", 85d, 95d)]
    [DataRow("GPU core", 80d, 87d)]
    [DataRow("GPU hotspot", 95d, 105d)]
    public void Temperature_InclusiveBoundariesAndMissingValue(string sensor, double caution, double critical)
    {
        Func<double?, AlertLevel> evaluate = sensor switch
        {
            "CPU" => AlertEvaluator.CpuTemperature,
            "GPU core" => AlertEvaluator.GpuCoreTemperature,
            _ => AlertEvaluator.GpuHotspotTemperature,
        };
        Assert.AreEqual(AlertLevel.None, evaluate(null));
        Assert.AreEqual(AlertLevel.None, evaluate(double.NaN));
        Assert.AreEqual(AlertLevel.None, evaluate(Math.BitDecrement(caution)));
        Assert.AreEqual(AlertLevel.Caution, evaluate(caution));
        Assert.AreEqual(AlertLevel.Caution, evaluate(Math.BitDecrement(critical)));
        Assert.AreEqual(AlertLevel.Critical, evaluate(critical));
    }

    [TestMethod]
    [DataRow(true, 70d, 80d)]
    [DataRow(false, 55d, 65d)]
    public void DiskTemperature_DefaultSsdAndHddBoundaries(bool isSsd, double caution, double critical)
    {
        Assert.AreEqual(AlertLevel.None, AlertEvaluator.DiskTemperature(null, null, null, isSsd));
        Assert.AreEqual(AlertLevel.None, AlertEvaluator.DiskTemperature(Math.BitDecrement(caution), null, null, isSsd));
        Assert.AreEqual(AlertLevel.Caution, AlertEvaluator.DiskTemperature(caution, null, null, isSsd));
        Assert.AreEqual(AlertLevel.Caution, AlertEvaluator.DiskTemperature(Math.BitDecrement(critical), null, null, isSsd));
        Assert.AreEqual(AlertLevel.Critical, AlertEvaluator.DiskTemperature(critical, null, null, isSsd));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void DiskTemperature_ReportedLimitsOverrideDefaults_AndMissingCriticalUsesMargin(bool isSsd)
    {
        Assert.AreEqual(AlertLevel.None, AlertEvaluator.DiskTemperature(83.99, 84, 100, isSsd));
        Assert.AreEqual(AlertLevel.Caution, AlertEvaluator.DiskTemperature(84, 84, 100, isSsd));
        Assert.AreEqual(AlertLevel.Caution, AlertEvaluator.DiskTemperature(99.99, 84, 100, isSsd));
        Assert.AreEqual(AlertLevel.Critical, AlertEvaluator.DiskTemperature(100, 84, 100, isSsd));
        Assert.AreEqual(AlertLevel.Caution, AlertEvaluator.DiskTemperature(93.99, 84, null, isSsd));
        Assert.AreEqual(AlertLevel.Critical, AlertEvaluator.DiskTemperature(94, 84, null, isSsd));
    }

    [TestMethod]
    public void CoolingFault_RequiresHotCpuOrBoardAndAtLeastOneFanWithAllStopped()
    {
        SensorReading[] stopped = [new("CPU", 0), new("Case", 0)];
        SensorReading[] running = [new("CPU", 0), new("Case", 1)];
        Assert.AreEqual(AlertLevel.None, AlertEvaluator.CoolingFault(null, null, stopped));
        Assert.AreEqual(AlertLevel.None, AlertEvaluator.CoolingFault(84.99, 84.99, stopped));
        Assert.AreEqual(AlertLevel.Caution, AlertEvaluator.CoolingFault(85, null, stopped));
        Assert.AreEqual(AlertLevel.Caution, AlertEvaluator.CoolingFault(null, 85, stopped));
        Assert.AreEqual(AlertLevel.None, AlertEvaluator.CoolingFault(100, 100, []));
        Assert.AreEqual(AlertLevel.None, AlertEvaluator.CoolingFault(100, 100, running));
    }

    [TestMethod]
    [DataRow(true, AlertLevel.None)]
    [DataRow(false, AlertLevel.Caution)]
    public void NetworkDriveDisconnected_UsesReadiness(bool isReady, AlertLevel expected) =>
        Assert.AreEqual(expected, AlertEvaluator.NetworkDriveDisconnected(isReady));
}
