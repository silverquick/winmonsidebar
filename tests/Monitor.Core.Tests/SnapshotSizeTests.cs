using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Core.Models;

namespace Monitor.Core.Tests;

/// <summary>B-12: 警告レベルを足しても、公開ごとに作る <see cref="MetricsSnapshot"/> のサイズを増やさない（毎秒の経路で確保を増やさない）。</summary>
[TestClass]
public sealed class SnapshotSizeTests
{
    // B-12 の前（19e44d7）と同じフィールドの型で作った、比較用の写し。
    private readonly record struct OriginalNetwork(IReadOnlyList<NetworkInterfaceSnapshot> Interfaces, double TotalReceiveBytesPerSec, double TotalSendBytesPerSec);

    private readonly record struct OriginalProcess(IReadOnlyList<ProcessInfo> Processes);

    private sealed record Original(
        DateTimeOffset Timestamp, CpuSnapshot Cpu, MemorySnapshot Memory, DiskSnapshot Disk, OriginalNetwork Network,
        GpuSnapshot Gpu, OriginalProcess Processes, ThermalSnapshot Thermal, IReadOnlyList<VolumeSnapshot> Volumes)
    {
        public MetricSources UnavailableSources { get; init; }
    }

    private static long Measure(Func<object> create)
    {
        for (int i = 0; i < 100; i++)
        {
            create();
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++)
        {
            create();
        }

        return (GC.GetAllocatedBytesForCurrentThread() - before) / 10_000;
    }

    [TestMethod]
    public void MetricsSnapshot_IsNotLargerThanBeforeTheAlertLevels()
    {
        long original = Measure(() => new Original(
            DateTimeOffset.UnixEpoch, CpuSnapshot.Empty, MemorySnapshot.Empty, DiskSnapshot.Empty, default, GpuSnapshot.Empty, default,
            ThermalSnapshot.Empty, Array.Empty<VolumeSnapshot>()) { UnavailableSources = MetricSources.Cpu });
        long current = Measure(() => new MetricsSnapshot(
            DateTimeOffset.UnixEpoch, CpuSnapshot.Empty, MemorySnapshot.Empty, DiskSnapshot.Empty, NetworkSnapshot.Empty, GpuSnapshot.Empty,
            ProcessSnapshot.Empty, ThermalSnapshot.Empty, Array.Empty<VolumeSnapshot>())
        { UnavailableSources = MetricSources.Cpu, NetworkAlertLevel = Alerts.AlertLevel.Caution, ProcessAlertLevel = Alerts.AlertLevel.Caution });

        Assert.AreEqual(original, current, "公開のたびに作るスナップショットのサイズ（B）が増えている");
    }
}
