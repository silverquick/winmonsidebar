using System.Collections.Concurrent;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.App.SensorHost;
using Monitor.App.Settings;
using Monitor.App.ViewModels;
using Monitor.Core;
using Monitor.Core.Models;
using Monitor.Core.SensorHost;

namespace Monitor.App.Tests;

/// <summary>
/// B-19 の段階 3: 起動の切り替え。<c>--sensor-host</c> の分岐、<see cref="SensorHostMain"/> の照合と終了コード、
/// 本物の入口（<see cref="SensorHostMain.Run(string[], Func{bool}, Func{IReadOnlyDictionary{string, string}, IReadOnlyList{string}, Monitor.Core.Abstractions.IThermalProvider}, Action{string}, SensorHostLoop.Options?)"/>）を
/// 同じプロセスの中で動かす結合テスト（昇格は差し替える）、温度欄の説明とボタン。exe は起動しない。
/// </summary>
[TestClass]
public sealed class B19StartupTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    // ================= 入口の分岐 =================

    [TestMethod]
    public void SensorHostSwitch_AnywhereInTheArguments_GoesToTheHost()
    {
        Assert.IsFalse(SensorHostArguments.IsSensorHost([]));
        Assert.IsFalse(SensorHostArguments.IsSensorHost(["--other"]));
        Assert.IsTrue(SensorHostArguments.IsSensorHost(["--sensor-host"]));
        // 先頭でなくても、大文字でもホストへ進む（UI を単一インスタンスの判定なしで起動しない）。引数の検査で終了コード 2 になる。
        Assert.IsTrue(SensorHostArguments.IsSensorHost(["x", "--SENSOR-HOST"]));
        Assert.AreEqual((int)SensorHostExitCode.InvalidArguments, RunMain(["x", "--SENSOR-HOST"], elevated: true));
    }

    [TestMethod]
    public void Main_IsTheStartupObject()
    {
        // 生成される App.Main ではなく Program.Main が入口（ホストのときに WPF に触れないため）。
        System.Reflection.MethodInfo? entry = typeof(App).Assembly.EntryPoint;
        Assert.IsNotNull(entry);
        Assert.AreEqual(typeof(Program), entry.DeclaringType);
    }

    private static int RunMain(string[] args, bool elevated) =>
        SensorHostMain.Run(args, () => elevated, (_, _) => new B19SensorHostTests.FakeThermal(), _ => { });

    // ================= SensorHostMain の終了コード =================

    [TestMethod]
    public void Host_InvalidArguments_Exit2_BeforeCheckingElevation()
    {
        bool checkedElevation = false;
        int code = SensorHostMain.Run(["--sensor-host"], () => checkedElevation = true, (_, _) => new B19SensorHostTests.FakeThermal(), _ => { });
        Assert.AreEqual((int)SensorHostExitCode.InvalidArguments, code);
        Assert.IsFalse(checkedElevation);
    }

    [TestMethod]
    public void Host_NotElevated_Exit4()
    {
        var args = new SensorHostArguments(SensorHostArguments.NewPipeName(), Environment.ProcessId, SensorHostNative.GetCurrentProcessStartTime());
        Assert.AreEqual((int)SensorHostExitCode.NotElevated, RunMain(args.Format().Split(' '), elevated: false));
    }

    /// <summary>親の作成時刻が違う（PID の再利用）なら接続せず終了コード 5。</summary>
    [TestMethod]
    public void Host_ParentStartTimeMismatch_Exit5()
    {
        var args = new SensorHostArguments(SensorHostArguments.NewPipeName(), Environment.ProcessId, SensorHostNative.GetCurrentProcessStartTime() + 1);
        Assert.AreEqual((int)SensorHostExitCode.ConnectionFailed, RunMain(args.Format().Split(' '), elevated: true));
    }

    /// <summary>パイプが無い（UI が作っていない）なら、接続を待ちきれず終了コード 5。</summary>
    [TestMethod]
    public void Host_NoPipe_Exit5()
    {
        var args = new SensorHostArguments(SensorHostArguments.NewPipeName(), Environment.ProcessId, SensorHostNative.GetCurrentProcessStartTime());
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.AreEqual((int)SensorHostExitCode.ConnectionFailed, RunMain(args.Format().Split(' '), elevated: true));
        Assert.IsTrue(watch.Elapsed < SensorHostMain.ConnectTimeout + TimeSpan.FromSeconds(5));
    }

    /// <summary>パイプのサーバーが親でない（別のプロセスが作った）なら終了コード 5。ここでは親の PID を別の生きているプロセスにする。</summary>
    [TestMethod]
    public void Host_ServerIsNotTheParent_Exit5()
    {
        using var other = System.Diagnostics.Process.GetProcessesByName("explorer").FirstOrDefault()
                          ?? System.Diagnostics.Process.GetCurrentProcess();
        if (other.Id == Environment.ProcessId)
        {
            Assert.Inconclusive("別のプロセスが見つからない");
        }

        ulong otherStart = (ulong)other.StartTime.ToUniversalTime().ToFileTimeUtc();
        string name = SensorHostArguments.NewPipeName();
        using var server = SensorHostPipe.CreateServer(name);
        var args = new SensorHostArguments(name, other.Id, otherStart);
        int code = RunMain(args.Format().Split(' '), elevated: true);
        // 親を開けない（権限）なら照合の前に 5、開ければサーバーの PID が違うので 5。
        Assert.AreEqual((int)SensorHostExitCode.ConnectionFailed, code);
    }

    // ================= 結合（本物の入口） =================

    /// <summary>UI の <see cref="RemoteThermalProvider"/> と、本物の入口 <see cref="SensorHostMain.Run(string[], Func{bool}, Func{IReadOnlyDictionary{string, string}, IReadOnlyList{string}, Monitor.Core.Abstractions.IThermalProvider}, Action{string}, SensorHostLoop.Options?)"/>
    /// をつなぐ（UAC の代わりに、同じプロセスの別のスレッドで入口を呼ぶ）。</summary>
    private sealed class MainLauncher(B19SensorHostTests.FakeThermal provider) : ISensorHostLauncher
    {
        public Task<int>? Run;
        public string? Arguments;

        public ISensorHostProcess Launch(string arguments)
        {
            Arguments = arguments;
            Run = Task.Factory.StartNew(
                () => SensorHostMain.Run(arguments.Split(' '), () => true, (_, _) => provider, _ => { },
                    new SensorHostLoop.Options { Interval = TimeSpan.FromMilliseconds(50) }),
                TaskCreationOptions.LongRunning);
            return new Proc(Run);
        }

        private sealed class Proc(Task<int> run) : ISensorHostProcess
        {
            public int Id => Environment.ProcessId;
            public bool TryGetExitCode(TimeSpan wait, out int exitCode)
            {
                exitCode = 0;
                if (!run.Wait(wait)) return false;
                exitCode = run.Result;
                return true;
            }

            public void Dispose() { }
        }
    }

    [TestMethod]
    public void EndToEnd_ButtonStartsTheHost_ValuesArrive_AndExitIsNormal()
    {
        var fake = new B19SensorHostTests.FakeThermal();
        var launcher = new MainLauncher(fake);
        var log = new ConcurrentQueue<string>();
        var first = new ConcurrentQueue<ThermalSnapshot>();
        var provider = new RemoteThermalProvider(launcher, new Dictionary<string, string>(), new List<string>(), log.Enqueue,
            new RemoteThermalProvider.Options { FirstSampleReceived = (s, _) => first.Enqueue(s) });

        Assert.IsTrue(provider.TryStart());
        Assert.IsTrue(SpinWait.SpinUntil(() => provider.Sample(TimeSpan.FromSeconds(5)).IsElevated, Wait), string.Join(Environment.NewLine, log));
        Assert.AreEqual(SensorHostState.Connected, provider.State);
        Assert.AreEqual(1, first.Count);
        Assert.IsTrue(launcher.Arguments!.StartsWith("--sensor-host --pipe WinMonSidebar.SensorHost.", StringComparison.Ordinal));

        provider.Dispose();
        Assert.IsTrue(launcher.Run!.Wait(Wait));
        Assert.AreEqual((int)SensorHostExitCode.Normal, launcher.Run.Result);
    }

    // ================= 温度欄 =================

    [STATestMethod]
    public void ThermalSection_HintAndButton_FollowTheSensorHostState()
    {
        var hub = MetricsHub.CreateForTest();
        hub.PublishSnapshotForTest(MetricsSnapshot.Empty with { Timestamp = DateTimeOffset.UtcNow });
        var settings = new AppSettings();
        settings.ExpandedSections["thermal"] = true;
        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, settings, _ => { });
        ThermalSectionViewModel thermal = vm.Thermal;

        Assert.AreEqual(ThermalSectionViewModel.NotStartedHint, thermal.ElevationHint);
        Assert.IsTrue(thermal.CanStartSensorHost);
        Assert.AreEqual("管理者権限が必要", thermal.Summary);

        (SensorHostState State, string Hint, bool CanStart, string Summary)[] cases =
        [
            (SensorHostState.Starting, ThermalSectionViewModel.StartingHint, false, "接続中"),
            (SensorHostState.Connected, ThermalSectionViewModel.ConnectingHint, false, "接続中"),
            (SensorHostState.Stopped, ThermalSectionViewModel.StoppedHint, true, "取得停止"),
            (SensorHostState.VersionMismatch, ThermalSectionViewModel.VersionMismatchHint, false, "要再起動"),
            (SensorHostState.NotStarted, ThermalSectionViewModel.NotStartedHint, true, "管理者権限が必要"),
        ];
        foreach (var c in cases)
        {
            thermal.ApplySensorHostState(c.State);
            Assert.AreEqual(c.Hint, thermal.ElevationHint, c.State.ToString());
            Assert.AreEqual(c.CanStart, thermal.CanStartSensorHost, c.State.ToString());
            Assert.AreEqual(c.Summary, thermal.Summary, c.State.ToString());
        }

        // 値が届いたら（IsElevated）、状態に関係なく値の要約を出す。
        thermal.ApplySensorHostState(SensorHostState.Connected);
        hub.PublishSnapshotForTest(MetricsSnapshot.Empty with
        {
            Timestamp = DateTimeOffset.UtcNow.AddSeconds(1),
            Thermal = new ThermalSnapshot { IsElevated = true, IsAvailable = true, CpuPackageTemperatureC = 55 },
        });
        vm.ApplyLatestSnapshot();
        StringAssert.StartsWith(thermal.Summary, "CPU ");
        thermal.ApplySensorHostState(SensorHostState.Connected);
        StringAssert.StartsWith(thermal.Summary, "CPU ", "値を出している間は状態の変化で要約を上書きしない");
    }

    /// <summary>説明の文言は、もとの「CPU・マザボ温度とファン RPM には管理者権限が必要」より長くしない（行を増やさない。1392px の制約）。
    /// 全角を 2、半角を 1 と数える。</summary>
    [TestMethod]
    public void ThermalSection_HintsAreNotLongerThanTheOriginal()
    {
        int original = Width(ThermalSectionViewModel.NotStartedHint);
        foreach (string hint in new[]
                 {
                     ThermalSectionViewModel.StartingHint, ThermalSectionViewModel.ConnectingHint,
                     ThermalSectionViewModel.StoppedHint, ThermalSectionViewModel.VersionMismatchHint,
                 })
        {
            Assert.IsTrue(Width(hint) <= original, $"「{hint}」は {Width(hint)}（もとの文言は {original}）");
        }

        static int Width(string text) => text.Sum(c => c < 0x80 ? 1 : 2);
    }
}
