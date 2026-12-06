using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.App.SensorHost;
using Monitor.Core.Abstractions;
using Monitor.Core.Models;
using Monitor.Core.SensorHost;

namespace Monitor.App.Tests;

/// <summary>
/// B-19 の段階 2: UI 側の <see cref="RemoteThermalProvider"/> とホストの <see cref="SensorHostLoop"/>。
/// 昇格はせず、同じテストのプロセスの中で名前付きパイプの両端を作り、偽の <see cref="IThermalProvider"/> を流す。
/// 実際の %LOCALAPPDATA% には書かない（ログはリストに集める）。
/// </summary>
[TestClass]
public sealed class B19SensorHostTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    // ================= 偽物 =================

    internal sealed class FakeThermal : IThermalProvider, IThermalProviderStatus
    {
        private readonly object _gate = new();
        private ThermalSnapshot _snapshot = Snapshot(50);
        private bool _failed;

        public string Name => "fake";
        public bool RequiresElevation => true;
        public bool IsAvailable { get; set; } = true;
        public bool LastSampleFailed { get { lock (_gate) return _failed; } }
        public string? LastFailureReason => "fake failure";
        public string PawnIoStatus { get; set; } = "running";
        public bool InitializationPending { get; set; }
        public int Samples;
        public int Disposed;
        public Func<bool>? FailNext;
        public ManualResetEventSlim? BlockSample;

        public void Set(ThermalSnapshot snapshot, bool failed = false)
        {
            lock (_gate)
            {
                _snapshot = snapshot;
                _failed = failed;
            }
        }

        public void Initialize() { }

        public ThermalSnapshot Sample(TimeSpan elapsed)
        {
            BlockSample?.Wait();
            Interlocked.Increment(ref Samples);
            lock (_gate)
            {
                if (FailNext is not null) _failed = FailNext();
                return _snapshot;
            }
        }

        public void Dispose() => Interlocked.Increment(ref Disposed);
    }

    internal static ThermalSnapshot Snapshot(double cpu) => new()
    {
        IsElevated = true,
        IsAvailable = true,
        Source = "LibreHardwareMonitor",
        CpuPackageTemperatureC = cpu,
        MotherboardTemperatureC = 35,
        CpuCoreTemperatures = [new("Core #1", cpu - 1)],
        Fans = [new("Fan #1", 1000)],
        StorageTemperatures = [new("SSD", 40)],
    };

    private sealed class FakeProcess(int id, Task<SensorHostExitCode>? run) : ISensorHostProcess
    {
        public int Id => id;

        public bool TryGetExitCode(TimeSpan wait, out int exitCode)
        {
            exitCode = 0;
            if (run is null || !run.Wait(wait)) return false;
            exitCode = (int)run.Result;
            return true;
        }

        public void Dispose() { }
    }

    /// <summary>同じプロセスの中で、本物のホストのループをクライアントとして動かす起動の差し替え。</summary>
    internal sealed class InProcessHost : ISensorHostLauncher
    {
        public readonly FakeThermal Provider = new();
        public SensorHostLoop.Options HostOptions { get; set; } = new() { Interval = TimeSpan.FromMilliseconds(50) };
        public int? ReportedPid { get; set; }
        public bool CancelUac { get; set; }
        public string? Arguments;
        public Task<SensorHostExitCode>? Run;
        public NamedPipeClientStream? Client;
        public int ServerPid;
        public bool ParentVerified;
        public IReadOnlyDictionary<string, string>? Aliases;
        public IReadOnlyList<string>? Hidden;
        /// <summary>直近の起動のホストを止める（親の終了の代わり）。起動のたびに作り直す。</summary>
        public CancellationTokenSource Stop { get; private set; } = new();
        public int Launches;

        public ISensorHostProcess Launch(string arguments)
        {
            Interlocked.Increment(ref Launches);
            if (CancelUac) throw new Win32Exception(ISensorHostLauncher.ErrorCancelled);
            Arguments = arguments;
            if (!SensorHostArguments.TryParse(arguments.Split(' '), out SensorHostArguments args))
            {
                throw new InvalidOperationException("bad arguments: " + arguments);
            }

            NamedPipeClientStream client = SensorHostPipe.CreateClient(args.PipeName);
            Client = client;
            var stop = new CancellationTokenSource();
            Stop = stop;
            Run = Task.Run(async () =>
            {
                await client.ConnectAsync(5000);
                ServerPid = SensorHostNative.GetServerProcessId(client);
                using (var parent = SensorHostNative.OpenProcessForExitWait(args.ParentProcessId, args.ParentStartTime))
                {
                    ParentVerified = parent is not null;
                }

                var loop = new SensorHostLoop(client, (a, h) => { Aliases = a; Hidden = h; return Provider; }, HostOptions);
                return await loop.RunAsync(stop.Token);
            });
            return new FakeProcess(ReportedPid ?? Environment.ProcessId, Run);
        }
    }

    internal sealed class LogSink
    {
        public readonly ConcurrentQueue<string> Lines = new();
        public void Write(string line) => Lines.Enqueue(line);
        public bool Contains(string text) => Lines.Any(l => l.Contains(text, StringComparison.Ordinal));
        public override string ToString() => string.Join(Environment.NewLine, Lines);
    }

    private static RemoteThermalProvider CreateProvider(InProcessHost host, LogSink log, RemoteThermalProvider.Options? options = null,
        Dictionary<string, string>? aliases = null, List<string>? hidden = null) =>
        new(host, aliases ?? new Dictionary<string, string> { ["Temperature #3"] = "VRM" }, hidden ?? ["Hidden #1"], log.Write, options);

    private static void Until(Func<bool> condition, string message, LogSink? log = null)
    {
        if (!SpinWait.SpinUntil(condition, Wait))
        {
            Assert.Fail(message + (log is null ? "" : Environment.NewLine + log));
        }
    }

    private static ThermalSnapshot WaitForValue(RemoteThermalProvider provider, LogSink log, double? cpu = null)
    {
        ThermalSnapshot? result = null;
        Until(() =>
        {
            ThermalSnapshot s = provider.Sample(TimeSpan.FromSeconds(5));
            if (s.IsElevated && (cpu is null || s.CpuPackageTemperatureC is double c && Math.Abs(c - cpu.Value) < 1e-3))
            {
                result = s;
                return true;
            }

            return false;
        }, "値が届かない", log);
        return result!;
    }

    // ================= 引数 =================

    [TestMethod]
    public void Arguments_RoundTrip_AndRejectAnythingElse()
    {
        string pipe = SensorHostArguments.NewPipeName();
        var args = new SensorHostArguments(pipe, 1234, 133_000_000_000_000_000UL);
        Assert.IsTrue(SensorHostArguments.TryParse(args.Format().Split(' '), out SensorHostArguments parsed));
        Assert.AreEqual(args, parsed);
        Assert.IsTrue(SensorHostArguments.IsSensorHost(args.Format().Split(' ')));

        string[] good = args.Format().Split(' ');
        string[][] bad =
        [
            [],
            good[..6],
            [.. good, "--extra"],
            ["--pipe", pipe, "--sensor-host", "--parent-pid", "1", "--parent-start", "1"],
            Replace(good, 0, "--SENSOR-HOST"),
            Replace(good, 2, pipe.ToUpperInvariant()),
            Replace(good, 2, "WinMonSidebar.SensorHost.abc"),
            Replace(good, 2, "Other.Prefix." + Guid.NewGuid().ToString("N")),
            Replace(good, 2, @"..\..\pipe\" + Guid.NewGuid().ToString("N")),
            Replace(good, 2, SensorHostArguments.PipeNamePrefix + new string('g', 32)),
            Replace(good, 4, "0"),
            Replace(good, 4, "-1"),
            Replace(good, 4, "+12"),
            Replace(good, 4, " 12"),
            Replace(good, 4, "99999999999"),
            Replace(good, 6, "0"),
            Replace(good, 6, "1e9"),
            Replace(good, 6, "184467440737095516150"),
        ];
        foreach (string[] candidate in bad)
        {
            Assert.IsFalse(SensorHostArguments.TryParse(candidate, out _), "受け付けてはならない: " + string.Join(" ", candidate));
        }
    }

    private static string[] Replace(string[] source, int index, string value)
    {
        string[] copy = (string[])source.Clone();
        copy[index] = value;
        return copy;
    }

    // ================= パイプ =================

    /// <summary>DACL は現在のユーザーの SID に読み書きを許可し、NETWORK を拒否する。継承せず、Everyone・Administrators には与えない。</summary>
    [TestMethod]
    public void Pipe_Security_AllowsOnlyTheCurrentUserAndDeniesNetwork()
    {
        using var server = SensorHostPipe.CreateServer(SensorHostArguments.NewPipeName());
        PipeSecurity security = server.GetAccessControl();
        Assert.IsTrue(security.AreAccessRulesProtected, "親から継承しない");
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        var network = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);

        Assert.IsTrue(rules.Any(r => r.IdentityReference.Equals(identity.User) && r.AccessControlType == AccessControlType.Allow &&
                                     (r.PipeAccessRights & PipeAccessRights.ReadWrite) == PipeAccessRights.ReadWrite));
        Assert.IsTrue(rules.Any(r => r.IdentityReference.Equals(network) && r.AccessControlType == AccessControlType.Deny));
        foreach (PipeAccessRule rule in rules.Where(r => r.AccessControlType == AccessControlType.Allow))
        {
            Assert.AreEqual(identity.User, rule.IdentityReference, "許可は現在のユーザーだけ: " + rule.IdentityReference);
        }
    }

    /// <summary>同じ名前のパイプが既にあれば作れない（名前の先取りを防ぐ <c>FirstPipeInstance</c>）。不正な名前は作らない。</summary>
    [TestMethod]
    public void Pipe_FirstInstanceOnly_AndRejectsInvalidNames()
    {
        string name = SensorHostArguments.NewPipeName();
        using var first = SensorHostPipe.CreateServer(name);
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => SensorHostPipe.CreateServer(name).Dispose());
        Assert.ThrowsExactly<ArgumentException>(() => SensorHostPipe.CreateServer("WinMonSidebar.SensorHost.x").Dispose());
    }

    /// <summary>同じユーザーのクライアントが <c>Identification</c> で接続でき、双方の PID が取れる。親の作成時刻の照合も働く。</summary>
    [TestMethod]
    public async Task Pipe_IdentificationClient_ConnectsAndProcessIdsMatch()
    {
        string name = SensorHostArguments.NewPipeName();
        using var server = SensorHostPipe.CreateServer(name);
        using var client = SensorHostPipe.CreateClient(name);
        Task wait = server.WaitForConnectionAsync();
        await client.ConnectAsync(5000);
        await wait;

        Assert.AreEqual(Environment.ProcessId, SensorHostNative.GetClientProcessId(server));
        Assert.AreEqual(Environment.ProcessId, SensorHostNative.GetServerProcessId(client));

        ulong start = SensorHostNative.GetCurrentProcessStartTime();
        Assert.AreNotEqual(0UL, start);
        using (var ok = SensorHostNative.OpenProcessForExitWait(Environment.ProcessId, start))
        {
            Assert.IsNotNull(ok);
        }

        Assert.IsNull(SensorHostNative.OpenProcessForExitWait(Environment.ProcessId, start + 1), "作成時刻が違えば（PID の再利用）開かない");
    }

    // ================= 正常 =================

    [TestMethod]
    public void Remote_StartsOnlyOnRequest_ConnectsAndReturnsTheLatestValue()
    {
        var host = new InProcessHost();
        var log = new LogSink();
        using var provider = CreateProvider(host, log);
        provider.Initialize();
        Assert.IsFalse(provider.IsAvailable, "ボタンを押すまでは未起動（Hub は前回値を使う）");
        Assert.AreEqual(SensorHostState.NotStarted, provider.State);
        Assert.AreEqual(0, host.Launches, "Initialize では起動しない");

        int changes = 0;
        provider.StateChanged += () => Interlocked.Increment(ref changes);
        Assert.IsTrue(provider.TryStart());
        Assert.IsFalse(provider.TryStart(), "起動中は押せない");

        ThermalSnapshot value = WaitForValue(provider, log);
        Assert.IsTrue(provider.IsAvailable);
        Assert.AreEqual(SensorHostState.Connected, provider.State);
        Assert.IsFalse(provider.LastSampleFailed);
        Assert.AreEqual(50, value.CpuPackageTemperatureC!.Value, 1e-3);
        Assert.AreEqual(ThermalWire.RemoteSource, value.Source);
        Assert.AreEqual("Core #1", value.CpuCoreTemperatures[0].Name);
        Assert.AreEqual(40, value.StorageTemperatures[0].Value, 1e-3);
        Assert.AreEqual("running", provider.PawnIoStatus);
        Assert.IsTrue(changes >= 2, "起動中 → 接続済み");

        // Configure で別名と非表示を受け渡す。ホストはファイルを読まない。
        Assert.AreEqual("VRM", host.Aliases!["Temperature #3"]);
        CollectionAssert.AreEqual(new[] { "Hidden #1" }, host.Hidden!.ToArray());
        // ホストはパイプの相手（UI）の PID と作成時刻を照合できる。
        Assert.AreEqual(Environment.ProcessId, host.ServerPid);
        Assert.IsTrue(host.ParentVerified);

        // 新しい値が届けば、それを返す。届くまでは同じインスタンスを返す（VM は参照が変わったときだけ反映する）。
        host.Provider.Set(Snapshot(60));
        WaitForValue(provider, log, 60);
        Assert.IsTrue(log.Contains("sensor-host: 接続した"), log.ToString());
        Assert.IsTrue(log.Contains("sensor-host: started"), log.ToString());
    }

    [TestMethod]
    public void Remote_FirstSampleOfEachSession_IsReported()
    {
        var host = new InProcessHost();
        var log = new LogSink();
        var first = new ConcurrentQueue<(ThermalSnapshot, string)>();
        using var provider = CreateProvider(host, log, new RemoteThermalProvider.Options { FirstSampleReceived = (s, p) => first.Enqueue((s, p)) });
        provider.TryStart();
        WaitForValue(provider, log);
        Until(() => host.Provider.Samples >= 3, "サンプルが進まない");
        Assert.AreEqual(1, first.Count, "接続ごとに最初の 1 回だけ");
        Assert.AreEqual("running", first.Single().Item2);
    }

    // ================= 失敗（B-02 / B-17） =================

    [TestMethod]
    public void Remote_HostSampleFailure_IsReportedAsFailure()
    {
        var host = new InProcessHost();
        var log = new LogSink();
        using var provider = CreateProvider(host, log);
        provider.TryStart();
        WaitForValue(provider, log);

        host.Provider.Set(Snapshot(70), failed: true);
        Until(() =>
        {
            provider.Sample(TimeSpan.FromSeconds(5));
            return provider.LastSampleFailed;
        }, "ホストの失敗が伝わらない", log);
        Assert.AreEqual(RemoteThermalProvider.SampleFailedReason, provider.LastFailureReason);
        Until(() => log.Contains("温度の取得に失敗した"), "ホストの失敗のログが届かない", log);

        host.Provider.Set(Snapshot(71));
        Until(() =>
        {
            provider.Sample(TimeSpan.FromSeconds(5));
            return !provider.LastSampleFailed;
        }, "回復が伝わらない", log);
        Until(() => log.Contains("温度の取得が回復した"), "回復のログが届かない", log);
    }

    [TestMethod]
    public void Remote_HostInitializationPending_IsAFailureWithItsOwnReason()
    {
        var host = new InProcessHost();
        host.Provider.InitializationPending = true;
        var log = new LogSink();
        using var provider = CreateProvider(host, log);
        provider.TryStart();
        Until(() => provider.State == SensorHostState.Connected, "接続しない", log);
        Until(() =>
        {
            ThermalSnapshot s = provider.Sample(TimeSpan.FromSeconds(5));
            return provider.LastSampleFailed && !s.IsAvailable;
        }, "再試行待ちが失敗にならない", log);
        Assert.AreEqual(RemoteThermalProvider.PendingReason, provider.LastFailureReason);
        Assert.IsTrue(provider.InitializationPending);

        host.Provider.InitializationPending = false;
        WaitForValue(provider, log);
        Until(() => !provider.InitializationPending, "再試行待ちの解除が伝わらない", log);
    }

    /// <summary>接続済みで 10 秒（テストでは短く）を超えて届かなければ、最新の値を返しつつ失敗に数える（3 回で「—」）。</summary>
    [TestMethod]
    public void Remote_NoFrameForTooLong_IsAFailure()
    {
        var host = new InProcessHost();
        var log = new LogSink();
        using var provider = CreateProvider(host, log, new RemoteThermalProvider.Options { StaleAfter = TimeSpan.FromMilliseconds(300) });
        provider.TryStart();
        WaitForValue(provider, log);

        using var block = new ManualResetEventSlim(false);
        host.Provider.BlockSample = block;
        try
        {
            Until(() =>
            {
                ThermalSnapshot s = provider.Sample(TimeSpan.FromSeconds(5));
                return provider.LastSampleFailed && s.IsElevated;
            }, "届かないことが失敗にならない", log);
            Assert.AreEqual(RemoteThermalProvider.StaleReason, provider.LastFailureReason);
            Assert.AreEqual(SensorHostState.Connected, provider.State);
        }
        finally
        {
            host.Provider.BlockSample = null;
            block.Set();
        }

        Until(() =>
        {
            provider.Sample(TimeSpan.FromSeconds(5));
            return !provider.LastSampleFailed;
        }, "届き直しても回復しない", log);
    }

    // ================= 切断・UAC・照合 =================

    /// <summary>ホストが終わったら、失敗を数えずにすぐ未接続（説明とボタン）に戻る。終了コードをログに残す。自動では起動し直さない。</summary>
    [TestMethod]
    public void Remote_HostExit_ReturnsToNotConnectedImmediately_AndLogsTheExitCode()
    {
        var host = new InProcessHost();
        var log = new LogSink();
        using var provider = CreateProvider(host, log);
        provider.TryStart();
        WaitForValue(provider, log);

        host.Stop.Cancel(); // 親の終了などで、ホストのループが終わる。
        Until(() => provider.State == SensorHostState.Stopped, "止まったことが伝わらない", log);
        ThermalSnapshot s = provider.Sample(TimeSpan.FromSeconds(5));
        Assert.AreSame(RemoteThermalProvider.NotConnectedSnapshot, s);
        Assert.IsFalse(s.IsElevated);
        Assert.IsFalse(provider.LastSampleFailed, "止まったのは一時的な失敗ではない");
        Assert.IsTrue(provider.IsAvailable, "未接続でも IsAvailable のまま（前回の正常値を出し続けない）");
        Until(() => log.Contains("exitCode=6 (parent-exited)"), "終了コードがログに残らない", log);
        Assert.AreEqual(1, host.Launches, "自動では起動し直さない");

        // ボタンで再開できる（新しいパイプ名で起動し直す）。
        string? firstArguments = host.Arguments;
        Assert.IsTrue(provider.TryStart());
        WaitForValue(provider, log);
        Assert.AreEqual(2, host.Launches);
        Assert.AreNotEqual(firstArguments, host.Arguments);
    }

    [TestMethod]
    public void Remote_UacCancelled_StaysNotStarted()
    {
        var host = new InProcessHost { CancelUac = true };
        var log = new LogSink();
        using var provider = CreateProvider(host, log);
        Assert.IsTrue(provider.TryStart());
        Until(() => provider.State == SensorHostState.NotStarted, "未起動に戻らない", log);
        Assert.IsFalse(provider.IsAvailable);
        Until(() => log.Contains("UAC が拒否された"), "UAC の拒否がログに残らない", log);
        Assert.IsTrue(provider.TryStart(), "もう一度押せる");
    }

    [TestMethod]
    public void Remote_ClientPidMismatch_Disconnects()
    {
        var host = new InProcessHost { ReportedPid = Environment.ProcessId + 100_000 };
        var log = new LogSink();
        using var provider = CreateProvider(host, log);
        provider.TryStart();
        Until(() => provider.State == SensorHostState.Stopped, "照合に失敗しても切断しない", log);
        Until(() => log.Contains("接続の照合に失敗した"), "照合の失敗がログに残らない", log);
        Assert.AreSame(RemoteThermalProvider.NotConnectedSnapshot, provider.Sample(TimeSpan.FromSeconds(5)));
    }

    /// <summary>ホストが接続してこなければ、上限で待つのをやめて止まった状態に戻す。</summary>
    [TestMethod]
    public void Remote_ConnectTimeout_StopsWaiting()
    {
        var log = new LogSink();
        var launcher = new SilentLauncher();
        using var provider = new RemoteThermalProvider(launcher, null, null, log.Write,
            new RemoteThermalProvider.Options { ConnectTimeout = TimeSpan.FromMilliseconds(200), ExitCodeWait = TimeSpan.Zero });
        provider.TryStart();
        Until(() => provider.State == SensorHostState.Stopped, "接続待ちをやめない", log);
        Until(() => log.Contains("接続されないため待つのをやめる"), "ログに残らない", log);
        Until(() => log.Contains("exitCode=unknown"), "終了コードが読めないときは unknown と残す", log);
    }

    private sealed class SilentLauncher : ISensorHostLauncher
    {
        public ISensorHostProcess Launch(string arguments) => new FakeProcess(Environment.ProcessId, null);
    }

    // ================= バージョンの不一致 =================

    [TestMethod]
    public void Remote_VersionMismatch_ShowsMismatch_HostExitsWith3_AndCannotRestart()
    {
        var host = new InProcessHost { HostOptions = new SensorHostLoop.Options { Interval = TimeSpan.FromMilliseconds(50), BuildId = Guid.NewGuid(), Version = "9.9.9" } };
        var log = new LogSink();
        using var provider = CreateProvider(host, log);
        provider.TryStart();
        Until(() => provider.State == SensorHostState.VersionMismatch, "不一致にならない", log);
        Assert.IsTrue(host.Run!.Wait(Wait));
        Assert.AreEqual(SensorHostExitCode.VersionMismatch, host.Run.Result);
        Until(() => log.Contains("exitCode=3 (version-mismatch)"), "終了コードが残らない", log);
        Assert.IsTrue(log.Contains("host=9.9.9"), log.ToString());
        Assert.AreEqual(0, host.Provider.Samples, "不一致ならプロバイダを動かさない");
        Assert.IsFalse(provider.TryStart(), "アプリを再起動するまでボタンは押せない");
        Assert.AreSame(RemoteThermalProvider.NotConnectedSnapshot, provider.Sample(TimeSpan.FromSeconds(5)));
    }

    // ================= 壊れたフレーム =================

    /// <summary>大きすぎるフレーム（64 KiB 超え）を送ってくる相手は即座に切断する。</summary>
    [TestMethod]
    public void Remote_OversizedFrameFromHost_Disconnects()
    {
        var log = new LogSink();
        var rogue = new RogueLauncher(stream =>
        {
            byte[] header = new byte[ThermalWire.HeaderSize];
            ThermalWire.WriteHeader(header, 0, WireMessageType.Hello);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header, ThermalWire.MaxPayload + 1);
            stream.Write(header);
        });
        using var provider = new RemoteThermalProvider(rogue, null, null, log.Write, new RemoteThermalProvider.Options { ExitCodeWait = TimeSpan.Zero });
        provider.TryStart();
        Until(() => provider.State == SensorHostState.Stopped, "切断しない", log);
        Assert.IsTrue(log.Contains("壊れたフレーム"), log.ToString());
    }

    /// <summary><c>Hello</c> より前の値や、ホストが送るはずのない種別（Configure）は切断する。</summary>
    [TestMethod]
    public void Remote_UnexpectedMessageFromHost_Disconnects()
    {
        var log = new LogSink();
        var rogue = new RogueLauncher(stream =>
        {
            byte[] frame = new byte[ThermalWire.BufferSize];
            int length = ThermalWire.EncodeConfigure(frame, null, null, out _);
            stream.Write(frame.AsSpan(0, length));
        });
        using var provider = new RemoteThermalProvider(rogue, null, null, log.Write, new RemoteThermalProvider.Options { ExitCodeWait = TimeSpan.Zero });
        provider.TryStart();
        Until(() => provider.State == SensorHostState.Stopped, "切断しない", log);
        Assert.IsTrue(log.Contains("想定外のメッセージ"), log.ToString());
    }

    private sealed class RogueLauncher(Action<Stream> behave) : ISensorHostLauncher
    {
        public ISensorHostProcess Launch(string arguments)
        {
            SensorHostArguments.TryParse(arguments.Split(' '), out SensorHostArguments args);
            var client = SensorHostPipe.CreateClient(args.PipeName);
            Task.Run(async () =>
            {
                await client.ConnectAsync(5000);
                behave(client);
                await Task.Delay(2000);
                client.Dispose();
            });
            return new FakeProcess(Environment.ProcessId, null);
        }
    }

    // ================= ホストのループ =================

    /// <summary>UI からほかの種別が届いたら、ホストは切断して終わる（UI の入力を信頼しない）。</summary>
    [TestMethod]
    public async Task Host_UnexpectedMessageFromUi_EndsWithConnectionFailed()
    {
        string name = SensorHostArguments.NewPipeName();
        using var server = SensorHostPipe.CreateServer(name);
        var client = SensorHostPipe.CreateClient(name);
        Task wait = server.WaitForConnectionAsync();
        await client.ConnectAsync(5000);
        await wait;
        var fake = new FakeThermal();
        var loop = new SensorHostLoop(client, (_, _) => fake, new SensorHostLoop.Options { Interval = TimeSpan.FromMilliseconds(20) });
        Task<SensorHostExitCode> run = loop.RunAsync();

        using var ui = new FrameChannel(server);
        Assert.AreEqual(FrameReadStatus.Frame, await ui.ReadFrameAsync());
        Assert.AreEqual(WireMessageType.Hello, ui.LastType);
        int length = ThermalWire.EncodeHello(ui.SendBuffer, WireRole.Ui, Environment.ProcessId, SensorHostPipe.BuildId, SensorHostPipe.Version);
        ui.WriteFrame(ui.SendBuffer.AsSpan(0, length));
        length = ThermalWire.EncodeConfigure(ui.SendBuffer, null, null, out _);
        ui.WriteFrame(ui.SendBuffer.AsSpan(0, length));
        // UI からホストへは送らないはずの種別。
        length = ThermalWire.EncodeStatus(ui.SendBuffer, SensorHostInitState.Ready, "x");
        ui.WriteFrame(ui.SendBuffer.AsSpan(0, length));

        Assert.IsTrue(run.Wait(Wait));
        Assert.AreEqual(SensorHostExitCode.ConnectionFailed, run.Result);
        Assert.AreEqual(1, fake.Disposed, "終わるときはプロバイダを破棄する");
    }

    /// <summary>UI の Hello の役割が違う・Configure が来ない（握手の失敗）は終了コード 5。</summary>
    [TestMethod]
    public async Task Host_BadHandshake_EndsWithConnectionFailed()
    {
        string name = SensorHostArguments.NewPipeName();
        using var server = SensorHostPipe.CreateServer(name);
        var client = SensorHostPipe.CreateClient(name);
        Task wait = server.WaitForConnectionAsync();
        await client.ConnectAsync(5000);
        await wait;
        var fake = new FakeThermal();
        var loop = new SensorHostLoop(client, (_, _) => fake, new SensorHostLoop.Options { HandshakeTimeout = TimeSpan.FromMilliseconds(500) });
        Task<SensorHostExitCode> run = loop.RunAsync();
        using var ui = new FrameChannel(server);
        await ui.ReadFrameAsync();
        int length = ThermalWire.EncodeHello(ui.SendBuffer, WireRole.SensorHost, 1, SensorHostPipe.BuildId, SensorHostPipe.Version);
        ui.WriteFrame(ui.SendBuffer.AsSpan(0, length));
        Assert.IsTrue(run.Wait(Wait));
        Assert.AreEqual(SensorHostExitCode.ConnectionFailed, run.Result);
        Assert.AreEqual(0, fake.Samples);
    }

    /// <summary>UI の終了時は Shutdown を送ってパイプを閉じるだけで、ホストの終了は待たない。ホストは正常（0）で終わる。</summary>
    [TestMethod]
    public void Remote_Dispose_SendsShutdownWithoutWaiting_AndHostExitsNormally()
    {
        var host = new InProcessHost();
        var log = new LogSink();
        var provider = CreateProvider(host, log);
        provider.TryStart();
        WaitForValue(provider, log);

        // 次のサンプルでホストを止めておいても、Dispose は待たない。
        using var block = new ManualResetEventSlim(false);
        host.Provider.BlockSample = block;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        provider.Dispose();
        Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(1), $"Dispose が {watch.Elapsed} かかった");
        block.Set();

        Assert.IsTrue(host.Run!.Wait(Wait));
        Assert.AreEqual(SensorHostExitCode.Normal, host.Run.Result);
        Until(() => host.Provider.Disposed == 1, "ホストがプロバイダを破棄しない");
        Assert.IsFalse(provider.TryStart(), "破棄したあとは起動しない");
    }

    /// <summary>ホストのログは 1 分に 20 行まで（失敗と回復を繰り返しても UI のログを埋めない）。</summary>
    [TestMethod]
    public void Host_LogIsRateLimited()
    {
        var host = new InProcessHost { HostOptions = new SensorHostLoop.Options { Interval = TimeSpan.FromMilliseconds(5) } };
        bool fail = false;
        host.Provider.FailNext = () => fail = !fail;
        var log = new LogSink();
        using var provider = CreateProvider(host, log);
        provider.TryStart();
        Until(() => host.Provider.Samples >= 80, "サンプルが進まない", log);
        int hostLines = log.Lines.Count(l => l.StartsWith("sensor-host: ", StringComparison.Ordinal) &&
            (l.Contains("温度の取得に失敗した") || l.Contains("温度の取得が回復した") || l.Contains("started") || l.Contains("initialized")));
        Assert.IsTrue(hostLines <= 20, $"ホストのログが {hostLines} 行（上限 20 行）");
    }

    [TestMethod]
    public void Watchdog_FiresOnceAfterTheLimit()
    {
        var clock = new ManualClock();
        int fired = 0;
        string? what = null;
        using var watchdog = new SensorHostWatchdog(TimeSpan.FromSeconds(60), clock, w => { fired++; what = w; }, TimeSpan.Zero);
        watchdog.CheckNow();
        watchdog.Enter("sample");
        clock.Advance(59);
        watchdog.CheckNow();
        Assert.AreEqual(0, fired);
        watchdog.Exit();
        clock.Advance(120);
        watchdog.CheckNow();
        Assert.AreEqual(0, fired, "呼び出しが終わっていれば発火しない");

        watchdog.Enter("initialize");
        clock.Advance(61);
        watchdog.CheckNow();
        watchdog.CheckNow();
        Assert.AreEqual(1, fired);
        Assert.AreEqual("initialize", what);
    }

    internal sealed class ManualClock : TimeProvider
    {
        private long _seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Interlocked.Read(ref _seconds);
        public void Advance(int seconds) => Interlocked.Add(ref _seconds, seconds);
    }

    // ================= 確保 =================

    private sealed class CountingHandler : IFrameHandler
    {
        public int Count;
        public bool OnFrame(WireMessageType type, ReadOnlySpan<byte> payload)
        {
            Volatile.Write(ref Count, Count + 1);
            return type == WireMessageType.ThermalSample && payload.Length > 0;
        }
    }

    /// <summary>
    /// UI の受信のループは、フレームごとに確保しない（バッファを使い回し、入れ子の非同期メソッドを使わない）。
    /// 読み取りがすぐに完了するストリームの上で回し、ループ全体を今のスレッドで測る（I/O の完了ポートのスレッドに移らない）。
    /// 入れ子の非同期メソッドでフレームごとに読んでいたときは、パイプの上で 256 B/回だった。パイプの非同期の読み取り自体は
    /// 1 回 約 1 B（2026-12-06 に計測。.NET が値の待機元を使い回す）。
    /// </summary>
    [TestMethod]
    public void Receive_Loop_DoesNotAllocatePerFrame()
    {
        byte[] frame = new byte[ThermalWire.BufferSize];
        var table = new SensorNameTable();
        ThermalSnapshot snapshot = Snapshot(50);
        table.Register(snapshot);
        int length = ThermalWire.EncodeThermalSample(frame, 1, ThermalSampleFlags.IsAvailable, snapshot, table);

        long Run(int frames)
        {
            var data = new MemoryStream();
            for (int i = 0; i < frames; i++) data.Write(frame, 0, length);
            data.Position = 0;
            var channel = new FrameChannel(data);
            var handler = new CountingHandler();
            long before = GC.GetAllocatedBytesForCurrentThread();
            Task<FrameReadStatus> loop = channel.RunReceiveLoopAsync(handler);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.IsTrue(loop.IsCompleted, "すぐに完了するストリームでは同期で終わる");
            Assert.AreEqual(FrameReadStatus.Closed, loop.Result);
            Assert.AreEqual(frames, handler.Count);
            return allocated;
        }

        Run(10);
        long few = Run(10);
        long many = Run(2010);
        long perFrame = (many - few) / 2000;
        Assert.AreEqual(0, perFrame, $"フレームの受信で {perFrame} B/回 確保した（10 件で {few} B、2010 件で {many} B）");
    }

    /// <summary>受け手が拒んだら、受信のループは止まる（パイプの上で）。</summary>
    [TestMethod]
    public async Task Receive_Loop_StopsWhenTheHandlerRejects()
    {
        string name = SensorHostArguments.NewPipeName();
        using var server = SensorHostPipe.CreateServer(name);
        using var client = SensorHostPipe.CreateClient(name);
        Task wait = server.WaitForConnectionAsync();
        await client.ConnectAsync(5000);
        await wait;
        using var reader = new FrameChannel(server);
        var handler = new CountingHandler();
        Task<FrameReadStatus> loop = reader.RunReceiveLoopAsync(handler);
        byte[] frame = new byte[ThermalWire.BufferSize];
        int length = ThermalWire.EncodeLog(frame, SensorHostLogLevel.Info, "x");
        client.Write(frame, 0, length);
        Assert.IsTrue(loop.Wait(Wait));
        Assert.AreEqual(FrameReadStatus.Rejected, loop.Result);
        Assert.AreEqual(1, handler.Count);
    }

    [TestMethod]
    public void Remote_Sample_DoesNotAllocate()
    {
        var host = new InProcessHost();
        var log = new LogSink();
        using var provider = CreateProvider(host, log);
        long notStarted = Measure(() => provider.Sample(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(0, notStarted);
        provider.TryStart();
        WaitForValue(provider, log);
        long connected = Measure(() => provider.Sample(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(0, connected, $"Sample で {connected} B/回 確保した");
    }

    private static long Measure(Action action)
    {
        for (int i = 0; i < 10; i++) action();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++) action();
        return (GC.GetAllocatedBytesForCurrentThread() - before) / 100;
    }
}
