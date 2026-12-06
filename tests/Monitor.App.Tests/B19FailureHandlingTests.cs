using System.Collections.Concurrent;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.App.SensorHost;
using Monitor.Core;
using Monitor.Core.Abstractions;
using Monitor.Core.Models;
using Monitor.Core.SensorHost;
using static Monitor.App.Tests.B19SensorHostTests;

namespace Monitor.App.Tests;

/// <summary>
/// B-19 の段階 4: ログ・状態・異常時の扱い。<see cref="MetricsHub"/> と組み合わせて、§4.4 の表のとおりに
/// B-02（2 回は前回値、3 回連続で「—」、成功で復帰）と未接続への戻りが働くことを確かめる。
/// </summary>
[TestClass]
public sealed class B19FailureHandlingTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private sealed class Fixed<T>(T value) : IMetricProvider<T>
    {
        public string Name => "fixed";
        public bool IsAvailable => true;
        public void Initialize() { }
        public T Sample(TimeSpan elapsed) => value;
        public void Dispose() { }
    }

    private static MetricsHub CreateHub(IThermalProvider thermal) => new(
        new MetricsHubOptions
        {
            FastInterval = TimeSpan.FromHours(1),
            ProcessInterval = TimeSpan.FromHours(1),
            VolumeInterval = TimeSpan.FromHours(1),
            ThermalInterval = TimeSpan.FromMilliseconds(30),
        },
        new Fixed<CpuSnapshot>(CpuSnapshot.Empty),
        new Fixed<MemorySnapshot>(MemorySnapshot.Empty),
        new Fixed<DiskSnapshot>(DiskSnapshot.Empty),
        new Fixed<NetworkSnapshot>(NetworkSnapshot.Empty),
        new Fixed<GpuSnapshot>(GpuSnapshot.Empty),
        new Fixed<ProcessSnapshot>(ProcessSnapshot.Empty),
        thermal,
        new Fixed<IReadOnlyList<VolumeSnapshot>>(Array.Empty<VolumeSnapshot>()));

    private static void Until(Func<bool> condition, string message, LogSink log)
    {
        if (!SpinWait.SpinUntil(condition, Wait))
        {
            Assert.Fail(message + Environment.NewLine + log);
        }
    }

    /// <summary>§4.4 の表を、Hub の公開で順にたどる: 未起動 → 接続済み・正常 → 届かない（3 回で「—」）→ 回復 →
    /// ホスト内の失敗（3 回で「—」）→ 回復 → 切断（失敗を数えずにすぐ未接続）。</summary>
    [TestMethod]
    public async Task Hub_FollowsTheStateTable()
    {
        var host = new InProcessHost();
        var log = new LogSink();
        var provider = new RemoteThermalProvider(host, null, null, log.Write,
            new RemoteThermalProvider.Options { StaleAfter = TimeSpan.FromMilliseconds(200) });
        MetricsHub hub = CreateHub(provider);
        var published = new ConcurrentQueue<MetricsSnapshot>();
        hub.SnapshotAvailable += published.Enqueue;
        hub.Start();
        try
        {
            ThermalSnapshot Thermal() => hub.Latest?.Thermal ?? ThermalSnapshot.Empty;
            bool Unavailable() => hub.Latest is { } l && (l.UnavailableSources & MetricSources.Thermal) != 0;

            // 未起動: IsAvailable = false なので、Hub は前回値（Empty）を使い、失敗に数えない。
            Until(() => published.Count >= 3, "公開されない", log);
            Assert.AreSame(ThermalSnapshot.Empty, Thermal());
            Assert.IsFalse(Unavailable());

            // 接続済み・正常。
            provider.TryStart();
            Until(() => Thermal().IsElevated && Thermal().CpuPackageTemperatureC == 50, "値が出ない", log);
            Assert.IsFalse(Unavailable());

            // 届かない: 2 回は前回値、3 回連続で「—」。
            using (var block = new ManualResetEventSlim(false))
            {
                host.Provider.BlockSample = block;
                Until(Unavailable, "届かないのに「—」にならない", log);
                Assert.IsTrue(Thermal().IsElevated, "「—」の間も、最後の正常値（参照）を保持している");
                host.Provider.BlockSample = null;
                block.Set();
            }

            Until(() => !Unavailable(), "届き直しても回復しない", log);

            // ホスト内の取得失敗: 3 回連続で「—」、成功で復帰。
            host.Provider.Set(Snapshot(80), failed: true);
            Until(Unavailable, "ホストの失敗で「—」にならない", log);
            host.Provider.Set(Snapshot(81));
            Until(() => !Unavailable() && Thermal().CpuPackageTemperatureC == 81, "ホストの回復で戻らない", log);

            // 切断: 一時的な失敗ではないので、失敗を数えずにすぐ未接続（説明とボタン）。
            host.Stop.Cancel();
            Until(() => provider.State == SensorHostState.Stopped, "止まらない", log);
            Until(() => ReferenceEquals(Thermal(), RemoteThermalProvider.NotConnectedSnapshot), "未接続に戻らない", log);
            Assert.IsFalse(Unavailable(), "切断は「—」ではなく説明とボタンに戻す");
        }
        finally
        {
            await hub.DisposeAsync();
        }

        Assert.AreEqual(SensorHostState.Stopped, provider.State);
    }

    /// <summary>Hub の破棄（UI の終了）で、ホストへ Shutdown を送り、ホストは正常に終わる。Hub の破棄はホストを待たない。</summary>
    [TestMethod]
    public async Task HubDispose_ShutsDownTheHostWithoutWaiting()
    {
        var host = new InProcessHost();
        var log = new LogSink();
        var provider = new RemoteThermalProvider(host, null, null, log.Write);
        MetricsHub hub = CreateHub(provider);
        hub.Start();
        provider.TryStart();
        Until(() => hub.Latest?.Thermal.IsElevated == true, "値が出ない", log);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        await hub.DisposeAsync();
        Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(2), $"Hub の破棄に {watch.Elapsed}");
        Assert.IsTrue(host.Run!.Wait(Wait));
        Assert.AreEqual(SensorHostExitCode.Normal, host.Run.Result);
    }

    /// <summary>ホストが異常終了した（パイプが突然切れた）ときも、すぐに止まった状態に戻る。</summary>
    [TestMethod]
    public void HostCrash_PipeBroken_ReturnsToStopped()
    {
        var host = new InProcessHost();
        var log = new LogSink();
        using var provider = new RemoteThermalProvider(host, null, null, log.Write);
        provider.TryStart();
        Until(() => provider.Sample(TimeSpan.Zero).IsElevated, "値が出ない", log);
        host.Client!.Dispose(); // ホストの側のパイプが突然閉じる。
        Until(() => provider.State == SensorHostState.Stopped, "止まらない", log);
        Assert.AreSame(RemoteThermalProvider.NotConnectedSnapshot, provider.Sample(TimeSpan.Zero));
        Assert.IsFalse(provider.LastSampleFailed);
        Until(() => log.Contains("温度の取得が止まった"), "止まったことがログに残らない", log);
    }

    /// <summary>接続したのに Hello を送ってこない相手は、上限で切断する（起動中のまま止まらない）。</summary>
    [TestMethod]
    public void SilentHost_HelloTimeout_Disconnects()
    {
        var log = new LogSink();
        var launcher = new SilentClientLauncher();
        using var provider = new RemoteThermalProvider(launcher, null, null, log.Write,
            new RemoteThermalProvider.Options { ConnectTimeout = TimeSpan.FromMilliseconds(300), ExitCodeWait = TimeSpan.Zero });
        provider.TryStart();
        Until(() => provider.State == SensorHostState.Stopped, "Hello が届かないのに切断しない", log);
        Assert.IsTrue(log.Contains("Hello が届かない"), log.ToString());
        launcher.Client?.Dispose();
    }

    private sealed class SilentClientLauncher : ISensorHostLauncher
    {
        public System.IO.Pipes.NamedPipeClientStream? Client;

        public ISensorHostProcess Launch(string arguments)
        {
            SensorHostArguments.TryParse(arguments.Split(' '), out SensorHostArguments args);
            Client = SensorHostPipe.CreateClient(args.PipeName);
            Client.Connect(5000);
            return new Proc();
        }

        private sealed class Proc : ISensorHostProcess
        {
            public int Id => Environment.ProcessId;
            public bool TryGetExitCode(TimeSpan wait, out int exitCode) { exitCode = 0; return false; }
            public void Dispose() { }
        }
    }

    /// <summary>LHM の呼び出しが上限を超えて戻らないと、見張りが発火する（本番は終了コード 7 で終わり、UI は止まった状態に戻る）。</summary>
    [TestMethod]
    public async Task Watchdog_FiresWhenTheProviderHangs()
    {
        string name = SensorHostArguments.NewPipeName();
        using var server = SensorHostPipe.CreateServer(name);
        var client = SensorHostPipe.CreateClient(name);
        Task wait = server.WaitForConnectionAsync();
        await client.ConnectAsync(5000);
        await wait;

        var fake = new FakeThermal();
        using var block = new ManualResetEventSlim(false);
        fake.BlockSample = block;
        using var fired = new ManualResetEventSlim(false);
        string? what = null;
        using var watchdog = new SensorHostWatchdog(TimeSpan.FromMilliseconds(200), TimeProvider.System,
            w => { what = w; fired.Set(); }, TimeSpan.FromMilliseconds(50));
        var loop = new SensorHostLoop(client, (_, _) => fake, new SensorHostLoop.Options { Interval = TimeSpan.FromMilliseconds(20) }, watchdog);
        Task<SensorHostExitCode> run = loop.RunAsync();

        using var ui = new FrameChannel(server);
        await ui.ReadFrameAsync();
        int length = ThermalWire.EncodeHello(ui.SendBuffer, WireRole.Ui, Environment.ProcessId, SensorHostPipe.BuildId, SensorHostPipe.Version);
        ui.WriteFrame(ui.SendBuffer.AsSpan(0, length));
        length = ThermalWire.EncodeConfigure(ui.SendBuffer, null, null, out _);
        ui.WriteFrame(ui.SendBuffer.AsSpan(0, length));

        Assert.IsTrue(fired.Wait(Wait), "見張りが発火しない");
        Assert.AreEqual("sample", what);
        block.Set();
        ui.Dispose();
        Assert.IsTrue(run.Wait(Wait));
    }

    [TestMethod]
    public void ExitCodeNames_CoverEveryCode()
    {
        Assert.AreEqual("normal", RemoteThermalProvider.ExitCodeName(0));
        Assert.AreEqual("invalid-arguments", RemoteThermalProvider.ExitCodeName(2));
        Assert.AreEqual("version-mismatch", RemoteThermalProvider.ExitCodeName(3));
        Assert.AreEqual("not-elevated", RemoteThermalProvider.ExitCodeName(4));
        Assert.AreEqual("connection-failed", RemoteThermalProvider.ExitCodeName(5));
        Assert.AreEqual("parent-exited", RemoteThermalProvider.ExitCodeName(6));
        Assert.AreEqual("watchdog", RemoteThermalProvider.ExitCodeName(7));
        Assert.AreEqual("unexpected", RemoteThermalProvider.ExitCodeName(10));
        Assert.AreEqual("other", RemoteThermalProvider.ExitCodeName(-1073741510));
        foreach (SensorHostExitCode code in Enum.GetValues<SensorHostExitCode>())
        {
            Assert.AreNotEqual("other", RemoteThermalProvider.ExitCodeName((int)code), code.ToString());
        }
    }
}
