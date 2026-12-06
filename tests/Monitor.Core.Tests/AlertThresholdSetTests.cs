using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Core.Alerts;
using Monitor.Core.Models;

namespace Monitor.Core.Tests;

/// <summary>B-06: 警告閾値の上書き（settings.json）を、既定値に重ねた <see cref="AlertThresholdSet"/> へ解決する。</summary>
[TestClass]
public sealed class AlertThresholdSetTests
{
    [TestMethod]
    public void Default_MatchesTheBuiltInConstants()
    {
        AlertThresholdSet t = AlertThresholdSet.Default;
        Assert.AreEqual(AlertThresholds.DriveUsedPercentCaution, t.DriveUsedPercentCaution);
        Assert.AreEqual(AlertThresholds.DriveFreeGbCaution, t.DriveFreeGbCaution);
        Assert.AreEqual(AlertThresholds.DriveUsedPercentCritical, t.DriveUsedPercentCritical);
        Assert.AreEqual(AlertThresholds.DriveFreeGbCritical, t.DriveFreeGbCritical);
        Assert.AreEqual(AlertThresholds.CommitPercentCaution, t.CommitPercentCaution);
        Assert.AreEqual(AlertThresholds.CommitPercentCritical, t.CommitPercentCritical);
        Assert.AreEqual(AlertThresholds.CpuTempCautionC, t.CpuTempCautionC);
        Assert.AreEqual(AlertThresholds.CpuTempCriticalC, t.CpuTempCriticalC);
        Assert.AreEqual(AlertThresholds.GpuCoreTempCautionC, t.GpuCoreTempCautionC);
        Assert.AreEqual(AlertThresholds.GpuCoreTempCriticalC, t.GpuCoreTempCriticalC);
        Assert.AreEqual(AlertThresholds.GpuHotspotTempCautionC, t.GpuHotspotTempCautionC);
        Assert.AreEqual(AlertThresholds.GpuHotspotTempCriticalC, t.GpuHotspotTempCriticalC);
        Assert.AreEqual(AlertThresholds.MotherboardTempCautionC, t.MotherboardTempCautionC);
        Assert.AreEqual(AlertThresholds.DiskTempCriticalFallbackMarginC, t.DiskTempCriticalFallbackMarginC);

        // 媒体ごとの既定値は今までと同じ（HDD は 55/65°C、SSD と NVMe は 70/80°C）。Busy は 3 媒体とも同じ。
        Assert.AreEqual(55.0, t.ForMedia(DiskMedia.Hdd).TemperatureCautionC);
        Assert.AreEqual(65.0, t.ForMedia(DiskMedia.Hdd).TemperatureCriticalC);
        foreach (DiskMedia media in new[] { DiskMedia.Ssd, DiskMedia.Nvme })
        {
            Assert.AreEqual(70.0, t.ForMedia(media).TemperatureCautionC);
            Assert.AreEqual(80.0, t.ForMedia(media).TemperatureCriticalC);
        }

        foreach (DiskMedia media in Enum.GetValues<DiskMedia>())
        {
            DiskMediaThresholds m = t.ForMedia(media);
            Assert.AreEqual(95.0, m.BusyCautionPercent);
            Assert.AreEqual(TimeSpan.FromSeconds(5), m.BusyCautionDuration);
            Assert.AreEqual(99.0, m.BusyCriticalPercent);
            Assert.AreEqual(TimeSpan.FromSeconds(15), m.BusyCriticalDuration);
            Assert.AreEqual(85.0, m.BusyRecoveryPercent);
            Assert.AreEqual(TimeSpan.FromSeconds(15), m.BusyRecoveryDuration);
        }
    }

    [TestMethod]
    public void NullOrEmptyOverrides_GiveDefaults()
    {
        Assert.AreSame(AlertThresholdSet.Default, AlertThresholdSet.FromOverrides(null));
        AlertThresholdSet empty = AlertThresholdSet.FromOverrides(new AlertThresholdOverrides { Hdd = new DiskMediaOverride(), Drive = new DriveCapacityOverride() });
        Assert.AreEqual(AlertThresholdSet.Default.CpuTempCautionC, empty.CpuTempCautionC);
        Assert.AreEqual(AlertThresholdSet.Default.ForMedia(DiskMedia.Hdd).BusyCautionPercent, empty.ForMedia(DiskMedia.Hdd).BusyCautionPercent);
    }

    [TestMethod]
    public void ValidOverrides_ReplaceOnlyTheNamedValues()
    {
        AlertThresholdSet t = AlertThresholdSet.FromOverrides(new AlertThresholdOverrides
        {
            CpuTemperature = new LevelOverride { Caution = 80 },
            MemoryCommitPercent = new LevelOverride { Caution = 70, Critical = 90 },
            Drive = new DriveCapacityOverride { UsedPercentCaution = 80, FreeGbCaution = 100 },
            MotherboardTemperatureCaution = 70,
            DiskTemperatureCriticalMargin = 15,
            Hdd = new DiskMediaOverride { TemperatureCaution = 50, BusyCautionPercent = 90, BusyCautionSeconds = 20, BusyRecoveryPercent = 70 },
        });

        Assert.AreEqual(80.0, t.CpuTempCautionC);
        Assert.AreEqual(95.0, t.CpuTempCriticalC, "省略した危険側は既定値");
        Assert.AreEqual(70.0, t.CommitPercentCaution);
        Assert.AreEqual(90.0, t.CommitPercentCritical);
        Assert.AreEqual(80.0, t.DriveUsedPercentCaution);
        Assert.AreEqual(100.0, t.DriveFreeGbCaution);
        Assert.AreEqual(95.0, t.DriveUsedPercentCritical);
        Assert.AreEqual(70.0, t.MotherboardTempCautionC);
        Assert.AreEqual(15.0, t.DiskTempCriticalFallbackMarginC);
        Assert.AreEqual(50.0, t.ForMedia(DiskMedia.Hdd).TemperatureCautionC);
        Assert.AreEqual(65.0, t.ForMedia(DiskMedia.Hdd).TemperatureCriticalC);
        Assert.AreEqual(90.0, t.ForMedia(DiskMedia.Hdd).BusyCautionPercent);
        Assert.AreEqual(TimeSpan.FromSeconds(20), t.ForMedia(DiskMedia.Hdd).BusyCautionDuration);
        Assert.AreEqual(70.0, t.ForMedia(DiskMedia.Hdd).BusyRecoveryPercent);
        Assert.AreEqual(95.0, t.ForMedia(DiskMedia.Ssd).BusyCautionPercent, "他の媒体は変わらない");
        Assert.AreEqual(95.0, t.ForMedia(DiskMedia.Nvme).BusyCautionPercent);
    }

    [TestMethod]
    public void OutOfRangeValues_AreClamped()
    {
        AlertThresholdSet t = AlertThresholdSet.FromOverrides(new AlertThresholdOverrides
        {
            CpuTemperature = new LevelOverride { Caution = -20, Critical = 900 },
            MemoryCommitPercent = new LevelOverride { Caution = 0, Critical = 500 },
            Drive = new DriveCapacityOverride { UsedPercentCaution = 0, FreeGbCaution = 1e12, UsedPercentCritical = 1000, FreeGbCritical = -5 },
            Ssd = new DiskMediaOverride { BusyCautionSeconds = 0, BusyCriticalSeconds = 1e9, BusyRecoverySeconds = -1 },
            DiskTemperatureCriticalMargin = 1000,
        });

        Assert.AreEqual(0.0, t.CpuTempCautionC);
        Assert.AreEqual(150.0, t.CpuTempCriticalC);
        Assert.AreEqual(1.0, t.CommitPercentCaution);
        Assert.AreEqual(100.0, t.CommitPercentCritical);
        Assert.AreEqual(1.0, t.DriveUsedPercentCaution);
        Assert.AreEqual(1_000_000.0, t.DriveFreeGbCaution);
        Assert.AreEqual(100.0, t.DriveUsedPercentCritical);
        Assert.AreEqual(0.0, t.DriveFreeGbCritical);
        Assert.AreEqual(100.0, t.DiskTempCriticalFallbackMarginC);
        Assert.AreEqual(TimeSpan.FromSeconds(1), t.ForMedia(DiskMedia.Ssd).BusyCautionDuration);
        Assert.AreEqual(TimeSpan.FromSeconds(3600), t.ForMedia(DiskMedia.Ssd).BusyCriticalDuration);
        Assert.AreEqual(TimeSpan.FromSeconds(1), t.ForMedia(DiskMedia.Ssd).BusyRecoveryDuration);
    }

    [TestMethod]
    public void NonFiniteValues_AreIgnored()
    {
        AlertThresholdSet t = AlertThresholdSet.FromOverrides(new AlertThresholdOverrides
        {
            CpuTemperature = new LevelOverride { Caution = double.NaN, Critical = double.PositiveInfinity },
            Nvme = new DiskMediaOverride { BusyCautionPercent = double.NaN, BusyCautionSeconds = double.NegativeInfinity },
        });

        Assert.AreEqual(85.0, t.CpuTempCautionC);
        Assert.AreEqual(95.0, t.CpuTempCriticalC);
        Assert.AreEqual(95.0, t.ForMedia(DiskMedia.Nvme).BusyCautionPercent);
        Assert.AreEqual(TimeSpan.FromSeconds(5), t.ForMedia(DiskMedia.Nvme).BusyCautionDuration);
    }

    [TestMethod]
    public void InvertedPairs_RevertThatGroupToDefaults_AndLeaveOthersAlone()
    {
        AlertThresholdSet t = AlertThresholdSet.FromOverrides(new AlertThresholdOverrides
        {
            CpuTemperature = new LevelOverride { Caution = 99, Critical = 90 },           // 注意 > 危険
            GpuCoreTemperature = new LevelOverride { Caution = 70 },                       // 正しい（70 ≤ 87）
            MemoryCommitPercent = new LevelOverride { Caution = 99 },                      // 既定の危険 95 を超える
            Drive = new DriveCapacityOverride { FreeGbCaution = 5 },                       // 空き: 注意 5 < 危険 10
            Hdd = new DiskMediaOverride { TemperatureCaution = 90, TemperatureCritical = 60 },
            Ssd = new DiskMediaOverride { BusyRecoveryPercent = 96 },                      // 解除 ≥ 注意
            Nvme = new DiskMediaOverride { BusyCautionPercent = 99.5, BusyCriticalPercent = 98 },
        });

        Assert.AreEqual(85.0, t.CpuTempCautionC);
        Assert.AreEqual(95.0, t.CpuTempCriticalC);
        Assert.AreEqual(70.0, t.GpuCoreTempCautionC);
        Assert.AreEqual(87.0, t.GpuCoreTempCriticalC);
        Assert.AreEqual(85.0, t.CommitPercentCaution);
        Assert.AreEqual(95.0, t.CommitPercentCritical);
        Assert.AreEqual(32.0, t.DriveFreeGbCaution);
        Assert.AreEqual(10.0, t.DriveFreeGbCritical);
        Assert.AreEqual(55.0, t.ForMedia(DiskMedia.Hdd).TemperatureCautionC);
        Assert.AreEqual(65.0, t.ForMedia(DiskMedia.Hdd).TemperatureCriticalC);
        Assert.AreEqual(85.0, t.ForMedia(DiskMedia.Ssd).BusyRecoveryPercent);
        Assert.AreEqual(95.0, t.ForMedia(DiskMedia.Nvme).BusyCautionPercent);
        Assert.AreEqual(99.0, t.ForMedia(DiskMedia.Nvme).BusyCriticalPercent);
    }

    [TestMethod]
    public void EqualCautionAndCritical_IsAccepted()
    {
        AlertThresholdSet t = AlertThresholdSet.FromOverrides(new AlertThresholdOverrides
        {
            CpuTemperature = new LevelOverride { Caution = 90, Critical = 90 },
        });
        Assert.AreEqual(90.0, t.CpuTempCautionC);
        Assert.AreEqual(90.0, t.CpuTempCriticalC);
        Assert.AreEqual(AlertLevel.Critical, AlertEvaluator.CpuTemperature(t, 90), "同じ値なら危険が優先される");
    }

    [TestMethod]
    [DataRow("NVMe", true, DiskMedia.Nvme)]
    [DataRow("nvme", true, DiskMedia.Nvme)]
    [DataRow("NVMe", false, DiskMedia.Nvme)]
    [DataRow("SATA", true, DiskMedia.Ssd)]
    [DataRow("USB", true, DiskMedia.Ssd)]
    [DataRow("SATA", false, DiskMedia.Hdd)]
    [DataRow("", false, DiskMedia.Hdd)]
    [DataRow(null, false, DiskMedia.Hdd)]
    public void ClassifyMedia_UsesBusTypeThenSsdFlag(string? busType, bool isSsd, DiskMedia expected) =>
        Assert.AreEqual(expected, AlertThresholdSet.ClassifyMedia(busType, isSsd));

    [TestMethod]
    public void Evaluator_UsesTheOverriddenThresholds()
    {
        AlertThresholdSet t = AlertThresholdSet.FromOverrides(new AlertThresholdOverrides
        {
            CpuTemperature = new LevelOverride { Caution = 60, Critical = 70 },
            GpuCoreTemperature = new LevelOverride { Caution = 60, Critical = 70 },
            GpuHotspotTemperature = new LevelOverride { Caution = 60, Critical = 70 },
            MemoryCommitPercent = new LevelOverride { Caution = 50, Critical = 60 },
            Drive = new DriveCapacityOverride { UsedPercentCaution = 50, FreeGbCaution = 1000, UsedPercentCritical = 60, FreeGbCritical = 500 },
            MotherboardTemperatureCaution = 60,
        });

        Assert.AreEqual(AlertLevel.Caution, AlertEvaluator.CpuTemperature(t, 60));
        Assert.AreEqual(AlertLevel.Critical, AlertEvaluator.CpuTemperature(t, 70));
        Assert.AreEqual(AlertLevel.None, AlertEvaluator.CpuTemperature(60), "オーバーロード無しは既定値のまま");
        Assert.AreEqual(AlertLevel.Caution, AlertEvaluator.GpuCoreTemperature(t, 65));
        Assert.AreEqual(AlertLevel.Critical, AlertEvaluator.GpuHotspotTemperature(t, 71));
        Assert.AreEqual(AlertLevel.Caution, AlertEvaluator.MemoryCommit(t, 55, 100));
        Assert.AreEqual(AlertLevel.Critical, AlertEvaluator.MemoryCommit(t, 60, 100));
        const ulong gb = 1024UL * 1024 * 1024;
        Assert.AreEqual(AlertLevel.Caution, AlertEvaluator.DriveCapacity(t, 55, 900 * gb));
        Assert.AreEqual(AlertLevel.Critical, AlertEvaluator.DriveCapacity(t, 60, 400 * gb));
        Assert.AreEqual(AlertLevel.None, AlertEvaluator.DriveCapacity(t, 55, 1100 * gb));
        Assert.AreEqual(AlertLevel.Caution, AlertEvaluator.CoolingFault(t, 30, 60, [new SensorReading("F", 0)]));
    }

    [TestMethod]
    public void DiskTemperature_UsesTheMediaDefaultsOnlyWithoutReportedLimits()
    {
        AlertThresholdSet t = AlertThresholdSet.FromOverrides(new AlertThresholdOverrides
        {
            Hdd = new DiskMediaOverride { TemperatureCaution = 40, TemperatureCritical = 50 },
            Nvme = new DiskMediaOverride { TemperatureCaution = 75, TemperatureCritical = 85, },
            DiskTemperatureCriticalMargin = 5,
        });
        DiskMediaThresholds hdd = t.ForDisk("SATA", isSsd: false);
        DiskMediaThresholds ssd = t.ForDisk("SATA", isSsd: true);
        DiskMediaThresholds nvme = t.ForDisk("NVMe", isSsd: true);

        Assert.AreEqual(AlertLevel.Caution, AlertEvaluator.DiskTemperature(t, 40, null, null, hdd));
        Assert.AreEqual(AlertLevel.Critical, AlertEvaluator.DiskTemperature(t, 50, null, null, hdd));
        Assert.AreEqual(AlertLevel.None, AlertEvaluator.DiskTemperature(t, 69.9, null, null, ssd), "SSD は既定の 70/80°C のまま");
        Assert.AreEqual(AlertLevel.None, AlertEvaluator.DiskTemperature(t, 74.9, null, null, nvme));
        Assert.AreEqual(AlertLevel.Caution, AlertEvaluator.DiskTemperature(t, 75, null, null, nvme));
        // 申告値があれば媒体の既定値は使わない。臨界が無ければ「警告 + マージン」。
        Assert.AreEqual(AlertLevel.None, AlertEvaluator.DiskTemperature(t, 59, 60, null, hdd));
        Assert.AreEqual(AlertLevel.Caution, AlertEvaluator.DiskTemperature(t, 64.9, 60, null, hdd));
        Assert.AreEqual(AlertLevel.Critical, AlertEvaluator.DiskTemperature(t, 65, 60, null, hdd));
    }

    [TestMethod]
    public void DiskSustainedBusy_UsesTheMediaThresholds()
    {
        AlertThresholdSet t = AlertThresholdSet.FromOverrides(new AlertThresholdOverrides
        {
            Hdd = new DiskMediaOverride { BusyCautionPercent = 98, BusyCautionSeconds = 30, BusyCriticalPercent = 100, BusyCriticalSeconds = 60, BusyRecoveryPercent = 90, BusyRecoverySeconds = 5 },
        });
        DiskMediaThresholds hdd = t.ForMedia(DiskMedia.Hdd);
        DiskMediaThresholds ssd = t.ForMedia(DiskMedia.Ssd);
        TimeSpan s(double v) => TimeSpan.FromSeconds(v);

        // 95% が 5 秒続いても、HDD の設定（98%・30 秒）では注意にならない。SSD は既定のまま。
        Assert.AreEqual(AlertLevel.None, AlertEvaluator.DiskSustainedBusy(hdd, 95, s(5), s(0), s(0), AlertLevel.None));
        Assert.AreEqual(AlertLevel.Caution, AlertEvaluator.DiskSustainedBusy(ssd, 95, s(5), s(0), s(0), AlertLevel.None));
        Assert.AreEqual(AlertLevel.None, AlertEvaluator.DiskSustainedBusy(hdd, 99, s(29), s(0), s(0), AlertLevel.None));
        Assert.AreEqual(AlertLevel.Caution, AlertEvaluator.DiskSustainedBusy(hdd, 99, s(30), s(15), s(0), AlertLevel.None));
        Assert.AreEqual(AlertLevel.Critical, AlertEvaluator.DiskSustainedBusy(hdd, 100, s(60), s(60), s(0), AlertLevel.None));
        // 解除は HDD なら 90% 未満が 5 秒、SSD なら 85% 未満が 15 秒。
        Assert.AreEqual(AlertLevel.None, AlertEvaluator.DiskSustainedBusy(hdd, 89, s(0), s(0), s(5), AlertLevel.Caution));
        Assert.AreEqual(AlertLevel.Caution, AlertEvaluator.DiskSustainedBusy(ssd, 89, s(0), s(0), s(5), AlertLevel.Caution));
    }

    [TestMethod]
    public void Tracker_AppliesThePerMediumThresholdsPerDevice()
    {
        AlertThresholdSet t = AlertThresholdSet.FromOverrides(new AlertThresholdOverrides
        {
            Hdd = new DiskMediaOverride { BusyCautionPercent = 98, BusyCautionSeconds = 8 },
        });
        var tracker = new DiskBusyAlertTracker(thresholds: t);
        var hdd = new DiskDeviceSnapshot { PhysicalDriveNumber = 0, BusType = "SATA", IsSsd = false, BusyPercent = 96 };
        var nvme = new DiskDeviceSnapshot { PhysicalDriveNumber = 1, BusType = "NVMe", IsSsd = true, BusyPercent = 96 };
        DiskSnapshot snapshot = DiskSnapshot.Empty with { Devices = [hdd, nvme] };

        DiskSnapshot result = snapshot;
        for (int i = 0; i < 6; i++)
        {
            result = tracker.Update(snapshot, TimeSpan.FromSeconds(1));
        }

        Assert.AreEqual(AlertLevel.None, result.Devices[0].BusyAlertLevel, "HDD は 98% 未満なので注意にならない");
        Assert.AreEqual(AlertLevel.Caution, result.Devices[1].BusyAlertLevel, "NVMe は既定（95% が 5 秒）で注意");

        DiskSnapshot hdd99 = DiskSnapshot.Empty with { Devices = [hdd with { BusyPercent = 99 }, nvme] };
        for (int i = 0; i < 7; i++)
        {
            result = tracker.Update(hdd99, TimeSpan.FromSeconds(1));
        }

        Assert.AreEqual(AlertLevel.None, result.Devices[0].BusyAlertLevel, "8 秒未満");
        result = tracker.Update(hdd99, TimeSpan.FromSeconds(1));
        Assert.AreEqual(AlertLevel.Caution, result.Devices[0].BusyAlertLevel);
    }

    [TestMethod]
    public void Observer_UsesTheOverriddenThresholds()
    {
        AlertThresholdSet t = AlertThresholdSet.FromOverrides(new AlertThresholdOverrides
        {
            CpuTemperature = new LevelOverride { Caution = 60, Critical = 70 },
        });
        MetricsSnapshot hot = MetricsSnapshot.Empty with { Cpu = CpuSnapshot.Empty with { PackageTemperatureC = 65 } };

        Assert.IsNull(new AlertSnapshotObserver().Observe(hot), "既定値では 65°C は警告でない");
        string[]? lines = new AlertSnapshotObserver(t).Observe(hot);
        Assert.IsNotNull(lines);
        StringAssert.Contains(lines[0], "発報 CPU");
    }

    [TestMethod]
    public void Evaluation_DoesNotAllocate()
    {
        AlertThresholdSet t = AlertThresholdSet.FromOverrides(new AlertThresholdOverrides { CpuTemperature = new LevelOverride { Caution = 60 } });
        DiskMediaThresholds media = t.ForDisk("NVMe", true);
        AlertLevel sink = AlertLevel.None;
        for (int i = 0; i < 100; i++)
        {
            sink = AlertEvaluator.CpuTemperature(t, 70 + i);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++)
        {
            sink = AlertEvaluator.CpuTemperature(t, 70 + (i % 30));
            sink = AlertEvaluator.DiskTemperature(t, 50 + (i % 40), null, null, t.ForDisk("NVMe", true));
            sink = AlertEvaluator.DiskSustainedBusy(media, 96, TimeSpan.FromSeconds(6), TimeSpan.Zero, TimeSpan.Zero, AlertLevel.None);
            sink = AlertEvaluator.DriveCapacity(t, 92, 20UL * 1024 * 1024 * 1024);
            sink = AlertEvaluator.MemoryCommit(t, 90, 100);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.AreEqual(0, allocated, $"評価で確保した（{sink}）");
    }
}
