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
        Assert.AreEqual(AlertLevel.None, vm.NetworkAlertLevel);
        Assert.IsTrue(vm.NetworkPulseSuppressed, "最初の更新は発報にしない");

        var down = up with
        {
            Timestamp = up.Timestamp.AddSeconds(1),
            Network = NetworkSnapshot.Empty with { LinkAlertLevel = AlertLevel.Caution, LinkLostName = "Ethernet" },
        };
        hub.PublishSnapshotForTest(down);
        vm.ApplyLatestSnapshot();
        Assert.IsFalse(vm.NetworkPulseSuppressed, "発報はパルスする");
        Assert.AreEqual(AlertLevel.Caution, vm.NetworkAlertLevel);
        Assert.AreEqual("リンク切断", vm.NetworkSummary);
        Assert.AreEqual("ネットワーク未接続", vm.NetworkNicName);

        hub.PublishSnapshotForTest(up with { Timestamp = up.Timestamp.AddSeconds(2) });
        vm.ApplyLatestSnapshot();
        Assert.AreEqual(AlertLevel.None, vm.NetworkAlertLevel);
        StringAssert.Contains(vm.NetworkSummary, "↓");
    }

    [STATestMethod]
    public void Network_Collapsed_StillShowsTheWarning_AndUnavailableClearsIt()
    {
        var hub = MetricsHub.CreateForTest();
        var down = MetricsSnapshot.Empty with
        {
            Network = NetworkSnapshot.Empty with { LinkAlertLevel = AlertLevel.Caution, LinkLostName = "Wi-Fi" },
        };
        hub.PublishSnapshotForTest(down);
        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, Settings(networkExpanded: false), _ => { });
        Assert.AreEqual(AlertLevel.Caution, vm.NetworkAlertLevel, "折りたたんでいても見出しに出る");
        Assert.AreEqual("リンク切断", vm.NetworkSummary);

        hub.PublishSnapshotForTest(down with { Timestamp = down.Timestamp.AddSeconds(1), UnavailableSources = MetricSources.Network });
        vm.ApplyLatestSnapshot();
        Assert.AreEqual(AlertLevel.None, vm.NetworkAlertLevel, "取得不能の間は警告しない");
        Assert.AreEqual("—", vm.NetworkSummary);
        Assert.IsTrue(vm.NetworkPulseSuppressed);

        hub.PublishSnapshotForTest(down with { Timestamp = down.Timestamp.AddSeconds(2) });
        vm.ApplyLatestSnapshot();
        Assert.AreEqual(AlertLevel.Caution, vm.NetworkAlertLevel);
        Assert.IsTrue(vm.NetworkPulseSuppressed, "復帰の最初の更新はパルスしない");
        hub.PublishSnapshotForTest(down with { Timestamp = down.Timestamp.AddSeconds(3) });
        vm.ApplyLatestSnapshot();
        Assert.IsFalse(vm.NetworkPulseSuppressed);
    }

    // ----- ViewModel: プロセス -----

    [STATestMethod]
    public void Process_Alert_ReplacesTheSummaryWithTheProcess_AndRestoresIt()
    {
        var hub = MetricsHub.CreateForTest();
        var normal = MetricsSnapshot.Empty with { Processes = new ProcessSnapshot([Proc(1, "idle", 1)]) };
        hub.PublishSnapshotForTest(normal);
        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, Settings(), _ => { });
        Assert.AreEqual(AlertLevel.None, vm.ProcessAlertLevel);
        Assert.AreEqual("上位 8 件", vm.ProcessSummary);

        var alert = new ProcessAlert(AlertLevel.Caution, 4242, "stuck", 99);
        var stuck = normal with
        {
            Timestamp = normal.Timestamp.AddSeconds(1),
            Processes = new ProcessSnapshot([Proc(4242, "stuck", 6)], alert),
        };
        hub.PublishSnapshotForTest(stuck);
        vm.ApplyLatestSnapshot();
        Assert.AreEqual(AlertLevel.Caution, vm.ProcessAlertLevel);
        Assert.AreEqual("stuck が CPU を占有", vm.ProcessSummary);
        Assert.IsFalse(vm.ProcessPulseSuppressed);

        string summary = vm.ProcessSummary;
        hub.PublishSnapshotForTest(stuck with { Timestamp = normal.Timestamp.AddSeconds(2) });
        vm.ApplyLatestSnapshot();
        Assert.AreSame(summary, vm.ProcessSummary, "同じプロセスの間は文字列を作り直さない");

        hub.PublishSnapshotForTest(normal with { Timestamp = normal.Timestamp.AddSeconds(3) });
        vm.ApplyLatestSnapshot();
        Assert.AreEqual(AlertLevel.None, vm.ProcessAlertLevel);
        Assert.AreEqual("上位 8 件", vm.ProcessSummary);
    }

    [STATestMethod]
    public void Process_Collapsed_StillShowsTheWarning_AndUnavailableShowsDash()
    {
        var hub = MetricsHub.CreateForTest();
        var alert = new ProcessAlert(AlertLevel.Caution, 7, "loop", 99);
        var stuck = MetricsSnapshot.Empty with { Processes = new ProcessSnapshot([Proc(7, "loop", 6)], alert) };
        hub.PublishSnapshotForTest(stuck);
        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, Settings(processExpanded: false), _ => { });
        Assert.AreEqual(AlertLevel.Caution, vm.ProcessAlertLevel);
        Assert.AreEqual("loop が CPU を占有", vm.ProcessSummary);

        hub.PublishSnapshotForTest(stuck with { Timestamp = stuck.Timestamp.AddSeconds(1), UnavailableSources = MetricSources.Processes });
        vm.ApplyLatestSnapshot();
        Assert.AreEqual(AlertLevel.None, vm.ProcessAlertLevel);
        Assert.AreEqual("—", vm.ProcessSummary);
        Assert.IsTrue(vm.ProcessPulseSuppressed);

        hub.PublishSnapshotForTest(stuck with { Timestamp = stuck.Timestamp.AddSeconds(2) });
        vm.ApplyLatestSnapshot();
        Assert.AreEqual("loop が CPU を占有", vm.ProcessSummary);
        Assert.IsTrue(vm.ProcessPulseSuppressed, "復帰の最初の更新はパルスしない");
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
        hub.SnapshotAvailable += s => { if (s.Network.LinkAlertLevel == AlertLevel.Caution) warned.Set(); };
        hub.Start();
        try { Assert.IsTrue(warned.Wait(TimeSpan.FromSeconds(10))); }
        finally { await hub.DisposeAsync(); }

        Assert.AreEqual(AlertLevel.Caution, hub.Latest!.Network.LinkAlertLevel);
        Assert.AreEqual("Ethernet", hub.Latest.Network.LinkLostName);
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

    [TestMethod]
    public async Task Hub_SamplesProcessesWhileCollapsed_WhenTheAlertIsEnabled()
    {
        var options = new MetricsHubOptions
        {
            FastInterval = TimeSpan.FromHours(1), ProcessInterval = TimeSpan.FromMilliseconds(20),
            ThermalInterval = TimeSpan.FromHours(1), VolumeInterval = TimeSpan.FromHours(1),
        };
        var processes = new PeggedProcesses();
        var hub = Hub(options, new Fixed<NetworkSnapshot>(NetworkSnapshot.Empty), processes);
        hub.SetProcessSamplingEnabled(false); // 折りたたんだ状態
        hub.Start();
        // 継続時間の判定は ProcessCpuAlertTrackerTests で確かめる。ここでは「折りたたんでも計測する」ことだけを確かめる。
        try { Assert.IsTrue(SpinWait.SpinUntil(() => processes.Samples >= 3, TimeSpan.FromSeconds(10))); }
        finally { await hub.DisposeAsync(); }
        Assert.IsTrue(hub.Latest!.Processes.Processes.Count > 0, "折りたたんでいても、警告が有効なら計測した一覧を公開する");
    }

    [TestMethod]
    public async Task Hub_DoesNotSampleProcessesWhileCollapsed_WhenTheAlertIsDisabled()
    {
        var options = new MetricsHubOptions
        {
            FastInterval = TimeSpan.FromHours(1), ProcessInterval = TimeSpan.FromMilliseconds(10),
            ThermalInterval = TimeSpan.FromHours(1), VolumeInterval = TimeSpan.FromHours(1),
            Thresholds = AlertThresholdSet.FromOverrides(new AlertThresholdOverrides
            {
                ProcessCpu = new ProcessCpuOverride { Enabled = false },
            }),
        };
        var processes = new PeggedProcesses();
        var hub = Hub(options, new Fixed<NetworkSnapshot>(NetworkSnapshot.Empty), processes);
        hub.SetProcessSamplingEnabled(false);
        hub.Start();
        await Task.Delay(300);
        Assert.AreEqual(0, processes.Samples, "従来どおり、折りたたんだ間は計測しない");
        hub.SetProcessSamplingEnabled(true);
        Assert.IsTrue(SpinWait.SpinUntil(() => processes.Samples >= 1, TimeSpan.FromSeconds(10)), "展開すれば計測する");
        await hub.DisposeAsync();
    }
}
