using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Core.Alerts;
using Monitor.Core.Models;

namespace Monitor.Core.Tests;

[TestClass]
public sealed class AlertSnapshotObserverTests
{
    private static MetricsSnapshot Snapshot(
        double? cpuTemp = 50, MetricSources unavailable = MetricSources.None, ThermalSnapshot? thermal = null,
        DiskSnapshot? disk = null, IReadOnlyList<VolumeSnapshot>? volumes = null, ulong committed = 10, ulong limit = 100) =>
        MetricsSnapshot.Empty with
        {
            Cpu = CpuSnapshot.Empty with { PackageTemperatureC = cpuTemp },
            Memory = MemorySnapshot.Empty with { CommittedBytes = committed, CommitLimitBytes = limit },
            Thermal = thermal ?? ThermalSnapshot.Empty,
            Disk = disk ?? DiskSnapshot.Empty,
            Volumes = volumes ?? Array.Empty<VolumeSnapshot>(),
            UnavailableSources = unavailable,
        };

    [TestMethod]
    public void RecordsEveryPublishedTransition_IndependentOfAnyUiTimer()
    {
        var lines = new List<string>();
        var observer = new AlertSnapshotObserver(lines.Add);
        observer.Observe(Snapshot(cpuTemp: 50));
        observer.Observe(Snapshot(cpuTemp: 110));
        observer.Observe(Snapshot(cpuTemp: 111));
        observer.Observe(Snapshot(cpuTemp: 50));
        Assert.HasCount(2, lines, "発報と解除の両方を、公開ごとに拾う");
        StringAssert.Contains(lines[0], "発報 CPU");
        StringAssert.Contains(lines[1], "解除 CPU");
    }

    [TestMethod]
    public void UnavailableSources_DoNotProduceFalseClearOrReAlert()
    {
        var lines = new List<string>();
        var observer = new AlertSnapshotObserver(lines.Add);
        // CPU 温度は Thermal 由来（CpuSnapshot 側は null）。
        var thermal = ThermalSnapshot.Empty with { CpuPackageTemperatureC = 96 };
        observer.Observe(Snapshot(cpuTemp: null, thermal: thermal));
        observer.Observe(Snapshot(cpuTemp: null, thermal: thermal, unavailable: MetricSources.Thermal));
        observer.Observe(Snapshot(cpuTemp: null, thermal: thermal));
        Assert.HasCount(1, lines);
    }

    [TestMethod]
    public void ReusedDiskNumber_IsRecordedAsANewDevice()
    {
        var lines = new List<string>();
        var observer = new AlertSnapshotObserver(lines.Add);
        DiskSnapshot Disk(string model, double temp) => new()
        {
            Devices = [new DiskDeviceSnapshot { PhysicalDriveNumber = 2, Model = model, BusType = "USB", CapacityBytes = 1000, TemperatureC = temp }],
        };

        observer.Observe(Snapshot(disk: Disk("USB A", 100)));
        observer.Observe(Snapshot(disk: DiskSnapshot.Empty));
        observer.Observe(Snapshot(disk: Disk("USB B", 100)));
        Assert.AreEqual(2, lines.Count(l => l.Contains("発報 Storage disk #2 temperature", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void NetworkAuthFailure_KeepsThePreviousLevel()
    {
        var lines = new List<string>();
        var observer = new AlertSnapshotObserver(lines.Add);
        VolumeSnapshot[] Volumes(bool ready, bool authFailed) =>
            [new VolumeSnapshot { DriveLetter = "Z:", Kind = VolumeKind.Network, NetworkPath = @"\\nas\share", IsReady = ready, IsAuthFailed = authFailed }];

        observer.Observe(Snapshot(volumes: Volumes(false, false)));
        observer.Observe(Snapshot(volumes: Volumes(false, true)));
        observer.Observe(Snapshot(volumes: Volumes(false, false)));
        Assert.HasCount(1, lines);
        observer.Observe(Snapshot(volumes: Volumes(true, false)));
        StringAssert.Contains(lines[1], "解除 Storage network drive Z:");
    }

    [TestMethod]
    public void CoolingFault_LogsTheSensorThatCausedIt()
    {
        var lines = new List<string>();
        var observer = new AlertSnapshotObserver(lines.Add);
        var thermal = ThermalSnapshot.Empty with
        {
            CpuPackageTemperatureC = 40,
            MotherboardTemperatureC = 90,
            Fans = [new SensorReading("Fan #1", 0)],
        };
        observer.Observe(Snapshot(thermal: thermal));
        Assert.HasCount(1, lines);
        StringAssert.Contains(lines[0], "value=90°C");
        StringAssert.Contains(lines[0], "motherboard");
    }

    [TestMethod]
    public void SteadyState_DoesNotAllocate()
    {
        var observer = new AlertSnapshotObserver(static _ => { });
        MetricsSnapshot snapshot = Snapshot(
            disk: new DiskSnapshot { Devices = [new DiskDeviceSnapshot { PhysicalDriveNumber = 0, Model = "M", TemperatureC = 40 }] },
            volumes: [new VolumeSnapshot { DriveLetter = "C:", IsReady = true, TotalBytes = 100, FreeBytes = 90, UsedPercent = 10 }]);
        for (int i = 0; i < 100; i++) observer.Observe(snapshot);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++) observer.Observe(snapshot);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.AreEqual(0, allocated, "警告が変わらない間は確保しない");
    }
}
