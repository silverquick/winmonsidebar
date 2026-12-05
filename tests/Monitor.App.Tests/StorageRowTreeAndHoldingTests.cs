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

        StorageRowViewModel Row(string key) => vm.StorageRows.Single(r => r.Key == key);
        CollectionAssert.AreEqual(new[] { "#0", "C:", "D:", "#1", "E:", "X:", "Z:" }, vm.StorageRows.Select(r => r.Key).ToArray());
        Assert.IsTrue(Row("C:").IsInDiskGroup);
        Assert.IsFalse(Row("C:").IsLastInGroup, "├");
        Assert.IsTrue(Row("D:").IsLastInGroup, "└");
        Assert.IsTrue(Row("E:").IsInDiskGroup && Row("E:").IsLastInGroup);
        Assert.IsFalse(Row("#0").IsInDiskGroup || Row("#0").IsLastInGroup);
        Assert.IsFalse(Row("X:").IsInDiskGroup || Row("X:").IsLastInGroup, "未解決ボリュームにはツリー線を描かない");
        Assert.IsFalse(Row("Z:").IsInDiskGroup || Row("Z:").IsLastInGroup, "ネットワーク行にはツリー線を描かない");

        // 同じ構成のまま値だけ更新されても、ツリー線のプロパティは通知しない。
        var changes = new List<string>();
        foreach (StorageRowViewModel row in vm.StorageRows)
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

        StorageRowViewModel disk = vm.StorageRows.Single(r => r.Kind == StorageRowKind.Disk);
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

        StorageRowViewModel disk = vm.StorageRows.Single(r => r.Kind == StorageRowKind.Disk);
        Assert.IsFalse(disk.IsBusyAlertHolding);
        Assert.IsFalse(disk.TooltipText.Contains("高 Busy"));
    }
}
