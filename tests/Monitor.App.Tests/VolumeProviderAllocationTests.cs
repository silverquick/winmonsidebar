using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Core.Models;
using Monitor.Windows.Providers;

namespace Monitor.App.Tests;

/// <summary>
/// B-33: VolumeProvider の更新（5 秒ごと）の 1 回あたりのヒープ確保の上限を確かめる回帰テスト。
/// 更新はバックグラウンドのスレッドで進むので、スレッド単位ではなくプロセス全体の累計
/// （<see cref="GC.GetTotalAllocatedBytes(bool)"/>）で測る。読み取りは注入し、実機のドライブに依存しない。
/// </summary>
[TestClass]
public sealed class VolumeProviderAllocationTests
{
    private const string Unc = @"\\yuzu.local\share";

    private static VolumeSnapshot Ready(string letter, VolumeKind kind, string? path = null) => new()
    {
        DriveLetter = letter, Kind = kind, NetworkPath = path, IsReady = true, TotalBytes = 1000, UsedBytes = 250, FreeBytes = 750, UsedPercent = 25,
    };

    private static VolumeProvider Create(int driveCount, bool supplement)
    {
        var drives = new string[driveCount];
        (string, string?)[] mappings = supplement ? [("Z", Unc)] : [];
        for (int i = 0; i < driveCount; i++) drives[i] = (char)('C' + i) + ":\\";
        var p = new VolumeProvider(null, supplement)
        {
            ReadDriveNamesForTest = () => drives,
            ReadPersistentMappingsForTest = () => mappings,
        };
        // 読み取りの結果は先に作っておく（テスト側の確保を測定に混ぜない）。
        var results = new Dictionary<string, VolumeProvider.VolumeReadResult>();
        foreach (string name in drives) results[name] = new(Ready(name.TrimEnd((char)92), VolumeKind.Fixed), false);
        var unc = new VolumeProvider.VolumeReadResult(Ready("Z:", VolumeKind.Network, Unc), false);
        p.ReadVolumeForTest = name => results[name];
        p.ReadUncVolumeForTest = (_, _) => unc;
        return p;
    }

    private static async Task<long> MeasureRefreshAsync(VolumeProvider p, int warmup, int iterations)
    {
        for (int i = 0; i < warmup; i++) await p.RefreshForTest();
        GC.Collect();
        long before = GC.GetTotalAllocatedBytes(precise: true);
        for (int i = 0; i < iterations; i++) await p.RefreshForTest();
        return (GC.GetTotalAllocatedBytes(precise: true) - before) / iterations;
    }

    /// <summary>ドライブ 8 本・補完なし。対応前は 1 回 約 10,100 B（読み取りの結果を先に作った本テストでは 約 10,300 → 約 1,300 B）。上限は対応後の値の 2〜3 倍。</summary>
    [TestMethod]
    public async Task Refresh_EightDrives_AllocationStaysUnderTheLimit()
    {
        using var p = Create(8, supplement: false);
        long bytes = await MeasureRefreshAsync(p, 10, 50);
        Console.WriteLine($"Refresh 8 drives: {bytes} B");
        Assert.AreEqual(8, p.Sample(TimeSpan.Zero).Count);
        Assert.IsTrue(bytes < LimitEight, $"allocated {bytes} B per refresh");
    }

    /// <summary>ドライブ 8 本に補ったネットワークドライブ 1 本。対応前は 1 回 約 12,100 B（本テストでは 約 11,900 → 約 1,900 B）。</summary>
    [TestMethod]
    public async Task Refresh_EightDrivesPlusSupplement_AllocationStaysUnderTheLimit()
    {
        using var p = Create(8, supplement: true);
        long bytes = await MeasureRefreshAsync(p, 10, 50);
        Console.WriteLine($"Refresh 8 drives + 1 UNC: {bytes} B");
        Assert.AreEqual(9, p.Sample(TimeSpan.Zero).Count);
        Assert.IsTrue(bytes < LimitEightPlusUnc, $"allocated {bytes} B per refresh");
    }

    private const long LimitEight = 3_000;
    private const long LimitEightPlusUnc = 4_000;
}
