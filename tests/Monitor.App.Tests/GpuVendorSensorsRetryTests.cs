using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Core;
using Monitor.Core.Abstractions;
using Monitor.Core.Models;
using Monitor.Vendors.Nvidia;
using Monitor.Vendors.Nvidia.Native;
using Monitor.Windows.Providers;

namespace Monitor.App.Tests;

/// <summary>B-22: NVIDIA 追加センサーの一時的な初期化失敗だけを、PDH 本体を止めずに再試行する。</summary>
[TestClass]
public sealed class GpuVendorSensorsRetryTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private const string AdapterName = "NVIDIA GeForce RTX Test";

    [TestMethod]
    public async Task TransientFailure_RetriesAtScheduledTime_RecoversWithoutReinitializingPdh()
    {
        var time = new Clock();
        int pdhAttempts = 0;
        int vendorAttempts = 0;
        var sensors = new FakeSensors();
        using var provider = new GpuProvider(
            () => { pdhAttempts++; return InitializationResult.Ready; }, time,
            () => ++vendorAttempts == 1 ? GpuVendorSensorsResult.TransientFailure("test", -1) : GpuVendorSensorsResult.Available(sensors),
            testAdapters: NewAdapters);
        provider.Initialize();

        GpuSnapshot snapshot = provider.Sample(TimeSpan.FromSeconds(1));
        Assert.IsFalse(provider.LastSampleFailed);
        Assert.IsNull(snapshot.Adapters[0].TemperatureC);

        time.Advance(29);
        provider.Sample(TimeSpan.FromSeconds(1));
        Assert.AreEqual(1, vendorAttempts);
        Assert.IsNull(VendorRetry(provider).Worker);

        time.Advance(1);
        provider.Sample(TimeSpan.FromSeconds(1));
        await VendorRetry(provider).Worker!.WaitAsync(Timeout);
        Assert.AreEqual(2, vendorAttempts);
        Assert.IsFalse(VendorRetry(provider).Pending);

        snapshot = provider.Sample(TimeSpan.FromSeconds(1));
        Assert.IsFalse(provider.LastSampleFailed);
        Assert.AreEqual(55.0, snapshot.Adapters[0].TemperatureC);
        Assert.AreEqual(1500.0, snapshot.Adapters[0].CoreClockMhz);
        Assert.AreEqual(1, pdhAttempts, "PDH 本体の初期化は再実行しない。");

        time.Advance(1000);
        provider.Sample(TimeSpan.FromSeconds(1));
        provider.Initialize();
        Assert.AreEqual(2, vendorAttempts, "回復後は再試行しない。");
    }

    [TestMethod]
    public void Unsupported_NeverRetries()
    {
        var time = new Clock();
        int vendorAttempts = 0;
        using var provider = new GpuProvider(() => InitializationResult.Ready, time,
            () => { vendorAttempts++; return GpuVendorSensorsResult.Unsupported("test", -6); }, testAdapters: NewAdapters);
        provider.Initialize();
        for (int i = 0; i < 10; i++)
        {
            time.Advance(1000);
            GpuSnapshot snapshot = provider.Sample(TimeSpan.FromSeconds(1));
            Assert.IsFalse(provider.LastSampleFailed);
            Assert.IsNull(snapshot.Adapters[0].TemperatureC);
            provider.Initialize();
        }

        Assert.AreEqual(1, vendorAttempts);
        Assert.IsNull(VendorRetry(provider).Worker);
        Assert.IsFalse(VendorRetry(provider).Pending);
    }

    [TestMethod]
    public async Task RepeatedTransientFailures_BackoffIsBounded_AndSamplesKeepSucceeding()
    {
        var time = new Clock();
        int vendorAttempts = 0;
        using var provider = new GpuProvider(() => InitializationResult.Ready, time,
            () => { vendorAttempts++; return GpuVendorSensorsResult.TransientFailure("test"); });
        provider.Initialize();
        foreach (int delay in new[] { 30, 60, 120, 120, 120 })
        {
            time.Advance(delay - 1);
            provider.Sample(TimeSpan.FromSeconds(1));
            int previous = vendorAttempts;
            Task? before = VendorRetry(provider).Worker;
            time.Advance(1);
            provider.Sample(TimeSpan.FromSeconds(1));
            Task worker = VendorRetry(provider).Worker!;
            Assert.AreNotSame(before, worker, $"{delay} 秒後に予約されること。");
            await worker.WaitAsync(Timeout);
            Assert.AreEqual(previous + 1, vendorAttempts);
            Assert.AreSame(worker, VendorRetry(provider).Worker, "期限前に次の予約をしない。");
            provider.Sample(TimeSpan.FromSeconds(1));
            Assert.IsFalse(provider.LastSampleFailed, "追加センサーの失敗で GPU のサンプルを失敗にしない。");
        }

        Assert.AreEqual(6, vendorAttempts);
    }

    [TestMethod]
    public async Task VendorRetry_IsNotScheduledWhilePdhIsPending()
    {
        var time = new Clock();
        int pdhAttempts = 0;
        int vendorAttempts = 0;
        using var provider = new GpuProvider(
            () => ++pdhAttempts == 1 ? InitializationResult.Retry : InitializationResult.Ready, time,
            () => { vendorAttempts++; return GpuVendorSensorsResult.TransientFailure("test"); });
        provider.Initialize();
        Assert.AreEqual(1, vendorAttempts);

        time.Advance(30);
        provider.Sample(TimeSpan.FromSeconds(1));
        Assert.IsTrue(provider.LastSampleFailed, "PDH 本体の待機中は従来どおり失敗サンプル。");
        Assert.IsNull(VendorRetry(provider).Worker, "PDH 本体の再試行中は追加センサーを予約しない。");
        await PdhRetry(provider).Worker!.WaitAsync(Timeout);
        Assert.AreEqual(2, pdhAttempts);
        Assert.AreEqual(1, vendorAttempts, "PDH 本体の再試行で追加センサーの初期化を重ねない。");

        provider.Sample(TimeSpan.FromSeconds(1));
        Assert.IsFalse(provider.LastSampleFailed);
        await VendorRetry(provider).Worker!.WaitAsync(Timeout);
        Assert.AreEqual(2, vendorAttempts);
        Assert.AreEqual(2, pdhAttempts);
    }

    [TestMethod]
    public void WaitingAndRecoveredSamples_DoNotAllocateMore()
    {
        var time = new Clock();
        var sensors = new FakeSensors();
        int vendorAttempts = 0;
        using var pending = new GpuProvider(() => InitializationResult.Ready, time,
            () => GpuVendorSensorsResult.TransientFailure("test"));
        using var recovering = new GpuProvider(() => InitializationResult.Ready, time,
            () => ++vendorAttempts == 1 ? GpuVendorSensorsResult.TransientFailure("test") : GpuVendorSensorsResult.Available(sensors));
        using var none = new GpuProvider(() => InitializationResult.Ready, time);
        pending.Initialize();
        recovering.Initialize();
        none.Initialize();

        Assert.AreEqual(0L, AllocatedPerThousandSamples(pending), "待機中のサンプルは確保しない。");
        Assert.AreEqual(0L, AllocatedPerThousandSamples(none));

        time.Advance(30);
        recovering.Sample(TimeSpan.FromSeconds(1));
        Assert.IsTrue(VendorRetry(recovering).Worker!.Wait(Timeout));
        Assert.AreEqual(0L, AllocatedPerThousandSamples(recovering), "回復後も再試行の仕組みはサンプルごとに確保しない。");

        // 実際に突き合わせる経路でも、待機中・回復後の確保は「最初から未対応」「最初から使える」と同じ。
        List<GpuAdapterSnapshot> pendingAdapters = NewAdapters();
        List<GpuAdapterSnapshot> unsupportedAdapters = NewAdapters();
        List<GpuAdapterSnapshot> recoveredAdapters = NewAdapters();
        List<GpuAdapterSnapshot> readyAdapters = NewAdapters();
        int attempts2 = 0;
        using var pendingMerge = new GpuProvider(() => InitializationResult.Ready, time,
            () => GpuVendorSensorsResult.TransientFailure("test"), testAdapters: () => pendingAdapters);
        using var unsupportedMerge = new GpuProvider(() => InitializationResult.Ready, time,
            () => GpuVendorSensorsResult.Unsupported(), testAdapters: () => unsupportedAdapters);
        using var recoveredMerge = new GpuProvider(() => InitializationResult.Ready, time,
            () => ++attempts2 == 1 ? GpuVendorSensorsResult.TransientFailure("test") : GpuVendorSensorsResult.Available(new FakeSensors()),
            testAdapters: () => recoveredAdapters);
        using var readyMerge = new GpuProvider(() => InitializationResult.Ready, time,
            () => GpuVendorSensorsResult.Available(new FakeSensors()), testAdapters: () => readyAdapters);
        pendingMerge.Initialize();
        unsupportedMerge.Initialize();
        recoveredMerge.Initialize();
        readyMerge.Initialize();
        time.Advance(30);
        recoveredMerge.Sample(TimeSpan.FromSeconds(1));
        Assert.IsTrue(VendorRetry(recoveredMerge).Worker!.Wait(Timeout));

        Assert.AreEqual(AllocatedPerThousandSamples(unsupportedMerge), AllocatedPerThousandSamples(pendingMerge));
        Assert.AreEqual(AllocatedPerThousandSamples(readyMerge), AllocatedPerThousandSamples(recoveredMerge));
        Assert.AreEqual(55.0, recoveredMerge.Sample(TimeSpan.FromSeconds(1)).Adapters[0].TemperatureC);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StopOrDispose_CancelsQueuedVendorRetry(bool dispose)
    {
        var time = new Clock();
        int vendorAttempts = 0;
        using var provider = new GpuProvider(() => InitializationResult.Ready, time,
            () => { vendorAttempts++; return GpuVendorSensorsResult.TransientFailure("test"); });
        provider.Initialize();
        InitializationRetry retry = VendorRetry(provider);
        Task worker;
        // 予約させたうえで、ワーカーが追加センサーの Gate を取る前に止める（Gate は再入可能）。
        lock (retry.Gate)
        {
            time.Advance(30);
            provider.Sample(TimeSpan.FromSeconds(1));
            worker = retry.Worker!;
            if (dispose) provider.Dispose();
            else ((IInitializationRetryProvider)provider).StopInitializationRetries();
        }

        await worker.WaitAsync(Timeout);
        Assert.AreEqual(1, vendorAttempts);
        time.Advance(1000);
        provider.Sample(TimeSpan.FromSeconds(1));
        Assert.AreSame(worker, retry.Worker, "停止後は新しい予約をしない。");
        Assert.AreEqual(1, vendorAttempts);
    }

    [TestMethod]
    public async Task DisposeDuringVendorInitialization_DisposesInstanceCreatedInRace()
    {
        var time = new Clock();
        int vendorAttempts = 0;
        var sensors = new FakeSensors();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var provider = new GpuProvider(() => InitializationResult.Ready, time, () =>
        {
            if (Interlocked.Increment(ref vendorAttempts) == 1) return GpuVendorSensorsResult.TransientFailure("test");
            entered.Set();
            Assert.IsTrue(release.Wait(Timeout));
            return GpuVendorSensorsResult.Available(sensors);
        }, testAdapters: NewAdapters);
        provider.Initialize();
        time.Advance(30);
        provider.Sample(TimeSpan.FromSeconds(1));
        Task worker = VendorRetry(provider).Worker!;
        Assert.IsTrue(entered.Wait(Timeout));
        Task? disposal = null;
        try
        {
            GpuSnapshot during = await Task.Run(() => provider.Sample(TimeSpan.FromSeconds(1))).WaitAsync(Timeout);
            Assert.IsFalse(provider.LastSampleFailed, "追加センサーの初期化中もサンプルは待たずに成功する。");
            Assert.IsNull(during.Adapters[0].TemperatureC);
            disposal = Task.Run(provider.Dispose);
            // Dispose が実際に入り、PDH の Gate を取ったうえで追加センサーの Gate を待っていることを確かめる。
            object pdhGate = PdhRetry(provider).Gate;
            Assert.IsTrue(SpinWait.SpinUntil(() =>
            {
                if (!System.Threading.Monitor.TryEnter(pdhGate)) return true;
                System.Threading.Monitor.Exit(pdhGate);
                return false;
            }, Timeout), "Dispose が PDH の Gate に入ること。");
            Assert.IsTrue(VendorStopped(provider), "Dispose は最初に予約を止めている。");
            Assert.IsFalse(disposal.IsCompleted, "Dispose は実行中の追加センサーの初期化を待つ。");
            Assert.AreEqual(0, sensors.DisposeCount);
        }
        finally { release.Set(); }

        await worker.WaitAsync(Timeout);
        if (disposal is not null) await disposal.WaitAsync(Timeout);
        Assert.AreEqual(1, sensors.DisposeCount, "競合して作られたインスタンスは一度だけ破棄される。");
        provider.Dispose();
        Assert.AreEqual(1, sensors.DisposeCount, "二重破棄しない。");
        Assert.AreSame(GpuSnapshot.Empty, provider.Sample(TimeSpan.FromSeconds(1)));
    }

    [TestMethod]
    public void Dispose_DisposesPublishedInstanceExactlyOnce()
    {
        var created = new FakeSensors();
        var provider = new GpuProvider(() => InitializationResult.Ready, new Clock(), () => GpuVendorSensorsResult.Available(created));
        provider.Initialize();
        Assert.AreEqual(0, created.DisposeCount);
        provider.Dispose();
        Assert.AreEqual(1, created.DisposeCount);
        provider.Dispose();
        Assert.AreEqual(1, created.DisposeCount);
    }

    [TestMethod]
    public async Task Logs_OnlyFailureStartAndRecovery()
    {
        var time = new Clock();
        var logs = new ConcurrentQueue<string>();
        int vendorAttempts = 0;
        using var provider = new GpuProvider(() => InitializationResult.Ready, time,
            () => ++vendorAttempts <= 3 ? GpuVendorSensorsResult.TransientFailure("NvAPI_Initialize", -1) : GpuVendorSensorsResult.Available(new FakeSensors()),
            logs.Enqueue);
        provider.Initialize();
        foreach (int delay in new[] { 30, 60, 120 })
        {
            time.Advance(delay);
            provider.Sample(TimeSpan.FromSeconds(1));
            await VendorRetry(provider).Worker!.WaitAsync(Timeout);
        }

        Assert.AreEqual(4, vendorAttempts);
        string[] lines = logs.ToArray();
        Assert.AreEqual(2, lines.Length, string.Join("\n", lines));
        StringAssert.Contains(lines[0], "一時的に失敗");
        StringAssert.Contains(lines[0], "NvAPI_Initialize: -1");
        StringAssert.Contains(lines[1], "回復");
        StringAssert.Contains(lines[1], "3 回");
    }

    [TestMethod]
    public void UnsupportedOrReady_NeverLogs()
    {
        var logs = new ConcurrentQueue<string>();
        using (var unsupported = new GpuProvider(() => InitializationResult.Ready, new Clock(), () => GpuVendorSensorsResult.Unsupported(), logs.Enqueue))
        {
            unsupported.Initialize();
        }

        using (var ready = new GpuProvider(() => InitializationResult.Ready, new Clock(), () => GpuVendorSensorsResult.Available(new FakeSensors()), logs.Enqueue))
        {
            ready.Initialize();
        }

        Assert.IsTrue(logs.IsEmpty);
    }

    [TestMethod]
    public async Task HubShutdown_FencesVendorRetryBeforeDeferredTeardown()
    {
        var time = new Clock();
        int vendorAttempts = 0;
        using var initialized = new ManualResetEventSlim();
        using var provider = new GpuProvider(() => InitializationResult.Ready, time, () =>
        {
            Interlocked.Increment(ref vendorAttempts);
            initialized.Set();
            return GpuVendorSensorsResult.TransientFailure("test");
        });
        using var closed = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var hub = new MetricsHub(new()
        {
            FastInterval = TimeSpan.FromHours(1), ThermalInterval = TimeSpan.FromHours(1),
            ProcessInterval = TimeSpan.FromHours(1), VolumeInterval = TimeSpan.FromHours(1),
            DisposeTimeout = TimeSpan.FromMilliseconds(100)
        }, new BlockingDisposeCpu(closed, release), new Fixed<MemorySnapshot>(MemorySnapshot.Empty),
            new Fixed<DiskSnapshot>(DiskSnapshot.Empty), new Fixed<NetworkSnapshot>(NetworkSnapshot.Empty), provider,
            new Fixed<ProcessSnapshot>(ProcessSnapshot.Empty), new FixedThermal(), new Fixed<IReadOnlyList<VolumeSnapshot>>([]));
        hub.Start();
        try
        {
            Assert.IsTrue(initialized.Wait(Timeout));
            await hub.DisposeAsync().AsTask().WaitAsync(Timeout);
            Assert.IsTrue(closed.Wait(Timeout));
            Assert.IsTrue(provider.IsAvailable, "Provider teardown is deferred behind CPU disposal.");
            time.Advance(1000);
            provider.Sample(TimeSpan.FromSeconds(1));
            Assert.IsNull(VendorRetry(provider).Worker, "終了開始時に追加センサーの再試行も止める。");
            Assert.AreEqual(1, Volatile.Read(ref vendorAttempts));
        }
        finally { release.Set(); await hub.DisposeAsync(); }
        Assert.IsTrue(SpinWait.SpinUntil(() => !provider.IsAvailable, Timeout));
    }

    [TestMethod]
    [DataRow(-2, GpuVendorSensorsStatus.Unsupported)]   // NVAPI_LIBRARY_NOT_FOUND
    [DataRow(-3, GpuVendorSensorsStatus.Unsupported)]   // NVAPI_NO_IMPLEMENTATION
    [DataRow(-6, GpuVendorSensorsStatus.Unsupported)]   // NVAPI_NVIDIA_DEVICE_NOT_FOUND
    [DataRow(-104, GpuVendorSensorsStatus.Unsupported)] // NVAPI_NOT_SUPPORTED
    [DataRow(-1, GpuVendorSensorsStatus.TransientFailure)]   // NVAPI_ERROR
    [DataRow(-4, GpuVendorSensorsStatus.TransientFailure)]   // NVAPI_API_NOT_INITIALIZED
    [DataRow(-5, GpuVendorSensorsStatus.TransientFailure)]   // NVAPI_INVALID_ARGUMENT
    [DataRow(-999, GpuVendorSensorsStatus.TransientFailure)] // 不明
    public void ClassifyNvApiStatus_OnlyMissingComponentsAreUnsupported(int status, GpuVendorSensorsStatus expected)
    {
        Assert.AreEqual(expected, NvidiaGpuSensors.ClassifyNvApiStatus((NvApi.NvStatus)status));
        Assert.AreEqual(expected, NvidiaGpuSensors.ClassifyInitializeFailure(NvApi.InitializeFailure.InitializeFailed, (NvApi.NvStatus)status).Status);
        Assert.AreEqual(expected, NvidiaGpuSensors.ClassifyEnumeration((NvApi.NvStatus)status, 0).Status);
    }

    [TestMethod]
    public void ClassifyInitializeFailure_MissingOrUnusableLibraryIsUnsupported_LoadFailureIsTransient()
    {
        Assert.AreEqual(GpuVendorSensorsStatus.Unsupported,
            NvidiaGpuSensors.ClassifyInitializeFailure(NvApi.InitializeFailure.LibraryMissing, NvApi.NvStatus.Ok).Status,
            "システムディレクトリに nvapi64.dll がない（NVIDIA 以外の PC）。");
        Assert.AreEqual(GpuVendorSensorsStatus.Unsupported,
            NvidiaGpuSensors.ClassifyInitializeFailure(NvApi.InitializeFailure.LibraryUnusable, NvApi.NvStatus.Ok).Status,
            "BadImageFormat / nvapi_QueryInterface がない。");
        foreach (NvApi.InitializeFailure failure in new[]
                 {
                     NvApi.InitializeFailure.LibraryLoadFailed,
                     NvApi.InitializeFailure.InitializeEntryMissing, NvApi.InitializeFailure.EnumEntryMissing,
                     NvApi.InitializeFailure.Exception, NvApi.InitializeFailure.None,
                 })
        {
            Assert.AreEqual(GpuVendorSensorsStatus.TransientFailure,
                NvidiaGpuSensors.ClassifyInitializeFailure(failure, NvApi.NvStatus.Ok).Status, failure.ToString());
        }

        GpuVendorSensorsResult result = NvidiaGpuSensors.ClassifyInitializeFailure(NvApi.InitializeFailure.InitializeFailed, NvApi.NvStatus.Error);
        Assert.AreEqual(NvidiaGpuSensors.StageInitialize, result.FailureStage);
        Assert.AreEqual(-1, result.FailureCode);
        Assert.IsNull(result.Sensors);
    }

    [TestMethod]
    public void ClassifyEnumeration_ZeroGpusIsUnsupported_NegativeCountIsTransient()
    {
        Assert.AreEqual(GpuVendorSensorsStatus.Unsupported, NvidiaGpuSensors.ClassifyEnumeration(NvApi.NvStatus.Ok, 0).Status);
        Assert.AreEqual(GpuVendorSensorsStatus.TransientFailure, NvidiaGpuSensors.ClassifyEnumeration(NvApi.NvStatus.Ok, -1).Status);
        Assert.AreEqual(GpuVendorSensorsStatus.Unsupported, default(GpuVendorSensorsResult).Status, "既定値は再試行しない側。");
    }

    [TestMethod]
    public void AvailableWithoutInstance_IsTreatedAsUnsupported()
    {
        var time = new Clock();
        int vendorAttempts = 0;
        using var provider = new GpuProvider(() => InitializationResult.Ready, time,
            () =>
            {
                vendorAttempts++;
                GpuVendorSensorsResult broken = GpuVendorSensorsResult.Available(null!);
                Assert.AreEqual(GpuVendorSensorsStatus.Available, broken.Status);
                Assert.IsNull(broken.Sensors);
                return broken;
            }, testAdapters: NewAdapters);
        provider.Initialize();
        time.Advance(1000);
        Assert.IsNull(provider.Sample(TimeSpan.FromSeconds(1)).Adapters[0].TemperatureC);
        Assert.AreEqual(1, vendorAttempts);
    }

    [TestMethod]
    public void PdhUnsupported_DirectSample_DoesNotScheduleVendorRetry()
    {
        var time = new Clock();
        int vendorAttempts = 0;
        using var provider = new GpuProvider(() => InitializationResult.Unsupported, time,
            () => { vendorAttempts++; return GpuVendorSensorsResult.TransientFailure("test"); });
        provider.Initialize();
        Assert.IsFalse(provider.IsAvailable);
        Assert.IsTrue(VendorRetry(provider).Pending);
        for (int i = 0; i < 5; i++)
        {
            time.Advance(1000);
            provider.Sample(TimeSpan.FromSeconds(1));
        }

        Assert.IsNull(VendorRetry(provider).Worker, "PDH 本体が Unsupported なら Sample() を直接呼んでも予約しない。");
        Assert.AreEqual(1, vendorAttempts);
    }

    [TestMethod]
    public async Task LogCallback_RunsOutsideBothGates_AndMayReenterProvider()
    {
        var time = new Clock();
        var sensors = new FakeSensors();
        int vendorAttempts = 0;
        object? pdhGate = null;
        object? vendorGate = null;
        var heldGateWhileLogging = new ConcurrentQueue<bool>();
        GpuProvider? provider = null;
        provider = new GpuProvider(() => InitializationResult.Ready, time,
            () => ++vendorAttempts == 1 ? GpuVendorSensorsResult.TransientFailure("test") : GpuVendorSensorsResult.Available(sensors),
            message =>
            {
                heldGateWhileLogging.Enqueue(System.Threading.Monitor.IsEntered(pdhGate!) || System.Threading.Monitor.IsEntered(vendorGate!));
                // 購読側が同期的にプロバイダへ再入しても止まらない（回復ログの中で Dispose する）。
                if (message.Contains("回復しました")) provider!.Dispose();
            });
        pdhGate = PdhRetry(provider).Gate;
        vendorGate = VendorRetry(provider).Gate;
        provider.Initialize();
        time.Advance(30);
        provider.Sample(TimeSpan.FromSeconds(1));
        await VendorRetry(provider).Worker!.WaitAsync(Timeout);

        CollectionAssert.AreEqual(new[] { false, false }, heldGateWhileLogging.ToArray(), "ログはどの Gate も持たずに呼ぶ。");
        Assert.AreEqual(1, sensors.DisposeCount);
        Assert.IsFalse(provider.IsAvailable);
    }

    [TestMethod]
    public async Task HubDeadline_VendorFactoryReleasedAfterDeadline_InstanceDisposedExactlyOnce()
    {
        var time = new Clock();
        var sensors = new FakeSensors();
        int vendorAttempts = 0;
        using var firstAttempt = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var provider = new GpuProvider(() => InitializationResult.Ready, time, () =>
        {
            if (Interlocked.Increment(ref vendorAttempts) == 1)
            {
                firstAttempt.Set();
                return GpuVendorSensorsResult.TransientFailure("test");
            }

            entered.Set();
            Assert.IsTrue(release.Wait(Timeout));
            return GpuVendorSensorsResult.Available(sensors);
        });
        var hub = new MetricsHub(new()
        {
            FastInterval = TimeSpan.FromMilliseconds(5), ThermalInterval = TimeSpan.FromHours(1),
            ProcessInterval = TimeSpan.FromHours(1), VolumeInterval = TimeSpan.FromHours(1),
            DisposeTimeout = TimeSpan.FromMilliseconds(100)
        }, new Fixed<CpuSnapshot>(CpuSnapshot.Empty), new Fixed<MemorySnapshot>(MemorySnapshot.Empty),
            new Fixed<DiskSnapshot>(DiskSnapshot.Empty), new Fixed<NetworkSnapshot>(NetworkSnapshot.Empty), provider,
            new Fixed<ProcessSnapshot>(ProcessSnapshot.Empty), new FixedThermal(), new Fixed<IReadOnlyList<VolumeSnapshot>>([]));
        hub.Start();
        try
        {
            Assert.IsTrue(firstAttempt.Wait(Timeout));
            time.Advance(30);
            Assert.IsTrue(entered.Wait(Timeout), "Hub のサンプリングで追加センサーの再試行が始まる。");
            await hub.DisposeAsync().AsTask().WaitAsync(Timeout);
            Assert.AreEqual(0, sensors.DisposeCount, "Hub は期限で戻り、GPU の破棄は実行中の初期化を待っている。");
            Assert.IsTrue(VendorStopped(provider));
        }
        finally { release.Set(); }

        Assert.IsTrue(SpinWait.SpinUntil(() => sensors.DisposeCount > 0, Timeout), "期限後に返ったインスタンスを遅延破棄で片付ける。");
        Assert.IsFalse(SpinWait.SpinUntil(() => sensors.DisposeCount > 1, TimeSpan.FromMilliseconds(200)));
        Assert.AreEqual(1, sensors.DisposeCount);
        Assert.IsTrue(SpinWait.SpinUntil(() => !provider.IsAvailable, Timeout));
        Assert.AreEqual(2, Volatile.Read(ref vendorAttempts));
    }

    [TestMethod]
    [DataRow("init-error", GpuVendorSensorsStatus.TransientFailure, false)]
    [DataRow("init-device-not-found", GpuVendorSensorsStatus.Unsupported, false)]
    [DataRow("library-missing", GpuVendorSensorsStatus.Unsupported, false)]
    [DataRow("library-load-failed", GpuVendorSensorsStatus.TransientFailure, false)]
    [DataRow("library-unusable", GpuVendorSensorsStatus.Unsupported, false)]
    [DataRow("init-throws", GpuVendorSensorsStatus.TransientFailure, false)]
    [DataRow("resolve-missing", GpuVendorSensorsStatus.TransientFailure, true)]
    [DataRow("resolve-throws", GpuVendorSensorsStatus.TransientFailure, true)]
    [DataRow("enum-error", GpuVendorSensorsStatus.TransientFailure, true)]
    [DataRow("enum-not-initialized", GpuVendorSensorsStatus.TransientFailure, true)]
    [DataRow("enum-device-not-found", GpuVendorSensorsStatus.Unsupported, true)]
    [DataRow("enum-no-implementation", GpuVendorSensorsStatus.Unsupported, true)]
    [DataRow("enum-not-supported", GpuVendorSensorsStatus.Unsupported, true)]
    [DataRow("enum-zero", GpuVendorSensorsStatus.Unsupported, true)]
    [DataRow("enum-throws", GpuVendorSensorsStatus.TransientFailure, true)]
    public void FailedAttempts_ReleaseEveryReferenceTheyTook(string scenario, GpuVendorSensorsStatus expected, bool referenceTaken)
    {
        var session = new FakeSession();
        switch (scenario)
        {
            case "init-error": session.InitFailure = NvApi.InitializeFailure.InitializeFailed; session.InitStatus = NvApi.NvStatus.Error; break;
            case "init-device-not-found": session.InitFailure = NvApi.InitializeFailure.InitializeFailed; session.InitStatus = NvApi.NvStatus.NvidiaDeviceNotFound; break;
            case "library-missing": session.InitFailure = NvApi.InitializeFailure.LibraryMissing; break;
            case "library-load-failed": session.InitFailure = NvApi.InitializeFailure.LibraryLoadFailed; break;
            case "library-unusable": session.InitFailure = NvApi.InitializeFailure.LibraryUnusable; break;
            case "init-throws": session.InitThrows = true; break;
            case "resolve-missing": session.Resolve = false; break;
            case "resolve-throws": session.ResolveThrows = true; break;
            case "enum-error": session.EnumStatus = NvApi.NvStatus.Error; break;
            case "enum-not-initialized": session.EnumStatus = NvApi.NvStatus.ApiNotInitialized; break;
            case "enum-device-not-found": session.EnumStatus = NvApi.NvStatus.NvidiaDeviceNotFound; break;
            case "enum-no-implementation": session.EnumStatus = NvApi.NvStatus.NoImplementation; break;
            case "enum-not-supported": session.EnumStatus = NvApi.NvStatus.NotSupported; break;
            case "enum-zero": session.EnumCount = 0; break;
            case "enum-throws": session.EnumThrows = true; break;
            default: Assert.Fail(scenario); break;
        }

        // 再試行を何度繰り返しても、毎回 NvAPI_Initialize を呼び、取った参照は毎回 1 回ずつ解放する。
        for (int i = 1; i <= 5; i++)
        {
            Assert.IsNull(NvidiaGpuSensors.TryCreate(session, queryDeviceDetails: false, out GpuVendorSensorsResult failure));
            Assert.AreEqual(expected, failure.Status, scenario);
            Assert.AreEqual(i, session.InitializeCalls, "初期化済みの状態をキャッシュしない。");
            Assert.AreEqual(referenceTaken ? i : 0, session.References, "取った参照の数。");
            Assert.AreEqual(session.References, session.Unloads, "取った参照はちょうど 1 回ずつ解放する。");
        }
    }

    [TestMethod]
    public void SuccessfulAttempt_TransfersReferenceToInstance_ReleasedOnceOnDispose_ThenReinitializes()
    {
        var session = new FakeSession();
        NvidiaGpuSensors? sensors = NvidiaGpuSensors.TryCreate(session, queryDeviceDetails: false, out GpuVendorSensorsResult failure);
        Assert.IsNotNull(sensors);
        Assert.AreEqual(GpuVendorSensorsStatus.Unsupported, failure.Status, "成功時の failure は既定値。");
        Assert.AreEqual(1, session.References);
        Assert.AreEqual(0, session.Unloads, "インスタンスが参照を持つ。");

        sensors.Dispose();
        Assert.AreEqual(1, session.Unloads);
        sensors.Dispose();
        Assert.AreEqual(1, session.Unloads, "二重に解放しない。");

        using NvidiaGpuSensors? again = NvidiaGpuSensors.TryCreate(session, queryDeviceDetails: false, out _);
        Assert.IsNotNull(again);
        Assert.AreEqual(2, session.InitializeCalls, "Unload のあとは実際に NvAPI_Initialize をやり直す。");
        Assert.AreEqual(2, session.References);
        Assert.AreEqual(1, session.Unloads);
    }

    private static long AllocatedPerThousandSamples(GpuProvider provider)
    {
        provider.Sample(TimeSpan.FromSeconds(1)); // Warm lock / JIT before allocation measurement.
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) provider.Sample(TimeSpan.FromSeconds(1));
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static List<GpuAdapterSnapshot> NewAdapters() =>
        [new GpuAdapterSnapshot { Name = AdapterName, Luid = 1, UsagePercent = 10 }];

    private static InitializationRetry VendorRetry(GpuProvider provider) => Field(provider, "_vendorInitialization");

    private static InitializationRetry PdhRetry(GpuProvider provider) => Field(provider, "_initialization");

    private static InitializationRetry Field(GpuProvider provider, string name) => (InitializationRetry)typeof(GpuProvider)
        .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(provider)!;

    private static bool VendorStopped(GpuProvider provider) => (int)typeof(InitializationRetry)
        .GetField("_stopped", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(VendorRetry(provider))! != 0;

    /// <summary>NvAPI_Initialize と NvAPI_Unload の対応を数える偽セッション。</summary>
    private sealed class FakeSession : INvApiSession
    {
        internal NvApi.InitializeFailure InitFailure = NvApi.InitializeFailure.None;
        internal NvApi.NvStatus InitStatus = NvApi.NvStatus.Ok;
        internal bool InitThrows;
        internal bool Resolve = true;
        internal bool ResolveThrows;
        internal NvApi.NvStatus EnumStatus = NvApi.NvStatus.Ok;
        internal int EnumCount = 1;
        internal bool EnumThrows;

        internal int InitializeCalls { get; private set; }
        internal int References { get; private set; }
        internal int Unloads { get; private set; }

        public NvApi.InitializeFailure Initialize(out NvApi.NvStatus status)
        {
            InitializeCalls++;
            if (InitThrows) throw new InvalidOperationException("initialize");
            status = InitStatus;
            if (InitFailure == NvApi.InitializeFailure.None) References++;
            return InitFailure;
        }

        public bool ResolveEntryPoints() => ResolveThrows ? throw new InvalidOperationException("resolve") : Resolve;

        public NvApi.NvStatus EnumPhysicalGpus(NvApi.NvPhysicalGpuHandle[] handles, out int count)
        {
            if (EnumThrows) throw new InvalidOperationException("enum");
            count = EnumCount;
            return EnumStatus;
        }

        public void Unload() => Unloads++;
    }

    private sealed class FakeSensors : IGpuVendorSensors
    {
        private readonly GpuVendorReading[] _readings =
        [
            new GpuVendorReading { Name = AdapterName, TemperatureC = 55, CoreClockMhz = 1500 },
        ];

        private int _disposeCount;
        internal int DisposeCount => Volatile.Read(ref _disposeCount);

        public IReadOnlyList<GpuVendorReading> Read() => _readings;

        public void Dispose() => Interlocked.Increment(ref _disposeCount);
    }

    private sealed class Clock : TimeProvider
    {
        private long _seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Interlocked.Read(ref _seconds);
        internal void Advance(int seconds) => Interlocked.Add(ref _seconds, seconds);
    }

    private sealed class BlockingDisposeCpu(ManualResetEventSlim closed, ManualResetEventSlim release) : IMetricProvider<CpuSnapshot>
    {
        public string Name => "blocking disposal";
        public bool IsAvailable => true;
        public void Initialize() { }
        public CpuSnapshot Sample(TimeSpan elapsed) => CpuSnapshot.Empty;
        public void Dispose() { closed.Set(); release.Wait(Timeout); }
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
