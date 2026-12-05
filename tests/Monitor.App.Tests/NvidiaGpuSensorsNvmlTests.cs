using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Core.Abstractions;
using Monitor.Core.Models;
using Monitor.Windows.Providers;
using Monitor.Vendors.Nvidia;
using Monitor.Vendors.Nvidia.Native;

namespace Monitor.App.Tests;

/// <summary>B-24 / B-04: NVML（電力値）の一時失敗からの復旧と、NvidiaGpuSensors の直接テスト。
/// NVAPI と NVML は偽の実装を注入し、ドライバ・実機に依存しない。</summary>
[TestClass]
public sealed class NvidiaGpuSensorsNvmlTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private const Nvml.NvmlReturn UnknownError = (Nvml.NvmlReturn)999;

    [TestMethod]
    public void Ready_ReadsPowerFromNvml_AndDisposeBalancesBothReferences()
    {
        var nvapi = new FakeSession();
        var nvml = new FakeNvml { UsageMw = 123_456, LimitMw = 200_000 };
        NvidiaGpuSensors sensors = Create(nvapi, nvml, new Clock());

        Assert.IsTrue(sensors.NvmlReady);
        Assert.IsFalse(sensors.NvmlRetryPending);
        NvidiaGpuReading reading = sensors.Read()[0];
        Assert.AreEqual(123.456, reading.PowerWatts!.Value, 1e-9);
        Assert.AreEqual(200.0, reading.PowerLimitWatts!.Value, 1e-9);
        Assert.AreEqual(0, reading.Index);

        sensors.Dispose();
        sensors.Dispose();
        Assert.AreEqual(1, nvapi.Unloads);
        Assert.AreEqual(1, nvapi.References, "NVAPI の参照は 1 つだけ作られ、Unload で返る。");
        Assert.AreEqual(1, nvml.Inits);
        Assert.AreEqual(1, nvml.Shutdowns);
        Assert.AreEqual(0, sensors.Read().Count, "Dispose 後の Read は空。");
    }

    [TestMethod]
    public void PowerCallFailure_YieldsNullForThatValueOnly()
    {
        var nvml = new FakeNvml { UsageStatus = UnknownError, LimitMw = 150_000 };
        using NvidiaGpuSensors sensors = Create(new FakeSession(), nvml, new Clock());

        NvidiaGpuReading reading = sensors.Read()[0];
        Assert.IsNull(reading.PowerWatts);
        Assert.AreEqual(150.0, reading.PowerLimitWatts!.Value, 1e-9);
    }

    [TestMethod]
    public void NvmlThrowingDuringPowerRead_DegradesToNullWithoutThrowing()
    {
        var nvml = new FakeNvml { UsageThrows = true };
        using NvidiaGpuSensors sensors = Create(new FakeSession(), nvml, new Clock());

        NvidiaGpuReading reading = sensors.Read()[0];
        Assert.IsNull(reading.PowerWatts);
        Assert.IsNull(reading.PowerLimitWatts);
    }

    [TestMethod]
    public void NoNvmlApi_NeverTouchesNvml_AndReadHasNoPower()
    {
        var nvapi = new FakeSession();
        NvidiaGpuSensors? sensors = NvidiaGpuSensors.TryCreate(nvapi, queryDeviceDetails: false, out GpuVendorSensorsResult failure);
        Assert.IsNotNull(sensors);
        Assert.AreEqual(GpuVendorSensorsStatus.Unsupported, failure.Status);
        Assert.IsFalse(sensors.NvmlRetryPending);
        Assert.IsNull(sensors.Read()[0].PowerWatts);
        sensors.Dispose();
        Assert.AreEqual(nvapi.References, nvapi.Unloads);
    }

    [TestMethod]
    [DataRow(12)]
    [DataRow(3)]
    [DataRow(13)]
    public void UnsupportedInitStatus_IsPermanent_AndKeepsNvApiInstance(int code)
    {
        var status = (Nvml.NvmlReturn)code;
        var nvapi = new FakeSession();
        var nvml = new FakeNvml { InitStatus = status };
        var clock = new Clock();
        NvidiaGpuSensors sensors = Create(nvapi, nvml, clock);

        Assert.IsFalse(sensors.NvmlRetryPending);
        Assert.IsFalse(sensors.NvmlReady);
        clock.Advance(1000);
        Assert.IsNull(sensors.Read()[0].PowerWatts);
        Assert.IsNull(sensors.NvmlRetryWorker);
        Assert.AreEqual(1, nvml.Inits, "恒久扱いは再試行しない。");
        Assert.AreEqual(0, nvml.Shutdowns, "初期化に成功していないので Shutdown もしない。");

        sensors.Dispose();
        Assert.AreEqual(nvapi.References, nvapi.Unloads);
        Assert.AreEqual(0, nvml.Shutdowns);
    }

    [TestMethod]
    public void MissingNvmlDll_OrEntryPoint_IsPermanent()
    {
        foreach (Exception ex in new Exception[] { new DllNotFoundException(), new EntryPointNotFoundException() })
        {
            var nvml = new FakeNvml { InitException = ex };
            using NvidiaGpuSensors sensors = Create(new FakeSession(), nvml, new Clock());
            Assert.IsFalse(sensors.NvmlRetryPending, ex.GetType().Name);
            Assert.IsFalse(sensors.NvmlReady);
        }
    }

    [TestMethod]
    public void OtherExceptionFromInit_IsTransient()
    {
        var nvml = new FakeNvml { InitException = new InvalidOperationException("boom") };
        using NvidiaGpuSensors sensors = Create(new FakeSession(), nvml, new Clock());
        Assert.IsTrue(sensors.NvmlRetryPending);
    }

    [TestMethod]
    public void DeviceCountMismatch_IsPermanent_AndReleasesItsReference()
    {
        var nvapi = new FakeSession { EnumCount = 2 };
        var nvml = new FakeNvml { Count = 1 };
        var clock = new Clock();
        NvidiaGpuSensors sensors = Create(nvapi, nvml, clock);

        Assert.IsFalse(sensors.NvmlRetryPending);
        Assert.IsFalse(sensors.NvmlReady);
        Assert.AreEqual(1, nvml.Inits);
        Assert.AreEqual(1, nvml.Shutdowns, "不一致のときは取った参照をその場で返す。");
        clock.Advance(1000);
        foreach (NvidiaGpuReading reading in sensors.Read())
        {
            Assert.IsNull(reading.PowerWatts);
        }

        Assert.AreEqual(1, nvml.Inits);
        sensors.Dispose();
        Assert.AreEqual(1, nvml.Shutdowns);
        Assert.AreEqual(nvapi.References, nvapi.Unloads);
    }

    [TestMethod]
    public async Task TransientFailure_RetriesAt30_60_120_120_ThenRecovers_WithBalancedReferences()
    {
        var nvapi = new FakeSession();
        var nvml = new FakeNvml { InitStatus = UnknownError, UsageMw = 80_000, LimitMw = 100_000 };
        var clock = new Clock();
        NvidiaGpuSensors sensors = Create(nvapi, nvml, clock);

        Assert.IsTrue(sensors.NvmlRetryPending);
        Assert.IsNull(sensors.Read()[0].PowerWatts);
        Assert.AreEqual(1, nvml.Inits);

        clock.Advance(29);
        sensors.Read();
        Assert.IsNull(sensors.NvmlRetryWorker, "30 秒に達するまで再試行しない。");
        Assert.AreEqual(1, nvml.Inits);

        foreach (int wait in new[] { 1, 60, 120, 120 })
        {
            // 次の間隔の 1 秒前では再試行しない（初回の 30 秒は上で 29 + 1 秒で到達する）。
            if (wait != 1)
            {
                clock.Advance(wait - 1);
                int before = nvml.Inits;
                sensors.Read();
                Assert.AreEqual(before, nvml.Inits, $"{wait} 秒の 1 秒前は再試行しない。");
                Assert.IsFalse(HasRunningWorker(sensors));
            }

            int attemptsBefore = nvml.Inits;
            clock.Advance(1);
            sensors.Read();
            await AwaitWorker(sensors);
            Assert.AreEqual(attemptsBefore + 1, nvml.Inits, $"{wait} 秒で 1 回再試行する。");
            Assert.IsTrue(sensors.NvmlRetryPending);
        }

        Assert.AreEqual(5, nvml.Inits);
        clock.Advance(120);
        nvml.InitStatus = Nvml.NvmlReturn.Success;
        sensors.Read();
        await AwaitWorker(sensors);

        Assert.IsTrue(sensors.NvmlReady);
        Assert.IsFalse(sensors.NvmlRetryPending);
        Assert.AreEqual(6, nvml.Inits);
        Assert.AreEqual(80.0, sensors.Read()[0].PowerWatts!.Value, 1e-9);

        clock.Advance(1000);
        sensors.Read();
        Assert.AreEqual(6, nvml.Inits, "回復後は再初期化しない。");

        sensors.Dispose();
        Assert.AreEqual(1, nvml.Shutdowns, "成功した 1 回分だけ Shutdown する。");
        Assert.AreEqual(nvapi.References, nvapi.Unloads);
        Assert.AreEqual(1, nvapi.Unloads);
    }

    [TestMethod]
    public async Task PartialInit_GetCountOrHandleFailure_ReleasesEachReference()
    {
        var nvml = new FakeNvml { CountStatus = UnknownError };
        var clock = new Clock();
        NvidiaGpuSensors sensors = Create(new FakeSession(), nvml, clock);
        Assert.IsTrue(sensors.NvmlRetryPending);
        Assert.AreEqual(nvml.Inits, nvml.Shutdowns);

        clock.Advance(30);
        sensors.Read();
        await AwaitWorker(sensors);
        Assert.AreEqual(2, nvml.Inits);
        Assert.AreEqual(nvml.Inits, nvml.Shutdowns);

        nvml.CountStatus = Nvml.NvmlReturn.Success;
        nvml.HandleStatus = UnknownError;
        clock.Advance(60);
        sensors.Read();
        await AwaitWorker(sensors);
        Assert.AreEqual(3, nvml.Inits);
        Assert.AreEqual(nvml.Inits, nvml.Shutdowns);
        Assert.IsTrue(sensors.NvmlRetryPending);

        nvml.HandleStatus = Nvml.NvmlReturn.Success;
        clock.Advance(120);
        sensors.Read();
        await AwaitWorker(sensors);
        Assert.IsTrue(sensors.NvmlReady);
        Assert.AreEqual(3, nvml.Shutdowns);
        sensors.Dispose();
        Assert.AreEqual(nvml.Inits, nvml.Shutdowns);
    }

    [TestMethod]
    public async Task RetryBecomesUnsupported_StopsRetrying()
    {
        var nvml = new FakeNvml { InitStatus = UnknownError };
        var clock = new Clock();
        using NvidiaGpuSensors sensors = Create(new FakeSession(), nvml, clock);

        nvml.InitStatus = Nvml.NvmlReturn.LibraryNotFound;
        clock.Advance(30);
        sensors.Read();
        await AwaitWorker(sensors);
        Assert.IsFalse(sensors.NvmlRetryPending);

        clock.Advance(1000);
        sensors.Read();
        Assert.AreEqual(2, nvml.Inits);
    }

    [TestMethod]
    public async Task Read_DoesNotWaitForSlowNvmlRetry_AndDisposeWaitsAndReleasesTheReference()
    {
        var nvapi = new FakeSession();
        var nvml = new FakeNvml { InitStatus = UnknownError };
        var clock = new Clock();
        NvidiaGpuSensors sensors = Create(nvapi, nvml, clock);

        nvml.InitStatus = Nvml.NvmlReturn.Success;
        nvml.BlockInit = new ManualResetEventSlim(false);
        nvml.InitEntered = new ManualResetEventSlim(false);
        clock.Advance(30);
        sensors.Read();
        Assert.IsTrue(nvml.InitEntered.Wait(Timeout));

        // 再初期化が止まっている間も Read は待たされず、電力は null のまま。
        Task<IReadOnlyList<NvidiaGpuReading>> read = Task.Run(sensors.Read);
        Assert.IsTrue(read.Wait(Timeout), "Read が NVML の再初期化を待っている。");
        Assert.IsNull(read.Result[0].PowerWatts);

        Task dispose = Task.Run(sensors.Dispose);
        Assert.IsTrue(nvapi.UnloadEntered.Wait(Timeout), "Dispose が実行を開始した（NVAPI の Unload まで進んだ）。");
        Assert.IsFalse(dispose.Wait(200), "Dispose は実行中の再初期化を待つ。");
        nvml.BlockInit.Set();
        Assert.IsTrue(dispose.Wait(Timeout));
        await AwaitWorker(sensors);

        Assert.AreEqual(2, nvml.Inits);
        Assert.AreEqual(2 - 1, nvml.Shutdowns, "待たせた再初期化が成功した分の参照を Dispose が返す。");
        Assert.AreEqual(nvapi.References, nvapi.Unloads);
    }

    [TestMethod]
    public void DisposeWhilePending_NeverRetriesAgain_AndShutdownsNothing()
    {
        var nvml = new FakeNvml { InitStatus = UnknownError };
        var clock = new Clock();
        NvidiaGpuSensors sensors = Create(new FakeSession(), nvml, clock);

        sensors.Dispose();
        clock.Advance(1000);
        sensors.Read();
        Assert.IsNull(sensors.NvmlRetryWorker);
        Assert.AreEqual(1, nvml.Inits);
        Assert.AreEqual(0, nvml.Shutdowns);
    }


    [TestMethod]
    public async Task DriverNotLoaded_IsTransient_AndRecoversOnALaterAttempt()
    {
        var nvml = new FakeNvml { InitStatus = Nvml.NvmlReturn.DriverNotLoaded, UsageMw = 70_000 };
        var clock = new Clock();
        NvidiaGpuSensors sensors = Create(new FakeSession(), nvml, clock);
        Assert.IsTrue(sensors.NvmlRetryPending);

        clock.Advance(30);
        sensors.Read();
        await AwaitWorker(sensors);
        Assert.IsTrue(sensors.NvmlRetryPending, "再試行中の DRIVER_NOT_LOADED も一時失敗。");

        nvml.InitStatus = Nvml.NvmlReturn.Success;
        clock.Advance(60);
        sensors.Read();
        await AwaitWorker(sensors);
        Assert.IsTrue(sensors.NvmlReady);
        Assert.AreEqual(70.0, sensors.Read()[0].PowerWatts!.Value, 1e-9);
        sensors.Dispose();
        Assert.AreEqual(nvml.Inits - 2, nvml.Shutdowns);
    }

    [TestMethod]
    public async Task StaleDueCheck_DoesNotSkipTheBackoff()
    {
        var nvml = new FakeNvml { InitStatus = UnknownError };
        var clock = new Clock();
        using NvidiaGpuSensors sensors = Create(new FakeSession(), nvml, clock);

        // 30 秒で 1 回目の再試行を失敗させ、次の期限は 60 秒後になる。
        clock.Advance(30);
        sensors.Read();
        await AwaitWorker(sensors);
        Assert.AreEqual(2, nvml.Inits);

        // 古い期限で予約を通過した Read が、失敗の記録後に起動したワーカーを再現する。
        typeof(NvidiaGpuSensors).GetMethod("RetryNvml", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(sensors, null);
        Assert.AreEqual(2, nvml.Inits, "期限（60 秒）前のワーカーは初期化しない。");

        clock.Advance(60);
        sensors.Read();
        await AwaitWorker(sensors);
        Assert.AreEqual(3, nvml.Inits);
    }

    [TestMethod]
    public async Task StopRetries_PreventsNewWorkers_ButDisposeStillReleases()
    {
        var nvml = new FakeNvml { InitStatus = UnknownError };
        var clock = new Clock();
        NvidiaGpuSensors sensors = Create(new FakeSession(), nvml, clock);
        Assert.IsTrue(sensors.NvmlRetryPending);

        sensors.StopRetries();
        clock.Advance(1000);
        sensors.Read();
        Assert.IsNull(sensors.NvmlRetryWorker, "停止通知後は新しいワーカーを始めない。");
        Assert.AreEqual(1, nvml.Inits);

        sensors.Dispose();
        await Task.CompletedTask;
        Assert.AreEqual(nvml.Inits, nvml.Shutdowns + 1, "Init に失敗した 1 回は Shutdown しない。");
    }

    [TestMethod]
    public void GpuProvider_ForwardsStopToPublishedVendorSensors()
    {
        var published = new StoppableSensors();
        using var provider = new GpuProvider(() => Monitor.Core.InitializationResult.Ready, null,
            () => GpuVendorSensorsResult.Available(published),
            testAdapters: () => [new GpuAdapterSnapshot { Name = "NVIDIA GeForce RTX Test", Luid = 1 }]);
        provider.Initialize();
        provider.StopInitializationRetries();
        Assert.IsTrue(published.Stopped, "公開済みのセンサーへ停止通知が届く。");
    }

    private sealed class StoppableSensors : IGpuVendorSensors, IInitializationRetryProvider
    {
        public bool Stopped;
        public IReadOnlyList<GpuVendorReading> Read() => Array.Empty<GpuVendorReading>();
        public void StopInitializationRetries() => Stopped = true;
        public void Dispose() { }
    }

    [TestMethod]
    public async Task FailedShutdown_BlocksTheNextInit_UntilItSucceeds()
    {
        // Init は成功するが GetCount が例外 → Shutdown も失敗して参照が残る。
        var nvml = new FakeNvml { CountThrows = true, ShutdownThrows = true };
        var clock = new Clock();
        NvidiaGpuSensors sensors = Create(new FakeSession(), nvml, clock);
        Assert.IsTrue(sensors.NvmlRetryPending);
        Assert.AreEqual(1, nvml.Inits);
        Assert.AreEqual(1, nvml.Shutdowns);

        // 次の試行は Shutdown をやり直し、成功するまで Init を重ねない。
        clock.Advance(30);
        sensors.Read();
        await AwaitWorker(sensors);
        Assert.AreEqual(1, nvml.Inits, "解放できていない参照があるうちは Init しない。");
        Assert.AreEqual(2, nvml.Shutdowns);

        nvml.ShutdownThrows = false;
        nvml.ShutdownStatus = UnknownError;
        clock.Advance(60);
        sensors.Read();
        await AwaitWorker(sensors);
        Assert.AreEqual(1, nvml.Inits);
        Assert.AreEqual(3, nvml.Shutdowns);

        nvml.ShutdownStatus = Nvml.NvmlReturn.Success;
        nvml.CountThrows = false;
        clock.Advance(120);
        sensors.Read();
        await AwaitWorker(sensors);
        Assert.AreEqual(2, nvml.Inits, "Shutdown が成功したので次の Init に進む。");
        Assert.AreEqual(4, nvml.Shutdowns);
        Assert.IsTrue(sensors.NvmlReady);
        sensors.Dispose();
        Assert.AreEqual(2, nvml.Inits);
        Assert.AreEqual(5, nvml.Shutdowns);
    }

    [TestMethod]
    public void ExceptionAfterInit_ReleasesTheReference()
    {
        var nvml = new FakeNvml { CountThrows = true };
        using NvidiaGpuSensors sensors = Create(new FakeSession(), nvml, new Clock());
        Assert.IsTrue(sensors.NvmlRetryPending);
        Assert.AreEqual(1, nvml.Inits);
        Assert.AreEqual(1, nvml.Shutdowns);
    }

    [TestMethod]
    public void IsNvmlUnsupported_ClassifiesStatuses()
    {
        Assert.IsTrue(NvidiaGpuSensors.IsNvmlUnsupported(Nvml.NvmlReturn.LibraryNotFound));
        Assert.IsFalse(NvidiaGpuSensors.IsNvmlUnsupported(Nvml.NvmlReturn.DriverNotLoaded), "ドライバー未ロードは再ロード後に回復しうる。");
        Assert.IsFalse(NvidiaGpuSensors.IsNvmlUnsupported(Nvml.NvmlReturn.Uninitialized));
        Assert.IsFalse(NvidiaGpuSensors.IsNvmlUnsupported(UnknownError));
    }

    // ---- NvidiaGpuSensors 本体（NVAPI 側）の直接テスト -------------------------------------

    [TestMethod]
    public void Read_WithoutNvApiEntryPoints_ReturnsOneNearEmptyReadingPerGpu()
    {
        var nvapi = new FakeSession { EnumCount = 2 };
        using NvidiaGpuSensors sensors = Create(nvapi, new FakeNvml { Count = 2 }, new Clock());

        IReadOnlyList<NvidiaGpuReading> readings = sensors.Read();
        Assert.AreEqual(2, readings.Count);
        for (int i = 0; i < 2; i++)
        {
            Assert.AreEqual(i, readings[i].Index);
            Assert.AreEqual("", readings[i].Name);
            Assert.IsNull(readings[i].Luid, "LUID は常に null。");
            Assert.IsNull(readings[i].DedicatedTotalBytes);
            Assert.IsNotNull(readings[i].PowerWatts);
        }

        Assert.IsNull(sensors.DriverVersion);
    }

    [TestMethod]
    [DataRow(-2, GpuVendorSensorsStatus.Unsupported)]
    [DataRow(-3, GpuVendorSensorsStatus.Unsupported)]
    [DataRow(-6, GpuVendorSensorsStatus.Unsupported)]
    [DataRow(-104, GpuVendorSensorsStatus.Unsupported)]
    [DataRow(-1, GpuVendorSensorsStatus.TransientFailure)]
    [DataRow(-4, GpuVendorSensorsStatus.TransientFailure)]
    [DataRow(-136, GpuVendorSensorsStatus.TransientFailure)]
    public void ClassifyNvApiStatus_SplitsUnsupportedFromTransient(int code, GpuVendorSensorsStatus expected)
    {
        var status = (NvApi.NvStatus)code;
        Assert.AreEqual(expected, NvidiaGpuSensors.ClassifyNvApiStatus(status));
    }

    [TestMethod]
    public void ClassifyEnumeration_ZeroGpusIsUnsupported_NegativeCountIsTransient()
    {
        Assert.AreEqual(GpuVendorSensorsStatus.Unsupported, NvidiaGpuSensors.ClassifyEnumeration(NvApi.NvStatus.Ok, 0).Status);
        Assert.AreEqual(GpuVendorSensorsStatus.TransientFailure, NvidiaGpuSensors.ClassifyEnumeration(NvApi.NvStatus.Ok, -1).Status);
        Assert.AreEqual(GpuVendorSensorsStatus.TransientFailure, NvidiaGpuSensors.ClassifyEnumeration(NvApi.NvStatus.Error, 1).Status);
        Assert.AreEqual(GpuVendorSensorsStatus.Unsupported, NvidiaGpuSensors.ClassifyEnumeration(NvApi.NvStatus.NoImplementation, 0).Status);
    }

    // ---- helpers ----------------------------------------------------------------------------

    private static NvidiaGpuSensors Create(FakeSession nvapi, FakeNvml nvml, Clock clock)
    {
        NvidiaGpuSensors? sensors = NvidiaGpuSensors.TryCreate(nvapi, queryDeviceDetails: false, nvml, clock, out GpuVendorSensorsResult failure);
        Assert.IsNotNull(sensors, $"{failure.Status} {failure.FailureStage}");
        return sensors;
    }

    private static bool HasRunningWorker(NvidiaGpuSensors sensors) =>
        sensors.NvmlRetryWorker is { IsCompleted: false };

    private static async Task AwaitWorker(NvidiaGpuSensors sensors)
    {
        Task? worker = sensors.NvmlRetryWorker;
        Assert.IsNotNull(worker, "再初期化が開始されていない。");
        await worker.WaitAsync(Timeout);
    }

    private sealed class Clock : TimeProvider
    {
        private long _seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Interlocked.Read(ref _seconds);
        internal void Advance(int seconds) => Interlocked.Add(ref _seconds, seconds);
    }

    private sealed class FakeNvml : INvmlApi
    {
        internal Nvml.NvmlReturn InitStatus = Nvml.NvmlReturn.Success;
        internal Exception? InitException;
        internal Nvml.NvmlReturn CountStatus = Nvml.NvmlReturn.Success;
        internal uint Count = 1;
        internal Nvml.NvmlReturn HandleStatus = Nvml.NvmlReturn.Success;
        internal Nvml.NvmlReturn UsageStatus = Nvml.NvmlReturn.Success;
        internal bool UsageThrows;
        internal uint UsageMw = 50_000;
        internal uint LimitMw = 100_000;
        internal Nvml.NvmlReturn ShutdownStatus = Nvml.NvmlReturn.Success;
        internal bool ShutdownThrows;
        internal bool CountThrows;
        internal ManualResetEventSlim? BlockInit;
        internal ManualResetEventSlim? InitEntered;

        private int _inits;
        private int _shutdowns;
        internal int Inits => Volatile.Read(ref _inits);
        internal int Shutdowns => Volatile.Read(ref _shutdowns);

        public Nvml.NvmlReturn Init()
        {
            Interlocked.Increment(ref _inits);
            InitEntered?.Set();
            BlockInit?.Wait(Timeout);
            if (InitException is not null) throw InitException;
            return InitStatus;
        }

        public Nvml.NvmlReturn Shutdown()
        {
            Interlocked.Increment(ref _shutdowns);
            if (ShutdownThrows) throw new InvalidOperationException("shutdown");
            return ShutdownStatus;
        }

        public Nvml.NvmlReturn GetCount(out uint count)
        {
            if (CountThrows) throw new InvalidOperationException("count");
            count = Count;
            return CountStatus;
        }

        public Nvml.NvmlReturn GetHandleByIndex(uint index, out nint device)
        {
            device = (nint)(index + 1);
            return HandleStatus;
        }

        public Nvml.NvmlReturn GetPowerUsage(nint device, out uint milliwatts)
        {
            if (UsageThrows) throw new InvalidOperationException("usage");
            milliwatts = UsageMw;
            return UsageStatus;
        }

        public Nvml.NvmlReturn GetPowerManagementLimit(nint device, out uint milliwatts)
        {
            if (UsageThrows) throw new InvalidOperationException("limit");
            milliwatts = LimitMw;
            return Nvml.NvmlReturn.Success;
        }
    }

    private sealed class FakeSession : INvApiSession
    {
        internal int EnumCount = 1;
        private int _references;
        private int _unloads;
        internal readonly ManualResetEventSlim UnloadEntered = new(false);
        internal int References => Volatile.Read(ref _references);
        internal int Unloads => Volatile.Read(ref _unloads);

        public NvApi.LibraryPresence ProbeLibrary() => NvApi.LibraryPresence.Present;

        public NvApi.InitializeFailure ResolveRequired(out NvApi.NvAPI_InitializeDelegate? initialize, out NvApi.NvAPI_UnloadDelegate? unload)
        {
            initialize = () => { Interlocked.Increment(ref _references); return NvApi.NvStatus.Ok; };
            unload = () => { Interlocked.Increment(ref _unloads); UnloadEntered.Set(); return NvApi.NvStatus.Ok; };
            return NvApi.InitializeFailure.None;
        }

        public bool ResolveEntryPoints() => true;

        public NvApi.NvStatus EnumPhysicalGpus(NvApi.NvPhysicalGpuHandle[] handles, out int count)
        {
            count = EnumCount;
            return NvApi.NvStatus.Ok;
        }
    }
}
