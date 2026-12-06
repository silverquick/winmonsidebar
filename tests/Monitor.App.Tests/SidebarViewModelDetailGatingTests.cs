using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.App.Settings;
using Monitor.App.ViewModels;
using Monitor.Core;
using Monitor.Core.Alerts;
using Monitor.Core.Models;

namespace Monitor.App.Tests;

[TestClass]
public sealed class SidebarViewModelDetailGatingTests
{
    [STATestMethod]
    public void Unavailable_IndependentStorageAndThermalSources_KeepHealthyReadings()
    {
        var hub = MetricsHub.CreateForTest();
        var snapshot = CreateSampleSnapshot(cpuTemp: 110, diskTemp: 100, diskBusyAlertLevel: AlertLevel.Critical);
        snapshot = snapshot with { Cpu = snapshot.Cpu with { PackageTemperatureC = null, PackagePowerWatts = null } };
        hub.PublishSnapshotForTest(snapshot);
        var settings = new AppSettings();
        settings.ExpandedSections["cpu"] = settings.ExpandedSections["storage"] = true;
        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, settings, _ => { });
        hub.PublishSnapshotForTest(snapshot with { UnavailableSources = MetricSources.Thermal });
        vm.ApplyLatestSnapshot();
        Assert.AreEqual("50%", vm.Cpu.UsageText);
        Assert.AreEqual("—", vm.Cpu.TemperatureText);
        Assert.AreEqual("—", vm.Cpu.PowerText);
        Assert.AreEqual(AlertLevel.None, vm.Cpu.AlertLevel);
        Assert.AreEqual(AlertLevel.Critical, vm.Storage.AlertLevel, "Healthy disk temperatures still alert.");
        hub.PublishSnapshotForTest(snapshot with { UnavailableSources = MetricSources.Disk });
        vm.ApplyLatestSnapshot();
        Assert.AreEqual("—", vm.Storage.Rows.First(r => r.Kind == StorageRowKind.Disk).ReadText);
        Assert.AreNotEqual("—", vm.Storage.Rows.First(r => r.Kind == StorageRowKind.Volume).CapacityText);
        Assert.AreEqual(AlertLevel.None, vm.Storage.AlertLevel);
        hub.PublishSnapshotForTest(snapshot with { UnavailableSources = MetricSources.Volumes });
        vm.ApplyLatestSnapshot();
        Assert.AreEqual(2, vm.Storage.Rows.Count, "Unavailable volumes keep their existing rows.");
        Assert.AreEqual("—", vm.Storage.Rows.First(r => r.Kind == StorageRowKind.Volume).CapacityText);
        Assert.AreNotEqual("—", vm.Storage.Rows.First(r => r.Kind == StorageRowKind.Disk).ReadText);
        Assert.AreEqual(AlertLevel.Critical, vm.Storage.AlertLevel);
    }

    /// <summary>見出しのパルス: 原因が Busy の解除待ちだけなら抑止し、温度など別の原因があれば抑止しない。
    /// 取得不能からの復帰の最初の更新も抑止する（B-29）。</summary>
    [STATestMethod]
    public void StoragePulseSuppressed_HoldingOnly_AndRecoveryFromUnavailable()
    {
        var hub = MetricsHub.CreateForTest();
        var settings = new AppSettings();
        settings.ExpandedSections["storage"] = true;
        var holdingOnly = CreateSampleSnapshot(diskBusy: 0, diskBusyAlertLevel: AlertLevel.Critical, diskTemp: 40);
        hub.PublishSnapshotForTest(holdingOnly);
        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, settings, _ => { });
        Assert.AreEqual(AlertLevel.Critical, vm.Storage.AlertLevel);
        Assert.IsTrue(vm.Storage.PulseSuppressed, "Busy の解除待ちだけが原因なら、見出しはパルスしない");

        var busyActive = CreateSampleSnapshot(diskBusy: 100, diskBusyAlertLevel: AlertLevel.Critical, diskTemp: 40);
        hub.PublishSnapshotForTest(busyActive with { Timestamp = busyActive.Timestamp.AddSeconds(1) });
        vm.ApplyLatestSnapshot();
        Assert.IsFalse(vm.Storage.PulseSuppressed);

        hub.PublishSnapshotForTest(busyActive with { Timestamp = busyActive.Timestamp.AddSeconds(2), UnavailableSources = MetricSources.Disk });
        vm.ApplyLatestSnapshot();
        Assert.AreEqual(AlertLevel.None, vm.Storage.AlertLevel, "ディスクが取得不能の間は警告がない");
        hub.PublishSnapshotForTest(busyActive with { Timestamp = busyActive.Timestamp.AddSeconds(3) });
        vm.ApplyLatestSnapshot();
        Assert.IsTrue(vm.Storage.PulseSuppressed, "復帰の最初の更新");
        hub.PublishSnapshotForTest(busyActive with { Timestamp = busyActive.Timestamp.AddSeconds(4) });
        vm.ApplyLatestSnapshot();
        Assert.IsFalse(vm.Storage.PulseSuppressed);

        // 指摘 5: 別の計測（Thermal）が取得不能でも、正常な Busy の発報でパルスできる。
        hub.PublishSnapshotForTest(CreateSampleSnapshot(diskBusy: 10) with { Timestamp = busyActive.Timestamp.AddSeconds(5), UnavailableSources = MetricSources.Thermal });
        vm.ApplyLatestSnapshot();
        hub.PublishSnapshotForTest(busyActive with { Timestamp = busyActive.Timestamp.AddSeconds(6), UnavailableSources = MetricSources.Thermal });
        vm.ApplyLatestSnapshot();
        Assert.AreEqual(AlertLevel.Critical, vm.Storage.AlertLevel);
        Assert.IsFalse(vm.Storage.PulseSuppressed, "Thermal の取得不能は Busy の発報の抑止にならない");
    }

    [STATestMethod]
    public void Unavailable_AllValuesAreDashes_AlertsClear_AndSameReferencesRecover()
    {
        var hub = MetricsHub.CreateForTest();
        var healthy = CreateSampleSnapshot(cpuTemp: 110, gpuTemp: 110, gpuHotspot: 120,
            committed: 20UL * 1024 * 1024 * 1024, diskBusyAlertLevel: AlertLevel.Critical,
            diskTemp: 100, thermalCpu: 110, thermalMb: 90, fanRpm: 0);
        hub.PublishSnapshotForTest(healthy);
        var settings = new AppSettings();
        foreach (string key in new[] { "cpu", "gpu", "memory", "memory-modules", "storage", "network", "network-all", "thermal", "process" })
            settings.ExpandedSections[key] = true;
        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, settings, _ => { });
        Assert.AreEqual(AlertLevel.Critical, vm.Cpu.AlertLevel);
        int storageCount = vm.Storage.Rows.Count;
        int processCount = vm.Process.Rows.Count;
        hub.PublishSnapshotForTest(healthy with { Timestamp = healthy.Timestamp.AddSeconds(1), UnavailableSources = MetricSources.All });
        vm.ApplyLatestSnapshot();
        foreach (SectionViewModel section in Sections(vm))
        {
            foreach (var property in section.GetType().GetProperties())
            {
                string name = section.GetType().Name + "." + property.Name;
                // 温度欄の説明（B-19。センサー ホストの状態で変わる）は値ではないので「—」にしない。
                if (name == nameof(ThermalSectionViewModel) + "." + nameof(ThermalSectionViewModel.ElevationHint))
                    continue;
                if (property.PropertyType == typeof(string))
                    Assert.AreEqual("—", property.GetValue(section), name);
                if (property.PropertyType == typeof(AlertLevel))
                    Assert.AreEqual(AlertLevel.None, property.GetValue(section), name);
            }
        }
        Assert.AreEqual(storageCount, vm.Storage.Rows.Count);
        Assert.AreEqual(processCount, vm.Process.Rows.Count);
        Assert.IsTrue(double.IsNaN(vm.Cpu.GaugeValue));
        Assert.IsTrue(double.IsNaN(vm.Gpu.GaugeValue));
        Assert.AreEqual(0, vm.Memory.StackedValues.Count);
        Assert.AreEqual(0, vm.Cpu.Sparkline.Length);
        Assert.IsTrue(vm.Storage.Rows.All(r => r.AlertLevel == AlertLevel.None));
        Assert.IsTrue(vm.Storage.Rows.Where(r => r.Kind == StorageRowKind.Disk).All(r => r.ReadText == "—" && r.WriteText == "—" && r.TemperatureText == "—" && r.WriteHistory.Length == 0));
        Assert.IsTrue(vm.Storage.Rows.Where(r => r.Kind != StorageRowKind.Disk).All(r => r.CapacityText == "—" && r.UsagePercentText == "—" && double.IsNaN(r.GaugeValue)));
        Assert.IsTrue(vm.Process.Rows.All(r => r.CpuText == "—" && r.MemoryText == "—"));
        Assert.IsTrue(vm.Network.AllRows.All(r => r.DownText == "—" && r.UpText == "—"));
        Assert.AreEqual("—", vm.MemoryModules.Rows[0].CapacityText);
        Assert.AreEqual("—", vm.Memory.PageFileRows[0].PercentText);
        Assert.IsTrue(double.IsNaN(vm.Memory.PageFileRows[0].GaugeValue));
        Assert.AreEqual("—", vm.Thermal.Fans[0].ValueText);

        hub.PublishSnapshotForTest(healthy with { Timestamp = healthy.Timestamp.AddSeconds(2) });
        vm.ApplyLatestSnapshot();
        Assert.AreEqual("50%", vm.Cpu.UsageText);
        Assert.AreEqual(AlertLevel.Critical, vm.Cpu.AlertLevel);
        Assert.AreEqual("8GB", vm.MemoryModules.Rows[0].CapacityText);
        Assert.AreNotEqual("—", vm.Memory.PageFileRows[0].PercentText);
        Assert.AreNotEqual("—", vm.Thermal.Fans[0].ValueText);
        Assert.AreNotEqual("—", vm.Process.Rows[0].CpuText);
        Assert.AreEqual(2, vm.Storage.Rows.First(r => r.Kind == StorageRowKind.Disk).WriteHistory.Length,
            "Unavailable disk ticks must not append a held or fabricated reading.");
    }

    [STATestMethod]
    public void Unavailable_WhileCollapsed_AlertsClear_ExpansionKeepsDashes()
    {
        var hub = MetricsHub.CreateForTest();
        var snapshot = CreateSampleSnapshot(cpuTemp: 110, diskBusyAlertLevel: AlertLevel.Critical);
        hub.PublishSnapshotForTest(snapshot);
        var settings = new AppSettings();
        foreach (string key in new[] { "cpu", "gpu", "memory", "storage", "network", "thermal", "process" })
            settings.ExpandedSections[key] = false;
        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, settings, _ => { });
        hub.PublishSnapshotForTest(snapshot with { Timestamp = snapshot.Timestamp.AddSeconds(1), UnavailableSources = MetricSources.All });
        vm.ApplyLatestSnapshot();
        Assert.AreEqual("—", vm.Cpu.Summary);
        Assert.AreEqual("—", vm.Storage.Summary);
        Assert.AreEqual(AlertLevel.None, vm.Cpu.AlertLevel);
        Assert.AreEqual(AlertLevel.None, vm.Storage.AlertLevel);
        vm.Cpu.IsExpanded = vm.Gpu.IsExpanded = vm.Memory.IsExpanded = vm.Storage.IsExpanded = vm.Network.IsExpanded = vm.Thermal.IsExpanded = true;
        Assert.AreEqual("—", vm.Cpu.UsageText);
        Assert.AreEqual("—", vm.Gpu.UsageText);
        Assert.AreEqual("—", vm.Memory.UsageText);
        Assert.AreEqual("—", vm.Storage.ReadLineText);
        Assert.AreEqual("—", vm.Network.DownText);
        Assert.AreEqual("—", vm.Thermal.CpuPackageText);
    }

    [STATestMethod]
    public void Unsupported_EmptyProvidersKeepExistingPresentation()
    {
        var hub = MetricsHub.CreateForTest();
        hub.PublishSnapshotForTest(MetricsSnapshot.Empty with { Timestamp = DateTimeOffset.UtcNow });
        var settings = new AppSettings();
        settings.ExpandedSections["gpu"] = settings.ExpandedSections["network"] = settings.ExpandedSections["thermal"] = true;
        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, settings, _ => { });
        Assert.AreEqual("0%", vm.Gpu.UsageText);
        Assert.AreEqual("GPU", vm.Gpu.AdapterNameText);
        Assert.AreEqual("ネットワーク未接続", vm.Network.NicName);
        Assert.AreEqual("管理者権限が必要", vm.Thermal.Summary);
        Assert.IsFalse(vm.Thermal.IsElevated);
        hub.PublishSnapshotForTest(MetricsSnapshot.Empty with
        {
            Timestamp = DateTimeOffset.UtcNow.AddSeconds(1),
            Thermal = new ThermalSnapshot { IsElevated = true, IsAvailable = false },
        });
        vm.ApplyLatestSnapshot();
        Assert.AreEqual("センサー無し", vm.Thermal.Summary);
        Assert.IsTrue(vm.Thermal.IsElevated);
        Assert.IsFalse(vm.Thermal.IsDataAvailable);
    }

    private static MetricsSnapshot CreateSampleSnapshot(
        double cpuUsage = 50.0,
        double cpuTemp = 60.0,
        double gpuUsage = 40.0,
        double gpuTemp = 55.0,
        double gpuHotspot = 65.0,
        ulong memUsed = 8UL * 1024 * 1024 * 1024,
        ulong memTotal = 16UL * 1024 * 1024 * 1024,
        ulong committed = 10UL * 1024 * 1024 * 1024,
        ulong commitLimit = 20UL * 1024 * 1024 * 1024,
        double diskRead = 1024 * 1024,
        double diskWrite = 2048 * 1024,
        double diskTemp = 42.0,
        double diskBusy = 10.0,
        AlertLevel diskBusyAlertLevel = AlertLevel.None,
        double netRecv = 500_000,
        double netSend = 100_000,
        double thermalCpu = 60.0,
        double thermalMb = 35.0,
        int fanRpm = 1200,
        IReadOnlyList<MemoryModuleInfo>? customModules = null,
        IReadOnlyList<PageFileInfo>? customPageFiles = null,
        IReadOnlyList<ProcessInfo>? customProcesses = null,
        ThermalSnapshot? customThermal = null,
        DiskSnapshot? customDisk = null)
    {
        var cpu = new CpuSnapshot
        {
            ModelName = "Test CPU 8-Core",
            TotalUsagePercent = cpuUsage,
            BaseClockMhz = 3600,
            CurrentClockMhz = 4200,
            PhysicalCoreCount = 8,
            LogicalCoreCount = 16,
            PerCoreUsagePercent = new double[] { cpuUsage, cpuUsage, cpuUsage, cpuUsage },
            PackageTemperatureC = cpuTemp,
            PackagePowerWatts = 65.0,
        };

        var gpu = new GpuSnapshot
        {
            TotalUsagePercent = gpuUsage,
            Adapters = new GpuAdapterSnapshot[]
            {
                new()
                {
                    Name = "Test GPU RTX",
                    CoreClockMhz = 1800,
                    MemoryClockMhz = 7000,
                    DedicatedUsedBytes = 4UL * 1024 * 1024 * 1024,
                    DedicatedTotalBytes = 8UL * 1024 * 1024 * 1024,
                    TemperatureC = gpuTemp,
                    HotspotTemperatureC = gpuHotspot,
                    PowerWatts = 150.0,
                    PowerLimitWatts = 220.0,
                    FanPercent = 50.0,
                    FanRpm = 1500,
                    Engine3DPercent = gpuUsage,
                },
            },
        };

        var memory = new MemorySnapshot
        {
            TotalBytes = memTotal,
            UsedBytes = memUsed,
            UsedPercent = (double)memUsed / memTotal * 100.0,
            AvailableBytes = memTotal - memUsed,
            CommittedBytes = committed,
            CommitLimitBytes = commitLimit,
            CommitPeakBytes = committed,
            CachedBytes = 2UL * 1024 * 1024 * 1024,
            StandbyBytes = 1UL * 1024 * 1024 * 1024,
            ModifiedBytes = 512UL * 1024 * 1024,
            FreeBytes = memTotal - memUsed,
            CompressedBytes = 256UL * 1024 * 1024,
            PoolPagedBytes = 300UL * 1024 * 1024,
            PoolNonPagedBytes = 200UL * 1024 * 1024,
            SystemCacheBytes = 100UL * 1024 * 1024,
            HandleCount = 40000,
            ProcessCount = 150,
            ThreadCount = 1200,
            Modules = customModules ?? new MemoryModuleInfo[]
            {
                new()
                {
                    Slot = "DIMM 1",
                    CapacityBytes = 8UL * 1024 * 1024 * 1024,
                    SpeedMhz = 3200,
                    MemoryType = "DDR4",
                },
            },
            PageFiles = customPageFiles ?? new PageFileInfo[]
            {
                new()
                {
                    Path = "C:\\pagefile.sys",
                    TotalBytes = 4UL * 1024 * 1024 * 1024,
                    UsedBytes = 1UL * 1024 * 1024 * 1024,
                    PeakBytes = 2UL * 1024 * 1024 * 1024,
                    UsagePercent = 25.0,
                },
            },
            SlotsTotal = 2,
            SlotsUsed = 1,
            SpeedMhz = 3200,
        };

        var disk = customDisk ?? new DiskSnapshot
        {
            TotalReadBytesPerSec = diskRead,
            TotalWriteBytesPerSec = diskWrite,
            BusyPercent = diskBusy,
            Devices = new DiskDeviceSnapshot[]
            {
                new()
                {
                    PhysicalDriveNumber = 0,
                    Model = "NVMe SSD Test",
                    BusType = "NVMe",
                    IsSsd = true,
                    CapacityBytes = 1000UL * 1024 * 1024 * 1024,
                    ReadBytesPerSec = diskRead,
                    WriteBytesPerSec = diskWrite,
                    BusyPercent = diskBusy,
                    BusyAlertLevel = diskBusyAlertLevel,
                    TemperatureC = diskTemp,
                    WarningTemperatureC = 70.0,
                    CriticalTemperatureC = 80.0,
                },
            },
        };

        var volumes = new VolumeSnapshot[]
        {
            new()
            {
                DriveLetter = "C:",
                Label = "System",
                FileSystem = "NTFS",
                Kind = VolumeKind.Fixed,
                PhysicalDriveNumber = 0,
                TotalBytes = 500UL * 1024 * 1024 * 1024,
                UsedBytes = 250UL * 1024 * 1024 * 1024,
                FreeBytes = 250UL * 1024 * 1024 * 1024,
                UsedPercent = 50.0,
                IsReady = true,
            },
        };

        var network = new NetworkSnapshot(
            Interfaces: new NetworkInterfaceSnapshot[]
            {
                new("Ethernet 1", "Primary NIC", 1_000_000_000, netRecv, netSend, true),
                new("vEthernet", "Virtual NIC", 10_000_000_000, 1000, 1000, true),
                new("Tailscale", "VPN NIC", 100_000_000, 500, 500, true),
            },
            TotalReceiveBytesPerSec: netRecv,
            TotalSendBytesPerSec: netSend);

        var thermal = customThermal ?? new ThermalSnapshot
        {
            IsAvailable = true,
            IsElevated = true,
            CpuPackageTemperatureC = thermalCpu,
            MotherboardTemperatureC = thermalMb,
            CpuCoreTemperatures = new SensorReading[] { new("Core 0", thermalCpu) },
            OtherTemperatures = new SensorReading[] { new("Chipset", thermalMb) },
            Fans = new SensorReading[] { new("CPU Fan", fanRpm) },
        };

        var processes = new ProcessSnapshot(customProcesses ?? new ProcessInfo[]
        {
            new(1001, "proc_a.exe", 25.0, 500UL * 1024 * 1024),
            new(1002, "proc_b.exe", 15.0, 300UL * 1024 * 1024),
        });

        return new MetricsSnapshot(
            Timestamp: DateTimeOffset.UtcNow,
            Cpu: cpu,
            Memory: memory,
            Disk: disk,
            Network: network,
            Gpu: gpu,
            Processes: processes,
            Thermal: thermal,
            Volumes: volumes);
    }

    [STATestMethod]
    public void Collapsed_DetailPropertiesDoNotUpdate_AndNoPropertyChangedFired()
    {
        var hub = MetricsHub.CreateForTest();
        var initial = CreateSampleSnapshot(cpuUsage: 10.0, gpuUsage: 10.0, memUsed: 4UL * 1024 * 1024 * 1024);
        hub.PublishSnapshotForTest(initial);

        var settings = new AppSettings();
        // 全セクションを折りたたみに設定
        settings.ExpandedSections["cpu"] = false;
        settings.ExpandedSections["gpu"] = false;
        settings.ExpandedSections["memory"] = false;
        settings.ExpandedSections["memory-modules"] = false;
        settings.ExpandedSections["storage"] = false;
        settings.ExpandedSections["network"] = false;
        settings.ExpandedSections["network-all"] = false;
        settings.ExpandedSections["thermal"] = false;
        settings.ExpandedSections["process"] = false;

        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, settings);

        // 折りたたみ状態を確認
        Assert.IsFalse(vm.Cpu.IsExpanded);
        Assert.IsFalse(vm.Gpu.IsExpanded);
        Assert.IsFalse(vm.Memory.IsExpanded);
        Assert.IsFalse(vm.MemoryModules.IsExpanded);
        Assert.IsFalse(vm.Storage.IsExpanded);
        Assert.IsFalse(vm.Network.IsExpanded);
        Assert.IsFalse(vm.Thermal.IsExpanded);
        Assert.IsFalse(vm.Process.IsExpanded);

        // 初期状態で詳細プロパティが更新されていないことを確認
        Assert.AreEqual(0, vm.Process.Rows.Count);
        Assert.AreEqual(0, vm.Storage.Rows.Count);
        Assert.AreEqual(0, vm.Cpu.Sparkline.Length);
        Assert.AreEqual(0, vm.Gpu.Sparkline.Length);
        Assert.AreEqual(0, vm.Memory.Sparkline.Length);
        Assert.AreEqual(0, vm.Storage.ReadSparkline.Length);
        Assert.AreEqual(0, vm.Network.DownSparkline.Length);
        Assert.AreEqual(0, vm.Thermal.CoreTemperatures.Count);
        Assert.AreEqual(0, vm.MemoryModules.Rows.Count);
        Assert.AreEqual(0, vm.Memory.PageFileRows.Count);

        var changedProps = new List<string>();
        foreach ((string prefix, SectionViewModel section) in NamedSections(vm))
        {
            section.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is not null)
                {
                    changedProps.Add(prefix + "." + e.PropertyName);
                }
            };
        }

        // 新しいスナップショットを発行
        var updated = CreateSampleSnapshot(
            cpuUsage: 80.0,
            cpuTemp: 75.0,
            gpuUsage: 90.0,
            gpuTemp: 80.0,
            memUsed: 12UL * 1024 * 1024 * 1024,
            diskRead: 50 * 1024 * 1024,
            diskWrite: 20 * 1024 * 1024,
            netRecv: 10_000_000,
            netSend: 5_000_000,
            thermalCpu: 75.0,
            thermalMb: 45.0);

        hub.PublishSnapshotForTest(updated);
        vm.ApplyLatestSnapshot();

        // 詳細プロパティの PropertyChanged が飛んでいないことを検証
        string[] forbiddenDetailProps =
        [
            "Cpu.UsageText",
            "Cpu.ModelText",
            "Cpu.CurrentClockText",
            "Cpu.GaugeValue",
            "Cpu.Sparkline",
            "Cpu.CoreValues",
            "Cpu.CoreCountText",
            "Cpu.TemperatureText",
            "Cpu.PowerText",
            "Gpu.AdapterNameText",
            "Gpu.UsageText",
            "Gpu.CoreClockText",
            "Gpu.GaugeValue",
            "Gpu.Sparkline",
            "Gpu.Engine3DValue",
            "Gpu.CopyValue",
            "Gpu.VideoValue",
            "Gpu.ComputeValue",
            "Gpu.TemperatureHotspotText",
            "Gpu.FanText",
            "Gpu.PowerText",
            "Gpu.MemoryClockText",
            "Gpu.VramText",
            "Gpu.VramGaugeValue",
            "Gpu.TemperatureSparkline",
            "Memory.UsageText",
            "Memory.UsagePercentText",
            "Memory.GaugeValue",
            "Memory.Sparkline",
            "Memory.StackedValues",
            "Memory.CachedText",
            "Memory.StandbyText",
            "Memory.ModifiedText",
            "Memory.FreeText",
            "Memory.CompressedText",
            "Memory.PoolText",
            "Memory.SystemCacheText",
            "Memory.CommitText",
            "Memory.HandlesLine",
            "Memory.HardwareReservedText",
            "MemoryModules.SlotSummaryText",
            "MemoryModules.Rows",
            "Memory.PageFileRows",
            "Storage.ReadLineText",
            "Storage.WriteLineText",
            "Storage.ReadSparkline",
            "Storage.WriteSparkline",
            "Network.NicName",
            "Network.DownText",
            "Network.UpText",
            "Network.DownSparkline",
            "Network.UpSparkline",
            "Network.AllRows",
            "Thermal.CpuPackageText",
            "Thermal.CpuPowerText",
            "Thermal.MotherboardText",
            "Thermal.VrmText",
            "Thermal.CoreTemperatures",
            "Thermal.OtherTemperatures",
            "Thermal.Fans",
        ];

        foreach (string forbidden in forbiddenDetailProps)
        {
            Assert.IsFalse(
                changedProps.Contains(forbidden),
                $"Detail property '{forbidden}' should NOT fire PropertyChanged while section is collapsed.");
        }

        // コレクションや配列が生成されていないことを検証
        Assert.AreEqual(0, vm.Process.Rows.Count);
        Assert.AreEqual(0, vm.Storage.Rows.Count);
        Assert.AreEqual(0, vm.Cpu.Sparkline.Length);
        Assert.AreEqual(0, vm.Gpu.Sparkline.Length);
        Assert.AreEqual(0, vm.Memory.Sparkline.Length);
        Assert.AreEqual(0, vm.Storage.ReadSparkline.Length);
        Assert.AreEqual(0, vm.Network.DownSparkline.Length);
        Assert.AreEqual(0, vm.Thermal.CoreTemperatures.Count);
        Assert.AreEqual(0, vm.MemoryModules.Rows.Count);
        Assert.AreEqual(0, vm.Memory.PageFileRows.Count);
    }

    [STATestMethod]
    public void Collapsed_SummaryAndAlertLevelsUpdateEverySample()
    {
        var hub = MetricsHub.CreateForTest();
        var initial = CreateSampleSnapshot(
            cpuUsage: 10.0,
            cpuTemp: 50.0,
            gpuUsage: 10.0,
            gpuTemp: 45.0,
            gpuHotspot: 50.0,
            memUsed: 4UL * 1024 * 1024 * 1024,
            committed: 4UL * 1024 * 1024 * 1024,
            commitLimit: 16UL * 1024 * 1024 * 1024,
            diskTemp: 40.0,
            netRecv: 1000,
            netSend: 500,
            thermalCpu: 50.0);

        hub.PublishSnapshotForTest(initial);

        var settings = new AppSettings();
        settings.ExpandedSections["cpu"] = false;
        settings.ExpandedSections["gpu"] = false;
        settings.ExpandedSections["memory"] = false;
        settings.ExpandedSections["storage"] = false;
        settings.ExpandedSections["network"] = false;
        settings.ExpandedSections["thermal"] = false;
        settings.ExpandedSections["process"] = false;

        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, settings);

        // 初期サマリーと警告レベル（None）を確認
        Assert.AreEqual(AlertLevel.None, vm.Cpu.AlertLevel);
        Assert.AreEqual(AlertLevel.None, vm.Gpu.AlertLevel);
        Assert.AreEqual(AlertLevel.None, vm.Memory.AlertLevel);
        Assert.AreEqual(AlertLevel.None, vm.Storage.AlertLevel);
        Assert.AreEqual(AlertLevel.None, vm.Thermal.AlertLevel);

        // 警告値（危険温度・コミット逼迫）を含むスナップショットを発行
        var criticalSnapshot = CreateSampleSnapshot(
            cpuUsage: 95.0,
            cpuTemp: 95.0,       // CPU critical: >= 90
            gpuUsage: 99.0,
            gpuTemp: 85.0,
            gpuHotspot: 105.0,   // GPU hotspot critical: >= 100
            memUsed: 15UL * 1024 * 1024 * 1024,
            committed: 19UL * 1024 * 1024 * 1024,
            commitLimit: 20UL * 1024 * 1024 * 1024, // commit critical: >= 95%
            diskTemp: 85.0,      // Disk critical: >= critical temp (80.0)
            netRecv: 125_000_000, // 1 Gbps
            netSend: 62_500_000,  // 500 Mbps
            thermalCpu: 95.0,
            fanRpm: 0);          // Cooling fault: Caution (CPU高温 + ファン0RPM、このカテゴリにCriticalは無し)

        hub.PublishSnapshotForTest(criticalSnapshot);
        vm.ApplyLatestSnapshot();

        // 各セクション折りたたみ中にもかかわらず、要約と AlertLevel が最新値へ即座に更新されることを検証
        Assert.AreEqual(AlertLevel.Critical, vm.Cpu.AlertLevel, "CPU temperature alert must update while collapsed.");
        StringAssert.Contains(vm.Cpu.Summary, "95%");
        StringAssert.Contains(vm.Cpu.Summary, "95°C");

        Assert.AreEqual(AlertLevel.Critical, vm.Gpu.AlertLevel, "GPU hotspot alert must update while collapsed.");
        StringAssert.Contains(vm.Gpu.Summary, "99%");
        StringAssert.Contains(vm.Gpu.Summary, "85°C");

        Assert.AreEqual(AlertLevel.Critical, vm.Memory.AlertLevel, "Memory commit alert must update while collapsed.");
        StringAssert.Contains(vm.Memory.Summary, "15 GB / 16 GB");

        Assert.AreEqual(AlertLevel.Critical, vm.Storage.AlertLevel, "Storage alert must update while collapsed.");
        StringAssert.Contains(vm.Storage.Summary, "1 ドライブ");

        StringAssert.Contains(vm.Network.Summary, "1.0 Gbps");
        StringAssert.Contains(vm.Network.Summary, "500 Mbps");

        Assert.AreEqual(AlertLevel.Caution, vm.Thermal.AlertLevel, "Thermal alert must update while collapsed.");
        StringAssert.Contains(vm.Thermal.Summary, "95°C");
    }

    [STATestMethod]
    public void Collapsed_AlertLevelTransitionsBackToNone_WhenValuesNormalize()
    {
        var hub = MetricsHub.CreateForTest();
        var initialCritical = CreateSampleSnapshot(
            cpuUsage: 95.0,
            cpuTemp: 95.0,
            gpuTemp: 85.0,
            gpuHotspot: 105.0,
            committed: 19UL * 1024 * 1024 * 1024,
            commitLimit: 20UL * 1024 * 1024 * 1024,
            diskTemp: 85.0,
            thermalCpu: 95.0,
            fanRpm: 0);

        hub.PublishSnapshotForTest(initialCritical);

        var settings = new AppSettings();
        settings.ExpandedSections["cpu"] = false;
        settings.ExpandedSections["gpu"] = false;
        settings.ExpandedSections["memory"] = false;
        settings.ExpandedSections["storage"] = false;
        settings.ExpandedSections["thermal"] = false;

        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, settings);

        // 初期状態で Critical / Caution になっていることを確認
        Assert.AreEqual(AlertLevel.Critical, vm.Cpu.AlertLevel);
        Assert.AreEqual(AlertLevel.Critical, vm.Gpu.AlertLevel);
        Assert.AreEqual(AlertLevel.Critical, vm.Memory.AlertLevel);
        Assert.AreEqual(AlertLevel.Critical, vm.Storage.AlertLevel);
        Assert.AreEqual(AlertLevel.Caution, vm.Thermal.AlertLevel);

        // 正常値に戻ったスナップショットを発行
        var normalSnapshot = CreateSampleSnapshot(
            cpuUsage: 25.0,
            cpuTemp: 45.0,
            gpuTemp: 40.0,
            gpuHotspot: 50.0,
            committed: 6UL * 1024 * 1024 * 1024,
            commitLimit: 20UL * 1024 * 1024 * 1024,
            diskTemp: 35.0,
            thermalCpu: 45.0,
            fanRpm: 1200);

        hub.PublishSnapshotForTest(normalSnapshot);
        vm.ApplyLatestSnapshot();

        // 折りたたみ中であっても警告解除（None）が即座に反映されることを検証
        Assert.AreEqual(AlertLevel.None, vm.Cpu.AlertLevel, "CPU alert should clear to None while collapsed.");
        Assert.AreEqual(AlertLevel.None, vm.Gpu.AlertLevel, "GPU alert should clear to None while collapsed.");
        Assert.AreEqual(AlertLevel.None, vm.Memory.AlertLevel, "Memory alert should clear to None while collapsed.");
        Assert.AreEqual(AlertLevel.None, vm.Storage.AlertLevel, "Storage alert should clear to None while collapsed.");
        Assert.AreEqual(AlertLevel.None, vm.Thermal.AlertLevel, "Thermal alert should clear to None while collapsed.");
    }

    [STATestMethod]
    public void Collapsed_StorageBusyAlert_UpdatesAndClearsHeaderAlertLevel()
    {
        var hub = MetricsHub.CreateForTest();
        var initial = CreateSampleSnapshot(diskBusy: 10.0, diskBusyAlertLevel: AlertLevel.None);
        hub.PublishSnapshotForTest(initial);

        var settings = new AppSettings();
        settings.ExpandedSections["storage"] = false;

        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, settings);

        // 折りたたみ初期状態
        Assert.IsFalse(vm.Storage.IsExpanded);
        Assert.AreEqual(0, vm.Storage.Rows.Count);
        Assert.AreEqual(AlertLevel.None, vm.Storage.AlertLevel);

        // 1. Caution 状態のディスクスナップショットを発行
        var cautionSnapshot = CreateSampleSnapshot(diskBusy: 95.0, diskBusyAlertLevel: AlertLevel.Caution);
        hub.PublishSnapshotForTest(cautionSnapshot);
        vm.ApplyLatestSnapshot();

        Assert.AreEqual(AlertLevel.Caution, vm.Storage.AlertLevel, "StorageAlertLevel must reflect Caution busy alert while collapsed.");
        Assert.AreEqual(0, vm.Storage.Rows.Count, "StorageRows must remain unpopulated while collapsed.");

        // 2. Critical 状態へ遷移
        var criticalSnapshot = CreateSampleSnapshot(diskBusy: 99.0, diskBusyAlertLevel: AlertLevel.Critical);
        hub.PublishSnapshotForTest(criticalSnapshot);
        vm.ApplyLatestSnapshot();

        Assert.AreEqual(AlertLevel.Critical, vm.Storage.AlertLevel, "StorageAlertLevel must reflect Critical busy alert while collapsed.");

        // 3. 正常値（None）へ復帰
        var clearedSnapshot = CreateSampleSnapshot(diskBusy: 20.0, diskBusyAlertLevel: AlertLevel.None);
        hub.PublishSnapshotForTest(clearedSnapshot);
        vm.ApplyLatestSnapshot();

        Assert.AreEqual(AlertLevel.None, vm.Storage.AlertLevel, "StorageAlertLevel must clear to None when busy alert is cleared.");
    }

    [STATestMethod]
    public void CollapsedToExpanded_ImmediatelyAppliesLatestSnapshotToDetails()
    {
        var hub = MetricsHub.CreateForTest();
        var initial = CreateSampleSnapshot(cpuUsage: 20.0, gpuUsage: 25.0);
        hub.PublishSnapshotForTest(initial);

        var settings = new AppSettings();
        settings.ExpandedSections["cpu"] = false;
        settings.ExpandedSections["gpu"] = false;
        settings.ExpandedSections["memory"] = false;
        settings.ExpandedSections["memory-modules"] = false;
        settings.ExpandedSections["storage"] = false;
        settings.ExpandedSections["network"] = false;
        settings.ExpandedSections["network-all"] = false;
        settings.ExpandedSections["thermal"] = false;
        settings.ExpandedSections["process"] = false;

        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, settings);

        // 新しいスナップショットを発行
        var latestSnapshot = CreateSampleSnapshot(
            cpuUsage: 77.0,
            cpuTemp: 68.0,
            gpuUsage: 88.0,
            gpuTemp: 62.0,
            gpuHotspot: 72.0,
            memUsed: 10UL * 1024 * 1024 * 1024,
            diskRead: 12 * 1024 * 1024,
            diskWrite: 34 * 1024 * 1024,
            netRecv: 25_000_000,
            netSend: 12_500_000,
            thermalCpu: 68.0);

        hub.PublishSnapshotForTest(latestSnapshot);
        // この時点では折りたたみ中のため detail はまだ未反映
        vm.ApplyLatestSnapshot();
        Assert.AreEqual("0%", vm.Cpu.UsageText);
        Assert.AreEqual(0, vm.Storage.Rows.Count);
        Assert.AreEqual(0, vm.Process.Rows.Count);

        // 1. CPU を展開 -> 即座に latestSnapshot の値が反映される
        vm.Cpu.IsExpanded = true;
        Assert.AreEqual("77%", vm.Cpu.UsageText);
        Assert.AreEqual("68°C", vm.Cpu.TemperatureText);
        Assert.IsTrue(vm.Cpu.Sparkline.Length > 0);
        Assert.AreEqual(4, vm.Cpu.CoreValues.Count);

        // 2. GPU を展開 -> 即座に反映
        vm.Gpu.IsExpanded = true;
        Assert.AreEqual("88%", vm.Gpu.UsageText);
        Assert.AreEqual("62 / 72 °C", vm.Gpu.TemperatureHotspotText);
        Assert.IsTrue(vm.Gpu.Sparkline.Length > 0);

        // 3. Memory を展開 -> 即座に反映
        vm.Memory.IsExpanded = true;
        StringAssert.Contains(vm.Memory.UsageText, "10 GB / 16 GB");
        Assert.IsTrue(vm.Memory.StackedValues.Count > 0);
        Assert.IsTrue(vm.Memory.Sparkline.Length > 0);
        Assert.AreEqual(1, vm.Memory.PageFileRows.Count);

        // 4. MemoryModules を展開 -> 即座に反映
        Assert.AreEqual(0, vm.MemoryModules.Rows.Count);
        vm.MemoryModules.IsExpanded = true;
        Assert.AreEqual(1, vm.MemoryModules.Rows.Count);
        Assert.AreEqual("DIMM 1", vm.MemoryModules.Rows[0].SlotText);
        StringAssert.Contains(vm.MemoryModules.SlotSummaryText, "8GB DDR4-3200");

        // 5. Storage を展開 -> 即座に反映
        vm.Storage.IsExpanded = true;
        Assert.IsTrue(vm.Storage.Rows.Count > 0, "StorageRows should be immediately populated on expand.");
        StringAssert.Contains(vm.Storage.ReadLineText, "12 MB/s");
        StringAssert.Contains(vm.Storage.WriteLineText, "34 MB/s");
        Assert.IsTrue(vm.Storage.ReadSparkline.Length > 0);

        // 6. Network を展開 -> 即座に反映
        vm.Network.IsExpanded = true;
        Assert.AreEqual("Ethernet 1", vm.Network.NicName);
        StringAssert.Contains(vm.Network.DownText, "200 Mbps");
        StringAssert.Contains(vm.Network.UpText, "100 Mbps");
        Assert.IsTrue(vm.Network.DownSparkline.Length > 0);

        // 7. NetworkAll を展開 -> 即座に secondary rows が作成される
        Assert.AreEqual(0, vm.Network.AllRows.Count);
        vm.Network.IsAllExpanded = true;
        Assert.AreEqual(2, vm.Network.AllRows.Count, "Secondary network adapters should be created when expanded.");

        // 8. Thermal を展開 -> 即座に反映
        vm.Thermal.IsExpanded = true;
        Assert.AreEqual("68°C", vm.Thermal.CpuPackageText);
        Assert.AreEqual(1, vm.Thermal.CoreTemperatures.Count);
        Assert.AreEqual(1, vm.Thermal.Fans.Count);

        // 9. Process を展開 -> 即座に反映
        vm.Process.IsExpanded = true;
        Assert.AreEqual(2, vm.Process.Rows.Count, "Processes should be populated immediately on expand.");
        Assert.AreEqual("proc_a.exe", vm.Process.Rows[0].Name);
    }

    [STATestMethod]
    public void RoundTrip_CollapsedExpandedCollapsed_RetainsCorrectValuesAndStopsUpdating()
    {
        var hub = MetricsHub.CreateForTest();
        var snapshot1 = CreateSampleSnapshot(cpuUsage: 30.0, cpuTemp: 55.0);
        hub.PublishSnapshotForTest(snapshot1);

        var settings = new AppSettings();
        settings.ExpandedSections["cpu"] = false;

        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, settings);

        // 1. 折りたたみ中: snapshot1 の詳細は反映されていない
        Assert.AreEqual("0%", vm.Cpu.UsageText);

        // 2. 展開: snapshot1 の詳細が即反映
        vm.Cpu.IsExpanded = true;
        Assert.AreEqual("30%", vm.Cpu.UsageText);
        Assert.AreEqual("55°C", vm.Cpu.TemperatureText);

        // 3. 展開中に snapshot2 到着: 更新される
        var snapshot2 = CreateSampleSnapshot(cpuUsage: 60.0, cpuTemp: 65.0);
        hub.PublishSnapshotForTest(snapshot2);
        vm.ApplyLatestSnapshot();
        Assert.AreEqual("60%", vm.Cpu.UsageText);
        Assert.AreEqual("65°C", vm.Cpu.TemperatureText);

        // 4. 再び折りたたむ: 値が壊れず残る
        vm.Cpu.IsExpanded = false;
        Assert.AreEqual("60%", vm.Cpu.UsageText);

        // 5. 折りたたみ中に snapshot3 到着: Summary は更新されるが Detail は更新されない
        var snapshot3 = CreateSampleSnapshot(cpuUsage: 85.0, cpuTemp: 78.0);
        hub.PublishSnapshotForTest(snapshot3);
        vm.ApplyLatestSnapshot();

        StringAssert.Contains(vm.Cpu.Summary, "85%");
        StringAssert.Contains(vm.Cpu.Summary, "78°C");
        Assert.AreEqual("60%", vm.Cpu.UsageText, "Detail CpuUsageText must not update while re-collapsed.");
        Assert.AreEqual("65°C", vm.Cpu.TemperatureText, "Detail CpuTemperatureText must not update while re-collapsed.");

        // 6. 再度展開: 最新 snapshot3 が即反映される
        vm.Cpu.IsExpanded = true;
        Assert.AreEqual("85%", vm.Cpu.UsageText);
        Assert.AreEqual("78°C", vm.Cpu.TemperatureText);
    }

    [STATestMethod]
    public void MemoryModules_SubSection_Gating()
    {
        var hub = MetricsHub.CreateForTest();
        var initial = CreateSampleSnapshot(
            customModules: new MemoryModuleInfo[]
            {
                new()
                {
                    Slot = "DIMM 1",
                    CapacityBytes = 16UL * 1024 * 1024 * 1024,
                    SpeedMhz = 3600,
                    MemoryType = "DDR4",
                },
                new()
                {
                    Slot = "DIMM 2",
                    CapacityBytes = 16UL * 1024 * 1024 * 1024,
                    SpeedMhz = 3600,
                    MemoryType = "DDR4",
                },
            });
        hub.PublishSnapshotForTest(initial);

        var settings = new AppSettings();
        settings.ExpandedSections["memory"] = true;
        settings.ExpandedSections["memory-modules"] = false;

        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, settings);

        // 親(memory)は展開中だが子(memory-modules)は折りたたみ中
        Assert.IsTrue(vm.Memory.IsExpanded);
        Assert.IsFalse(vm.MemoryModules.IsExpanded);

        // 子セクションの要約（Summary）は更新される
        Assert.AreEqual("2 本", vm.MemoryModules.Summary);
        // 子セクションの詳細（Detail: 行VMリストおよびスロット要約）は未生成
        Assert.AreEqual(0, vm.MemoryModules.Rows.Count);
        Assert.AreEqual("—", vm.MemoryModules.SlotSummaryText);

        // 子を展開 -> 即座に最新スナップショットから反映される
        vm.MemoryModules.IsExpanded = true;
        Assert.AreEqual(2, vm.MemoryModules.Rows.Count);
        Assert.AreEqual("DIMM 1", vm.MemoryModules.Rows[0].SlotText);
        Assert.AreEqual("DIMM 2", vm.MemoryModules.Rows[1].SlotText);
        StringAssert.Contains(vm.MemoryModules.SlotSummaryText, "16GB DDR4-3200 × 2");

        // 子を折りたたむ -> 行VMリストは残る
        vm.MemoryModules.IsExpanded = false;
        Assert.AreEqual(2, vm.MemoryModules.Rows.Count);

        // 折りたたみ中に新しいモジュール構成が届く
        var newModules = new MemoryModuleInfo[]
        {
            new()
            {
                Slot = "DIMM 1",
                CapacityBytes = 32UL * 1024 * 1024 * 1024,
                SpeedMhz = 3200,
                MemoryType = "DDR4",
            },
        };
        var updated = CreateSampleSnapshot(customModules: newModules);
        hub.PublishSnapshotForTest(updated);
        vm.ApplyLatestSnapshot();

        // 折りたたみ中は Summary だけが "1 本" に更新され、MemoryModules は更新されない
        Assert.AreEqual("1 本", vm.MemoryModules.Summary);
        Assert.AreEqual(2, vm.MemoryModules.Rows.Count, "MemoryModules must not be rebuilt while collapsed.");

        // 再展開時に即座に新しい構成へ反映される
        vm.MemoryModules.IsExpanded = true;
        Assert.AreEqual(1, vm.MemoryModules.Rows.Count);
        Assert.AreEqual("32GB", vm.MemoryModules.Rows[0].CapacityText);
        StringAssert.Contains(vm.MemoryModules.SlotSummaryText, "32GB DDR4-3200 × 1");
    }

    [STATestMethod]
    public void ReferenceEqualityGuards_DoNotRecreateViewModels_WhenReferencesAreUnchanged()
    {
        var hub = MetricsHub.CreateForTest();

        var modules = new MemoryModuleInfo[]
        {
            new() { Slot = "DIMM 1", CapacityBytes = 8UL * 1024 * 1024 * 1024, SpeedMhz = 3200, MemoryType = "DDR4" },
        };
        var pageFiles = new PageFileInfo[]
        {
            new() { Path = "C:\\pagefile.sys", TotalBytes = 4UL * 1024 * 1024 * 1024, UsedBytes = 1UL * 1024 * 1024 * 1024, PeakBytes = 2UL * 1024 * 1024 * 1024, UsagePercent = 25.0 },
        };
        var processes = new ProcessInfo[]
        {
            new(1001, "proc_a.exe", 25.0, 500UL * 1024 * 1024),
        };
        var thermal = new ThermalSnapshot
        {
            IsAvailable = true,
            IsElevated = true,
            CpuPackageTemperatureC = 50.0,
            CpuCoreTemperatures = new SensorReading[] { new("Core 0", 50.0) },
            Fans = new SensorReading[] { new("Fan 1", 1200) },
        };

        var initial = CreateSampleSnapshot(
            customModules: modules,
            customPageFiles: pageFiles,
            customProcesses: processes,
            customThermal: thermal);

        hub.PublishSnapshotForTest(initial);

        var settings = new AppSettings();
        settings.ExpandedSections["memory"] = true;
        settings.ExpandedSections["memory-modules"] = true;
        settings.ExpandedSections["thermal"] = true;
        settings.ExpandedSections["process"] = true;

        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, settings);

        IReadOnlyList<MemoryModuleRowViewModel> initialModules = vm.MemoryModules.Rows;
        IReadOnlyList<PageFileRowViewModel> initialPageFiles = vm.Memory.PageFileRows;
        IReadOnlyList<SensorRowViewModel> initialThermalCores = vm.Thermal.CoreTemperatures;
        int initialProcessCount = vm.Process.Rows.Count;

        // 同じ参照のリスト/インスタンスを載せた新しい snapshot を発行
        var sameReferenceSnapshot = CreateSampleSnapshot(
            cpuUsage: 99.0, // fast tick の値だけ変更
            customModules: modules,
            customPageFiles: pageFiles,
            customProcesses: processes,
            customThermal: thermal);

        hub.PublishSnapshotForTest(sameReferenceSnapshot);
        vm.ApplyLatestSnapshot();

        // 参照等価により再生成されていないことを検証
        Assert.AreSame(initialModules, vm.MemoryModules.Rows, "MemoryModules should not be recreated when list reference is unchanged.");
        Assert.AreSame(initialPageFiles, vm.Memory.PageFileRows, "PageFileRows should not be recreated when list reference is unchanged.");
        Assert.AreSame(initialThermalCores, vm.Thermal.CoreTemperatures, "ThermalCoreTemperatures should not be recreated when thermal reference is unchanged.");
        Assert.AreEqual(initialProcessCount, vm.Process.Rows.Count);

        // 異なる参照のリストを載せた snapshot を発行
        var newModules = new MemoryModuleInfo[]
        {
            new() { Slot = "DIMM 1", CapacityBytes = 16UL * 1024 * 1024 * 1024, SpeedMhz = 3200, MemoryType = "DDR4" },
        };
        var newPageFiles = new PageFileInfo[]
        {
            new() { Path = "D:\\pagefile.sys", TotalBytes = 8UL * 1024 * 1024 * 1024, UsedBytes = 2UL * 1024 * 1024 * 1024, PeakBytes = 3UL * 1024 * 1024 * 1024, UsagePercent = 25.0 },
        };
        var newThermal = new ThermalSnapshot
        {
            IsAvailable = true,
            IsElevated = true,
            CpuPackageTemperatureC = 60.0,
            CpuCoreTemperatures = new SensorReading[] { new("Core 0", 60.0), new("Core 1", 58.0) },
            Fans = new SensorReading[] { new("Fan 1", 1400) },
        };
        var differentReferenceSnapshot = CreateSampleSnapshot(
            customModules: newModules,
            customPageFiles: newPageFiles,
            customThermal: newThermal);

        hub.PublishSnapshotForTest(differentReferenceSnapshot);
        vm.ApplyLatestSnapshot();

        // 参照が変わったため再生成されていることを検証
        Assert.AreNotSame(initialModules, vm.MemoryModules.Rows, "MemoryModules should be recreated when list reference changes.");
        Assert.AreNotSame(initialPageFiles, vm.Memory.PageFileRows, "PageFileRows should be recreated when list reference changes.");
        Assert.AreNotSame(initialThermalCores, vm.Thermal.CoreTemperatures, "ThermalCoreTemperatures should be recreated when thermal reference changes.");
    }

    [STATestMethod]
    public void Expanded_AllDetailsUpdateEverySample()
    {
        var hub = MetricsHub.CreateForTest();
        var initial = CreateSampleSnapshot(cpuUsage: 10.0, gpuUsage: 15.0);
        hub.PublishSnapshotForTest(initial);

        var settings = new AppSettings();
        // 全セクションを展開状態にする
        settings.ExpandedSections["cpu"] = true;
        settings.ExpandedSections["gpu"] = true;
        settings.ExpandedSections["memory"] = true;
        settings.ExpandedSections["memory-modules"] = true;
        settings.ExpandedSections["storage"] = true;
        settings.ExpandedSections["network"] = true;
        settings.ExpandedSections["network-all"] = true;
        settings.ExpandedSections["thermal"] = true;
        settings.ExpandedSections["process"] = true;

        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, settings);

        // 初期状態で展開されていることを確認
        Assert.AreEqual("10%", vm.Cpu.UsageText);
        Assert.AreEqual("15%", vm.Gpu.UsageText);
        Assert.IsTrue(vm.Storage.Rows.Count > 0);
        Assert.AreEqual(2, vm.Process.Rows.Count);
        Assert.AreEqual(2, vm.Network.AllRows.Count);
        Assert.AreEqual(1, vm.MemoryModules.Rows.Count);

        // 新しいスナップショットを発行
        var updated = CreateSampleSnapshot(
            cpuUsage: 65.0,
            cpuTemp: 58.0,
            gpuUsage: 75.0,
            gpuTemp: 60.0,
            gpuHotspot: 68.0,
            memUsed: 12UL * 1024 * 1024 * 1024,
            diskRead: 8 * 1024 * 1024,
            diskWrite: 16 * 1024 * 1024,
            netRecv: 50_000_000,
            netSend: 20_000_000,
            thermalCpu: 58.0);

        hub.PublishSnapshotForTest(updated);
        vm.ApplyLatestSnapshot();

        // 展開中は全 detail が毎サンプル更新されることを検証
        Assert.AreEqual("65%", vm.Cpu.UsageText);
        Assert.AreEqual("58°C", vm.Cpu.TemperatureText);
        Assert.AreEqual("75%", vm.Gpu.UsageText);
        Assert.AreEqual("60 / 68 °C", vm.Gpu.TemperatureHotspotText);
        StringAssert.Contains(vm.Memory.UsageText, "12 GB / 16 GB");
        StringAssert.Contains(vm.Storage.ReadLineText, "8.0 MB/s");
        StringAssert.Contains(vm.Storage.WriteLineText, "16 MB/s");
        StringAssert.Contains(vm.Network.DownText, "400 Mbps");
        StringAssert.Contains(vm.Network.UpText, "160 Mbps");
        Assert.AreEqual("58°C", vm.Thermal.CpuPackageText);
        Assert.AreEqual(2, vm.Process.Rows.Count);
        Assert.AreEqual(2, vm.Network.AllRows.Count);
    }

    private static MetricsSnapshot WithZ(MetricsSnapshot snapshot, VolumeSnapshot z) =>
        snapshot with { Volumes = snapshot.Volumes.Concat(new[] { z }).ToArray() };

    private static VolumeSnapshot NetworkZ(bool isReady, bool isAuthFailed) => new()
    {
        DriveLetter = "Z:", Kind = VolumeKind.Network, NetworkPath = @"\\yuzu.local\share",
        IsReady = isReady, IsAuthFailed = isAuthFailed,
        TotalBytes = isReady ? 1000UL : 0UL, UsedBytes = isReady ? 250UL : 0UL, FreeBytes = isReady ? 750UL : 0UL, UsedPercent = isReady ? 25.0 : 0.0,
    };

    [STATestMethod]
    public void B25_AuthFailedNetworkVolume_ShowsDashAndNoAlert_ExpandedAndCollapsed()
    {
        var hub = MetricsHub.CreateForTest();
        var snapshot = WithZ(CreateSampleSnapshot(), NetworkZ(isReady: false, isAuthFailed: true));
        hub.PublishSnapshotForTest(snapshot);
        var settings = new AppSettings();
        settings.ExpandedSections["storage"] = true;
        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, settings, _ => { });
        vm.ApplyLatestSnapshot();
        StorageRowViewModel row = vm.Storage.Rows.Single(r => r.Kind == StorageRowKind.Network);
        Assert.AreEqual("—", row.CapacityText);
        Assert.AreEqual(AlertLevel.None, row.AlertLevel);
        Assert.AreEqual(AlertLevel.None, vm.Storage.AlertLevel);

        settings.ExpandedSections["storage"] = false;
        using var collapsed = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, settings, _ => { });
        collapsed.ApplyLatestSnapshot();
        Assert.AreEqual(0, collapsed.Storage.Rows.Count);
        Assert.AreEqual(AlertLevel.None, collapsed.Storage.AlertLevel);
    }

    [STATestMethod]
    public void B25_DisconnectedNetworkVolume_AlertsOnRowAndHeader_AndOnlyHeaderWhenCollapsed()
    {
        var hub = MetricsHub.CreateForTest();
        var snapshot = WithZ(CreateSampleSnapshot(), NetworkZ(isReady: false, isAuthFailed: false));
        hub.PublishSnapshotForTest(snapshot);
        var settings = new AppSettings();
        settings.ExpandedSections["storage"] = true;
        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, settings, _ => { });
        vm.ApplyLatestSnapshot();
        Assert.AreEqual(AlertLevel.Caution, vm.Storage.Rows.Single(r => r.Kind == StorageRowKind.Network).AlertLevel);
        Assert.AreEqual(AlertLevel.Caution, vm.Storage.AlertLevel);

        settings.ExpandedSections["storage"] = false;
        using var collapsed = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, settings, _ => { });
        collapsed.ApplyLatestSnapshot();
        Assert.AreEqual(0, collapsed.Storage.Rows.Count, "折りたたみ時は行を作らない。");
        Assert.AreEqual(AlertLevel.Caution, collapsed.Storage.AlertLevel, "折りたたみ時も見出しだけは Caution。");
    }

    /// <summary>サイドバーのセクションの VM（B-09）。プロパティの網羅的な確認に使う。</summary>
    private static SectionViewModel[] Sections(SidebarViewModel vm) =>
        [vm.Cpu, vm.Gpu, vm.Memory, vm.MemoryModules, vm.Storage, vm.Network, vm.Thermal, vm.Process];

    /// <summary>セクションの VM と、通知の名前に付ける接頭辞（SidebarViewModel のプロパティ名）。</summary>
    private static (string Prefix, SectionViewModel Section)[] NamedSections(SidebarViewModel vm) =>
    [
        (nameof(vm.Cpu), vm.Cpu), (nameof(vm.Gpu), vm.Gpu), (nameof(vm.Memory), vm.Memory), (nameof(vm.MemoryModules), vm.MemoryModules),
        (nameof(vm.Storage), vm.Storage), (nameof(vm.Network), vm.Network), (nameof(vm.Thermal), vm.Thermal), (nameof(vm.Process), vm.Process),
    ];
}
