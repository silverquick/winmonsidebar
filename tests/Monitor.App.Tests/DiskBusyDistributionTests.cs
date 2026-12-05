using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Core;
using Monitor.Core.Abstractions;
using Monitor.Core.Alerts;
using Monitor.Core.Models;

namespace Monitor.App.Tests;

/// <summary>物理ディスクごとの Busy% の分布の採取（B-28）。警告の判定は変えず、判断用のデータだけを取る。</summary>
[TestClass]
public sealed class DiskBusyDistributionTests
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);

    private static DiskSnapshot Disk(int number, double busy) => new()
    {
        Devices =
        [
            new DiskDeviceSnapshot { PhysicalDriveNumber = number, Model = $"Test {number}", BusyPercent = busy },
        ],
    };

    private static void Feed(DiskBusyAlertTracker tracker, int number, double busy, int seconds)
    {
        for (int i = 0; i < seconds; i++)
        {
            tracker.Update(Disk(number, busy), Tick);
        }
    }

    [TestMethod]
    public void Distribution_CountsSecondsInFourBuckets_AndWritesOnFlush()
    {
        var lines = new List<string>();
        var tracker = new DiskBusyAlertTracker(distributionLog: lines.Add);
        Feed(tracker, 0, 10, 5);     // 0-85
        Feed(tracker, 0, 85, 2);     // 85-95（下端を含む）
        Feed(tracker, 0, 94.9, 1);   // 85-95
        Feed(tracker, 0, 95, 3);     // 95-99
        Feed(tracker, 0, 99, 4);     // 99+
        Assert.IsEmpty(lines, "間隔が来るまで書かない");

        tracker.FlushDistribution();
        Assert.HasCount(1, lines);
        StringAssert.Contains(lines[0], "disk #0 (Test 0)");
        StringAssert.Contains(lines[0], "0-85=5s");
        StringAssert.Contains(lines[0], "85-95=3s");
        StringAssert.Contains(lines[0], "95-99=3s");
        StringAssert.Contains(lines[0], "99+=4s");
        StringAssert.Contains(lines[0], "window=15s");

        tracker.FlushDistribution();
        Assert.HasCount(1, lines, "書き出したあとは数え直す（データが無ければ書かない）");
    }

    [TestMethod]
    public void Distribution_WritesPerDisk_AndOnTheConfiguredInterval()
    {
        var lines = new List<string>();
        var tracker = new DiskBusyAlertTracker(
            distributionLog: lines.Add, distributionInterval: TimeSpan.FromSeconds(10));
        for (int i = 0; i < 10; i++)
        {
            tracker.Update(new DiskSnapshot
            {
                Devices =
                [
                    new DiskDeviceSnapshot { PhysicalDriveNumber = 0, Model = "A", BusyPercent = 1 },
                    new DiskDeviceSnapshot { PhysicalDriveNumber = 1, Model = "B", BusyPercent = 100 },
                ],
            }, Tick);
        }

        Assert.HasCount(2, lines);
        Assert.IsTrue(lines.Any(l => l.Contains("disk #0 (A)", StringComparison.Ordinal) && l.Contains("0-85=10s", StringComparison.Ordinal)));
        Assert.IsTrue(lines.Any(l => l.Contains("disk #1 (B)", StringComparison.Ordinal) && l.Contains("99+=10s", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void HoldExtension_CountsRecoveryResetsInTheHysteresisBand()
    {
        var lines = new List<string>();
        var tracker = new DiskBusyAlertTracker(distributionLog: lines.Add);
        Feed(tracker, 0, 100, 20);  // 発報して Critical
        Assert.AreEqual(AlertLevel.Critical, tracker.GetAlertLevel(0));
        Feed(tracker, 0, 10, 3);    // 解除待ち（RecoveryDuration > 0）
        Feed(tracker, 0, 90, 1);    // 85〜95% の帯 → 解除の時間が 0 に戻る（1 回目）
        Feed(tracker, 0, 90, 1);    // 続けて帯にいても、すでに 0 なので数えない
        Feed(tracker, 0, 10, 2);
        Feed(tracker, 0, 90, 1);    // 2 回目
        Assert.AreEqual(AlertLevel.Critical, tracker.GetAlertLevel(0), "仕様は変えない（解除は延びたまま）");

        tracker.FlushDistribution();
        StringAssert.Contains(lines.Single(), "hold-extensions=2");
    }

    [TestMethod]
    public void HoldExtension_IsNotCountedWithoutAnAlert()
    {
        var lines = new List<string>();
        var tracker = new DiskBusyAlertTracker(distributionLog: lines.Add);
        Feed(tracker, 0, 10, 3);
        Feed(tracker, 0, 90, 2);
        tracker.FlushDistribution();
        StringAssert.Contains(lines.Single(), "hold-extensions=0");
    }

    [TestMethod]
    public void Distribution_IgnoresGapsAndInvalidSamples_AndKeepsAlertBehavior()
    {
        var lines = new List<string>();
        var tracker = new DiskBusyAlertTracker(distributionLog: lines.Add);
        tracker.Update(Disk(0, 50), TimeSpan.FromHours(3)); // スリープ復帰等のギャップは算入しない
        tracker.Update(Disk(0, double.NaN), Tick);
        tracker.FlushDistribution();
        Assert.IsEmpty(lines);

        var plain = new DiskBusyAlertTracker();
        Feed(plain, 0, 100, 20);
        Assert.AreEqual(AlertLevel.Critical, plain.GetAlertLevel(0), "ログ先が無くても判定は同じ");
        plain.FlushDistribution();
    }

    [TestMethod]
    public void Distribution_SkipsSecondsWhereBusyWasNotMeasured()
    {
        var lines = new List<string>();
        var tracker = new DiskBusyAlertTracker(distributionLog: lines.Add);
        Feed(tracker, 0, 50, 2);
        tracker.Update(new DiskSnapshot { Devices = [new DiskDeviceSnapshot { PhysicalDriveNumber = 0, Model = "Test 0", BusyPercent = 0, IsBusyMeasured = false }] }, Tick);
        tracker.FlushDistribution();
        StringAssert.Contains(lines.Single(), "0-85=2s");
        StringAssert.Contains(lines.Single(), "window=2s");
    }

    [TestMethod]
    public void Distribution_UsesTheMeasuredIntervalNotTheAccumulatedElapsed()
    {
        var lines = new List<string>();
        var tracker = new DiskBusyAlertTracker(distributionLog: lines.Add);
        // 失敗が続いて累積 3 秒になっても、この Busy を測った区間は 1 秒。
        tracker.Update(Disk(0, 50), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(1));
        tracker.FlushDistribution();
        StringAssert.Contains(lines.Single(), "window=1s");
    }

    [TestMethod]
    public void Distribution_ReusedNumberWithAnotherDisk_IsAttributedToEach()
    {
        var lines = new List<string>();
        var tracker = new DiskBusyAlertTracker(distributionLog: lines.Add);
        DiskSnapshot Usb(string model, double busy) => new() { Devices = [new DiskDeviceSnapshot { PhysicalDriveNumber = 2, Model = model, BusType = "USB", CapacityBytes = 1, BusyPercent = busy }] };
        tracker.Update(Usb("USB A", 100), Tick);
        tracker.Update(Usb("USB B", 0), Tick);
        tracker.FlushDistribution();
        Assert.HasCount(2, lines);
        Assert.IsTrue(lines.Any(l => l.Contains("(USB A) window=1s", StringComparison.Ordinal) && l.Contains("99+=1s", StringComparison.Ordinal)));
        Assert.IsTrue(lines.Any(l => l.Contains("(USB B) window=1s", StringComparison.Ordinal) && l.Contains("0-85=1s", StringComparison.Ordinal)));
    }

    /// <summary>警告の遷移は、UI の更新ではなく公開されたサンプルごとに記録する。UI が間に入らなくても、発報と解除の両方が残る。</summary>
    [TestMethod]
    public async Task Hub_RecordsAlertTransitionsOnPublish()
    {
        var lines = new List<string>();
        var hub = MetricsHub.CreateForTest(new MetricsHubOptions { AlertLog = message => { lock (lines) { lines.Add(message); } } });
        MetricsSnapshot Cpu(double temp) => MetricsSnapshot.Empty with { Cpu = CpuSnapshot.Empty with { PackageTemperatureC = temp } };
        hub.PublishSnapshotForTest(Cpu(50));
        hub.PublishSnapshotForTest(Cpu(110));
        hub.PublishSnapshotForTest(Cpu(50));
        await hub.DisposeAsync();
        Assert.HasCount(2, lines);
        StringAssert.Contains(lines[0], "発報 CPU");
        StringAssert.Contains(lines[1], "解除 CPU");
    }

    /// <summary>指摘 3: Busy が欠測した秒は、解除の時間も分布も延長の回数も進めず、警告も解除しない。</summary>
    [TestMethod]
    public void MissingBusy_DoesNotClearTheAlert_NorCountAsHoldExtension()
    {
        var lines = new List<string>();
        var tracker = new DiskBusyAlertTracker(distributionLog: lines.Add);
        DiskSnapshot Missing() => new() { Devices = [new DiskDeviceSnapshot { PhysicalDriveNumber = 0, Model = "Test 0", BusyPercent = 0, IsBusyMeasured = false }] };
        Feed(tracker, 0, 100, 20);
        Assert.AreEqual(AlertLevel.Critical, tracker.GetAlertLevel(0));
        for (int i = 0; i < 20; i++) tracker.Update(Missing(), Tick);
        Assert.AreEqual(AlertLevel.Critical, tracker.Update(Missing(), Tick).Devices[0].BusyAlertLevel, "欠測だけでは解除しない");

        Feed(tracker, 0, 90, 1);
        tracker.FlushDistribution();
        StringAssert.Contains(lines.Single(), "hold-extensions=0");
        StringAssert.Contains(lines.Single(), "0-85=0s");
    }

    /// <summary>指摘 4: 1 サンプルでも一覧から消えたディスクは、同じ型番・容量で番号が再利用されても別の機器として数える。</summary>
    [TestMethod]
    public void DiskThatDisappearedForASample_StartsOverEvenWithTheSameAttributes()
    {
        var lines = new List<string>();
        var tracker = new DiskBusyAlertTracker(distributionLog: lines.Add);
        DiskSnapshot Usb(double busy) => new() { Devices = [new DiskDeviceSnapshot { PhysicalDriveNumber = 2, Model = "USB X", BusType = "USB", CapacityBytes = 1000, BusyPercent = busy }] };
        Feed(tracker, 99, 0, 0);
        tracker.Update(Usb(100), Tick);
        tracker.Update(DiskSnapshot.Empty, Tick);
        tracker.Update(Usb(0), Tick);
        tracker.FlushDistribution();
        Assert.HasCount(2, lines);
        Assert.IsTrue(lines.Any(l => l.Contains("99+=1s", StringComparison.Ordinal)));
        Assert.IsTrue(lines.Any(l => l.Contains("0-85=1s", StringComparison.Ordinal)));
    }

    /// <summary>指摘 6: 終了時、高速レーンが最後のサンプルを取り込んだあとで分布を書き出す。</summary>
    [TestMethod]
    public async Task Hub_FinalSampleIsFlushedAfterTheFastLaneStops()
    {
        var lines = new List<string>();
        var options = new MetricsHubOptions
        {
            FastInterval = TimeSpan.FromMilliseconds(20),
            Log = (message, _) => { lock (lines) { lines.Add(message); } },
        };
        var hub = MetricsHub.CreateForTest(options, disk: new FixedDiskProvider(Disk(3, 50)));
        hub.Start();
        await Task.Delay(300);
        await hub.DisposeAsync();
        await Task.Delay(200);
        string[] snapshot;
        lock (lines) { snapshot = lines.Where(l => l.StartsWith("busy-distribution:", StringComparison.Ordinal)).ToArray(); }
        Assert.IsNotEmpty(snapshot);
        await Task.Delay(300);
        lock (lines) { Assert.HasCount(snapshot.Length, lines.Where(l => l.StartsWith("busy-distribution:", StringComparison.Ordinal)).ToList(), "終了後に取り込まれたサンプルが書き出されずに残らない"); }
    }

    /// <summary>指摘 1: 複数のスレッドが並行して公開しても、記録の判定は公開を確定する順に 1 つずつ行われ、
    /// 最後に記録されたレベルは最後に公開された状態と一致する。</summary>
    [TestMethod]
    public async Task Hub_ConcurrentPublishes_LogTransitionsInPublishOrder()
    {
        var lines = new List<string>();
        var hub = MetricsHub.CreateForTest(new MetricsHubOptions { AlertLog = message => { lock (lines) { lines.Add(message); } } });
        MetricsSnapshot Cpu(double temp) => MetricsSnapshot.Empty with { Cpu = CpuSnapshot.Empty with { PackageTemperatureC = temp } };
        await Task.WhenAll(Enumerable.Range(0, 3).Select(t => Task.Run(() =>
        {
            for (int i = 0; i < 5_000; i++)
            {
                hub.PublishSnapshotForTest(Cpu((i + t) % 2 == 0 ? 50 : 110), appendHistory: false);
            }
        })));
        hub.PublishSnapshotForTest(Cpu(50), appendHistory: false);
        await hub.DisposeAsync();
        lock (lines)
        {
            Assert.IsNotEmpty(lines);
            for (int i = 1; i < lines.Count; i++)
            {
                Assert.AreNotEqual(lines[i].Contains("発報", StringComparison.Ordinal), lines[i - 1].Contains("発報", StringComparison.Ordinal), "発報と解除は交互に記録される");
            }

            StringAssert.Contains(lines[^1], "解除 CPU", "最後に公開した状態（正常）で終わる");
        }
    }

    private sealed class FixedDiskProvider(DiskSnapshot snapshot) : IMetricProvider<DiskSnapshot>
    {
        public string Name => "Fixed";
        public bool IsAvailable => true;
        public void Initialize() { }
        public DiskSnapshot Sample(TimeSpan elapsed) => snapshot;
        public void Dispose() { }
    }

    /// <summary>MetricsHub は診断ログの出力先へ分布を出し、終了時（DisposeAsync）にも書き出す。</summary>
    [TestMethod]
    public async Task Hub_WritesDistributionToTheLogOnDispose()
    {
        var lines = new List<string>();
        var options = new MetricsHubOptions { Log = (message, _) => { lock (lines) { lines.Add(message); } } };
        var hub = MetricsHub.CreateForTest(options, disk: new FixedDiskProvider(Disk(3, 97)));
        for (int i = 0; i < 4; i++)
        {
            hub.SampleDisk(Tick);
        }

        await hub.DisposeAsync();
        string line = lines.Single(l => l.StartsWith("busy-distribution:", StringComparison.Ordinal));
        StringAssert.Contains(line, "disk #3");
        StringAssert.Contains(line, "95-99=4s");
    }
}
