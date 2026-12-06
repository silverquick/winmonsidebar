using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Core.Models;
using Monitor.Windows.Native;
using Monitor.Windows.Providers;

namespace Monitor.App.Tests;

/// <summary>
/// B-19（権限分離の段階 0 の結果）: プロセスの CPU 時間は、プロセスのハンドルを開かずに一覧
/// （<c>SYSTEM_PROCESS_INFORMATION</c> の UserTime + KernelTime）から読む。非昇格の UI でも、SYSTEM のサービスや
/// 昇格したプロセスが上位から落ちない。
/// </summary>
[TestClass]
public sealed class B19ProcessCpuTimeTests
{
    /// <summary>CPU 時間を持つ固定の一覧。</summary>
    private sealed class CpuTimeList(params int[] pids) : IProcessList
    {
        public readonly ulong[] CpuTimes = new ulong[pids.Length];

        public bool Refresh() => true;
        public int First => pids.Length > 0 ? 0 : -1;
        public int Next(int offset) => offset + 1 < pids.Length ? offset + 1 : -1;
        public int Pid(int offset) => pids[offset];
        public ulong CreateTime(int offset) => 1_000_000UL + (ulong)offset;
        public ulong CpuTime(int offset) => CpuTimes[offset];
        public ulong WorkingSetBytes(int offset) => 1_048_576UL;
        public ReadOnlySpan<char> ShortName(int offset) => pids[offset] == 0 ? "Idle" : "proc";
    }

    [TestMethod]
    public void Sample_DefaultReader_UsesTheListCpuTimeWithoutHandles()
    {
        var list = new CpuTimeList(4, 1000, 2000);
        using var provider = new ProcessProvider(8, list, readTimes: null, () => false, () => false);
        provider.Initialize();
        provider.Sample(TimeSpan.FromSeconds(1));

        // 1 秒に 1 コア分（1000）と 0.5 コア分（2000）。
        list.CpuTimes[1] += 10_000_000UL;
        list.CpuTimes[2] += 5_000_000UL;
        ProcessSnapshot snapshot = provider.Sample(TimeSpan.FromSeconds(1));

        double oneCore = 100.0 / Math.Max(1, Environment.ProcessorCount);
        Assert.AreEqual(1000, snapshot.Processes[0].Pid);
        Assert.AreEqual(oneCore, snapshot.Processes[0].CpuPercent, 1e-9);
        Assert.AreEqual(2000, snapshot.Processes[1].Pid);
        Assert.AreEqual(oneCore / 2, snapshot.Processes[1].CpuPercent, 1e-9);
        Assert.IsFalse(provider.LastSampleFailed);
    }

    /// <summary>PID 0（Idle）のカーネル時間はアイドル時間なので、上位に出さない（CPU% は 0）。</summary>
    [TestMethod]
    public void Sample_DefaultReader_IdleProcessStaysAtZero()
    {
        var list = new CpuTimeList(0, 1000);
        using var provider = new ProcessProvider(8, list, readTimes: null, () => false, () => false);
        provider.Initialize();
        provider.Sample(TimeSpan.FromSeconds(1));
        list.CpuTimes[0] += 80_000_000UL;
        list.CpuTimes[1] += 1_000_000UL;
        ProcessSnapshot snapshot = provider.Sample(TimeSpan.FromSeconds(1));

        Assert.AreEqual(1000, snapshot.Processes[0].Pid);
        Assert.AreEqual(0.0, snapshot.Processes.Single(p => p.Pid == 0).CpuPercent);
        Assert.IsFalse(provider.PrevSamples.ContainsKey(0));
    }

    /// <summary>実際の一覧から、System（PID 4）の CPU 時間が読める。System は非昇格の <c>OpenProcess</c> では開けないが、
    /// 一覧なら権限に関係なく読める。</summary>
    [TestMethod]
    public void SystemProcessTable_ReadsCpuTimeOfTheSystemProcess()
    {
        using var table = new SystemProcessTable();
        Assert.IsTrue(table.Refresh());
        ulong systemCpu = 0;
        ulong total = 0;
        for (int offset = table.First; offset >= 0; offset = table.Next(offset))
        {
            ulong cpu = table.CpuTime(offset);
            total += cpu;
            if (table.Pid(offset) == 4)
            {
                systemCpu = cpu;
            }
        }

        Assert.IsTrue(systemCpu > 0, "System の CPU 時間が 0");
        Assert.IsTrue(total > systemCpu);
    }
}
