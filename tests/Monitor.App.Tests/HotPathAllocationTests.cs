using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.App.Settings;
using Monitor.App.ViewModels;
using Monitor.Core;
using Monitor.Core.Alerts;
using Monitor.Core.Models;
using Monitor.Windows.Native;
using Monitor.Windows.Providers;

namespace Monitor.App.Tests;

/// <summary>
/// B-07: 毎秒・2 秒ごとの経路（プロバイダの Sample と SidebarViewModel の更新）の 1 回あたりのヒープ確保の上限を、
/// 経路ごとに確かめる回帰テスト。
/// <para>
/// 計測は <see cref="GC.GetAllocatedBytesForCurrentThread"/>（呼び出したスレッドだけの累計）なので、バックグラウンドの
/// スレッドや GC のタイミングに揺れない。上限は、対応後に測った値に 2〜3 倍の余裕を持たせてある（対応前の値は各テストに記す）。
/// 値が確定している入力（乱数は固定の種）で測り、実機の負荷に依存するのはプロセス一覧と PDH だけにしている。
/// </para>
/// </summary>
[TestClass]
public sealed unsafe class HotPathAllocationTests
{
    /// <summary>ウォームアップのあと、<paramref name="iterations"/> 回の平均確保バイト数を返す。</summary>
    private static long Measure(Action action, int warmup, int iterations)
    {
        for (int i = 0; i < warmup; i++) action();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++) action();
        return (GC.GetAllocatedBytesForCurrentThread() - before) / iterations;
    }

    // ================= プロバイダ =================

    /// <summary>固定の一覧（実機の列挙・ハンドルに依存しない）。</summary>
    private sealed class FakeProcessList(int count) : IProcessList
    {
        public readonly Dictionary<int, ulong> CreateTimes = new();

        public bool Refresh() => true;

        public int First => count > 0 ? 0 : -1;

        public int Next(int offset) => offset + 1 < count ? offset + 1 : -1;

        public int Pid(int offset) => 100 + offset * 4;

        public ulong CreateTime(int offset) => CreateTimes.TryGetValue(offset, out ulong v) ? v : 1_000_000UL + (ulong)offset;

        public ulong WorkingSetBytes(int offset) => (ulong)(offset + 1) * 1_048_576UL;

        public ReadOnlySpan<char> ShortName(int offset) => offset == count - 1 ? default : FakeNames[offset % FakeNames.Length];

        private static readonly string[] FakeNames = ["alpha", "beta", "gamma", "delta", "epsilon", "zeta", "eta", "theta", "iota", "kappa"];
    }

    /// <summary>プロセス一覧（2 秒ごと）の上限。対応前は <c>Process.GetProcesses()</c> が全プロセス・全スレッドのオブジェクトを作り、
    /// 約 500 プロセスで 1 回 約 900,000 B。固定の一覧（600 プロセス）で測り、対応後は上位 K 件の結果だけ（約 600 B）。
    /// 前回値の辞書は 2 つを交互に使うので、容量が決まるまでウォームアップしてから測る。</summary>
    [TestMethod]
    public void ProcessProvider_Sample_FixedList_AllocatesOnlyTheTopKResult()
    {
        var list = new FakeProcessList(600);
        long ticks = 0;
        using var provider = new ProcessProvider(
            8,
            list,
            (int pid, out ulong creation, out ulong cpu) =>
            {
                creation = 1_000_000UL + (ulong)((pid - 100) / 4);
                cpu = (ulong)(Interlocked.Increment(ref ticks) % 7) * 1_000UL + (ulong)pid * 100_000UL;
                return true;
            },
            () => false,
            () => false);
        provider.Initialize();
        ProcessSnapshot snapshot = default;

        long average = Measure(() => snapshot = provider.Sample(TimeSpan.FromSeconds(2)), warmup: 6, iterations: 20);

        Assert.IsFalse(provider.LastSampleFailed);
        Assert.AreEqual(8, snapshot.Processes.Count);
        Assert.IsTrue(average < 2_000, $"600 プロセスで {average} B/回（上限 2,000 B）");
    }

    /// <summary>実機のプロセス一覧でも、確保はプロセス数に比例しない（対応前は約 500 プロセスで 900,000 B）。
    /// 辞書の容量の拡張が入りうるので上限は広く、固定の一覧のテストで厳密に見る。</summary>
    [TestMethod]
    public void ProcessProvider_Sample_RealProcesses_DoesNotScaleWithProcessCount()
    {
        using var provider = new ProcessProvider(8);
        provider.Initialize();
        int processCount = Process.GetProcesses().Length;
        ProcessSnapshot snapshot = default;

        long average = Measure(() => snapshot = provider.Sample(TimeSpan.FromSeconds(2)), warmup: 5, iterations: 10);

        Assert.IsFalse(provider.LastSampleFailed);
        Assert.IsTrue(snapshot.Processes.Count is > 0 and <= 8);
        Assert.IsTrue(average < 100_000, $"プロセス {processCount} 件で {average} B/回（上限 100,000 B）");
    }

    /// <summary>同じサンプルの中で PID が別のプロセスに再利用された（一覧の作成時刻とハンドルの作成時刻が違う）とき、
    /// 別個体の CPU 時間を混ぜない: CPU% は 0 で、前回値にも積まない。</summary>
    [TestMethod]
    public void ProcessProvider_Sample_PidReusedWithinTheSample_IsNotMixedIn()
    {
        var list = new FakeProcessList(3);
        ulong cpuNow = 0;
        using var provider = new ProcessProvider(
            8,
            list,
            (int pid, out ulong creation, out ulong cpu) =>
            {
                // pid 104（offset 1）だけ、ハンドルを開いたときには一覧と別のプロセス（作成時刻が違う）になっている。
                creation = pid == 104 ? 9_999_999UL : 1_000_000UL + (ulong)((pid - 100) / 4);
                cpu = cpuNow;
                return true;
            },
            () => false,
            () => false);
        provider.Initialize();
        provider.Sample(TimeSpan.FromSeconds(1));
        cpuNow = 10_000_000UL; // 1 秒に 1 コア分
        ProcessSnapshot snapshot = provider.Sample(TimeSpan.FromSeconds(1));

        Assert.IsTrue(provider.PrevSamples.ContainsKey(100));
        Assert.IsFalse(provider.PrevSamples.ContainsKey(104), "別個体の時間は前回値に積まない");
        ProcessInfo reused = snapshot.Processes.Single(p => p.Pid == 104);
        Assert.AreEqual(0.0, reused.CpuPercent);
        ProcessInfo normal = snapshot.Processes.Single(p => p.Pid == 100);
        Assert.IsTrue(normal.CpuPercent > 0, "作成時刻が一致するプロセスは通常どおり計算する");
    }

    /// <summary>空のイメージ名は .NET の <c>Process.ProcessName</c> と同じ規則で補う（PID 0 は Idle、4 は System、それ以外は数値）。</summary>
    [TestMethod]
    public void ProcessProvider_Sample_EmptyImageName_FallsBackLikeDotNet()
    {
        Assert.AreEqual("Idle", ProcessProvider.FallbackName(0));
        Assert.AreEqual("System", ProcessProvider.FallbackName(4));
        Assert.AreEqual("1234", ProcessProvider.FallbackName(1234));

        // FakeProcessList は最後のプロセスの名前を空にする（pid = 100 + 2 * 4 = 108）。
        var list = new FakeProcessList(3);
        using var provider = new ProcessProvider(8, list, (int pid, out ulong c, out ulong u) => { c = 1; u = 0; return false; }, () => false, () => false);
        provider.Initialize();
        ProcessSnapshot snapshot = provider.Sample(TimeSpan.FromSeconds(1));
        Assert.AreEqual("108", snapshot.Processes.Single(p => p.Pid == 108).Name);
        Assert.AreEqual("alpha", snapshot.Processes.Single(p => p.Pid == 100).Name);
    }

    /// <summary>昇格しているときだけ SeDebugPrivilege を有効にする（変更前は .NET の ProcessManager が暗黙にしていた）。
    /// 非昇格では呼ばない。呼ぶのは <c>Initialize</c> の 1 回だけで、失敗しても例外にしない。</summary>
    [TestMethod]
    public void ProcessProvider_Initialize_EnablesDebugPrivilegeOnlyWhenElevated()
    {
        int calls = 0;
        using (var elevated = new ProcessProvider(8, new FakeProcessList(1), null, () => true, () => { calls++; return true; }))
        {
            elevated.Initialize();
            elevated.Sample(TimeSpan.FromSeconds(1));
            Assert.AreEqual(1, calls);
            Assert.IsTrue(elevated.DebugPrivilegeEnabled);
        }

        calls = 0;
        using (var normal = new ProcessProvider(8, new FakeProcessList(1), null, () => false, () => { calls++; return true; }))
        {
            normal.Initialize();
            Assert.AreEqual(0, calls, "非昇格では何もしない");
            Assert.IsFalse(normal.DebugPrivilegeEnabled);
        }

        using var failing = new ProcessProvider(8, new FakeProcessList(1), null, () => true, () => throw new InvalidOperationException("x"));
        failing.Initialize();
        Assert.IsTrue(failing.IsAvailable);
        Assert.IsFalse(failing.DebugPrivilegeEnabled);
    }

    /// <summary>実際の特権の有効化は例外を投げない。非昇格のテスト実行では特権がトークンにないので <c>false</c>、昇格していれば <c>true</c>。</summary>
    [TestMethod]
    public void DebugPrivilege_TryEnable_MatchesTheElevationAndDoesNotThrow()
    {
        bool elevated = DebugPrivilege.IsProcessElevated();
        bool enabled = DebugPrivilege.TryEnable();
        if (!elevated)
        {
            Assert.IsFalse(enabled, "非昇格のトークンには SeDebugPrivilege がない");
        }
    }

    /// <summary>一覧のプロセスのうち、ハンドルから読んだ作成時刻が一覧の作成時刻と一致する（PID 再利用の照合が通常は通る）。</summary>
    [TestMethod]
    public void RealProcessTimes_CreationTimeMatchesTheListedCreateTime()
    {
        using var table = new SystemProcessTable();
        Assert.IsTrue(table.Refresh());
        int opened = 0;
        int mismatched = 0;
        for (int offset = table.First; offset >= 0; offset = table.Next(offset))
        {
            nint handle = Kernel32.OpenProcessHandle(Kernel32.PROCESS_QUERY_LIMITED_INFORMATION, false, table.Pid(offset));
            if (handle == 0)
            {
                continue;
            }

            try
            {
                if (Kernel32.GetProcessTimes(handle, out FILETIME creation, out _, out _, out _))
                {
                    opened++;
                    if (creation.ToUInt64() != table.CreateTime(offset))
                    {
                        mismatched++;
                    }
                }
            }
            finally
            {
                Kernel32.CloseHandle(handle);
            }
        }

        Assert.IsTrue(opened > 20, $"opened={opened}");
        Assert.IsTrue(mismatched <= 2, $"作成時刻の不一致 {mismatched} / {opened}");
    }

    /// <summary>圧縮メモリの探索の一覧は、プロバイダの寿命のあいだ使い回す（毎回作って捨てると、前回のバッファの容量を失い、
    /// 確保と長さ不足の再照会を繰り返す）。初回の拡張のあとは、ネイティブのバッファを確保し直さない。</summary>
    [TestMethod]
    public void MemoryProvider_SlowRefresh_ReusesTheNativeProcessBuffer()
    {
        using var provider = new MemoryProvider();
        provider.Initialize();
        System.Reflection.FieldInfo field = typeof(MemoryProvider).GetField(
            "_lastSlowRefreshUtc", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        void ForceRefresh()
        {
            field.SetValue(provider, DateTime.MinValue);
            provider.Sample(TimeSpan.FromSeconds(1));
        }

        ForceRefresh();
        ForceRefresh();
        int allocations = provider.ProcessTableForTest.AllocationCount;
        int capacity = provider.ProcessTableForTest.Capacity;
        Assert.IsTrue(allocations >= 1 && capacity > 0);
        for (int i = 0; i < 10; i++) ForceRefresh();

        Assert.AreEqual(allocations, provider.ProcessTableForTest.AllocationCount, "確保し直さない");
        Assert.AreEqual(capacity, provider.ProcessTableForTest.Capacity);
    }

    /// <summary>プロセス一覧の表も、初回の拡張のあとは確保し直さない（ProcessProvider）。</summary>
    [TestMethod]
    public void SystemProcessTable_Refresh_KeepsItsCapacityAfterTheFirstGrowth()
    {
        using var table = new SystemProcessTable();
        Assert.IsTrue(table.Refresh());
        Assert.IsTrue(table.Refresh());
        int allocations = table.AllocationCount;
        for (int i = 0; i < 20; i++) Assert.IsTrue(table.Refresh());
        Assert.AreEqual(allocations, table.AllocationCount);
    }

    /// <summary>ネイティブのプロセス一覧が <c>Process.GetProcesses()</c> と同じ PID・名前・作成時刻を返す（名前の短縮規則を含む）。</summary>
    [TestMethod]
    public void SystemProcessTable_MatchesTheFrameworkProcessList()
    {
        using var table = new SystemProcessTable();
        Assert.IsTrue(table.Refresh());
        var nativeNames = new Dictionary<int, string>();
        var nativeCreation = new Dictionary<int, ulong>();
        for (int offset = table.First; offset >= 0; offset = table.Next(offset))
        {
            nativeNames[table.Pid(offset)] = new string(table.ShortName(offset));
            nativeCreation[table.Pid(offset)] = table.CreateTime(offset);
        }

        int compared = 0;
        int mismatched = 0;
        foreach (Process process in Process.GetProcesses())
        {
            using (process)
            {
                if (!nativeNames.TryGetValue(process.Id, out string? nativeName))
                {
                    continue; // 一覧の取得のあとに起動したプロセス
                }

                compared++;
                if (!string.Equals(process.ProcessName, nativeName, StringComparison.Ordinal))
                {
                    mismatched++;
                }
            }
        }

        Assert.IsTrue(compared > 20, $"compared={compared}");
        Assert.IsTrue(mismatched <= 2, $"名前の不一致 {mismatched} / {compared}");

        using Process self = Process.GetCurrentProcess();
        Assert.AreEqual(self.ProcessName, nativeNames[self.Id]);
        Assert.AreEqual((ulong)self.StartTime.ToFileTime(), nativeCreation[self.Id]);
        Assert.AreEqual("Idle", nativeNames[0]);
    }

    [TestMethod]
    [DataRow("chrome.exe", "chrome")]
    [DataRow("Chrome.EXE", "Chrome")]
    [DataRow("System", "System")]
    [DataRow("Memory Compression", "Memory Compression")]
    [DataRow("a.b.exe", "a.b")]
    [DataRow("service.dll", "service.dll")]
    [DataRow(@"C:\Windows\x.exe", "x")]
    [DataRow(".exe", "")]
    [DataRow("", "")]
    public void SystemProcessTable_ShortName_FollowsTheFrameworkRule(string imageName, string expected) =>
        Assert.AreEqual(expected, new string(SystemProcessTable.ShortName(imageName)));

    /// <summary>メモリ（毎秒の速い経路）。対応前から 264 B（スナップショットの 1 オブジェクト）で、増やさない。</summary>
    [TestMethod]
    public void MemoryProvider_Sample_FastPath_AllocatesOnlyTheSnapshot()
    {
        using var provider = new MemoryProvider();
        provider.Initialize();

        long average = Measure(() => provider.Sample(TimeSpan.FromSeconds(1)), warmup: 5, iterations: 5);

        Assert.IsTrue(average < 1_000, $"{average} B/回（上限 1,000 B）");
    }

    /// <summary>メモリ（2 秒ごとの圧縮メモリとページファイル）。対応前は <c>Process.GetProcessesByName</c> が
    /// プロセスとスレッドのオブジェクトを作り、毎回 約 7,500 B。対応後は約 320 B 増えるだけ。</summary>
    [TestMethod]
    public void MemoryProvider_Sample_SlowRefreshEveryCall_StaysSmall()
    {
        using var provider = new MemoryProvider();
        provider.Initialize();
        System.Reflection.FieldInfo field = typeof(MemoryProvider).GetField(
            "_lastSlowRefreshUtc", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        long average = Measure(
            () =>
            {
                field.SetValue(provider, DateTime.MinValue); // ボックス化はこのテストの側（Measure の外で効かせるため値は共有）
                provider.Sample(TimeSpan.FromSeconds(1));
            },
            warmup: 3,
            iterations: 10);

        // field.SetValue のボックス化（24 B）を含む。
        Assert.IsTrue(average < 2_000, $"{average} B/回（上限 2,000 B）");
    }

    private static MIB_IF_ROW2 NetworkRow(ulong luid, string alias, string description, ulong inOctets, ulong outOctets, uint type = 6, int oper = 1)
    {
        var row = default(MIB_IF_ROW2);
        row.InterfaceLuid = luid;
        row.Type = type;
        row.OperStatus = oper;
        row.ReceiveLinkSpeed = 1_000_000_000;
        row.TransmitLinkSpeed = 1_000_000_000;
        row.InOctets = inOctets;
        row.OutOctets = outOctets;
        alias.AsSpan().CopyTo(new Span<char>(row.Alias, 257));
        description.AsSpan().CopyTo(new Span<char>(row.Description, 257));
        return row;
    }

    /// <summary>ネットワーク（毎秒）。物理 6 本＋ループバック＋ダウンの 8 行。対応前は行ごとのコピーと列挙子、伸びる List で
    /// 数 KB（実機で 4,392 B）。対応後は公開する配列の 1 本分（約 310 B）で、行数に比例して増えるのは配列だけ。</summary>
    [TestMethod]
    public void NetworkProvider_Sample_AllocatesOnlyThePublishedArray()
    {
        ulong counter = 0;
        // 行の文字列はテストの側で毎回作らない（計測に入るため）。
        string[] aliases = ["Ethernet 0", "Ethernet 1", "Ethernet 2", "Ethernet 3", "Ethernet 4", "Ethernet 5", "Ethernet 6"];
        string[] descriptions = ["Adapter 0", "Adapter 1", "Adapter 2", "Adapter 3", "Adapter 4", "Adapter 5", "Adapter 6"];
        var provider = new NetworkProvider(rows =>
        {
            rows.Clear();
            counter += 5_000;
            for (int i = 1; i <= 6; i++)
            {
                rows.Add(NetworkRow((ulong)i, aliases[i], descriptions[i], counter * (ulong)i, counter * (ulong)i / 2));
            }

            rows.Add(NetworkRow(100, "Loopback", "Loopback", 0, 0, type: 24));
            rows.Add(NetworkRow(101, "Down", "Down", 0, 0, oper: 2));
            return true;
        });
        provider.Initialize();
        NetworkSnapshot snapshot = default;

        long average = Measure(() => snapshot = provider.Sample(TimeSpan.FromSeconds(1)), warmup: 5, iterations: 50);

        Assert.AreEqual(6, snapshot.Interfaces.Count);
        Assert.IsTrue(snapshot.TotalReceiveBytesPerSec > 0);
        // 並びは受信+送信の降順（従来どおり）。
        for (int i = 1; i < snapshot.Interfaces.Count; i++)
        {
            Assert.IsTrue(
                snapshot.Interfaces[i - 1].ReceiveBytesPerSec + snapshot.Interfaces[i - 1].SendBytesPerSec
                >= snapshot.Interfaces[i].ReceiveBytesPerSec + snapshot.Interfaces[i].SendBytesPerSec);
        }

        Assert.IsTrue(average < 700, $"{average} B/回（上限 700 B）");
    }

    /// <summary>ディスク（毎秒）。8 台がすべて待機中（読み書き・Busy・温度が前回と同じ）なら、前回のスナップショットを
    /// 使い回す。対応前は台数分のレコードを毎回作り、1,352 B/回。対応後は配列 1 本（約 140 B）。</summary>
    [TestMethod]
    public void DiskProvider_Sample_ReusesUnchangedDeviceSnapshots_AndCreatesNewOnesWhenValuesChange()
    {
        var disks = new List<PhysicalDiskInfo>();
        for (int i = 0; i < 8; i++)
        {
            disks.Add(new PhysicalDiskInfo(i, "Disk model " + i, i < 3 ? "NVMe" : "SATA", i < 3, 2_000_000_000_000UL));
        }

        var volumes = new List<VolumeToDiskMapping>();
        for (int i = 0; i < 8; i++)
        {
            volumes.Add(new VolumeToDiskMapping(((char)('C' + i)) + ":", "Vol" + i, 1_000_000_000_000UL, 400_000_000_000UL, i));
        }

        var rates = new Dictionary<int, DiskProvider.PdhDiskRates>();
        for (int i = 0; i < 8; i++)
        {
            rates[i] = new DiskProvider.PdhDiskRates(0, 0, 0);
        }

        DiskProvider.PdhDiskRates? total = new DiskProvider.PdhDiskRates(0, 0, 0);
        using var provider = new DiskProvider(() => disks, () => volumes, _ => default, () => (rates, total));
        provider.Initialize();
        DiskSnapshot first = provider.Sample(TimeSpan.FromSeconds(1));
        DiskSnapshot second = provider.Sample(TimeSpan.FromSeconds(1));
        for (int i = 0; i < 8; i++)
        {
            Assert.AreSame(first.Devices[i], second.Devices[i], $"変化のないディスク {i} は同じインスタンス");
        }

        // 1 台だけ値が変わると、その 1 台だけが新しいインスタンスになる。
        rates[3] = new DiskProvider.PdhDiskRates(1_000_000, 2_000, 12);
        DiskSnapshot third = provider.Sample(TimeSpan.FromSeconds(1));
        for (int i = 0; i < 8; i++)
        {
            if (i == 3)
            {
                Assert.AreNotSame(second.Devices[i], third.Devices[i]);
                Assert.AreEqual(1_000_000, third.Devices[i].ReadBytesPerSec);
                Assert.AreEqual(12, third.Devices[i].BusyPercent);
            }
            else
            {
                Assert.AreSame(second.Devices[i], third.Devices[i]);
            }
        }

        rates[3] = new DiskProvider.PdhDiskRates(0, 0, 0);
        long average = Measure(() => provider.Sample(TimeSpan.FromSeconds(1)), warmup: 5, iterations: 50);
        Assert.IsTrue(average < 500, $"{average} B/回（上限 500 B）");
    }

    /// <summary>ハブが 1 回の公開（スナップショットの合成と履歴の追加）で確保する量。スナップショット 1 つ分で、増やさない。</summary>
    [TestMethod]
    public void MetricsHub_Publish_AllocatesOnlyTheSnapshot()
    {
        var hub = MetricsHub.CreateForTest();
        MetricsSnapshot snapshot = Scenario.Build(1, Scenario.Processes(1), Scenario.Thermal(1), null, null);
        long average = Measure(() => hub.PublishSnapshotForTest(snapshot), warmup: 5, iterations: 100);
        Assert.IsTrue(average < 400, $"{average} B/回（上限 400 B）");
    }

    // ================= SidebarViewModel =================

    private static readonly string[] AllSections = ["cpu", "gpu", "memory", "memory-modules", "storage", "network", "network-all", "thermal", "process"];

    private static SidebarViewModel CreateViewModel(MetricsHub hub, bool expanded, string? onlySection = null)
    {
        var settings = new AppSettings();
        foreach (string key in AllSections)
        {
            settings.ExpandedSections[key] = onlySection is null ? expanded : key == onlySection;
        }

        return new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, settings, _ => { });
    }

    /// <summary>公開（計測の外）のあと、<see cref="SidebarViewModel.ApplyLatestSnapshot"/> だけの確保バイト数を返す。</summary>
    private static long ApplyOnce(MetricsHub hub, SidebarViewModel vm, MetricsSnapshot snapshot)
    {
        hub.PublishSnapshotForTest(snapshot);
        long before = GC.GetAllocatedBytesForCurrentThread();
        vm.ApplyLatestSnapshot();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static (MetricsHub Hub, SidebarViewModel Vm, int NextTick) StartViewModel(bool expanded, string? onlySection = null)
    {
        var hub = MetricsHub.CreateForTest();
        IReadOnlyList<ProcessInfo> processes = Scenario.Processes(0);
        ThermalSnapshot thermal = Scenario.Thermal(0);
        hub.PublishSnapshotForTest(Scenario.Build(0, processes, thermal, Scenario.PageFiles, Scenario.Modules));
        SidebarViewModel vm = CreateViewModel(hub, expanded, onlySection);
        int tick = 1;
        // 履歴（180 点）を満たす。スパークラインの配列が満杯の長さになってから測る。
        for (; tick <= 200; tick++)
        {
            ApplyOnce(hub, vm, Scenario.Build(tick, processes, thermal, Scenario.PageFiles, Scenario.Modules));
        }

        return (hub, vm, tick);
    }

    /// <summary>全セクションを展開した毎秒の更新（CPU・GPU・メモリ・ストレージ 8 台＋ボリューム 9 行・ネットワーク・スパークライン 8 本）。
    /// 値は毎秒すべて変わる（乱数）ので、変わった値の文字列は作られる。対応前は 24,358 B/回（スパークライン 8 本＋ディスク行の書き込み履歴 8 本の
    /// 配列だけで約 12,000 B、整形の文字列が残り）。対応後は約 1,900〜2,500 B。</summary>
    [STATestMethod]
    public void SidebarViewModel_Apply_AllSectionsExpanded_EverythingChanging_StaysUnder5KB()
    {
        (MetricsHub hub, SidebarViewModel vm, int tick) = StartViewModel(expanded: true);
        using (vm)
        {
            IReadOnlyList<ProcessInfo> processes = Scenario.Processes(0);
            ThermalSnapshot thermal = Scenario.Thermal(0);
            long total = 0;
            const int iterations = 30;
            for (int i = 0; i < iterations; i++, tick++)
            {
                total += ApplyOnce(hub, vm, Scenario.Build(tick, processes, thermal, Scenario.PageFiles, Scenario.Modules));
            }

            long average = total / iterations;
            Assert.IsTrue(average < 5_000, $"{average} B/回（上限 5,000 B）");
        }
    }

    /// <summary>値がまったく変わらない更新では、整形も配列も作らない。対応前は 22,682 B/回（全セクション展開）、対応後は約 56 B。</summary>
    [STATestMethod]
    public void SidebarViewModel_Apply_AllSectionsExpanded_UnchangedValues_AllocatesAlmostNothing()
    {
        (MetricsHub hub, SidebarViewModel vm, int tick) = StartViewModel(expanded: true);
        using (vm)
        {
            IReadOnlyList<ProcessInfo> processes = Scenario.Processes(0);
            ThermalSnapshot thermal = Scenario.Thermal(0);
            MetricsSnapshot same = Scenario.Build(tick, processes, thermal, Scenario.PageFiles, Scenario.Modules, jitter: false);
            // 値が揃うまでの最初の数十回（文字列を作り、スパークラインの予備の配列をそろえ、同じ組に入った文字列の
            // 置き換えが落ち着くまで）は測らない。
            for (int i = 0; i < 40; i++) ApplyOnce(hub, vm, same with { Timestamp = DateTimeOffset.UtcNow.AddMilliseconds(i) });

            long total = 0;
            const int iterations = 50;
            for (int i = 0; i < iterations; i++)
            {
                total += ApplyOnce(hub, vm, same with { Timestamp = DateTimeOffset.UtcNow.AddMilliseconds(100 + i) });
            }

            long average = total / iterations;
            // MemoryStackedValues の double[4]（56 B）だけ。
            Assert.IsTrue(average < 300, $"{average} B/回（上限 300 B）");
        }
    }

    /// <summary>全セクションを折りたたんだ毎秒の更新（要約だけ）。対応前は 1,659 B/回（List と string.Join による要約）。対応後は約 120〜350 B。</summary>
    [STATestMethod]
    public void SidebarViewModel_Apply_AllSectionsCollapsed_StaysUnder1KB()
    {
        (MetricsHub hub, SidebarViewModel vm, int tick) = StartViewModel(expanded: false);
        using (vm)
        {
            IReadOnlyList<ProcessInfo> processes = Scenario.Processes(0);
            ThermalSnapshot thermal = Scenario.Thermal(0);
            long total = 0;
            const int iterations = 30;
            for (int i = 0; i < iterations; i++, tick++)
            {
                total += ApplyOnce(hub, vm, Scenario.Build(tick, processes, thermal, Scenario.PageFiles, Scenario.Modules));
            }

            long average = total / iterations;
            Assert.IsTrue(average < 1_000, $"{average} B/回（上限 1,000 B）");
        }
    }

    /// <summary>ストレージだけを展開（ディスク 8 台＋ボリューム 8 行＋補ったネットワークドライブ 1 行）した毎秒の更新。
    /// 対応前は約 17,200 B/回（書き込み履歴の配列 8 本＋行ごとの整形）。対応後は約 1,200〜1,600 B（値が毎秒変わる分の文字列）。</summary>
    [STATestMethod]
    public void SidebarViewModel_Apply_StorageOnly_StaysUnder4KB()
    {
        (MetricsHub hub, SidebarViewModel vm, int tick) = StartViewModel(expanded: true, onlySection: "storage");
        using (vm)
        {
            IReadOnlyList<ProcessInfo> processes = Scenario.Processes(0);
            ThermalSnapshot thermal = Scenario.Thermal(0);
            long total = 0;
            const int iterations = 30;
            for (int i = 0; i < iterations; i++, tick++)
            {
                total += ApplyOnce(hub, vm, Scenario.Build(tick, processes, thermal, Scenario.PageFiles, Scenario.Modules));
            }

            long average = total / iterations;
            Assert.AreEqual(8 + 9, vm.Storage.Rows.Count);
            Assert.IsTrue(average < 4_000, $"{average} B/回（上限 4,000 B）");
        }
    }

    /// <summary>管理者で補ったネットワークドライブの行（B-25）。容量・ラベル・ツールチップの整形は、値が変わらない間は確保しない。</summary>
    [STATestMethod]
    public void SidebarViewModel_Apply_SuppliedNetworkDriveRows_AreNotReformattedWhileUnchanged()
    {
        var hub = MetricsHub.CreateForTest();
        var volumes = new List<VolumeSnapshot>();
        foreach (string letter in new[] { "X:", "Y:", "Z:" })
        {
            volumes.Add(new VolumeSnapshot
            {
                DriveLetter = letter, Kind = VolumeKind.Network, NetworkPath = @"\\yuzu.local\" + letter[0], FileSystem = "NTFS", IsReady = true,
                TotalBytes = 8_000_000_000_000UL, UsedBytes = 4_000_000_000_000UL, FreeBytes = 4_000_000_000_000UL, UsedPercent = 50,
            });
        }

        volumes.Add(new VolumeSnapshot { DriveLetter = "W:", Kind = VolumeKind.Network, NetworkPath = @"\\nas\auth", IsReady = false, IsAuthFailed = true });
        MetricsSnapshot BuildSnapshot(int n) => Scenario.Build(1, Scenario.Processes(0), Scenario.Thermal(0), null, null, jitter: false) with
        {
            Volumes = volumes,
            Timestamp = DateTimeOffset.UtcNow.AddMilliseconds(n),
        };

        hub.PublishSnapshotForTest(BuildSnapshot(0));
        using SidebarViewModel vm = CreateViewModel(hub, expanded: false, onlySection: "storage");
        // ディスク行の書き込み履歴が満杯になるまで進める（そのあいだは配列が伸びる）。
        int warmup = MetricsHistory.DefaultCapacity + 20;
        for (int i = 1; i <= warmup; i++) ApplyOnce(hub, vm, BuildSnapshot(i));

        long total = 0;
        for (int i = warmup + 1; i <= warmup + 50; i++) total += ApplyOnce(hub, vm, BuildSnapshot(i));
        long average = total / 50;

        StorageRowViewModel z = vm.Storage.Rows.Single(r => r.Key == "Z:");
        Assert.AreEqual(StorageRowKind.Network, z.Kind);
        Assert.AreEqual(@"\\yuzu.local\Z", z.LabelText);
        Assert.AreEqual("3.6 / 7.3 TB", z.CapacityText);
        Assert.AreEqual("NTFS · 総容量 7.3 TB", z.TooltipText);
        Assert.AreEqual("50%", z.UsagePercentText);
        Assert.AreEqual("—", vm.Storage.Rows.Single(r => r.Key == "W:").CapacityText);
        Assert.IsTrue(average < 300, $"{average} B/回（上限 300 B）");
    }

    /// <summary>B-11 の経路: ボリュームのないディスクを隠す設定（<c>ShowAllDisks=false</c>）のときも、毎秒の更新は確保を増やさない。
    /// 隠す候補の判定（<c>IsHideCandidate</c>）と <c>IsHiddenByFilter</c> は bool で、値が変わったときだけ通知する。
    /// 設定の切り替え（右クリックメニュー）も、行の表示だけを計算し直し、行や履歴の配列は作らない。</summary>
    [STATestMethod]
    public void SidebarViewModel_Apply_HidingDisksWithoutVolumes_DoesNotAddAllocations()
    {
        var hub = MetricsHub.CreateForTest();
        IReadOnlyList<ProcessInfo> processes = Scenario.Processes(0);
        ThermalSnapshot thermal = Scenario.Thermal(0);
        // ボリュームのあるディスク（0〜7）に加え、ボリュームのないディスク 8 を足す。
        MetricsSnapshot WithEmptyDisk(int tick, bool jitter)
        {
            MetricsSnapshot snapshot = Scenario.Build(tick, processes, thermal, Scenario.PageFiles, Scenario.Modules, jitter);
            var devices = new List<DiskDeviceSnapshot>(snapshot.Disk.Devices)
            {
                new() { PhysicalDriveNumber = 8, Model = "Empty disk", BusType = "SATA", IsSsd = false, CapacityBytes = 1_000_000_000_000UL, TemperatureC = 38 },
            };
            return snapshot with { Disk = snapshot.Disk with { Devices = devices } };
        }

        hub.PublishSnapshotForTest(WithEmptyDisk(0, jitter: true));
        var settings = new AppSettings { ShowAllDisks = false };
        foreach (string key in AllSections) settings.ExpandedSections[key] = key == "storage";
        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, settings, _ => { });
        int tick = 1;
        for (; tick <= 200; tick++) ApplyOnce(hub, vm, WithEmptyDisk(tick, jitter: true));

        StorageRowViewModel empty = vm.Storage.Rows.Single(r => r.Key == "#8");
        Assert.IsTrue(empty.IsHiddenByFilter, "ボリュームのないディスクは隠れる");
        Assert.IsFalse(vm.Storage.Rows.Single(r => r.Key == "#0").IsHiddenByFilter);

        long total = 0;
        const int iterations = 30;
        for (int i = 0; i < iterations; i++, tick++) total += ApplyOnce(hub, vm, WithEmptyDisk(tick, jitter: true));
        long average = total / iterations;
        // ディスクが 1 台（隠れる行）増えた分を含めても、行の数に比例する小さな増加だけ。
        Assert.IsTrue(average < 3_000, $"{average} B/回（上限 3,000 B）");

        // 設定の切り替え: 表示だけを計算し直す。確保は通知の引数（使い回し）と bool のボックス化なしで、配列を作らない。
        long toggle = Measure(() => { vm.Storage.ShowAllDisks = true; vm.Storage.ShowAllDisks = false; }, warmup: 10, iterations: 100);
        Assert.IsTrue(toggle < 200, $"切り替え {toggle} B/回（上限 200 B）");
        Assert.IsTrue(empty.IsHiddenByFilter);
        vm.Storage.ShowAllDisks = true;
        Assert.IsFalse(empty.IsHiddenByFilter);
    }

    /// <summary>スパークラインは公開中の配列と予備の配列を交互に使う。公開済みの配列は、次の更新で書き換えない
    /// （表示が読んでいる配列を書き換えない）。内容は履歴どおり。</summary>
    [STATestMethod]
    public void SidebarViewModel_Sparklines_AlternateBetweenTwoArrays_AndNeverRewriteThePublishedOne()
    {
        (MetricsHub hub, SidebarViewModel vm, int tick) = StartViewModel(expanded: true);
        using (vm)
        {
            IReadOnlyList<ProcessInfo> processes = Scenario.Processes(0);
            ThermalSnapshot thermal = Scenario.Thermal(0);
            float[] previous = vm.Cpu.Sparkline;
            float[] previousCopy = (float[])previous.Clone();
            var distinct = new HashSet<float[]>(ReferenceEqualityComparer.Instance) { previous };
            for (int i = 0; i < 6; i++, tick++)
            {
                ApplyOnce(hub, vm, Scenario.Build(tick, processes, thermal, Scenario.PageFiles, Scenario.Modules));
                float[] current = vm.Cpu.Sparkline;
                Assert.AreNotSame(previous, current, "毎秒、参照が変わる（Sparkline は参照の変化で再描画する）");
                CollectionAssert.AreEqual(previousCopy, previous, "公開済みの配列は書き換えない");
                CollectionAssert.AreEqual(hub.History.Snapshot(MetricSeries.CpuTotal), current, "内容は履歴どおり");
                distinct.Add(current);
                previous = current;
                previousCopy = (float[])current.Clone();
            }

            Assert.IsTrue(distinct.Count <= 3, $"満杯になった後は 2 本を交互に使う（{distinct.Count} 本）");
            Assert.AreEqual(MetricsHistory.DefaultCapacity, vm.Cpu.Sparkline.Length);

            // ディスク行の書き込み履歴も同じ。
            StorageRowViewModel disk = vm.Storage.Rows.First(r => r.Kind == StorageRowKind.Disk);
            float[] writePrevious = disk.WriteHistory;
            float[] writePreviousCopy = (float[])writePrevious.Clone();
            for (int i = 0; i < 4; i++, tick++)
            {
                ApplyOnce(hub, vm, Scenario.Build(tick, processes, thermal, Scenario.PageFiles, Scenario.Modules));
                Assert.AreNotSame(writePrevious, disk.WriteHistory);
                CollectionAssert.AreEqual(writePreviousCopy, writePrevious);
                writePrevious = disk.WriteHistory;
                writePreviousCopy = (float[])writePrevious.Clone();
            }

            Assert.AreEqual(MetricsHistory.DefaultCapacity, disk.WriteHistory.Length);
        }
    }

    /// <summary>取得不能（空配列）を挟んでも、スパークラインは正しい内容で復帰する。</summary>
    [STATestMethod]
    public void SidebarViewModel_Sparklines_RecoverWithTheRightContentAfterUnavailable()
    {
        (MetricsHub hub, SidebarViewModel vm, int tick) = StartViewModel(expanded: true);
        using (vm)
        {
            IReadOnlyList<ProcessInfo> processes = Scenario.Processes(0);
            ThermalSnapshot thermal = Scenario.Thermal(0);
            ApplyOnce(hub, vm, Scenario.Build(tick++, processes, thermal, Scenario.PageFiles, Scenario.Modules) with { UnavailableSources = MetricSources.Cpu });
            Assert.AreEqual(0, vm.Cpu.Sparkline.Length);
            for (int i = 0; i < 4; i++, tick++)
            {
                ApplyOnce(hub, vm, Scenario.Build(tick, processes, thermal, Scenario.PageFiles, Scenario.Modules));
                CollectionAssert.AreEqual(hub.History.Snapshot(MetricSeries.CpuTotal), vm.Cpu.Sparkline);
            }
        }
    }

    /// <summary>要約・各行の表示は、従来と同じ文字列のまま（確保を減らしても表示は変えない）。値が確定した 1 秒分で確かめる。</summary>
    [STATestMethod]
    public void SidebarViewModel_Texts_AreUnchangedByTheAllocationWork()
    {
        var hub = MetricsHub.CreateForTest();
        var thermal = new ThermalSnapshot
        {
            IsAvailable = true, IsElevated = true, CpuPackageTemperatureC = 55.4, CpuPackagePowerWatts = 65.04, MotherboardTemperatureC = 35.6,
        };
        MetricsSnapshot snapshot = Scenario.Build(3, Scenario.Processes(3), thermal, Scenario.PageFiles, Scenario.Modules, jitter: false);
        hub.PublishSnapshotForTest(snapshot);
        using SidebarViewModel vm = CreateViewModel(hub, expanded: true);

        Assert.AreEqual("5% · 3.80 GHz · 55°C", vm.Cpu.Summary);
        Assert.AreEqual("AMD Ryzen 7 5800X 8-Core Processor", vm.Cpu.ModelText);
        Assert.AreEqual("8C / 16T · ベース 3.80 GHz", vm.Cpu.CoreCountText);
        Assert.AreEqual("55°C", vm.Cpu.TemperatureText);
        Assert.AreEqual("65.0 W", vm.Cpu.PowerText);
        Assert.AreEqual("1% · 40°C · 30 W", vm.Gpu.Summary);
        Assert.AreEqual("40 / 50 °C", vm.Gpu.TemperatureHotspotText);
        Assert.AreEqual("30.0 / 320.0 W", vm.Gpu.PowerText);
        Assert.AreEqual("30% · 1000 rpm", vm.Gpu.FanText);
        Assert.AreEqual("3.7 GB / 10 GB", vm.Gpu.VramText);
        Assert.AreEqual("11 GB / 32 GB · 35%", vm.Memory.Summary);
        Assert.AreEqual("コミットピーク 20 GB", vm.Memory.CommitTooltipText);
        Assert.AreEqual("ハンドル 100,000 · プロセス 250 · スレッド 3,000", vm.Memory.HandlesLine);
        Assert.AreEqual("ハードウェア予約 300 MB", vm.Memory.HardwareReservedText);
        Assert.AreEqual("2 本", vm.MemoryModules.Summary);
        Assert.AreEqual("9 ドライブ · 50% · R · W ·", vm.Storage.Summary);
        Assert.AreEqual("R 0 B/s", vm.Storage.ReadLineText);
        Assert.AreEqual("W 0 B/s", vm.Storage.WriteLineText);
        Assert.AreEqual("↓ 800 Kbps ↑ 80 Kbps", vm.Network.Summary);
        Assert.AreEqual("2 個", vm.Network.AllSummary);
        Assert.AreEqual("CPU 55°C · M/B 36°C", vm.Thermal.Summary);
        Assert.AreEqual("上位 8 件", vm.Process.Summary);

        StorageRowViewModel nvme = vm.Storage.Rows.First(r => r.Key == "#0");
        Assert.AreEqual("Model 0 WDC WD40EZAX", nvme.ModelText);
        Assert.AreEqual("NVMe SSD", nvme.BusTypeText);
        Assert.AreEqual("SATA HDD", vm.Storage.Rows.First(r => r.Key == "#5").BusTypeText);
        Assert.AreEqual("·", nvme.ReadText);
        Assert.AreEqual("0%", nvme.BusyPercentText);
        Assert.AreEqual("35°C", nvme.TemperatureText);
        Assert.AreEqual("Model 0 WDC WD40EZAX · 物理ディスク 0 · 総容量 2.0 TB · Busy 0%", nvme.TooltipText);
        StorageRowViewModel c = vm.Storage.Rows.First(r => r.Key == "C:");
        Assert.AreEqual("1.0 / 2.0 TB", c.CapacityText);
        Assert.AreEqual("NTFS · 総容量 2.0 TB", c.TooltipText);
        Assert.AreEqual("50%", c.UsagePercentText);
        Assert.AreEqual("PID 1000", Scenario.UnnamedProcessRowText());
    }

    // ================= 行のビューモデル =================

    /// <summary><see cref="PropertyChangedEventArgs"/> はプロパティ名ごとに使い回す（値が変わるたびに作らない）。</summary>
    [TestMethod]
    public void RowViewModels_ReusePropertyChangedEventArgsPerPropertyName()
    {
        var row = new StorageRowViewModel("#0");
        var seen = new List<PropertyChangedEventArgs>();
        row.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(StorageRowViewModel.ReadText)) seen.Add(e); };
        row.UpdateAsDisk("M", "NVMe SSD", "1K", "·", "1%", "40°C", 0, "t", AlertLevel.None);
        row.UpdateAsDisk("M", "NVMe SSD", "2K", "·", "1%", "40°C", 0, "t", AlertLevel.None);
        row.UpdateAsDisk("M", "NVMe SSD", "3K", "·", "1%", "40°C", 0, "t", AlertLevel.None);
        Assert.AreEqual(3, seen.Count);
        Assert.AreSame(seen[0], seen[1]);
        Assert.AreSame(seen[1], seen[2]);

        var processRow = new ProcessRowViewModel(1);
        var processEvents = new List<PropertyChangedEventArgs>();
        processRow.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ProcessRowViewModel.CpuText)) processEvents.Add(e); };
        processRow.Update(new ProcessInfo(1, "a", 1.5, 1), false);
        processRow.Update(new ProcessInfo(1, "a", 2.5, 1), false);
        Assert.AreSame(processEvents[0], processEvents[1]);
        Assert.AreEqual("2.5%", processRow.CpuText);
    }

    /// <summary>プロセス行（2 秒ごと）。値が変わらない更新は確保しない。変わる更新も整形した文字列だけ。</summary>
    [TestMethod]
    public void ProcessRowViewModel_Update_UnchangedValuesDoNotAllocate()
    {
        var row = new ProcessRowViewModel(1);
        var info = new ProcessInfo(1, "chrome", 12.3, 456UL * 1024 * 1024);
        row.Update(info);
        long average = Measure(() => row.Update(info), warmup: 5, iterations: 1_000);
        Assert.AreEqual(0, average);
        Assert.AreEqual("12.3%", row.CpuText);
        Assert.AreEqual("456 MB", row.MemoryText);
    }

    // ================= ゼロ境界の色の切り替え（B-27） =================

    /// <summary>ストレージ行の R/W・Busy の色は、ゼロと非ゼロが切り替わるときだけ DataTrigger が動く。切り替わりの確保は
    /// WPF のトリガー 1 本あたり約 250 B で（実測）、Foreground を VM のブラシへ直接バインドする案（切り替え 1 回あたり
    /// 約 1,280 B）より小さい。非ゼロ同士の変化（"12M"→"13M"）ではトリガーのバインドは動かない。</summary>
    [STATestMethod]
    public void StorageRow_ZeroBoundaryColorTrigger_CostsLittle_AndIsSilentForNonZeroChanges()
    {
        var resources = (ResourceDictionary)Application.LoadComponent(new Uri("/Monitor.App;component/Themes/Dark.xaml", UriKind.Relative));
        var row = new StorageRowViewModel("#0");
        var read = new TextBlock { DataContext = row, Style = (Style)resources["StorageReadStyle"] };
        read.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("ReadText"));
        var busy = new TextBlock { DataContext = row, Style = (Style)resources["StorageBusyStyle"] };
        busy.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("BusyPercentText"));
        read.ApplyTemplate();
        busy.ApplyTemplate();

        void Update(string readText, string busyText) =>
            row.UpdateAsDisk("M", "NVMe SSD", readText, "·", busyText, "40°C", 0, "t", AlertLevel.None);

        // 書き込み履歴の配列が満杯になるまで進める（そのあいだは配列が伸びる）。
        for (int i = 0; i < MetricsHistory.DefaultCapacity + 4; i++) Update(i % 2 == 0 ? "12M" : "13M", i % 2 == 0 ? "5%" : "6%");

        Update("·", "0%");
        Color idle = ((SolidColorBrush)read.Foreground).Color;
        Update("12M", "5%");
        Color active = ((SolidColorBrush)read.Foreground).Color;
        Assert.AreNotEqual(idle, active, "ゼロ境界で色が切り替わる");

        long toggling = Measure(() => { Update("·", "0%"); Update("12M", "5%"); }, warmup: 20, iterations: 200) / 2;
        long steady = Measure(() => { Update("12M", "5%"); Update("13M", "6%"); }, warmup: 20, iterations: 200) / 2;

        // 1 回の更新（行の VM・バインドされた 2 つの TextBlock・ゼロ境界のトリガー 2 本）。
        // 実測: ゼロ境界をまたぐ更新 約 1,170 B、非ゼロ同士の更新 約 670 B、増分 約 500 B（トリガー 2 本分）。
        Assert.IsTrue(toggling < 2_000, $"ゼロ境界をまたぐ更新 {toggling} B/回（上限 2,000 B）");
        Assert.IsTrue(steady < 1_200, $"非ゼロ同士の更新 {steady} B/回（上限 1,200 B）");
        Assert.IsTrue(toggling - steady < 900, $"切り替えの増分 {toggling - steady} B（上限 900 B）");
    }

    // ================= シナリオ =================

    internal static class Scenario
    {
        public static readonly IReadOnlyList<PageFileInfo> PageFiles =
            [new PageFileInfo { Path = "C:\\pagefile.sys", TotalBytes = 4UL << 30, UsedBytes = 1UL << 30, PeakBytes = 2UL << 30, UsagePercent = 25 }];

        public static readonly IReadOnlyList<MemoryModuleInfo> Modules =
        [
            new MemoryModuleInfo { Slot = "DIMM 1", CapacityBytes = 16UL << 30, SpeedMhz = 3200, MemoryType = "DDR4" },
            new MemoryModuleInfo { Slot = "DIMM 3", CapacityBytes = 16UL << 30, SpeedMhz = 3200, MemoryType = "DDR4" },
        ];

        public static IReadOnlyList<ProcessInfo> Processes(int tick)
        {
            var random = new Random(tick * 31 + 5);
            var list = new ProcessInfo[8];
            for (int i = 0; i < 8; i++)
            {
                list[i] = new ProcessInfo(1000 + (i + tick / 3) % 12, "process" + i, random.NextDouble() * 20, (ulong)(random.NextDouble() * 5e8));
            }

            return list;
        }

        public static ThermalSnapshot Thermal(int tick)
        {
            var random = new Random(tick * 17 + 3);
            var cores = new SensorReading[8];
            for (int i = 0; i < cores.Length; i++) cores[i] = new SensorReading("Core " + i, 40 + random.NextDouble() * 20);
            return new ThermalSnapshot
            {
                IsAvailable = true, IsElevated = true, CpuPackageTemperatureC = 40 + random.NextDouble() * 20, CpuPackagePowerWatts = 50 + random.NextDouble() * 30,
                MotherboardTemperatureC = 35 + random.NextDouble() * 5, VrmTemperatureC = 45, CpuCoreTemperatures = cores,
                OtherTemperatures = [new("Chipset", 50 + random.NextDouble()), new("Temperature #3", 60)],
                Fans = [new("CPU Fan", 1200 + random.Next(50)), new("Chassis 1", 800)],
            };
        }

        public static string UnnamedProcessRowText()
        {
            var row = new ProcessRowViewModel(1000);
            row.Update(new ProcessInfo(1000, "", 0, 0));
            return row.Name;
        }

        /// <summary>実機に近い構成（物理ディスク 8 台・ボリューム 8 行＋ネットワークドライブ 1 行・NIC 3 本）の 1 秒分。
        /// <paramref name="jitter"/> が true なら値は毎秒変わり、読み書きは 4 秒に 1 台ずつゼロになる。</summary>
        public static MetricsSnapshot Build(
            int tick,
            IReadOnlyList<ProcessInfo> processes,
            ThermalSnapshot thermal,
            IReadOnlyList<PageFileInfo>? pageFiles,
            IReadOnlyList<MemoryModuleInfo>? modules,
            bool jitter = true)
        {
            var random = new Random(tick * 7919 + 13);
            double J(double basis, double span) => jitter ? basis + random.NextDouble() * span : basis;
            var devices = new DiskDeviceSnapshot[8];
            var volumes = new List<VolumeSnapshot>();
            for (int i = 0; i < 8; i++)
            {
                bool zero = !jitter || tick % 4 == i % 4;
                devices[i] = new DiskDeviceSnapshot
                {
                    PhysicalDriveNumber = i, Model = "Model " + i + " WDC WD40EZAX", BusType = i < 3 ? "NVMe" : "SATA", IsSsd = i < 3,
                    CapacityBytes = 2000UL * 1024 * 1024 * 1024,
                    ReadBytesPerSec = zero ? 0 : J(1e6, 5e7), WriteBytesPerSec = zero ? 0 : J(1e5, 3e7), BusyPercent = zero ? 0 : J(0, 40),
                    TemperatureC = J(35, 10), WarningTemperatureC = 70, CriticalTemperatureC = 80,
                };
                volumes.Add(new VolumeSnapshot
                {
                    DriveLetter = ((char)('C' + i)) + ":", Label = "Vol" + i, FileSystem = "NTFS", Kind = VolumeKind.Fixed, PhysicalDriveNumber = i,
                    TotalBytes = 2000UL * 1024 * 1024 * 1024, UsedBytes = (ulong)(1000 + (jitter ? tick % 3 : 0)) * 1024 * 1024 * 1024,
                    FreeBytes = 1000UL * 1024 * 1024 * 1024, UsedPercent = 50 + (jitter ? (tick % 3) * 0.05 : 0), IsReady = true,
                });
            }

            volumes.Add(new VolumeSnapshot
            {
                DriveLetter = "Z:", Kind = VolumeKind.Network, NetworkPath = @"\\yuzu.local\share", FileSystem = "NTFS", IsReady = true,
                TotalBytes = 8000UL * 1024 * 1024 * 1024, UsedBytes = 4000UL * 1024 * 1024 * 1024, FreeBytes = 4000UL * 1024 * 1024 * 1024, UsedPercent = 50,
            });
            var disk = new DiskSnapshot { Devices = devices, TotalReadBytesPerSec = jitter ? J(1e6, 5e7) : 0, TotalWriteBytesPerSec = jitter ? J(1e5, 3e7) : 0, BusyPercent = J(0, 50) };
            var cpu = new CpuSnapshot
            {
                ModelName = "AMD Ryzen 7 5800X 8-Core Processor", TotalUsagePercent = J(5, 60), BaseClockMhz = 3800, CurrentClockMhz = J(3800, 900),
                PhysicalCoreCount = 8, LogicalCoreCount = 16, PerCoreUsagePercent = new double[16],
            };
            var gpu = new GpuSnapshot
            {
                TotalUsagePercent = J(1, 80),
                Adapters = new[]
                {
                    new GpuAdapterSnapshot
                    {
                        Name = "NVIDIA GeForce RTX 3080", CoreClockMhz = J(1500, 300), MemoryClockMhz = 9500, DedicatedUsedBytes = (ulong)J(4e9, 1e9),
                        DedicatedTotalBytes = 10UL * 1024 * 1024 * 1024, TemperatureC = J(40, 20), HotspotTemperatureC = J(50, 20), PowerWatts = J(30, 200),
                        PowerLimitWatts = 320, FanPercent = J(30, 40), FanRpm = (int)J(1000, 800), Engine3DPercent = J(0, 80),
                    },
                },
            };
            ulong total = 32UL * 1024 * 1024 * 1024;
            ulong used = (ulong)J(12e9, 4e9);
            var memory = new MemorySnapshot
            {
                TotalBytes = total, UsedBytes = used, UsedPercent = (double)used / total * 100, AvailableBytes = total - used,
                CommittedBytes = (ulong)J(15e9, 2e9), CommitLimitBytes = 40UL * 1024 * 1024 * 1024, CommitPeakBytes = 20UL * 1024 * 1024 * 1024,
                CachedBytes = (ulong)J(3e9, 1e9), StandbyBytes = (ulong)J(5e9, 1e9), ModifiedBytes = (ulong)J(2e8, 1e8), FreeBytes = total - used,
                CompressedBytes = 500UL * 1024 * 1024, PoolPagedBytes = (ulong)J(4e8, 1e7), PoolNonPagedBytes = (ulong)J(3e8, 1e7),
                SystemCacheBytes = (ulong)J(1e8, 1e7), HandleCount = (int)J(100000, 500), ProcessCount = (int)J(250, 3), ThreadCount = (int)J(3000, 40),
                HardwareReservedBytes = 300UL * 1024 * 1024, Modules = modules ?? Array.Empty<MemoryModuleInfo>(),
                PageFiles = pageFiles ?? Array.Empty<PageFileInfo>(), SlotsTotal = 4, SlotsUsed = 2, SpeedMhz = 3200,
            };
            var network = new NetworkSnapshot(
                new NetworkInterfaceSnapshot[]
                {
                    new("Ethernet", "Intel I225-V", 1_000_000_000, J(1e5, 1e7), J(1e4, 1e6), true),
                    new("vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter", 10_000_000_000, J(0, 1e3), J(0, 1e3), true),
                    new("Tailscale", "Tailscale Tunnel", 100_000_000, J(0, 500), J(0, 500), true),
                },
                J(1e5, 1e7),
                J(1e4, 1e6));
            return new MetricsSnapshot(
                DateTimeOffset.UtcNow, cpu, memory, disk, network, gpu, new ProcessSnapshot(processes), thermal, volumes);
        }
    }
}
