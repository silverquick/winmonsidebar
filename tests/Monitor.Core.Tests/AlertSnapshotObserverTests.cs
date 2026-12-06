using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Core.Alerts;
using Monitor.Core.Models;

namespace Monitor.Core.Tests;

[TestClass]
public sealed class AlertSnapshotObserverTests
{
    private static MetricsSnapshot Snapshot(
        double? cpuTemp = 50, MetricSources unavailable = MetricSources.None, ThermalSnapshot? thermal = null,
        DiskSnapshot? disk = null, IReadOnlyList<VolumeSnapshot>? volumes = null, GpuSnapshot? gpu = null) =>
        MetricsSnapshot.Empty with
        {
            Cpu = CpuSnapshot.Empty with { PackageTemperatureC = cpuTemp },
            Thermal = thermal ?? ThermalSnapshot.Empty,
            Disk = disk ?? DiskSnapshot.Empty,
            Volumes = volumes ?? Array.Empty<VolumeSnapshot>(),
            Gpu = gpu ?? GpuSnapshot.Empty,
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

    private static GpuSnapshot Gpu(double? core, double? hotspot) =>
        GpuSnapshot.Empty with { Adapters = [GpuAdapterSnapshot.Empty with { TemperatureC = core, HotspotTemperatureC = hotspot }] };

    [TestMethod]
    public void RecordsSectionTransitions_AtPublishGranularity()
    {
        List<string> lines = Run(Snapshot(50), Snapshot(110), Snapshot(111), Snapshot(50));
        Assert.HasCount(2, lines);
        StringAssert.Contains(lines[0], "発報 CPU");
        StringAssert.Contains(lines[1], "解除 CPU");
    }

    /// <summary>B-11: ボリュームを持たない物理ディスク（UI で隠せるディスク）の警告も、セクション単位の記録に入る。</summary>
    [TestMethod]
    public void Storage_IncludesDisksWithoutVolumes()
    {
        var volumeless = new DiskDeviceSnapshot { PhysicalDriveNumber = 1, Model = "Hidden", BusyAlertLevel = AlertLevel.Critical, TemperatureC = 30 };
        var cool = volumeless with { BusyAlertLevel = AlertLevel.None };
        List<string> lines = Run(
            Snapshot(disk: DiskSnapshot.Empty with { Devices = [volumeless] }),
            Snapshot(disk: DiskSnapshot.Empty with { Devices = [cool] }));
        Assert.HasCount(2, lines.Where(l => l.Contains("Storage", StringComparison.Ordinal)).ToList());
        StringAssert.Contains(lines[0], "発報 Storage");
    }

    /// <summary>指摘 2: マザーボード温度を持たない構成でも、ファンが回れば冷却異常を解除できる。GPU もコアだけで解除できる。</summary>
    [TestMethod]
    public void NonexistentSensors_AreTreatedAsNone_SoSectionsCanClear()
    {
        var fault = ThermalSnapshot.Empty with { CpuPackageTemperatureC = 90, MotherboardTemperatureC = null, Fans = [new SensorReading("F", 0)] };
        var spinning = fault with { Fans = [new SensorReading("F", 1000)] };
        List<string> thermal = Run(Snapshot(thermal: fault), Snapshot(thermal: spinning));
        Assert.HasCount(2, thermal.Where(l => l.Contains("Thermal", StringComparison.Ordinal)).ToList());
        StringAssert.Contains(thermal.Last(l => l.Contains("Thermal", StringComparison.Ordinal)), "解除 Thermal");

        List<string> gpu = Run(Snapshot(gpu: Gpu(100, null)), Snapshot(gpu: Gpu(55, null)));
        Assert.HasCount(2, gpu);
        StringAssert.Contains(gpu[1], "解除 GPU");
    }

    [TestMethod]
    public void UnavailableSources_KeepThePreviousLevel_ButStillAllowAnEscalation()
    {
        var thermal = ThermalSnapshot.Empty with { CpuPackageTemperatureC = 96 };
        List<string> lines = Run(
            Snapshot(cpuTemp: null, thermal: thermal),
            Snapshot(cpuTemp: null, thermal: thermal, unavailable: MetricSources.Thermal),
            Snapshot(cpuTemp: null, thermal: thermal));
        Assert.HasCount(1, lines, "取得不能の間の偽の解除と、復帰での再発報を記録しない");

        var diskCritical = new DiskSnapshot { Devices = [new DiskDeviceSnapshot { PhysicalDriveNumber = 0, Model = "M", TemperatureC = 100 }] };
        List<string> storage = Run(Snapshot(disk: diskCritical, unavailable: MetricSources.Volumes));
        Assert.HasCount(1, storage, "ほかの計測が取得不能でも、取れている計測の発報は記録する");
        StringAssert.Contains(storage[0], "disk #0 temperature (M) 100°C");
    }

    [TestMethod]
    public void Storage_ReportsTheHighestLevelCause_AndNetworkAuthFailureKeepsTheLevel()
    {
        VolumeSnapshot[] Volumes(bool ready, bool authFailed) =>
            [new VolumeSnapshot { DriveLetter = "Z:", Kind = VolumeKind.Network, NetworkPath = @"\\nas\share", IsReady = ready, IsAuthFailed = authFailed }];
        // 認証系エラー（切断と確定できない）の間は、警告の対象にならず、レベルは下がらない。
        List<string> lines = Run(
            Snapshot(volumes: Volumes(false, false)), Snapshot(volumes: Volumes(false, true)), Snapshot(volumes: Volumes(false, false)),
            Snapshot(volumes: Volumes(true, false)));
        Assert.HasCount(2, lines.Where(l => l.Contains("Storage", StringComparison.Ordinal)).ToList());
        StringAssert.Contains(lines[0], "network drive Z: disconnected");
    }

    [TestMethod]
    public void SteadyState_DoesNotAllocate()
    {
        var observer = new AlertSnapshotObserver();
        MetricsSnapshot snapshot = Snapshot(
            disk: new DiskSnapshot { Devices = [new DiskDeviceSnapshot { PhysicalDriveNumber = 0, Model = "M", TemperatureC = 40 }] },
            volumes: [new VolumeSnapshot { DriveLetter = "C:", IsReady = true, TotalBytes = 100, FreeBytes = 90, UsedPercent = 10 }]);
        for (int i = 0; i < 100; i++) observer.Observe(snapshot);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++) observer.Observe(snapshot);
        Assert.AreEqual(0, GC.GetAllocatedBytesForCurrentThread() - before, "警告が変わらない間は確保しない");
    }
}
