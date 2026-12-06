using System.Collections.Concurrent;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.App.Settings;
using Monitor.App.ViewModels;
using Monitor.Core;
using Monitor.Core.Abstractions;
using Monitor.Core.Alerts;
using Monitor.Core.Models;
using Monitor.Windows.Providers;

namespace Monitor.App.Tests;

/// <summary>B-12: ネットワークのリンク切断とプロセスの CPU 張り付きの警告（見出しのアクセントバーと要約の色）。</summary>
[TestClass]
public sealed class B12NetworkProcessAlertTests
{
    private static NetworkInterfaceSnapshot Nic(string name, bool physical, double rx = 0) =>
        new(name, name, 1_000_000_000, rx, 0, true, physical);

    private static ProcessInfo Proc(int pid, string name, double percent) => new(pid, name, percent, 1000);

    private static AppSettings Settings(bool networkExpanded = true, bool processExpanded = true)
    {
        var settings = new AppSettings();
        settings.ExpandedSections["network"] = networkExpanded;
        settings.ExpandedSections["process"] = processExpanded;
        return settings;
    }

    // ----- プロバイダ: 物理のアダプターの判定 -----

    [TestMethod]
    [DataRow(6u, true, "Realtek PCIe GbE Family Controller", true)]
    [DataRow(71u, true, "Intel(R) Wi-Fi 6 AX200 160MHz", true)]
    [DataRow(6u, false, "Hyper-V Virtual Ethernet Adapter", false)]
    [DataRow(6u, true, "Hyper-V Virtual Ethernet Adapter #2", false)]
    [DataRow(6u, true, "VMware Virtual Ethernet Adapter for VMnet8", false)]
    [DataRow(6u, true, "TAP-Windows Adapter V9", false)]
    [DataRow(6u, true, "Microsoft Wi-Fi Direct Virtual Adapter", false)]
    [DataRow(71u, true, "Cisco AnyConnect Secure Mobility Client Virtual Miniport Adapter", false)]
    [DataRow(53u, true, "Some Virtual Adapter", false)]
    [DataRow(131u, true, "WireGuard Tunnel", false)]
    [DataRow(24u, true, "Loopback", false)]
    [DataRow(6u, false, "Realtek PCIe GbE Family Controller", false)]
    public void IsPhysicalAdapter_UsesTypeHardwareFlagAndDescription(uint type, bool hardware, string description, bool expected) =>
        Assert.AreEqual(expected, NetworkProvider.IsPhysicalAdapter(type, hardware, description));

    // ----- ViewModel: ネットワーク -----

    [STATestMethod]
    public void Network_LinkDown_MarksTheHeadingAndShowsLinkDownSummary()
    {
        var hub = MetricsHub.CreateForTest();
        var up = MetricsSnapshot.Empty with { Network = NetworkSnapshot.Empty with { Interfaces = [Nic("Ethernet", true, 500)] } };
        hub.PublishSnapshotForTest(up);
        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, Settings(), _ => { });
        Assert.AreEqual(AlertLevel.None, vm.Network.AlertLevel);
        Assert.IsTrue(vm.Network.PulseSuppressed, "最初の更新は発報にしない");

        var down = up with
        {
            Timestamp = up.Timestamp.AddSeconds(1),
            Network = NetworkSnapshot.Empty,
            NetworkAlertLevel = AlertLevel.Caution,
        };
        hub.PublishSnapshotForTest(down);
        vm.ApplyLatestSnapshot();
        Assert.IsFalse(vm.Network.PulseSuppressed, "発報はパルスする");
        Assert.AreEqual(AlertLevel.Caution, vm.Network.AlertLevel);
        Assert.AreEqual("リンク切断", vm.Network.Summary);
        Assert.AreEqual("ネットワーク未接続", vm.Network.NicName);

        hub.PublishSnapshotForTest(up with { Timestamp = up.Timestamp.AddSeconds(2) });
        vm.ApplyLatestSnapshot();
        Assert.AreEqual(AlertLevel.None, vm.Network.AlertLevel);
        StringAssert.Contains(vm.Network.Summary, "↓");
    }

    [STATestMethod]
    public void Network_Collapsed_StillShowsTheWarning_AndUnavailableClearsIt()
    {
        var hub = MetricsHub.CreateForTest();
        var down = MetricsSnapshot.Empty with { NetworkAlertLevel = AlertLevel.Caution };
        hub.PublishSnapshotForTest(down);
        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, Settings(networkExpanded: false), _ => { });
        Assert.AreEqual(AlertLevel.Caution, vm.Network.AlertLevel, "折りたたんでいても見出しに出る");
        Assert.AreEqual("リンク切断", vm.Network.Summary);

        hub.PublishSnapshotForTest(down with { Timestamp = down.Timestamp.AddSeconds(1), UnavailableSources = MetricSources.Network });
        vm.ApplyLatestSnapshot();
        Assert.AreEqual(AlertLevel.None, vm.Network.AlertLevel, "取得不能の間は警告しない");
        Assert.AreEqual("—", vm.Network.Summary);
        Assert.IsTrue(vm.Network.PulseSuppressed);

        hub.PublishSnapshotForTest(down with { Timestamp = down.Timestamp.AddSeconds(2) });
        vm.ApplyLatestSnapshot();
        Assert.AreEqual(AlertLevel.Caution, vm.Network.AlertLevel);
        Assert.IsTrue(vm.Network.PulseSuppressed, "復帰の最初の更新はパルスしない");
        hub.PublishSnapshotForTest(down with { Timestamp = down.Timestamp.AddSeconds(3) });
        vm.ApplyLatestSnapshot();
        Assert.IsFalse(vm.Network.PulseSuppressed);
    }

    // ----- ViewModel: プロセス -----

    private static readonly AlertThresholdSet ProcessAlertEnabled = AlertThresholdSet.FromOverrides(
        new AlertThresholdOverrides { ProcessCpu = new ProcessCpuOverride { Enabled = true } });

    private static MetricsHub ProcessHub() => MetricsHub.CreateForTest(new MetricsHubOptions { Thresholds = ProcessAlertEnabled });

    /// <summary>トラッカーに 1 コア分の張り付きを 30 秒入力して、警告中の対象を作る。</summary>
    private static ProcessAlertInfo Peg(MetricsHub hub, int pid, string name)
    {
        ProcessInfo[] top = [Proc(pid, name, 99.0 / Environment.ProcessorCount)];
        for (int i = 0; i < 16; i++)
        {
            hub.ProcessAlertTrackerForTest.Update(top, null, TimeSpan.FromSeconds(2));
        }

        return hub.ProcessAlertTrackerForTest.Current!;
    }

    [STATestMethod]
    public void Process_Alert_ReplacesTheSummaryWithTheProcess_AndRestoresIt()
    {
        MetricsHub hub = ProcessHub();
        var normal = MetricsSnapshot.Empty with { Processes = new ProcessSnapshot([Proc(1, "idle", 1)]) };
        hub.PublishSnapshotForTest(normal);
        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, Settings(), _ => { });
        Assert.AreEqual(AlertLevel.None, vm.Process.AlertLevel);
        Assert.AreEqual("上位 8 件", vm.Process.Summary);

        ProcessAlertInfo info = Peg(hub, 4242, "stuck");
        var stuck = normal with { Timestamp = normal.Timestamp.AddSeconds(1), ProcessAlertLevel = AlertLevel.Caution };
        hub.PublishSnapshotForTest(stuck, processInfo: info);
        vm.ApplyLatestSnapshot();
        Assert.AreEqual(AlertLevel.Caution, vm.Process.AlertLevel);
        Assert.AreEqual("stuck が CPU を占有", vm.Process.Summary);
        Assert.IsFalse(vm.Process.PulseSuppressed);

        string summary = vm.Process.Summary;
        hub.PublishSnapshotForTest(stuck with { Timestamp = normal.Timestamp.AddSeconds(2) }, processInfo: info);
        vm.ApplyLatestSnapshot();
        Assert.AreSame(summary, vm.Process.Summary, "同じプロセスの間は文字列を作り直さない");

        hub.PublishSnapshotForTest(normal with { Timestamp = normal.Timestamp.AddSeconds(3) });
        vm.ApplyLatestSnapshot();
        Assert.AreEqual(AlertLevel.None, vm.Process.AlertLevel);
        Assert.AreEqual("上位 8 件", vm.Process.Summary);
    }

    [STATestMethod]
    public void Process_Collapsed_StillShowsTheWarning_AndUnavailableShowsDash()
    {
        MetricsHub hub = ProcessHub();
        ProcessAlertInfo info = Peg(hub, 7, "loop");
        var stuck = MetricsSnapshot.Empty with { ProcessAlertLevel = AlertLevel.Caution };
        hub.PublishSnapshotForTest(stuck, processInfo: info);
        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, Settings(processExpanded: false), _ => { });
        Assert.AreEqual(AlertLevel.Caution, vm.Process.AlertLevel);
        Assert.AreEqual("loop が CPU を占有", vm.Process.Summary);

        hub.PublishSnapshotForTest(stuck with { Timestamp = stuck.Timestamp.AddSeconds(1), UnavailableSources = MetricSources.Processes }, processInfo: info);
        vm.ApplyLatestSnapshot();
        Assert.AreEqual(AlertLevel.None, vm.Process.AlertLevel);
        Assert.AreEqual("—", vm.Process.Summary);
        Assert.IsTrue(vm.Process.PulseSuppressed);

        hub.PublishSnapshotForTest(stuck with { Timestamp = stuck.Timestamp.AddSeconds(2) }, processInfo: info);
        vm.ApplyLatestSnapshot();
        Assert.AreEqual("loop が CPU を占有", vm.Process.Summary);
        Assert.IsTrue(vm.Process.PulseSuppressed, "復帰の最初の更新はパルスしない");
    }

    // ----- Hub: トラッカーの配線とプロセス計測のゲート -----

    private sealed class Fixed<T>(T value) : IMetricProvider<T>
    {
        public int Samples;
        public string Name => "fixed";
        public bool IsAvailable => true;
        public bool LastSampleFailed => false;
        public void Initialize() { }
        public T Sample(TimeSpan elapsed) { Interlocked.Increment(ref Samples); return value; }
        public void Dispose() { }
    }

    private sealed class EmptyThermal : IThermalProvider
    {
        public string Name => "thermal";
        public bool IsAvailable => true;
        public bool RequiresElevation => false;
        public bool LastSampleFailed => false;
        public void Initialize() { }
        public ThermalSnapshot Sample(TimeSpan elapsed) => ThermalSnapshot.Empty;
        public void Dispose() { }
    }

    private static MetricsHub Hub(
        MetricsHubOptions options, IMetricProvider<NetworkSnapshot> network, IMetricProvider<ProcessSnapshot> processes) => new(
        options,
        new Fixed<CpuSnapshot>(CpuSnapshot.Empty), new Fixed<MemorySnapshot>(MemorySnapshot.Empty),
        new Fixed<DiskSnapshot>(DiskSnapshot.Empty), network, new Fixed<GpuSnapshot>(GpuSnapshot.Empty), processes,
        new EmptyThermal(), new Fixed<IReadOnlyList<VolumeSnapshot>>(Array.Empty<VolumeSnapshot>()));

    private sealed class ScriptedNetwork : IMetricProvider<NetworkSnapshot>
    {
        private int _calls;
        public string Name => "scripted network";
        public bool IsAvailable => true;
        public bool LastSampleFailed => false;
        public void Initialize() { }
        public NetworkSnapshot Sample(TimeSpan elapsed) =>
            Interlocked.Increment(ref _calls) <= 3
                ? NetworkSnapshot.Empty with { Interfaces = [Nic("Ethernet", true, 100)] }
                : NetworkSnapshot.Empty;
        public void Dispose() { }
    }

    [TestMethod]
    public async Task Hub_DecoratesTheNetworkSnapshotWithTheLinkAlert_AndLogsTheTransition()
    {
        var lines = new ConcurrentQueue<string>();
        var options = new MetricsHubOptions
        {
            FastInterval = TimeSpan.FromMilliseconds(20), ProcessInterval = TimeSpan.FromHours(1),
            ThermalInterval = TimeSpan.FromHours(1), VolumeInterval = TimeSpan.FromHours(1),
            AlertLog = lines.Enqueue,
        };
        var hub = Hub(options, new ScriptedNetwork(), new Fixed<ProcessSnapshot>(ProcessSnapshot.Empty));
        using var warned = new ManualResetEventSlim();
        hub.SnapshotAvailable += s => { if (s.NetworkAlertLevel == AlertLevel.Caution) warned.Set(); };
        hub.Start();
        try { Assert.IsTrue(warned.Wait(TimeSpan.FromSeconds(10))); }
        finally { await hub.DisposeAsync(); }

        Assert.AreEqual(AlertLevel.Caution, hub.Latest!.NetworkAlertLevel);
        Assert.AreEqual("Ethernet", hub.LatestAlertDetails.NetworkLinkName);
        string[] logged = lines.ToArray();
        Assert.AreEqual(1, logged.Count(l => l.Contains("発報 Network", StringComparison.Ordinal)));
        StringAssert.Contains(logged.Single(l => l.Contains("Network", StringComparison.Ordinal)), "last in use: Ethernet");
    }

    private sealed class PeggedProcesses : IMetricProvider<ProcessSnapshot>
    {
        public int Samples;
        public string Name => "pegged";
        public bool IsAvailable => true;
        public bool LastSampleFailed => false;
        public void Initialize() { }
        public ProcessSnapshot Sample(TimeSpan elapsed)
        {
            Interlocked.Increment(ref Samples);
            // 全体を 100 とした値。1 コア分で 99% になる値。
            return new ProcessSnapshot([new ProcessInfo(99, "stuck", 99.0 / Environment.ProcessorCount, 1)]);
        }
        public void Dispose() { }
    }

    private static MetricsHubOptions ProcessOptions(AlertThresholdSet? thresholds) => new()
    {
        FastInterval = TimeSpan.FromHours(1), ProcessInterval = TimeSpan.FromMilliseconds(10),
        ThermalInterval = TimeSpan.FromHours(1), VolumeInterval = TimeSpan.FromHours(1),
        Thresholds = thresholds ?? AlertThresholdSet.Default,
    };

    [TestMethod]
    public async Task Hub_SamplesProcessesWhileCollapsed_OnlyWhenTheAlertIsEnabled()
    {
        var processes = new PeggedProcesses();
        var hub = Hub(ProcessOptions(ProcessAlertEnabled), new Fixed<NetworkSnapshot>(NetworkSnapshot.Empty), processes);
        hub.SetProcessSamplingEnabled(false); // 折りたたんだ状態
        hub.Start();
        try { Assert.IsTrue(SpinWait.SpinUntil(() => processes.Samples >= 3, TimeSpan.FromSeconds(10))); }
        finally { await hub.DisposeAsync(); }
        Assert.IsTrue(hub.Latest!.Processes.Processes.Count > 0, "警告を有効にしたときは、折りたたんでいても計測した一覧を公開する");
    }

    [TestMethod]
    public async Task Hub_DoesNotSampleProcessesWhileCollapsed_ByDefault()
    {
        // 回帰: 既定で折りたたみ中も計測して、2 秒ごとに約 1 MB のヒープ確保が増えていた。
        var processes = new PeggedProcesses();
        var hub = Hub(ProcessOptions(null), new Fixed<NetworkSnapshot>(NetworkSnapshot.Empty), processes);
        hub.SetProcessSamplingEnabled(false);
        hub.Start();
        await Task.Delay(300);
        Assert.AreEqual(0, processes.Samples, "既定では、従来どおり折りたたんだ間は計測しない");
        hub.SetProcessSamplingEnabled(true);
        Assert.IsTrue(SpinWait.SpinUntil(() => processes.Samples >= 1, TimeSpan.FromSeconds(10)), "展開すれば計測する");
        await hub.DisposeAsync();
    }

    // ----- プロバイダ: 上位 K 件の外の候補 -----

    [TestMethod]
    public void ProcessProvider_WithoutAlertMinimum_CollectsNoCandidates()
    {
        using var provider = new ProcessProvider(topProcessCount: 1);
        provider.Initialize();
        provider.Sample(TimeSpan.FromSeconds(1));
        Thread.Sleep(200);
        provider.Sample(TimeSpan.FromMilliseconds(200));
        Assert.AreEqual(0, provider.AlertCandidates.Count, "警告を無効にしている（既定）ときは、候補を集めず確保も増やさない");
    }

    [TestMethod]
    public void ProcessProvider_WithAlertMinimum_ReturnsBusyProcessesOutsideTheTopK()
    {
        using var provider = new ProcessProvider(topProcessCount: 1, alertMinCpuPercent: 0.0001);
        provider.Initialize();
        provider.Sample(TimeSpan.FromSeconds(1));
        for (int attempt = 0; attempt < 20; attempt++)
        {
            Thread.Sleep(250);
            ProcessSnapshot snapshot = provider.Sample(TimeSpan.FromMilliseconds(250));
            if (provider.AlertCandidates.Count > 0)
            {
                Assert.AreEqual(1, snapshot.Processes.Count);
                foreach (ProcessInfo extra in provider.AlertCandidates)
                {
                    Assert.AreNotEqual(snapshot.Processes[0].Pid, extra.Pid, "上位 K 件と重複しない");
                    Assert.IsTrue(extra.CpuPercent >= 0.0001);
                }

                return;
            }
        }

        Assert.Inconclusive("5 秒のあいだ、上位 1 件の外に CPU を使うプロセスが見つからなかった。");
    }

    // ----- B-13: 遷移ログの原因は、レベルと同じ公開で確定する -----

    [TestMethod]
    public void Hub_ReleaseLog_NamesTheAlertedCause_NotTheLaterOne()
    {
        var lines = new List<string>();
        var hub = MetricsHub.CreateForTest(new MetricsHubOptions { AlertLog = lines.Add, Thresholds = ProcessAlertEnabled });
        ProcessAlertInfo info = Peg(hub, 9, "stuck");
        MetricsSnapshot caution = MetricsSnapshot.Empty with { NetworkAlertLevel = AlertLevel.Caution, ProcessAlertLevel = AlertLevel.Caution };
        hub.PublishSnapshotForTest(caution, networkName: "Ethernet", processInfo: info);
        // 解除の公開: 切り替わった先の Wi-Fi が最新のアダプターで、プロセスは終了して対象が無い。
        hub.PublishSnapshotForTest(caution with { Timestamp = caution.Timestamp.AddSeconds(1), NetworkAlertLevel = AlertLevel.None, ProcessAlertLevel = AlertLevel.None },
            networkName: "Wi-Fi", processInfo: null);

        string network = lines.Single(l => l.Contains("解除 Network", StringComparison.Ordinal));
        string process = lines.Single(l => l.Contains("解除 Process", StringComparison.Ordinal));
        StringAssert.Contains(network, "last in use: Ethernet");
        StringAssert.Contains(process, "process stuck (pid 9)");
        Assert.IsTrue(hub.TryGetLatest(out MetricsSnapshot latest, out AlertDetails details));
        Assert.AreEqual(AlertLevel.None, latest.NetworkAlertLevel);
        Assert.AreEqual("Wi-Fi", details.NetworkLinkName, "UI が読む組は、同じ公開のもの");
        Assert.IsNull(details.Process);
    }

    // ----- NVMe と IsSsd の食い違い（仕様として明記したもの） -----

    [TestMethod]
    public void NvmeBus_WithTheSsdFlagFalse_UsesTheNvmeDefaultTemperature()
    {
        // バス種別 NVMe を IsSsd より優先する。食い違う構成で、申告温度が無いときの既定は HDD の 55/65°C から
        // NVMe の 70/80°C に変わる（README に明記）。
        AlertThresholdSet t = AlertThresholdSet.Default;
        Assert.AreEqual(AlertLevel.None, AlertEvaluator.DiskTemperature(t, 66, null, null, t.ForDisk("NVMe", isSsd: false)));
        Assert.AreEqual(AlertLevel.Critical, AlertEvaluator.DiskTemperature(t, 66, null, null, t.ForDisk("SATA", isSsd: false)));
    }
}
