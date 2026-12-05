using System.Collections.Concurrent;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Windows.Providers;
using Monitor.Core.Models;

namespace Monitor.App.Tests;

[TestClass]
public sealed class B25ElevatedNetworkDriveTests
{
    private const string Unc = @"\\yuzu.local\share";

    private static VolumeSnapshot Ready(string letter, VolumeKind kind, string? path = null) => new()
    {
        DriveLetter = letter, Kind = kind, NetworkPath = path, IsReady = true, TotalBytes = 1000, UsedBytes = 250, FreeBytes = 750, UsedPercent = 25,
    };

    private static VolumeProvider Create(string[] drives, (string, string?)[] mappings, Func<string, string, VolumeProvider.VolumeReadResult>? unc = null,
        ConcurrentQueue<string>? logs = null, bool elevated = true)
    {
        var p = new VolumeProvider(logs is null ? null : logs.Enqueue, elevated)
        {
            ReadDriveNamesForTest = () => drives,
            ReadPersistentMappingsForTest = () => mappings,
            ReadUncVolumeForTest = unc,
        };
        p.ReadVolumeForTest = name => new(Ready(name.TrimEnd((char)92), VolumeKind.Fixed), false);
        return p;
    }

    private static VolumeProvider.UncCapacity Fail(int error) => new(false, 0, 0, error);

    // ---- 補完（昇格時のみ）----

    [TestMethod]
    public async Task MissingLetterInGetDrives_IsSuppliedFromRegistryAsNetworkWithCapacity()
    {
        using var p = Create(["C:\\"], [("Z", Unc)], (l, path) => new(Ready(l, VolumeKind.Network, path), false));
        await p.RefreshForTest();
        var list = p.Sample(TimeSpan.Zero);
        Assert.AreEqual(2, list.Count);
        VolumeSnapshot z = list.Single(v => v.DriveLetter == "Z:");
        Assert.AreEqual(VolumeKind.Network, z.Kind);
        Assert.AreEqual(Unc, z.NetworkPath);
        Assert.AreEqual(1000UL, z.TotalBytes);
        Assert.IsTrue(z.IsReady);
        Assert.IsFalse(p.LastSampleFailed);
    }

    [TestMethod]
    public async Task NotElevated_DoesNotSupplement()
    {
        int uncCalls = 0;
        using var p = Create(["C:\\"], [("Z", Unc)], (l, path) => { Interlocked.Increment(ref uncCalls); return new(Ready(l, VolumeKind.Network, path), false); }, elevated: false);
        await p.RefreshForTest();
        Assert.AreEqual(1, p.Sample(TimeSpan.Zero).Count);
        Assert.AreEqual(0, uncCalls);
    }

    [TestMethod]
    public async Task LetterAlreadyVisible_IsNotDuplicatedOrReadViaUnc()
    {
        int uncCalls = 0;
        using var p = Create(["C:\\", "Z:\\"], [("Z", Unc)], (l, path) => { Interlocked.Increment(ref uncCalls); return new(Ready(l, VolumeKind.Network, path), false); });
        await p.RefreshForTest();
        Assert.AreEqual(1, p.Sample(TimeSpan.Zero).Count(v => v.DriveLetter == "Z:"));
        Assert.AreEqual(0, uncCalls);
    }

    [TestMethod]
    public async Task RegistryReadThrows_OtherDrivesStillRefresh()
    {
        using var p = new VolumeProvider(null, true)
        {
            ReadDriveNamesForTest = () => ["C:\\"],
            ReadPersistentMappingsForTest = () => throw new InvalidOperationException("registry"),
        };
        p.ReadVolumeForTest = n => new(Ready(n.TrimEnd((char)92), VolumeKind.Fixed), false);
        await p.RefreshForTest();
        Assert.AreEqual("C:", p.Sample(TimeSpan.Zero).Single().DriveLetter);
        Assert.IsFalse(p.LastSampleFailed);
    }

    // ---- RemotePath / ドライブ文字の検証 ----

    [TestMethod]
    [DataRow("Z", null)] [DataRow("Z", "")] [DataRow("Z", "   ")] [DataRow("Z", "not-unc")] [DataRow("Z", @"\\")]
    [DataRow("Z", @"\\\x")] [DataRow("Z", @"\\server")] [DataRow("Z", @"\\server\")] [DataRow("Z", @"\\ \share")]
    [DataRow("Z", @"\\server\ ")] [DataRow("Z", @"\\?\C:\")] [DataRow("Z", @"\\.\C:\")] [DataRow("Z", @"\\?\UNC\server\share")]
    [DataRow("Z", "\\\\server\\sh\0are")] [DataRow("", Unc)] [DataRow(null, Unc)] [DataRow("ZZ", Unc)] [DataRow("Z:", Unc)]
    [DataRow("1", Unc)] [DataRow("Z::", Unc)]
    public async Task InvalidMapping_IsIgnoredWithoutThrowing(string? letter, string? path)
    {
        int uncCalls = 0;
        using var p = Create(["C:\\"], [(letter!, path)], (l, pa) => { Interlocked.Increment(ref uncCalls); return new(Ready(l, VolumeKind.Network, pa), false); });
        await p.RefreshForTest();
        Assert.AreEqual(1, p.Sample(TimeSpan.Zero).Count);
        Assert.IsFalse(p.LastSampleFailed);
        Assert.AreEqual(0, uncCalls);
    }

    [TestMethod]
    [DataRow(@"\\yuzu.local\share", @"\\yuzu.local\share\")]
    [DataRow(@"\\yuzu.local\share\", @"\\yuzu.local\share\")]
    [DataRow(@"\\yuzu.local\share\dir\sub", @"\\yuzu.local\share\")]
    public void ShareRoot_IsServerAndShareOnly(string path, string expectedRoot)
    {
        Assert.IsTrue(VolumeProvider.TryGetShareRoot(path, out string root));
        Assert.AreEqual(expectedRoot, root);
    }

    [TestMethod]
    public async Task FolderMapping_QueriesCapacityAtAssignedPath()
    {
        var queried = new ConcurrentQueue<string>();
        using var p = Create(["C:\\"], [("Z", @"\\yuzu.local\share\dir")]);
        p.ReadUncVolumeForTest = null;
        p.QueryUncCapacityForTest = path => { queried.Enqueue(path); return new(true, 1000, 400, 0); };
        await p.RefreshForTest();
        Assert.AreEqual(@"\\yuzu.local\share\dir\", queried.Single());
        VolumeSnapshot z = p.Sample(TimeSpan.Zero).Single(v => v.DriveLetter == "Z:");
        Assert.AreEqual(@"\\yuzu.local\share\dir", z.NetworkPath);
        Assert.AreEqual(600UL, z.UsedBytes);
    }

    [TestMethod]
    public async Task LowercaseLetterIsNormalizedToUpper()
    {
        using var p = Create([], [("z", Unc)], (l, path) => new(Ready(l, VolumeKind.Network, path), false));
        await p.RefreshForTest();
        Assert.AreEqual("Z:", p.Sample(TimeSpan.Zero).Single().DriveLetter);
    }

    // ---- Win32 エラーコード → 分類（本番と同じ処理を通す）----

    [TestMethod]
    [DataRow(5)] [DataRow(86)] [DataRow(1219)] [DataRow(1244)] [DataRow(1326)]
    [DataRow(1327)] [DataRow(1330)] [DataRow(1331)] [DataRow(1385)] [DataRow(1909)]
    public async Task RawWin32AuthError_IsAuthFailedNotDisconnect_AndLoggedOnce(int error)
    {
        var logs = new ConcurrentQueue<string>();
        using var p = Create(["C:\\"], [("Z", Unc)], logs: logs);
        p.ReadUncVolumeForTest = null;
        p.QueryUncCapacityForTest = _ => Fail(error);
        await p.RefreshForTest();
        await p.RefreshForTest();
        VolumeSnapshot z = p.Sample(TimeSpan.Zero).Single(v => v.DriveLetter == "Z:");
        Assert.IsTrue(z.IsAuthFailed);
        Assert.IsFalse(z.IsReady);
        Assert.AreEqual(Unc, z.NetworkPath);
        Assert.IsFalse(p.LastSampleFailed);
        Assert.AreEqual(1, logs.Count);
        StringAssert.Contains(logs.Single(), $"Win32={error}");
        if (error == 5)
        {
            StringAssert.Contains(logs.Single(), "アクセス拒否");
            StringAssert.Contains(logs.Single(), "原因は特定できない");
        }
    }

    [TestMethod]
    [DataRow(53)] [DataRow(64)] [DataRow(67)] [DataRow(1231)] [DataRow(1225)] [DataRow(1226)] [DataRow(1229)] [DataRow(1233)] [DataRow(1234)]
    public async Task RawWin32ConnectionError_IsPublishedAsDisconnected(int error)
    {
        using var p = Create(["C:\\"], [("Z", Unc)]);
        p.ReadUncVolumeForTest = null;
        p.QueryUncCapacityForTest = _ => Fail(error);
        await p.RefreshForTest();
        VolumeSnapshot z = p.Sample(TimeSpan.Zero).Single(v => v.DriveLetter == "Z:");
        Assert.IsFalse(z.IsReady);
        Assert.IsFalse(z.IsAuthFailed);
        Assert.IsFalse(p.LastSampleFailed);
    }

    [TestMethod]
    public async Task RawWin32ConnectionError_OverridesPreviouslyReadyCache()
    {
        using var p = Create(["C:\\"], [("Z", Unc)]);
        p.ReadUncVolumeForTest = null;
        p.QueryUncCapacityForTest = _ => new(true, 1000, 400, 0);
        await p.RefreshForTest();
        Assert.IsTrue(p.Sample(TimeSpan.Zero).Single(v => v.DriveLetter == "Z:").IsReady);
        p.QueryUncCapacityForTest = _ => Fail(1225);
        await p.RefreshForTest();
        Assert.IsFalse(p.Sample(TimeSpan.Zero).Single(v => v.DriveLetter == "Z:").IsReady);
    }

    [TestMethod]
    public async Task RawWin32UnknownError_KeepsPreviousCache_AndSignalsFailure()
    {
        using var p = Create(["C:\\"], [("Z", Unc)]);
        p.ReadUncVolumeForTest = null;
        p.QueryUncCapacityForTest = _ => new(true, 1000, 400, 0);
        await p.RefreshForTest();
        p.QueryUncCapacityForTest = _ => Fail(31);
        await p.RefreshForTest();
        Assert.IsTrue(p.Sample(TimeSpan.Zero).Single(v => v.DriveLetter == "Z:").IsReady);
        Assert.IsTrue(p.LastSampleFailed);
    }

    [TestMethod]
    [DataRow(1225)] [DataRow(1226)] [DataRow(1234)] [DataRow(53)]
    public void ConnectionErrors_AreDisconnectForAllNetworkVolumes(int error) =>
        Assert.IsTrue(VolumeProvider.IsExpectedNotReady(VolumeKind.Network, error));

    [TestMethod]
    [DataRow(5, true)] [DataRow(86, true)] [DataRow(1219, true)] [DataRow(1244, true)] [DataRow(1326, true)]
    [DataRow(1327, true)] [DataRow(1330, true)] [DataRow(1331, true)] [DataRow(1385, true)] [DataRow(1909, true)]
    [DataRow(53, false)] [DataRow(67, false)] [DataRow(1231, false)] [DataRow(1225, false)] [DataRow(0, false)]
    public void AuthenticationErrorClassification(int error, bool expected) =>
        Assert.AreEqual(expected, VolumeProvider.IsAuthenticationError(error));

    // ---- ログと状態の失効 ----

    [TestMethod]
    public async Task AuthFailureLog_FiresAgainAfterRecovery()
    {
        var logs = new ConcurrentQueue<string>();
        bool fail = true;
        using var p = Create(["C:\\"], [("Z", Unc)], logs: logs);
        p.ReadUncVolumeForTest = null;
        p.QueryUncCapacityForTest = _ => fail ? Fail(1326) : new(true, 1000, 400, 0);
        await p.RefreshForTest();
        fail = false; await p.RefreshForTest();
        fail = true; await p.RefreshForTest();
        Assert.AreEqual(2, logs.Count);
    }

    [TestMethod]
    public async Task ChangedTarget_DiscardsCacheAndLogState()
    {
        var logs = new ConcurrentQueue<string>();
        string target = @"\\old\share";
        VolumeProvider.UncCapacity result = new(true, 1000, 400, 0);
        var mappings = new (string, string?)[] { ("Z", target) };
        using var p = new VolumeProvider(logs.Enqueue, true)
        {
            ReadDriveNamesForTest = () => ["C:\\"],
            ReadPersistentMappingsForTest = () => mappings,
        };
        p.ReadVolumeForTest = n => new(Ready(n.TrimEnd((char)92), VolumeKind.Fixed), false);
        p.QueryUncCapacityForTest = _ => result;
        await p.RefreshForTest();
        Assert.AreEqual(@"\\old\share", p.Sample(TimeSpan.Zero).Single(v => v.DriveLetter == "Z:").NetworkPath);

        // 新しい接続先が不明なエラー（取得失敗）のとき、旧共有の容量を引き継がない。
        mappings = [("Z", @"\\new\share")];
        result = Fail(31);
        await p.RefreshForTest();
        Assert.IsFalse(p.Sample(TimeSpan.Zero).Any(v => v.DriveLetter == "Z:"));

        // 認証失敗のログ状態も接続先ごとに分かれる。
        result = Fail(1326);
        await p.RefreshForTest();
        mappings = [("Z", @"\\other\share")];
        await p.RefreshForTest();
        Assert.AreEqual(2, logs.Count);
    }

    [TestMethod]
    public async Task RemovedMapping_ResetsLogState_EvenWhenEnumerationBecomesEmpty()
    {
        var logs = new ConcurrentQueue<string>();
        var mappings = new (string, string?)[] { ("Z", Unc) };
        string[] drives = [];
        using var p = new VolumeProvider(logs.Enqueue, true)
        {
            ReadDriveNamesForTest = () => drives,
            ReadPersistentMappingsForTest = () => mappings,
            QueryUncCapacityForTest = _ => Fail(1326),
        };
        await p.RefreshForTest();
        mappings = [];
        await p.RefreshForTest();   // 列挙も補完も空になった回
        Assert.AreEqual(0, p.Sample(TimeSpan.Zero).Count);
        mappings = [("Z", Unc)];
        await p.RefreshForTest();
        Assert.AreEqual(2, logs.Count, "状態を捨てたので、再び現れた認証失敗はもう一度記録される。");
    }

    [TestMethod]
    public async Task ResultCompletingAfterDispose_DoesNotLogOrPublish()
    {
        var logs = new ConcurrentQueue<string>();
        using var release = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        var p = Create(["C:\\"], [("Z", Unc)], logs: logs);
        p.ReadUncVolumeForTest = (l, path) =>
        {
            started.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            return new(new VolumeSnapshot { DriveLetter = l, Kind = VolumeKind.Network, NetworkPath = path, IsAuthFailed = true }, false, 1326);
        };
        p.Initialize();   // 本番と同じく、Dispose で取り消される更新を起動する。
        Assert.IsTrue(started.Wait(TimeSpan.FromSeconds(5)));
        p.Dispose();
        release.Set();
        await Task.Delay(300);
        Assert.AreEqual(0, logs.Count);
        Assert.AreEqual(0, p.Sample(TimeSpan.Zero).Count);
    }

    // ---- 遅い UNC が他のドライブを止めない ----

    [TestMethod]
    public async Task SlowUnc_DoesNotHoldBackOtherDrives_InSameRound_AndNextRoundRefetches()
    {
        using var uncRelease = new ManualResetEventSlim();
        using var slowLocalRelease = new ManualResetEventSlim();
        int uncCalls = 0, cReads = 0;
        var p = new VolumeProvider(null, true)
        {
            ReadDriveNamesForTest = () => ["C:\\", "D:\\"],
            ReadPersistentMappingsForTest = () => [("Z", Unc)],
            PublishIntervalForTest = TimeSpan.FromMilliseconds(10),
            UncGraceForTest = TimeSpan.FromSeconds(30),
        };
        using var _ = p;
        p.ReadVolumeForTest = name =>
        {
            string letter = name.TrimEnd((char)92);
            if (letter == "C:") Interlocked.Increment(ref cReads);
            if (letter == "D:") slowLocalRelease.Wait(TimeSpan.FromSeconds(10));
            return new(Ready(letter, VolumeKind.Fixed), false);
        };
        p.ReadUncVolumeForTest = (l, path) =>
        {
            Interlocked.Increment(ref uncCalls);
            uncRelease.Wait(TimeSpan.FromSeconds(10));
            return new(Ready(l, VolumeKind.Network, path), false);
        };

        // 同じ回: C: は最初の結果として公開され、D: の完了も、更新の終了を待たず一定間隔で公開される。
        Task round1 = p.RefreshForTest();
        await WaitUntil(() => p.Sample(TimeSpan.Zero).Any(v => v.DriveLetter == "C:"));
        slowLocalRelease.Set();
        await WaitUntil(() => p.Sample(TimeSpan.Zero).Any(v => v.DriveLetter == "D:"));
        Assert.IsFalse(round1.IsCompleted, "UNC がまだ進行中のため、更新は終わっていない。");
        Assert.IsFalse(p.Sample(TimeSpan.Zero).Any(v => v.DriveLetter == "Z:"));

        // UNC が終われば、同じ回のうちに取り込まれる（次の回の取り直しは次のテストで確認する）。
        Assert.AreEqual(1, Volatile.Read(ref uncCalls));
        uncRelease.Set();
        await round1;
        Assert.IsTrue(p.Sample(TimeSpan.Zero).Any(v => v.DriveLetter == "Z:" && v.IsReady));
        Assert.AreEqual(1, Volatile.Read(ref uncCalls));
        Assert.IsTrue(Volatile.Read(ref cReads) >= 1);
    }

    [TestMethod]
    public async Task InFlightUnc_IsNotRestartedByNextRound_WhileOtherDrivesAreRefetched()
    {
        using var uncRelease = new ManualResetEventSlim();
        int uncCalls = 0, cReads = 0;
        using var p = new VolumeProvider(null, true)
        {
            ReadDriveNamesForTest = () => ["C:\\"],
            ReadPersistentMappingsForTest = () => [("Z", Unc)],
            PublishIntervalForTest = TimeSpan.FromMilliseconds(10),
            UncGraceForTest = TimeSpan.FromMilliseconds(40),
        };
        p.ReadVolumeForTest = name => { Interlocked.Increment(ref cReads); return new(Ready(name.TrimEnd((char)92), VolumeKind.Fixed), false); };
        p.ReadUncVolumeForTest = (l, path) =>
        {
            Interlocked.Increment(ref uncCalls);
            uncRelease.Wait(TimeSpan.FromSeconds(10));
            return new(Ready(l, VolumeKind.Network, path), false);
        };

        await p.RefreshForTest();   // 猶予で打ち切られ、UNC は持ち越し。ローカルは公開済み。
        Assert.AreEqual("C:", p.Sample(TimeSpan.Zero).Single().DriveLetter);
        await p.RefreshForTest();   // 次の回: C: は取り直し、UNC は起動し直さない。
        Assert.AreEqual(2, Volatile.Read(ref cReads));
        Assert.AreEqual(1, Volatile.Read(ref uncCalls));

        uncRelease.Set();
        await p.RefreshForTest();   // 持ち越した UNC の結果をここで取り込む。
        Assert.IsTrue(p.Sample(TimeSpan.Zero).Any(v => v.DriveLetter == "Z:" && v.IsReady));
        Assert.AreEqual(1, Volatile.Read(ref uncCalls));
        await p.RefreshForTest();   // 取り込み済みなので、ここで初めて起動し直す。
        Assert.AreEqual(2, Volatile.Read(ref uncCalls));
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (int i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(condition(), "条件が時間内に満たされなかった。");
    }
}
