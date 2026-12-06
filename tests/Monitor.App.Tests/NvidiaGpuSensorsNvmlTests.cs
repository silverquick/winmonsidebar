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
        /// <summary>設定すると、電力はハンドルごとにこの値（ミリワット）を返す（B-32）。</summary>
        internal Func<nint, uint>? UsageByHandle;
        /// <summary>NVML のデバイス（添字）ごとの PCI バス番号。null なら識別子なし（未対応）。</summary>
        internal uint[]? PciBuses;
        internal Nvml.NvmlReturn PciStatus = Nvml.NvmlReturn.Success;
        internal Exception? PciException;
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
            milliwatts = UsageByHandle is { } byHandle ? byHandle(device) : UsageMw;
            return UsageStatus;
        }

        public Nvml.NvmlReturn GetPciBus(nint device, out uint domain, out uint bus)
        {
            domain = 0;
            bus = 0;
            if (PciException is not null) throw PciException;
            if (PciBuses is null) return Nvml.NvmlReturn.NotSupported;
            if (PciStatus != Nvml.NvmlReturn.Success) return PciStatus;
            bus = PciBuses[(int)device - 1];
            return Nvml.NvmlReturn.Success;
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
        /// <summary>GPU（添字）ごとの NVAPI の PCI バス番号。null なら取れない（未対応）。</summary>
        internal uint[]? BusIds;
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

        public bool TryGetBusId(int index, NvApi.NvPhysicalGpuHandle handle, out uint busId)
        {
            busId = 0;
            if (BusIds is null) return false;
            busId = BusIds[index];
            return true;
        }
    }

    // ---- B-32: PCI バス番号による対応付け ----

    /// <summary>NVML の列挙順が NVAPI と逆でも、バス番号が同じデバイスの電力を GPU ごとに返す。</summary>
    [TestMethod]
    public void PairsByPciBus_WhenTheEnumerationOrdersDiffer()
    {
        var nvapi = new FakeSession { EnumCount = 2, BusIds = [0x01, 0x0A] };
        // NVML は 0x0A（添字 0 = ハンドル 1）、0x01（添字 1 = ハンドル 2）の順。
        var nvml = new FakeNvml { Count = 2, PciBuses = [0x0A, 0x01], UsageByHandle = h => (uint)h * 10_000 };
        using NvidiaGpuSensors sensors = Create(nvapi, nvml, new Clock());

        IReadOnlyList<NvidiaGpuReading> readings = sensors.Read();
        Assert.AreEqual(20.0, readings[0].PowerWatts!.Value, 1e-9, "NVAPI の GPU 0（バス 0x01）は NVML のハンドル 2。");
        Assert.AreEqual(10.0, readings[1].PowerWatts!.Value, 1e-9, "NVAPI の GPU 1（バス 0x0A）は NVML のハンドル 1。");
    }

    /// <summary>識別子がない（NVAPI 側・NVML 側のどちらか）ときは、従来どおり列挙順（台数が一致するときだけ）。</summary>
    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, false)]
    public void WithoutIdentifiers_FallsBackToEnumerationOrder(bool nvapiHasBus, bool nvmlHasBus)
    {
        var nvapi = new FakeSession { EnumCount = 2, BusIds = nvapiHasBus ? [0x01, 0x0A] : null };
        var nvml = new FakeNvml { Count = 2, PciBuses = nvmlHasBus ? [0x0A, 0x01] : null, UsageByHandle = h => (uint)h * 10_000 };
        using NvidiaGpuSensors sensors = Create(nvapi, nvml, new Clock());

        IReadOnlyList<NvidiaGpuReading> readings = sensors.Read();
        Assert.AreEqual(10.0, readings[0].PowerWatts!.Value, 1e-9);
        Assert.AreEqual(20.0, readings[1].PowerWatts!.Value, 1e-9);
    }

    [TestMethod]
    public void WithoutIdentifiers_CountMismatchIsStillPermanent()
    {
        var nvapi = new FakeSession { EnumCount = 2, BusIds = null };
        var nvml = new FakeNvml { Count = 1, PciBuses = [0x01] };
        using NvidiaGpuSensors sensors = Create(nvapi, nvml, new Clock());
        Assert.IsFalse(sensors.NvmlReady);
        Assert.IsFalse(sensors.NvmlRetryPending);
        Assert.AreEqual(1, nvml.Shutdowns);
    }

    /// <summary>PCI 情報の入口がない（NOT_SUPPORTED / FUNCTION_NOT_FOUND / 入口の欠落）ときは識別子なしとして、台数一致の列挙順へ戻る。
    /// 必須の入口は揃っているので、NVML 全体を恒久的に未対応にはしない。</summary>
    [TestMethod]
    [DataRow(3)]
    [DataRow(13)]
    [DataRow(-1)]
    public void PciEntryUnavailable_FallsBackToEnumerationOrder(int code)
    {
        var nvapi = new FakeSession { EnumCount = 2, BusIds = [0x01, 0x0A] };
        var nvml = new FakeNvml { Count = 2, PciBuses = [0x0A, 0x01], UsageByHandle = h => (uint)h * 10_000 };
        if (code < 0) nvml.PciException = new EntryPointNotFoundException();
        else nvml.PciStatus = (Nvml.NvmlReturn)code;
        using NvidiaGpuSensors sensors = Create(nvapi, nvml, new Clock());
        Assert.IsTrue(sensors.NvmlReady);
        Assert.AreEqual(10.0, sensors.Read()[0].PowerWatts!.Value, 1e-9);
    }

    /// <summary>入口がなくて台数も違うなら、従来どおり恒久的に未対応。</summary>
    [TestMethod]
    public void PciEntryMissing_WithCountMismatch_IsPermanent()
    {
        var nvapi = new FakeSession { EnumCount = 2, BusIds = [0x01, 0x0A] };
        var nvml = new FakeNvml { Count = 3, PciException = new EntryPointNotFoundException() };
        using NvidiaGpuSensors sensors = Create(nvapi, nvml, new Clock());
        Assert.IsFalse(sensors.NvmlReady);
        Assert.IsFalse(sensors.NvmlRetryPending);
        Assert.AreEqual(1, nvml.Shutdowns);
    }

    /// <summary>PCI 情報の一時的な失敗（GPU_IS_LOST など）では列挙順で確定せず、B-24 の再初期化で照合し直す。
    /// 台数が一致していても確定しない。参照は失敗のたびに返し、回復後は 1 つだけ持つ。</summary>
    [TestMethod]
    public async Task PciTransientFailure_RetriesAndThenPairsByBus()
    {
        var nvapi = new FakeSession { EnumCount = 2, BusIds = [0x01, 0x0A] };
        var nvml = new FakeNvml { Count = 2, PciBuses = [0x0A, 0x01], PciStatus = UnknownError, UsageByHandle = h => (uint)h * 10_000 };
        var clock = new Clock();
        NvidiaGpuSensors sensors = Create(nvapi, nvml, clock);
        Assert.IsFalse(sensors.NvmlReady, "列挙順では確定しない。");
        Assert.IsTrue(sensors.NvmlRetryPending);
        Assert.AreEqual(nvml.Inits, nvml.Shutdowns);

        nvml.PciStatus = Nvml.NvmlReturn.Success;
        clock.Advance(NvidiaGpuSensors.NvmlRetryInitialSeconds);
        sensors.Read();
        await AwaitWorker(sensors);

        Assert.IsTrue(sensors.NvmlReady);
        Assert.AreEqual(20.0, sensors.Read()[0].PowerWatts!.Value, 1e-9, "バス 0x01 は NVML のハンドル 2。");
        sensors.Dispose();
        Assert.AreEqual(nvml.Inits, nvml.Shutdowns);
    }

    /// <summary>NVAPI の GPU 3 台目より台数の多い NVML で、一部だけ PCI 取得が一時失敗しても Unsupported にならず再試行になる。</summary>
    [TestMethod]
    public void PciTransientFailure_WithCountMismatch_IsTransientNotPermanent()
    {
        var nvapi = new FakeSession { EnumCount = 2, BusIds = [0x01, 0x0A] };
        var nvml = new FakeNvml { Count = 3, PciBuses = [0x01, 0x0A, 0x20], PciStatus = UnknownError };
        using NvidiaGpuSensors sensors = Create(nvapi, nvml, new Clock());
        Assert.IsTrue(sensors.NvmlRetryPending);
    }

    /// <summary>NVAPI の GPU に対応するバス番号の NVML デバイスがなければ、その GPU は電力なし（別の GPU の値を出さない）。
    /// 台数が違っても、識別子が取れていれば一致した分だけ使う。</summary>
    [TestMethod]
    public void UnmatchedGpu_HasNoPower_AndCountsMayDiffer()
    {
        var nvapi = new FakeSession { EnumCount = 2, BusIds = [0x01, 0x0A] };
        var nvml = new FakeNvml { Count = 1, PciBuses = [0x0A], UsageByHandle = h => 77_000 };
        using NvidiaGpuSensors sensors = Create(nvapi, nvml, new Clock());

        Assert.IsTrue(sensors.NvmlReady);
        IReadOnlyList<NvidiaGpuReading> readings = sensors.Read();
        Assert.IsNull(readings[0].PowerWatts);
        Assert.AreEqual(77.0, readings[1].PowerWatts!.Value, 1e-9);
        sensors.Dispose();
        Assert.AreEqual(nvml.Inits, nvml.Shutdowns);
    }

    /// <summary>どの GPU とも一致しないときは対応付けを信頼せず、恒久的に未使用（取った参照は返す）。</summary>
    [TestMethod]
    public void NoGpuMatches_IsPermanent_AndReleasesItsReference()
    {
        var nvapi = new FakeSession { EnumCount = 2, BusIds = [0x01, 0x02] };
        var nvml = new FakeNvml { Count = 2, PciBuses = [0x10, 0x11] };
        using NvidiaGpuSensors sensors = Create(nvapi, nvml, new Clock());
        Assert.IsFalse(sensors.NvmlReady);
        Assert.IsFalse(sensors.NvmlRetryPending);
        Assert.AreEqual(1, nvml.Inits);
        Assert.AreEqual(1, nvml.Shutdowns);
    }

    /// <summary>NVAPI のバス番号が重複する（ドメイン違いなど）GPU は曖昧なので、列挙順に戻らず電力を出さない。
    /// 重複していない GPU は照合できる。</summary>
    [TestMethod]
    public void DuplicateNvApiBusIds_AreAmbiguous_AndShowNoPower()
    {
        var nvapi = new FakeSession { EnumCount = 3, BusIds = [0x01, 0x01, 0x05] };
        var nvml = new FakeNvml { Count = 3, PciBuses = [0x01, 0x01, 0x05], UsageByHandle = h => (uint)h * 10_000 };
        using NvidiaGpuSensors sensors = Create(nvapi, nvml, new Clock());
        IReadOnlyList<NvidiaGpuReading> readings = sensors.Read();
        Assert.IsNull(readings[0].PowerWatts);
        Assert.IsNull(readings[1].PowerWatts);
        Assert.AreEqual(30.0, readings[2].PowerWatts!.Value, 1e-9);
    }

    /// <summary>NVML 側で同じバス番号が複数（NVAPI 側は 1 台）なら曖昧で、電力を出さない（列挙順の入れ替わりで別 GPU の値を出さない）。</summary>
    [TestMethod]
    public void AmbiguousOnNvmlSide_ShowsNoPower()
    {
        var nvapi = new FakeSession { EnumCount = 2, BusIds = [0x01, 0x0A] };
        var nvml = new FakeNvml { Count = 3, PciBuses = [0x0A, 0x01, 0x01], UsageByHandle = h => (uint)h * 10_000 };
        using NvidiaGpuSensors sensors = Create(nvapi, nvml, new Clock());
        IReadOnlyList<NvidiaGpuReading> readings = sensors.Read();
        Assert.IsNull(readings[0].PowerWatts);
        Assert.AreEqual(10.0, readings[1].PowerWatts!.Value, 1e-9);
    }

    /// <summary>GPU が 1 台ずつでも、読めたバス番号が違えば対応付けない（別の GPU の電力を出さない）。</summary>
    [TestMethod]
    public void SingleGpuOnBothSides_WithDifferentBuses_IsNotPaired()
    {
        var nvapi = new FakeSession { EnumCount = 1, BusIds = [0x01] };
        var nvml = new FakeNvml { Count = 1, PciBuses = [0x99], UsageByHandle = h => 33_000 };
        using NvidiaGpuSensors sensors = Create(nvapi, nvml, new Clock());
        Assert.IsFalse(sensors.NvmlReady);
        Assert.IsNull(sensors.Read()[0].PowerWatts);
        Assert.AreEqual(nvml.Inits, nvml.Shutdowns);
    }

    /// <summary>1 台ずつでバス番号が一致すれば対応付ける。識別子が読めなければ、そのまま対応付ける。</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void SingleGpuOnBothSides_PairsWhenBusMatchesOrIsUnreadable(bool readable)
    {
        var nvapi = new FakeSession { EnumCount = 1, BusIds = readable ? [0x0A] : null };
        var nvml = new FakeNvml { Count = 1, PciBuses = readable ? [0x0A] : null, UsageByHandle = h => 33_000 };
        using NvidiaGpuSensors sensors = Create(nvapi, nvml, new Clock());
        Assert.AreEqual(33.0, sensors.Read()[0].PowerWatts!.Value, 1e-9);
    }

    /// <summary>B-24 の再初期化でも、そのときの NVML の列挙順に対して NVAPI のバス番号で対応付け直し、参照の数は釣り合う。</summary>
    [TestMethod]
    public async Task RetryAfterTransientFailure_PairsByBusAgainstTheLaterEnumeration()
    {
        var nvapi = new FakeSession { EnumCount = 2, BusIds = [0x01, 0x0A] };
        var nvml = new FakeNvml
        {
            Count = 2, PciBuses = [0x0A, 0x01], UsageByHandle = h => (uint)h * 10_000, InitStatus = Nvml.NvmlReturn.DriverNotLoaded,
        };
        var clock = new Clock();
        NvidiaGpuSensors sensors = Create(nvapi, nvml, clock);
        Assert.IsTrue(sensors.NvmlRetryPending);

        // 回復後は NVML の列挙順が入れ替わっている。
        nvml.InitStatus = Nvml.NvmlReturn.Success;
        nvml.PciBuses = [0x01, 0x0A];
        clock.Advance(NvidiaGpuSensors.NvmlRetryInitialSeconds);
        sensors.Read();
        await AwaitWorker(sensors);

        Assert.IsTrue(sensors.NvmlReady);
        IReadOnlyList<NvidiaGpuReading> readings = sensors.Read();
        Assert.AreEqual(10.0, readings[0].PowerWatts!.Value, 1e-9, "GPU 0（バス 0x01）は今度は NVML のハンドル 1。");
        Assert.AreEqual(20.0, readings[1].PowerWatts!.Value, 1e-9);

        sensors.Dispose();
        Assert.AreEqual(nvml.Inits - 1, nvml.Shutdowns, "失敗した Init は参照を取らない。成功した 1 回ぶんだけ Shutdown する。");
        Assert.AreEqual(nvapi.References, nvapi.Unloads);
    }
}
