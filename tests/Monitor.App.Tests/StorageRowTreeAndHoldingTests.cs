using System.ComponentModel;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.App.Settings;
using Monitor.App.ViewModels;
using Monitor.Core;
using Monitor.Core.Alerts;
using Monitor.Core.Models;

namespace Monitor.App.Tests;

/// <summary>
/// ストレージ行の <see cref="StorageRowViewModel.IsBusyAlertHolding"/>（解除待ち）と
/// <see cref="StorageRowViewModel.IsLastInGroup"/> / <see cref="StorageRowViewModel.IsInDiskGroup"/>（ツリー線）を検証する（B-27）。
/// </summary>
[TestClass]
public sealed class StorageRowTreeAndHoldingTests
{
    private static List<string> TrackChanges(INotifyPropertyChanged source)
    {
        var changes = new List<string>();
        source.PropertyChanged += (_, e) => changes.Add(e.PropertyName ?? "");
        return changes;
    }

    private static void UpdateDisk(StorageRowViewModel row, AlertLevel busy, bool holding, string busyText = "0%") =>
        row.UpdateAsDisk("Disk", "SATA HDD", "·", "·", busyText, "34°C", 0, "", busy, busy, AlertLevel.None, holding);

    // ----- StorageRowViewModel 単体 -----

    [TestMethod]
    public void IsBusyAlertHolding_NotifiesOnlyWhenTheValueChanges()
    {
        var row = new StorageRowViewModel("#0");
        UpdateDisk(row, AlertLevel.Critical, holding: false, busyText: "100%");
        List<string> changes = TrackChanges(row);

        UpdateDisk(row, AlertLevel.Critical, holding: true);
        Assert.IsTrue(row.IsBusyAlertHolding);
        Assert.AreEqual(1, changes.Count(n => n == nameof(StorageRowViewModel.IsBusyAlertHolding)));

        changes.Clear();
        UpdateDisk(row, AlertLevel.Critical, holding: true);
        // WriteHistory は毎回新しい配列を渡す（Sparkline の再描画のため）ので除く。
        CollectionAssert.AreEqual(new[] { nameof(StorageRowViewModel.WriteHistory) }, changes, "同じ値なら WriteHistory 以外は通知しない");

        UpdateDisk(row, AlertLevel.None, holding: false);
        Assert.IsFalse(row.IsBusyAlertHolding);
        Assert.AreEqual(1, changes.Count(n => n == nameof(StorageRowViewModel.IsBusyAlertHolding)));
    }

    [TestMethod]
    public void IsBusyAlertHolding_IsFalseWithoutBusyAlert_AndResetByUnavailableOrVolumeUpdate()
    {
        var row = new StorageRowViewModel("#0");
        UpdateDisk(row, AlertLevel.None, holding: true);
        Assert.IsFalse(row.IsBusyAlertHolding, "発報していなければ解除待ちではない");

        UpdateDisk(row, AlertLevel.Caution, holding: true);
        Assert.IsTrue(row.IsBusyAlertHolding);
        row.MarkDiskUnavailable();
        Assert.IsFalse(row.IsBusyAlertHolding);

        UpdateDisk(row, AlertLevel.Caution, holding: true);
        row.MarkVolumeUnavailable(StorageRowKind.Volume, hasCapacity: false);
        Assert.IsFalse(row.IsBusyAlertHolding);

        UpdateDisk(row, AlertLevel.Caution, holding: true);
        row.UpdateAsVolume(StorageRowKind.Volume, "C:", "", true, true, 10, "10%", "1 / 10 GB", "", AlertLevel.None);
        Assert.IsFalse(row.IsBusyAlertHolding);
    }

    [TestMethod]
    public void SetTreePosition_NotifiesOnlyWhenTheValueChanges()
    {
        var row = new StorageRowViewModel("C:");
        List<string> changes = TrackChanges(row);

        row.SetTreePosition(isInDiskGroup: false, isLastInGroup: false);
        Assert.AreEqual(0, changes.Count, "既定値と同じなら通知しない");

        row.SetTreePosition(isInDiskGroup: true, isLastInGroup: true);
        CollectionAssert.AreEquivalent(new[] { nameof(StorageRowViewModel.IsInDiskGroup), nameof(StorageRowViewModel.IsLastInGroup) }, changes);

        changes.Clear();
        row.SetTreePosition(isInDiskGroup: true, isLastInGroup: true);
        Assert.AreEqual(0, changes.Count);

        row.SetTreePosition(isInDiskGroup: true, isLastInGroup: false);
        CollectionAssert.AreEqual(new[] { nameof(StorageRowViewModel.IsLastInGroup) }, changes);

        changes.Clear();
        row.SetTreePosition(isInDiskGroup: false, isLastInGroup: true);
        Assert.IsFalse(row.IsLastInGroup, "グループ外では └ にしない");
        CollectionAssert.AreEqual(new[] { nameof(StorageRowViewModel.IsInDiskGroup) }, changes);
    }

    // ----- SidebarViewModel 経由 -----

    private static DiskDeviceSnapshot Disk(int number, double busy = 0, AlertLevel busyLevel = AlertLevel.None) => new()
    {
        PhysicalDriveNumber = number,
        Model = "Disk " + number,
        BusType = "SATA",
        IsSsd = false,
        CapacityBytes = 1000UL * 1024 * 1024 * 1024,
        BusyPercent = busy,
        BusyAlertLevel = busyLevel,
        TemperatureC = 35,
    };

    private static VolumeSnapshot Volume(string letter, int? disk, VolumeKind kind = VolumeKind.Fixed) => new()
    {
        DriveLetter = letter,
        Label = "L",
        FileSystem = "NTFS",
        Kind = kind,
        NetworkPath = kind == VolumeKind.Network ? @"\\server\share" : null,
        PhysicalDriveNumber = disk,
        TotalBytes = 100UL * 1024 * 1024 * 1024,
        UsedBytes = 10UL * 1024 * 1024 * 1024,
        FreeBytes = 90UL * 1024 * 1024 * 1024,
        UsedPercent = 10,
        IsReady = true,
    };

    private static MetricsSnapshot Snapshot(DateTimeOffset time, DiskDeviceSnapshot[] disks, VolumeSnapshot[] volumes) =>
        MetricsSnapshot.Empty with
        {
            Timestamp = time,
            Disk = new DiskSnapshot { Devices = disks },
            Volumes = volumes,
        };

    private static SidebarViewModel CreateViewModel(MetricsHub hub)
    {
        var settings = new AppSettings();
        settings.ExpandedSections["storage"] = true;
        return new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, settings, _ => { });
    }

    [STATestMethod]
    public void SidebarViewModel_SetsTreePosition_ForEachDiskGroup()
    {
        var hub = MetricsHub.CreateForTest();
        DateTimeOffset t0 = DateTimeOffset.UtcNow;
        DiskDeviceSnapshot[] disks = [Disk(0), Disk(1)];
        hub.PublishSnapshotForTest(Snapshot(t0, disks,
        [
            Volume("C:", 0), Volume("D:", 0), Volume("E:", 1), Volume("X:", null), Volume("Z:", null, VolumeKind.Network),
        ]));
        using SidebarViewModel vm = CreateViewModel(hub);
        vm.ApplyLatestSnapshot();

        StorageRowViewModel Row(string key) => vm.Storage.Rows.Single(r => r.Key == key);
        CollectionAssert.AreEqual(new[] { "#0", "C:", "D:", "#1", "E:", "X:", "Z:" }, vm.Storage.Rows.Select(r => r.Key).ToArray());
        Assert.IsTrue(Row("C:").IsInDiskGroup);
        Assert.IsFalse(Row("C:").IsLastInGroup, "├");
        Assert.IsTrue(Row("D:").IsLastInGroup, "└");
        Assert.IsTrue(Row("E:").IsInDiskGroup && Row("E:").IsLastInGroup);
        Assert.IsFalse(Row("#0").IsInDiskGroup || Row("#0").IsLastInGroup);
        Assert.IsFalse(Row("X:").IsInDiskGroup || Row("X:").IsLastInGroup, "未解決ボリュームにはツリー線を描かない");
        Assert.IsFalse(Row("Z:").IsInDiskGroup || Row("Z:").IsLastInGroup, "ネットワーク行にはツリー線を描かない");

        // 同じ構成のまま値だけ更新されても、ツリー線のプロパティは通知しない。
        var changes = new List<string>();
        foreach (StorageRowViewModel row in vm.Storage.Rows)
        {
            row.PropertyChanged += (_, e) => changes.Add(e.PropertyName ?? "");
        }

        hub.PublishSnapshotForTest(Snapshot(t0.AddSeconds(1), disks,
        [
            Volume("C:", 0), Volume("D:", 0), Volume("E:", 1), Volume("X:", null), Volume("Z:", null, VolumeKind.Network),
        ]));
        vm.ApplyLatestSnapshot();
        Assert.IsFalse(changes.Contains(nameof(StorageRowViewModel.IsLastInGroup)));
        Assert.IsFalse(changes.Contains(nameof(StorageRowViewModel.IsInDiskGroup)));

        // 構成が変わったら（ディスク 0 に F: が増える）、最後の子が入れ替わる。
        StorageRowViewModel d = Row("D:");
        changes.Clear();
        hub.PublishSnapshotForTest(Snapshot(t0.AddSeconds(2), disks,
        [
            Volume("C:", 0), Volume("D:", 0), Volume("F:", 0), Volume("E:", 1), Volume("X:", null), Volume("Z:", null, VolumeKind.Network),
        ]));
        vm.ApplyLatestSnapshot();
        Assert.IsFalse(d.IsLastInGroup);
        Assert.IsTrue(Row("F:").IsLastInGroup);
        Assert.AreEqual(1, changes.Count(n => n == nameof(StorageRowViewModel.IsLastInGroup)), "D: の └ → ├ だけを通知する");
    }

    [STATestMethod]
    [DataRow(0.0, true)]
    [DataRow(94.9, true)]
    [DataRow(95.0, false)]
    [DataRow(100.0, false)]
    public void SidebarViewModel_DerivesBusyAlertHoldingFromCurrentBusy(double busy, bool expectedHolding)
    {
        var hub = MetricsHub.CreateForTest();
        hub.PublishSnapshotForTest(Snapshot(DateTimeOffset.UtcNow, [Disk(0, busy, AlertLevel.Critical)], [Volume("C:", 0)]));
        using SidebarViewModel vm = CreateViewModel(hub);
        vm.ApplyLatestSnapshot();

        StorageRowViewModel disk = vm.Storage.Rows.Single(r => r.Kind == StorageRowKind.Disk);
        Assert.AreEqual(expectedHolding, disk.IsBusyAlertHolding);
        Assert.AreEqual(AlertLevel.Critical, disk.BusyAlertLevel);
        Assert.AreEqual(AlertLevel.Critical, disk.AlertLevel, "解除待ちでも行（マーカー）は警告のまま");
        if (expectedHolding)
        {
            StringAssert.Contains(disk.TooltipText, "高 Busy が継続（解除待ち）");
        }
        else
        {
            StringAssert.Contains(disk.TooltipText, "高 Busy が継続");
            Assert.IsFalse(disk.TooltipText.Contains("解除待ち"));
        }
    }

    [STATestMethod]
    public void SidebarViewModel_NoBusyAlert_IsNeverHolding()
    {
        var hub = MetricsHub.CreateForTest();
        hub.PublishSnapshotForTest(Snapshot(DateTimeOffset.UtcNow, [Disk(0, 0, AlertLevel.None)], [Volume("C:", 0)]));
        using SidebarViewModel vm = CreateViewModel(hub);
        vm.ApplyLatestSnapshot();

        StorageRowViewModel disk = vm.Storage.Rows.Single(r => r.Kind == StorageRowKind.Disk);
        Assert.IsFalse(disk.IsBusyAlertHolding);
        Assert.IsFalse(disk.TooltipText.Contains("高 Busy"));
    }

    // ----- ゼロ値の bool（レビュー指摘 must-fix 1） -----

    [TestMethod]
    public void ZeroFlags_NotifyOnlyWhenCrossingZero()
    {
        var row = new StorageRowViewModel("#0");
        row.UpdateAsDisk("Disk", "SATA HDD", "·", "·", "0%", "34°C", 0, "", AlertLevel.None);
        Assert.IsTrue(row.IsReadZero && row.IsWriteZero && row.IsBusyZero);
        List<string> changes = TrackChanges(row);

        row.UpdateAsDisk("Disk", "SATA HDD", "12M", "3.4M", "5%", "34°C", 0, "", AlertLevel.None);
        Assert.IsFalse(row.IsReadZero || row.IsWriteZero || row.IsBusyZero);
        Assert.AreEqual(1, changes.Count(n => n == nameof(StorageRowViewModel.IsReadZero)));
        Assert.AreEqual(1, changes.Count(n => n == nameof(StorageRowViewModel.IsWriteZero)));
        Assert.AreEqual(1, changes.Count(n => n == nameof(StorageRowViewModel.IsBusyZero)));

        // 非ゼロの値同士の変化（"12M"→"13M"）では、表示文字列だけが通知され、ゼロの bool は通知しない。
        changes.Clear();
        row.UpdateAsDisk("Disk", "SATA HDD", "13M", "3.5M", "6%", "34°C", 0, "", AlertLevel.None);
        CollectionAssert.IsSubsetOf(
            new[] { nameof(StorageRowViewModel.ReadText), nameof(StorageRowViewModel.WriteText), nameof(StorageRowViewModel.BusyPercentText) },
            changes);
        Assert.IsFalse(changes.Contains(nameof(StorageRowViewModel.IsReadZero)));
        Assert.IsFalse(changes.Contains(nameof(StorageRowViewModel.IsWriteZero)));
        Assert.IsFalse(changes.Contains(nameof(StorageRowViewModel.IsBusyZero)));

        row.MarkDiskUnavailable();
        Assert.IsFalse(row.IsReadZero || row.IsWriteZero || row.IsBusyZero, "取得不能の「—」は沈めない");
    }

    // ----- ツールチップ（レビュー指摘 must-fix 2） -----

    [TestMethod]
    public void BuildDiskTooltip_KeepsTheSameText()
    {
        DiskDeviceSnapshot normal = Disk(3, 10) with { Model = "WDC WD40EZAX" };
        Assert.AreEqual("WDC WD40EZAX · 物理ディスク 3 · 総容量 1000 GB · Busy 10%",
            StorageSectionViewModel.BuildDiskTooltip(normal, "10%", false));
        DiskDeviceSnapshot alert = normal with { BusyAlertLevel = AlertLevel.Critical };
        Assert.AreEqual("WDC WD40EZAX · 物理ディスク 3 · 総容量 1000 GB · Busy 100% · 高 Busy が継続",
            StorageSectionViewModel.BuildDiskTooltip(alert, "100%", false));
        Assert.AreEqual("WDC WD40EZAX · 物理ディスク 3 · 総容量 1000 GB · Busy 0% · 高 Busy が継続（解除待ち）",
            StorageSectionViewModel.BuildDiskTooltip(alert, "0%", true));
        Assert.AreEqual("物理ディスク 3 · Busy 0%",
            StorageSectionViewModel.BuildDiskTooltip(normal with { Model = " ", CapacityBytes = 0 }, "0%", false));
    }

    /// <summary>解除待ちの文言を足した組み立てでも、変更前（List と Join で組み立て、解除待ちの文言なし）より
    /// 1 回あたりの確保が少ないことを確かめる。変更前の実装は比較用にこのテストに写してある。</summary>
    [TestMethod]
    public void BuildDiskTooltip_AllocatesLessThanTheParentImplementation()
    {
        DiskDeviceSnapshot device = Disk(3, 0, AlertLevel.Critical) with { Model = "WDC WD40EZAX-00C8UB0" };
        const int iterations = 2_000;
        for (int i = 0; i < 100; i++)
        {
            _ = StorageSectionViewModel.BuildDiskTooltip(device, "0%", true);
            _ = ParentBuildDiskTooltip(device);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            _ = ParentBuildDiskTooltip(device);
        }

        long parent = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            _ = StorageSectionViewModel.BuildDiskTooltip(device, ByteFormatterPercentZero, true);
        }

        long current = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.IsTrue(current < parent, $"current={current / iterations} B/回, parent={parent / iterations} B/回");
    }

    private const string ByteFormatterPercentZero = "0%";

    /// <summary>親コミット（f79ab7f）の BuildDiskTooltip の写し。</summary>
    private static string ParentBuildDiskTooltip(DiskDeviceSnapshot device)
    {
        var parts = new List<string>(5);
        if (!string.IsNullOrWhiteSpace(device.Model))
        {
            parts.Add(device.Model);
        }

        parts.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"物理ディスク {device.PhysicalDriveNumber}"));
        if (device.CapacityBytes > 0)
        {
            parts.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"総容量 {Monitor.Core.Formatting.ByteFormatter.Bytes(device.CapacityBytes)}"));
        }

        parts.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Busy {Monitor.Core.Formatting.ByteFormatter.Percent(device.BusyPercent)}"));
        if (device.BusyAlertLevel != AlertLevel.None)
        {
            parts.Add("高 Busy が継続");
        }

        return string.Join(" · ", parts);
    }

    /// <summary>解除待ちで表示に使う値が変わらない間は、ツールチップを組み直さない（同じ文字列のインスタンスを使い続ける）。
    /// 値が変わったとき、取得不能から戻ったときは組み直す。</summary>
    [STATestMethod]
    public void SidebarViewModel_ReusesTooltipWhileDisplayedValuesAreUnchanged()
    {
        var hub = MetricsHub.CreateForTest();
        DateTimeOffset t0 = DateTimeOffset.UtcNow;
        hub.PublishSnapshotForTest(Snapshot(t0, [Disk(0, 0, AlertLevel.Critical)], [Volume("C:", 0)]));
        using SidebarViewModel vm = CreateViewModel(hub);
        vm.ApplyLatestSnapshot();
        StorageRowViewModel disk = vm.Storage.Rows.Single(r => r.Kind == StorageRowKind.Disk);
        string first = disk.TooltipText;
        StringAssert.Contains(first, "（解除待ち）");

        for (int i = 1; i <= 3; i++)
        {
            hub.PublishSnapshotForTest(Snapshot(t0.AddSeconds(i), [Disk(0, 0.2, AlertLevel.Critical)], [Volume("C:", 0)]));
            vm.ApplyLatestSnapshot();
            Assert.AreSame(first, disk.TooltipText, $"tick {i}: 表示が同じ（0%）なら組み直さない");
        }

        hub.PublishSnapshotForTest(Snapshot(t0.AddSeconds(4), [Disk(0, 40, AlertLevel.Critical)], [Volume("C:", 0)]));
        vm.ApplyLatestSnapshot();
        Assert.AreNotSame(first, disk.TooltipText);
        StringAssert.Contains(disk.TooltipText, "Busy 40% · 高 Busy が継続（解除待ち）");

        hub.PublishSnapshotForTest(Snapshot(t0.AddSeconds(5), [Disk(0, 100, AlertLevel.Critical)], [Volume("C:", 0)]));
        vm.ApplyLatestSnapshot();
        Assert.IsTrue(disk.TooltipText.EndsWith("Busy 100% · 高 Busy が継続", StringComparison.Ordinal), disk.TooltipText);

        hub.PublishSnapshotForTest(Snapshot(t0.AddSeconds(6), [Disk(0, 100, AlertLevel.Critical)], [Volume("C:", 0)]) with { UnavailableSources = MetricSources.Disk });
        vm.ApplyLatestSnapshot();
        Assert.AreEqual("—", disk.TooltipText);

        hub.PublishSnapshotForTest(Snapshot(t0.AddSeconds(7), [Disk(0, 100, AlertLevel.Critical)], [Volume("C:", 0)]));
        vm.ApplyLatestSnapshot();
        Assert.IsTrue(disk.TooltipText.EndsWith("Busy 100% · 高 Busy が継続", StringComparison.Ordinal), "取得不能から戻ったら組み直す");
    }
}
