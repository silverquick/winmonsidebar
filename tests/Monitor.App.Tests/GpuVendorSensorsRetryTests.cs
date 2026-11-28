using System.Collections.Concurrent;
using System.IO;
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
        Assert.AreEqual(GpuVendorSensorsStatus.Unsupported,
            NvidiaGpuSensors.ClassifyInitializeFailure(NvApi.InitializeFailure.InitializeEntryMissing, NvApi.NvStatus.Ok).Status,
            "必須の入口（NvAPI_Initialize）がない。");
        Assert.AreEqual(GpuVendorSensorsStatus.Unsupported,
            NvidiaGpuSensors.ClassifyInitializeFailure(NvApi.InitializeFailure.UnloadEntryMissing, NvApi.NvStatus.Ok).Status,
            "必須の入口（NvAPI_Unload）がない。");
        foreach (NvApi.InitializeFailure failure in new[]
                 {
                     NvApi.InitializeFailure.LibraryLoadFailed, NvApi.InitializeFailure.LibraryProbeFailed,
                     NvApi.InitializeFailure.EnumEntryMissing,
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
        Assert.IsFalse(VendorRetry(provider).Pending, "Available + null は再試行の待機にしない。");
        time.Advance(1000);
        Assert.IsNull(provider.Sample(TimeSpan.FromSeconds(1)).Adapters[0].TemperatureC);
        Assert.IsFalse(VendorRetry(provider).Pending);
        Assert.IsNull(VendorRetry(provider).Worker, "期限を過ぎても再試行を予約しない。");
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
        InitializationRetry retry = VendorRetry(provider);
        hub.Start();
        try
        {
            Assert.IsTrue(firstAttempt.Wait(Timeout));
            // ファクトリが戻り、初回の失敗時刻（バックオフの起点）が Gate 内で記録されたことを確かめてから時刻を進める。
            Assert.IsTrue(SpinWait.SpinUntil(() =>
            {
                if (!retry.Pending || !System.Threading.Monitor.TryEnter(retry.Gate)) return false;
                System.Threading.Monitor.Exit(retry.Gate);
                return true;
            }, Timeout), "初回の失敗が記録されること。");
            time.Advance(30);
            Assert.IsTrue(entered.Wait(Timeout), "Hub のサンプリングで追加センサーの再試行が始まる。");
            await hub.DisposeAsync().AsTask().WaitAsync(Timeout);
            Assert.AreEqual(0, sensors.DisposeCount, "Hub は期限で戻り、GPU の破棄は実行中の初期化を待っている。");
            Assert.IsTrue(VendorStopped(provider));
        }
        finally
        {
            release.Set();
            // テストが途中で失敗しても Hub を必ず終了させる（2 回目以降の DisposeAsync は既存の終了処理を待つだけ）。
            await hub.DisposeAsync();
        }

        Assert.IsTrue(SpinWait.SpinUntil(() => sensors.DisposeCount > 0, Timeout), "期限後に返ったインスタンスを遅延破棄で片付ける。");
        Assert.IsFalse(SpinWait.SpinUntil(() => sensors.DisposeCount > 1, TimeSpan.FromMilliseconds(200)));
        Assert.AreEqual(1, sensors.DisposeCount);
        Assert.IsTrue(SpinWait.SpinUntil(() => !provider.IsAvailable, Timeout));
        Assert.AreEqual(2, Volatile.Read(ref vendorAttempts));
    }

    [TestMethod]
    [DataRow("library-missing", GpuVendorSensorsStatus.Unsupported, false, false)]
    [DataRow("library-probe-failed", GpuVendorSensorsStatus.TransientFailure, false, false)]
    [DataRow("library-load-failed", GpuVendorSensorsStatus.TransientFailure, false, false)]
    [DataRow("library-unusable", GpuVendorSensorsStatus.Unsupported, false, false)]
    [DataRow("resolve-required-exception", GpuVendorSensorsStatus.TransientFailure, false, false)]
    [DataRow("initialize-entry-missing", GpuVendorSensorsStatus.Unsupported, false, false)]
    [DataRow("unload-entry-missing", GpuVendorSensorsStatus.Unsupported, false, false)]
    [DataRow("both-entries-missing", GpuVendorSensorsStatus.Unsupported, false, false)]
    [DataRow("init-error", GpuVendorSensorsStatus.TransientFailure, true, false)]
    [DataRow("init-device-not-found", GpuVendorSensorsStatus.Unsupported, true, false)]
    [DataRow("init-throws", GpuVendorSensorsStatus.TransientFailure, true, false)]
    [DataRow("resolve-missing", GpuVendorSensorsStatus.TransientFailure, true, true)]
    [DataRow("resolve-throws", GpuVendorSensorsStatus.TransientFailure, true, true)]
    [DataRow("enum-error", GpuVendorSensorsStatus.TransientFailure, true, true)]
    [DataRow("enum-not-initialized", GpuVendorSensorsStatus.TransientFailure, true, true)]
    [DataRow("enum-device-not-found", GpuVendorSensorsStatus.Unsupported, true, true)]
    [DataRow("enum-no-implementation", GpuVendorSensorsStatus.Unsupported, true, true)]
    [DataRow("enum-not-supported", GpuVendorSensorsStatus.Unsupported, true, true)]
    [DataRow("enum-zero", GpuVendorSensorsStatus.Unsupported, true, true)]
    [DataRow("enum-throws", GpuVendorSensorsStatus.TransientFailure, true, true)]
    public void FailedAttempts_ReleaseEveryReferenceTheyTook(string scenario, GpuVendorSensorsStatus expected, bool initializeCalled, bool referenceTaken)
    {
        var session = new FakeSession();
        switch (scenario)
        {
            case "library-missing": session.Presence = NvApi.LibraryPresence.Missing; break;
            case "library-probe-failed": session.Presence = NvApi.LibraryPresence.Unknown; break;
            case "library-load-failed": session.ResolveFailure = NvApi.InitializeFailure.LibraryLoadFailed; break;
            case "library-unusable": session.ResolveFailure = NvApi.InitializeFailure.LibraryUnusable; break;
            case "resolve-required-exception": session.ResolveFailure = NvApi.InitializeFailure.Exception; break;
            case "initialize-entry-missing": session.InitializeResolvable = false; break;
            case "unload-entry-missing": session.UnloadResolvable = false; break;
            case "both-entries-missing": session.InitializeResolvable = false; session.UnloadResolvable = false; break;
            case "init-error": session.InitStatus = NvApi.NvStatus.Error; break;
            case "init-device-not-found": session.InitStatus = NvApi.NvStatus.NvidiaDeviceNotFound; break;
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

        // DLL と必須の入口（Unload を含む）を使える試行は毎回 NvAPI_Initialize を呼び、取った参照は毎回 1 回ずつ解放する。
        for (int i = 1; i <= 5; i++)
        {
            Assert.IsNull(NvidiaGpuSensors.TryCreate(session, queryDeviceDetails: false, out GpuVendorSensorsResult failure));
            Assert.AreEqual(expected, failure.Status, scenario);
            Assert.AreEqual(initializeCalled ? i : 0, session.InitializeCalls, "初期化済みの状態をキャッシュしない。");
            Assert.AreEqual(referenceTaken ? i : 0, session.References, "取った参照の数。");
            Assert.AreEqual(session.References, session.Unloads, "取った参照はちょうど 1 回ずつ解放する。");
        }
    }

    [TestMethod]
    public void UnloadUnresolvable_NeverCallsInitialize_AndIsUnsupported()
    {
        var session = new FakeSession { UnloadResolvable = false };
        Assert.IsNull(NvidiaGpuSensors.TryCreate(session, queryDeviceDetails: false, out GpuVendorSensorsResult failure));
        Assert.AreEqual(GpuVendorSensorsStatus.Unsupported, failure.Status);
        Assert.AreEqual(NvidiaGpuSensors.StageUnloadEntry, failure.FailureStage);
        Assert.AreEqual(0, session.InitializeCalls, "解放できない参照は取らない。");
        Assert.AreEqual(0, session.References);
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

    [TestMethod]
    public void LiveInstance_KeepsItsOwnUnload_WhenLaterAttemptCannotResolveIt()
    {
        var first = new FakeSession();
        NvidiaGpuSensors? live = NvidiaGpuSensors.TryCreate(first, queryDeviceDetails: false, out _);
        Assert.IsNotNull(live);

        // 後の試行で Unload が解決できなくなっても（未対応になっても）、生きているインスタンスの解放先は変わらない。
        first.UnloadResolvable = false;
        Assert.IsNull(NvidiaGpuSensors.TryCreate(first, queryDeviceDetails: false, out GpuVendorSensorsResult later));
        Assert.AreEqual(GpuVendorSensorsStatus.Unsupported, later.Status);
        Assert.AreEqual(1, first.InitializeCalls);

        live.Dispose();
        Assert.AreEqual(1, first.Unloads, "作られた時点の Unload で解放する。");
    }

    [TestMethod]
    public void ConcurrentDispose_ReleasesReferenceExactlyOnce()
    {
        for (int round = 0; round < 50; round++)
        {
            var session = new FakeSession();
            NvidiaGpuSensors sensors = NvidiaGpuSensors.TryCreate(session, queryDeviceDetails: false, out _)!;
            const int threads = 8;
            using var barrier = new Barrier(threads);
            var tasks = new Task[threads];
            for (int t = 0; t < threads; t++)
            {
                tasks[t] = Task.Factory.StartNew(() => { Assert.IsTrue(barrier.SignalAndWait(Timeout), "全スレッドがそろってから Dispose する。"); sensors.Dispose(); }, TaskCreationOptions.LongRunning);
            }

            Assert.IsTrue(Task.WaitAll(tasks, Timeout));
            Assert.AreEqual(1, session.Unloads, $"round {round}");
            Assert.AreEqual(0, sensors.Read().Count);
        }
    }

    [TestMethod]
    [DataRow("file-not-found", GpuVendorSensorsStatus.Unsupported)]
    [DataRow("directory-not-found", GpuVendorSensorsStatus.Unsupported)]
    [DataRow("access-denied", GpuVendorSensorsStatus.TransientFailure)]
    [DataRow("io-error", GpuVendorSensorsStatus.TransientFailure)]
    public void ExistenceProbe_ThroughClassification(string scenario, GpuVendorSensorsStatus expected)
    {
        string? probedPath = null;
        var session = new NativeNvApiSession(path =>
        {
            probedPath = path;
            throw scenario switch
            {
                "file-not-found" => new FileNotFoundException(),
                "directory-not-found" => new DirectoryNotFoundException(),
                "access-denied" => new UnauthorizedAccessException(),
                _ => new IOException("sharing violation"),
            };
        }, @"C:\probe\nvapi64.dll");

        // 存在を確かめられなかった時点で返るので、実際の DLL は読み込まない。
        Assert.IsNull(NvidiaGpuSensors.TryCreate(session, queryDeviceDetails: false, out GpuVendorSensorsResult failure));
        Assert.AreEqual(@"C:\probe\nvapi64.dll", probedPath);
        Assert.AreEqual(expected, failure.Status);
        Assert.AreEqual(expected == GpuVendorSensorsStatus.Unsupported ? NvidiaGpuSensors.StageLibrary : NvidiaGpuSensors.StageLibraryProbe,
            failure.FailureStage);
    }

    [TestMethod]
    public void SystemLibraryPath_PointsAtSystemDirectory()
    {
        Assert.AreEqual(Path.Combine(Environment.SystemDirectory, "nvapi64.dll"), NvApi.SystemLibraryPath);
        Assert.AreEqual(NvApi.LibraryPresence.Present, NvApi.ProbeLibrary(_ => FileAttributes.Normal, "x"));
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

    /// <summary>存在確認・入口の解決・NvAPI_Initialize と NvAPI_Unload の対応を数える偽セッション。</summary>
    private sealed class FakeSession : INvApiSession
    {
        internal NvApi.LibraryPresence Presence = NvApi.LibraryPresence.Present;
        internal NvApi.InitializeFailure ResolveFailure = NvApi.InitializeFailure.None;
        internal bool InitializeResolvable = true;
        internal bool UnloadResolvable = true;
        internal NvApi.NvStatus InitStatus = NvApi.NvStatus.Ok;
        internal bool InitThrows;
        internal bool Resolve = true;
        internal bool ResolveThrows;
        internal NvApi.NvStatus EnumStatus = NvApi.NvStatus.Ok;
        internal int EnumCount = 1;
        internal bool EnumThrows;

        private int _initializeCalls;
        private int _references;
        private int _unloads;
        internal int InitializeCalls => Volatile.Read(ref _initializeCalls);
        internal int References => Volatile.Read(ref _references);
        internal int Unloads => Volatile.Read(ref _unloads);

        public NvApi.LibraryPresence ProbeLibrary() => Presence;

        public NvApi.InitializeFailure ResolveRequired(out NvApi.NvAPI_InitializeDelegate? initialize, out NvApi.NvAPI_UnloadDelegate? unload)
        {
            initialize = InitializeResolvable ? NativeInitialize : null;
            unload = UnloadResolvable ? NativeUnload : null;
            return ResolveFailure;
        }

        private NvApi.NvStatus NativeInitialize()
        {
            Interlocked.Increment(ref _initializeCalls);
            if (InitThrows) throw new InvalidOperationException("initialize");
            if (InitStatus == NvApi.NvStatus.Ok) Interlocked.Increment(ref _references);
            return InitStatus;
        }

        private NvApi.NvStatus NativeUnload()
        {
            Interlocked.Increment(ref _unloads);
            return NvApi.NvStatus.Ok;
        }

        public bool ResolveEntryPoints() => ResolveThrows ? throw new InvalidOperationException("resolve") : Resolve;

        public NvApi.NvStatus EnumPhysicalGpus(NvApi.NvPhysicalGpuHandle[] handles, out int count)
        {
            if (EnumThrows) throw new InvalidOperationException("enum");
            count = EnumCount;
            return EnumStatus;
        }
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
