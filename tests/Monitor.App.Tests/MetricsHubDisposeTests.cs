using System.Collections.Concurrent;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Core;
using Monitor.Core.Abstractions;
using Monitor.Core.Models;

namespace Monitor.App.Tests;

/// <summary>B-20: MetricsHub の終了処理（同時 DisposeAsync、Dispose 後の Start、例外を投げる Dispose）。</summary>
[TestClass]
public sealed class MetricsHubDisposeTests
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    private static MetricsHubOptions Options(ConcurrentQueue<string>? logs = null) => new()
    {
        FastInterval = TimeSpan.FromMilliseconds(5),
        ProcessInterval = TimeSpan.FromHours(1),
        ThermalInterval = TimeSpan.FromHours(1),
        VolumeInterval = TimeSpan.FromHours(1),
        DisposeTimeout = TimeSpan.FromSeconds(5),
        Log = logs is null ? null : (message, _) => logs.Enqueue(message),
    };

    [TestMethod]
    public async Task ConcurrentDisposeAsync_DisposesEachProviderOnce_AndAllCallersComplete()
    {
        var cpu = new CountingCpuProvider();
        var hub = MetricsHub.CreateForTest(Options(), cpu: cpu);
        hub.Start();
        Assert.IsTrue(cpu.Sampled.Wait(WaitTimeout));

        using var start = new ManualResetEventSlim();
        Task[] callers = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(async () => { start.Wait(); await hub.DisposeAsync(); }))
            .ToArray();
        start.Set();
        await Task.WhenAll(callers).WaitAsync(WaitTimeout);

        Assert.AreEqual(1, cpu.DisposeCount, "同時に呼んでも、プロバイダの破棄は 1 回だけ。");
        await hub.DisposeAsync();
        Assert.AreEqual(1, cpu.DisposeCount, "あとから呼んでも再び破棄しない。");
    }

    [TestMethod]
    public async Task StartAfterDispose_DoesNotInitializeOrSample()
    {
        var cpu = new CountingCpuProvider();
        var hub = MetricsHub.CreateForTest(Options(), cpu: cpu);
        await hub.DisposeAsync();

        hub.Start();
        await Task.Delay(100);

        Assert.AreEqual(0, cpu.InitializeCount, "Dispose 後の Start は何もしない。");
        Assert.AreEqual(0, cpu.SampleCount);
        Assert.AreEqual(1, cpu.DisposeCount);
        await hub.DisposeAsync();
    }

    [TestMethod]
    public async Task ThrowingProviderDispose_IsLogged_AndOtherProvidersStillDisposed()
    {
        var logs = new ConcurrentQueue<string>();
        var cpu = new CountingCpuProvider { ThrowOnDispose = true };
        var disk = new CountingDiskProvider();
        var hub = MetricsHub.CreateForTest(Options(logs), cpu: cpu, disk: disk);
        hub.Start();
        Assert.IsTrue(cpu.Sampled.Wait(WaitTimeout));

        await hub.DisposeAsync().AsTask().WaitAsync(WaitTimeout); // 例外は呼び出し元へ出さない

        Assert.AreEqual(1, cpu.DisposeCount);
        Assert.AreEqual(1, disk.DisposeCount, "例外を投げる Dispose のあとも、残りのプロバイダを破棄する。");
        Assert.IsTrue(logs.Any(m => m.Contains(nameof(CountingCpuProvider)) && m.Contains("破棄に失敗")), string.Join(" | ", logs));
    }

    private sealed class CountingCpuProvider : IMetricProvider<CpuSnapshot>
    {
        private int _initialize, _sample, _dispose;
        public bool ThrowOnDispose { get; init; }
        public ManualResetEventSlim Sampled { get; } = new();
        public int InitializeCount => Volatile.Read(ref _initialize);
        public int SampleCount => Volatile.Read(ref _sample);
        public int DisposeCount => Volatile.Read(ref _dispose);
        public string Name => "CountingCpu";
        public bool IsAvailable => true;
        public void Initialize() => Interlocked.Increment(ref _initialize);

        public CpuSnapshot Sample(TimeSpan elapsed)
        {
            Interlocked.Increment(ref _sample);
            Sampled.Set();
            return CpuSnapshot.Empty;
        }

        public void Dispose()
        {
            Interlocked.Increment(ref _dispose);
            if (ThrowOnDispose) throw new InvalidOperationException("dispose failure");
        }
    }

    private sealed class CountingDiskProvider : IMetricProvider<DiskSnapshot>
    {
        private int _dispose;
        public int DisposeCount => Volatile.Read(ref _dispose);
        public string Name => "CountingDisk";
        public bool IsAvailable => true;
        public void Initialize() { }
        public DiskSnapshot Sample(TimeSpan elapsed) => DiskSnapshot.Empty;
        public void Dispose() => Interlocked.Increment(ref _dispose);
    }
}
