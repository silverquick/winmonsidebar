using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Core.Models;

namespace Monitor.Core.Tests;

[TestClass]
public sealed class MetricsHistoryTests
{
    [TestMethod]
    [DataRow(MetricSources.Cpu)]
    [DataRow(MetricSources.Gpu)]
    [DataRow(MetricSources.Memory)]
    [DataRow(MetricSources.Network)]
    [DataRow(MetricSources.Disk)]
    [DataRow(MetricSources.Fast)]
    [DataRow(MetricSources.All)]
    [DataRow(MetricSources.Processes | MetricSources.Thermal | MetricSources.Volumes)]
    public void Append_UnavailableSources_SkipsOnlyTheirSeriesAndResumesWithFreshValues(MetricSources unavailable)
    {
        var history = new MetricsHistory(3);
        history.Append(Sample(1));
        history.Append(Sample(2) with { UnavailableSources = unavailable });
        history.Append(Sample(3));

        foreach (MetricSeries series in Enum.GetValues<MetricSeries>())
        {
            (MetricSources source, int offset) = Mapping(series);
            float[] expected = (unavailable & source) != 0
                ? [10 + offset, 30 + offset]
                : [10 + offset, 20 + offset, 30 + offset];
            CollectionAssert.AreEqual(expected, history.Snapshot(series), series.ToString());
        }
    }

    [TestMethod]
    public void Append_BeyondCapacity_ReadAndSnapshotReturnIndependentOldestFirstCopies()
    {
        var history = new MetricsHistory(2);
        Assert.AreEqual(2, history.Capacity);
        foreach (MetricSeries series in Enum.GetValues<MetricSeries>())
            Assert.AreEqual(0, history.Snapshot(series).Length);

        history.Append(Sample(1));
        history.Append(Sample(2));
        history.Append(Sample(3));
        foreach (MetricSeries series in Enum.GetValues<MetricSeries>())
        {
            int offset = Mapping(series).Offset;
            float[] expected = [20 + offset, 30 + offset];
            float[] snapshot = history.Snapshot(series);
            CollectionAssert.AreEqual(expected, snapshot);
            snapshot[0] = -1;
            history.Read(series, values => CollectionAssert.AreEqual(expected, values.ToArray()));
            CollectionAssert.AreEqual(expected, history.Snapshot(series));
        }
    }

    [TestMethod]
    public void Append_MissingTemperatures_HoldsLastAvailableValueWithoutLearningUnavailableValues()
    {
        var history = new MetricsHistory();
        Assert.AreEqual(MetricsHistory.DefaultCapacity, history.Capacity);
        history.Append(MetricsSnapshot.Empty); // No reading yet: zero is the initial fallback.
        history.Append(Sample(1));
        history.Append(Sample(9) with { UnavailableSources = MetricSources.Cpu | MetricSources.Gpu });
        history.Append(MetricsSnapshot.Empty);
        history.Append(Sample(2));
        CollectionAssert.AreEqual(new float[] { 0, 17, 17, 27 }, history.Snapshot(MetricSeries.GpuTemperature));
        CollectionAssert.AreEqual(new float[] { 0, 18, 18, 28 }, history.Snapshot(MetricSeries.CpuTemperature));
    }

    [TestMethod]
    public void InvalidCapacityAndSeries_Throw()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new MetricsHistory(0));
        var history = new MetricsHistory();
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => history.Snapshot((MetricSeries)(-1)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => history.Read((MetricSeries)(-1), _ => Assert.Fail()));
    }

    private static (MetricSources Source, int Offset) Mapping(MetricSeries series) => series switch
    {
        MetricSeries.CpuTotal => (MetricSources.Cpu, 0),
        MetricSeries.GpuTotal => (MetricSources.Gpu, 1),
        MetricSeries.MemoryUsedPercent => (MetricSources.Memory, 2),
        MetricSeries.NetReceiveBytesPerSec => (MetricSources.Network, 3),
        MetricSeries.NetSendBytesPerSec => (MetricSources.Network, 4),
        MetricSeries.DiskReadBytesPerSec => (MetricSources.Disk, 5),
        MetricSeries.DiskWriteBytesPerSec => (MetricSources.Disk, 6),
        MetricSeries.GpuTemperature => (MetricSources.Gpu, 7),
        MetricSeries.CpuTemperature => (MetricSources.Cpu, 8),
        _ => throw new ArgumentOutOfRangeException(nameof(series)),
    };

    private static MetricsSnapshot Sample(int step) => MetricsSnapshot.Empty with
    {
        Cpu = CpuSnapshot.Empty with { TotalUsagePercent = step * 10, PackageTemperatureC = step * 10 + 8 },
        Gpu = new GpuSnapshot
        {
            TotalUsagePercent = step * 10 + 1,
            Adapters = [new GpuAdapterSnapshot { TemperatureC = step * 10 + 7 }],
        },
        Memory = new MemorySnapshot { UsedPercent = step * 10 + 2 },
        Network = new NetworkSnapshot([], step * 10 + 3, step * 10 + 4),
        Disk = new DiskSnapshot { TotalReadBytesPerSec = step * 10 + 5, TotalWriteBytesPerSec = step * 10 + 6 },
    };
}
