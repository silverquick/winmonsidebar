using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Core;
using Monitor.Core.Abstractions;
using Monitor.Core.Models;
using Monitor.Optional.Lhm;
using Monitor.Windows.Providers;

namespace Monitor.App.Tests;

[TestClass]
public sealed class InitializationRetryTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TransientInitializationException_RetriesAndRecovers(bool thermal)
    {
        var time = new Clock();
        int attempts = 0;
        using var provider = Create(thermal, () => ++attempts == 1
            ? throw new InvalidOperationException("transient open failure") : InitializationResult.Ready, time);
        provider.Initialize();
        Assert.IsTrue(provider.Available);
        provider.Sample();
        Assert.IsTrue(provider.Failed);
        time.Advance(29);
        provider.Sample();
        Assert.AreEqual(1, attempts);
        time.Advance(1);
        provider.Sample();
        await provider.Retry.Worker!.WaitAsync(Timeout);
        provider.Sample();
        Assert.IsFalse(provider.Failed);
        Assert.IsFalse(provider.Retry.Pending);
        Assert.AreEqual(2, attempts);
        provider.Initialize();
        Assert.AreEqual(2, attempts, "Initialize is idempotent after recovery.");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void PermanentUnsupported_NeverRetries(bool thermal)
    {
        var time = new Clock();
        int attempts = 0;
        using var provider = Create(thermal, () => { attempts++; return InitializationResult.Unsupported; }, time);
        provider.Initialize();
        for (int i = 0; i < 10; i++) { time.Advance(1000); provider.Sample(); provider.Initialize(); }
        Assert.IsFalse(provider.Available);
        Assert.IsFalse(provider.Failed);
        Assert.IsNull(provider.Retry.Worker);
        Assert.AreEqual(1, attempts);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RepeatedFailures_BackoffIsBoundedAndWaitingSamplesAllocateNothing(bool thermal)
    {
        var time = new Clock();
        int attempts = 0;
        using var provider = Create(thermal, () => { attempts++; return InitializationResult.Retry; }, time);
        provider.Initialize();
        foreach (int delay in new[] { 30, 60, 120, 120, 120 })
        {
            time.Advance(delay - 1);
            provider.Sample(); // Warm lock / JIT before allocation measurement.
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++) provider.Sample();
            Assert.AreEqual(0L, GC.GetAllocatedBytesForCurrentThread() - before);
            int previous = attempts;
            time.Advance(1);
            provider.Sample();
            await provider.Retry.Worker!.WaitAsync(Timeout);
            Assert.AreEqual(previous + 1, attempts);
            Assert.IsTrue(provider.Failed);
        }
        Assert.AreEqual(6, attempts);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DisposeOrStopDuringRetryWindow_NeverReopens(bool thermal)
    {
        var time = new Clock();
        int attempts = 0;
        using var provider = Create(thermal, () => { attempts++; return InitializationResult.Retry; }, time);
        provider.Initialize();
        // Keep the queued worker outside the gate, then fence it as shutdown does.
        Task worker;
        lock (provider.Retry.Gate)
        {
            time.Advance(30);
            provider.Sample();
            worker = provider.Retry.Worker!;
            provider.Stop();
        }
        await worker.WaitAsync(Timeout);
        Assert.AreEqual(1, attempts);
        provider.Dispose();
        time.Advance(1000);
        provider.Initialize();
        provider.Sample();
        Assert.AreEqual(1, attempts);
        Assert.IsFalse(provider.Available);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BlockedRetry_DoesNotBlockSampling_AndDisposeWaitsForInitialization(bool thermal)
    {
        var time = new Clock();
        int attempts = 0;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var disposing = new ManualResetEventSlim();
        using var provider = Create(thermal, () =>
        {
            if (++attempts == 1) return InitializationResult.Retry;
            entered.Set();
            Assert.IsTrue(release.Wait(Timeout));
            return InitializationResult.Ready;
        }, time);
        provider.Initialize();
        time.Advance(30);
        provider.Sample();
        Task worker = provider.Retry.Worker!;
        Assert.IsTrue(entered.Wait(Timeout));
        Task? disposal = null;
        try
        {
            await Task.Run(provider.Sample).WaitAsync(Timeout);
            Assert.IsTrue(provider.Failed);
            disposal = Task.Run(() => { disposing.Set(); provider.Dispose(); });
            Assert.IsTrue(disposing.Wait(Timeout));
            Assert.IsFalse(disposal.IsCompleted, "Dispose cannot close resources during initialization.");
        }
        finally { release.Set(); }
        await worker.WaitAsync(Timeout);
        if (disposal is not null) await disposal.WaitAsync(Timeout);
        provider.Initialize();
        Assert.AreEqual(2, attempts);
        Assert.IsFalse(provider.Available);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Hub_ThreeFailuresAreUnavailable_RecoveryClearsHealth_LogsOnlyTransitions(bool thermal)
    {
        var time = new Clock();
        int attempts = 0;
        using var provider = Create(thermal, () => Interlocked.Increment(ref attempts) == 1
            ? InitializationResult.Retry : InitializationResult.Ready, time);
        var logs = new ConcurrentQueue<string>();
        MetricSources source = thermal ? MetricSources.Thermal : MetricSources.Gpu;
        using var unavailable = new ManualResetEventSlim();
        using var recovered = new ManualResetEventSlim();
        int failures = 0;
        using var enoughFailures = new ManualResetEventSlim();
        var hub = new MetricsHub(new()
        {
            FastInterval = thermal ? TimeSpan.FromHours(1) : TimeSpan.FromMilliseconds(5),
            ThermalInterval = thermal ? TimeSpan.FromMilliseconds(5) : TimeSpan.FromHours(1),
            ProcessInterval = TimeSpan.FromHours(1), VolumeInterval = TimeSpan.FromHours(1),
            Log = (message, _) => logs.Enqueue(message)
        }, new Fixed<CpuSnapshot>(CpuSnapshot.Empty), new Fixed<MemorySnapshot>(MemorySnapshot.Empty),
            new Fixed<DiskSnapshot>(DiskSnapshot.Empty), new Fixed<NetworkSnapshot>(NetworkSnapshot.Empty),
            provider.Gpu ?? new Fixed<GpuSnapshot>(GpuSnapshot.Empty), new Fixed<ProcessSnapshot>(ProcessSnapshot.Empty),
            provider.Thermal ?? new FixedThermal(), new Fixed<IReadOnlyList<VolumeSnapshot>>([]));
        hub.SnapshotAvailable += snapshot =>
        {
            if ((snapshot.UnavailableSources & source) != 0)
            {
                unavailable.Set();
                if (Interlocked.Increment(ref failures) >= 5) enoughFailures.Set();
            }
            else if (unavailable.IsSet && Volatile.Read(ref attempts) >= 2) recovered.Set();
        };
        hub.Start();
        try
        {
            Assert.IsTrue(enoughFailures.Wait(Timeout));
            time.Advance(30);
            Assert.IsTrue(recovered.Wait(Timeout));
        }
        finally { await hub.DisposeAsync(); }
        string label = thermal ? nameof(LhmThermalProvider) : nameof(GpuProvider);
        string[] ownLogs = logs.Where(s => s.Contains(label)).ToArray();
        Assert.AreEqual(2, ownLogs.Length, string.Join("\n", ownLogs));
        StringAssert.Contains(ownLogs[0], "initialization pending retry");
        StringAssert.Contains(ownLogs[1], "回復");
        Assert.IsFalse((hub.Latest!.UnavailableSources & source) != 0);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task HubShutdown_FencesRetriesBeforeDeferredTeardown(bool thermal)
    {
        var time = new Clock();
        int attempts = 0;
        using var initialized = new ManualResetEventSlim();
        using var provider = Create(thermal, () => { attempts++; initialized.Set(); return InitializationResult.Retry; }, time);
        using var closed = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var cpu = new BlockingDisposeCpu(closed, release);
        var hub = new MetricsHub(new()
        {
            FastInterval = TimeSpan.FromHours(1), ThermalInterval = TimeSpan.FromHours(1),
            ProcessInterval = TimeSpan.FromHours(1), VolumeInterval = TimeSpan.FromHours(1),
            DisposeTimeout = TimeSpan.FromMilliseconds(100)
        }, cpu, new Fixed<MemorySnapshot>(MemorySnapshot.Empty), new Fixed<DiskSnapshot>(DiskSnapshot.Empty),
            new Fixed<NetworkSnapshot>(NetworkSnapshot.Empty), provider.Gpu ?? new Fixed<GpuSnapshot>(GpuSnapshot.Empty),
            new Fixed<ProcessSnapshot>(ProcessSnapshot.Empty), provider.Thermal ?? new FixedThermal(),
            new Fixed<IReadOnlyList<VolumeSnapshot>>([]));
        hub.Start();
        try
        {
            Assert.IsTrue(initialized.Wait(Timeout));
            await hub.DisposeAsync().AsTask().WaitAsync(Timeout);
            Assert.IsTrue(closed.Wait(Timeout));
            Assert.IsTrue(provider.Available, "Provider teardown is deferred behind CPU disposal.");
            time.Advance(1000);
            provider.Sample();
            Assert.IsNull(provider.Retry.Worker, "Shutdown must fence retries before deferred Dispose is reached.");
            Assert.AreEqual(1, attempts);
        }
        finally { release.Set(); await hub.DisposeAsync(); }
        Assert.IsTrue(SpinWait.SpinUntil(() => !provider.Available, Timeout));
    }

    private sealed class BlockingDisposeCpu(ManualResetEventSlim closed, ManualResetEventSlim release) : IMetricProvider<CpuSnapshot>
    {
        public string Name => "blocking disposal";
        public bool IsAvailable => true;
        public void Initialize() { }
        public CpuSnapshot Sample(TimeSpan elapsed) => CpuSnapshot.Empty;
        public void Dispose() { closed.Set(); release.Wait(Timeout); }
    }

    private static Provider Create(bool thermal, Func<InitializationResult> initialize, TimeProvider time) =>
        thermal ? new(new LhmThermalProvider(initialize, time)) : new(new GpuProvider(initialize, time));

    private sealed class Provider : IDisposable
    {
        internal readonly IMetricProvider<GpuSnapshot>? Gpu;
        internal readonly IThermalProvider? Thermal;
        private object Inner => (object?)Gpu ?? Thermal!;
        internal Provider(GpuProvider provider) => Gpu = provider;
        internal Provider(LhmThermalProvider provider) => Thermal = provider;
        internal InitializationRetry Retry => (InitializationRetry)Inner.GetType()
            .GetField("_initialization", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Inner)!;
        internal bool Available => Gpu?.IsAvailable ?? Thermal!.IsAvailable;
        internal bool Failed => Gpu?.LastSampleFailed ?? Thermal!.LastSampleFailed;
        internal void Initialize() { if (Gpu is not null) Gpu.Initialize(); else Thermal!.Initialize(); }
        internal void Sample() { if (Gpu is not null) Gpu.Sample(TimeSpan.FromSeconds(1)); else Thermal!.Sample(TimeSpan.FromSeconds(5)); }
        internal void Stop() => ((IInitializationRetryProvider)Inner).StopInitializationRetries();
        public void Dispose() => ((IDisposable)Inner).Dispose();
    }

    private sealed class Clock : TimeProvider
    {
        private long _seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Interlocked.Read(ref _seconds);
        internal void Advance(int seconds) => Interlocked.Add(ref _seconds, seconds);
    }
    private sealed class Fixed<T>(T value) : IMetricProvider<T>
    {
        public string Name => "fixed";
        public bool IsAvailable => true;
        public void Initialize() { }
        public T Sample(TimeSpan elapsed) => value;
        public void Dispose() { }
    }
    private sealed class FixedThermal : IThermalProvider
    {
        public string Name => "fixed thermal";
        public bool IsAvailable => true;
        public bool RequiresElevation => false;
        public void Initialize() { }
        public ThermalSnapshot Sample(TimeSpan elapsed) => ThermalSnapshot.Empty;
        public void Dispose() { }
    }
}
