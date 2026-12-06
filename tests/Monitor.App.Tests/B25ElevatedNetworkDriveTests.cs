using Monitor.App.Diagnostics;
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
        ConcurrentQueue<string>? logs = null, bool elevated = true, TimeProvider? time = null)
    {
        var p = new VolumeProvider(logs is null ? null : logs.Enqueue, elevated, time)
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
    [DataRow("Z", @"\\bad/name\share")] [DataRow("Z", @"\\server\sh:are")] [DataRow("Z", @"\\ser*ver\share")]
    [DataRow("Z", @"\\server\sh?are")] [DataRow("Z", "\\\\server\\sh\"are")] [DataRow("Z", @"\\server\sh<are")]
    [DataRow("Z", @"\\server\sh>are")] [DataRow("Z", @"\\server\sh|are")] [DataRow("Z", "\\\\server\\sh\u0001are")]
    [DataRow("Z", "\\\\ser\u007fver\\share")]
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
    [DataRow(@"\\server\share\sub\dir", @"\\server\share\")]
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
    [DataRow(53)] [DataRow(64)] [DataRow(67)] [DataRow(1231)] [DataRow(1225)] [DataRow(1226)] [DataRow(1229)] [DataRow(1233)] [DataRow(1234)] [DataRow(1256)]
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
    public async Task RawWin32UnknownError_ShowsUnavailableRow_WithoutFailingProvider()
    {
        var logs = new ConcurrentQueue<string>();
        using var p = Create(["C:\\"], [("Z", Unc)], logs: logs);
        p.ReadUncVolumeForTest = null;
        p.QueryUncCapacityForTest = _ => new(true, 1000, 400, 0);
        await p.RefreshForTest();
        p.QueryUncCapacityForTest = _ => Fail(31);
        await p.RefreshForTest();
        var list = p.Sample(TimeSpan.Zero);
        VolumeSnapshot z = list.Single(v => v.DriveLetter == "Z:");
        Assert.IsFalse(z.IsReady);
        Assert.IsTrue(z.IsAuthFailed);
        Assert.IsTrue(list.Single(v => v.DriveLetter == "C:").IsReady);
        Assert.IsFalse(p.LastSampleFailed);
        StringAssert.Contains(logs.Single(), "Win32=31");
    }

    [TestMethod]
    [DataRow(1225)] [DataRow(1226)] [DataRow(1234)] [DataRow(1256)] [DataRow(53)]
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
        VolumeSnapshot unavailable = p.Sample(TimeSpan.Zero).Single(v => v.DriveLetter == "Z:");
        Assert.IsFalse(unavailable.IsReady);
        Assert.AreEqual(@"\\new\share", unavailable.NetworkPath, "旧共有の容量・パスは引き継がない。");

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

    // ---- 照会の状態管理（時間は TimeProvider、開始と完了はシグナルで制御する）----

    private static readonly TimeSpan SafetyBound = TimeSpan.FromSeconds(20);

    private static void Wait(ManualResetEventSlim signal) => Assert.IsTrue(signal.Wait(SafetyBound), "シグナルが届かなかった。");

    /// <summary>更新を 1 回走らせる。UNC が進行中のまま持ち越される回（uncBlocked）は、ローカルの取り込みを待ってから
    /// 偽の TimeProvider で猶予を経過させる。UNC が完了する回は時間を進めず、完了を待つ。</summary>
    private sealed class Rounds
    {
        private readonly VolumeProvider _p;
        private readonly ManualTimeProvider _time;
        private readonly SemaphoreSlim _merged = new(0);

        public Rounds(VolumeProvider p, ManualTimeProvider time)
        {
            _p = p;
            _time = time;
            p.ResultMergedForTest = _ => _merged.Release();
        }

        public async Task RunAsync(bool uncBlocked)
        {
            while (_merged.CurrentCount > 0) _merged.Wait(0);
            Task round = _p.RefreshForTest();
            if (uncBlocked)
            {
                Assert.IsTrue(await _merged.WaitAsync(SafetyBound), "ローカルの結果が取り込まれなかった。");
                _time.Advance(_p.UncGraceForTest);
            }

            await round;
        }
    }

    private static VolumeProvider.VolumeReadResult UncReady(string l, string path) => new(Ready(l, VolumeKind.Network, path), false);

    [TestMethod]
    public async Task Tick_PublishesCompletedResultsMidRound_WhileUncIsPending()
    {
        var time = new ManualTimeProvider();
        using var dRelease = new ManualResetEventSlim();
        using var uncRelease = new ManualResetEventSlim();
        var merged = new ConcurrentDictionary<string, ManualResetEventSlim>();
        ManualResetEventSlim MergedFor(string letter) => merged.GetOrAdd(letter, _ => new ManualResetEventSlim());
        using var published = new SemaphoreSlim(0);
        using var p = new VolumeProvider(null, true, time)
        {
            ReadDriveNamesForTest = () => ["C:\\", "D:\\"],
            ReadPersistentMappingsForTest = () => [("Z", Unc)],
            ReadUncVolumeForTest = (l, path) => { uncRelease.Wait(SafetyBound); return UncReady(l, path); },
            ResultMergedForTest = l => MergedFor(l).Set(),
            CachePublishedForTest = () => published.Release(),
        };
        p.ReadVolumeForTest = name =>
        {
            string letter = name.TrimEnd((char)92);
            if (letter == "D:") dRelease.Wait(SafetyBound);
            return new(Ready(letter, VolumeKind.Fixed), false);
        };

        Task round = p.RefreshForTest();
        Wait(MergedFor("C:"));
        Assert.IsTrue(p.Sample(TimeSpan.Zero).Any(v => v.DriveLetter == "C:"), "最初の結果はすぐ公開される。");

        dRelease.Set();
        Wait(MergedFor("D:"));
        Assert.IsFalse(p.Sample(TimeSpan.Zero).Any(v => v.DriveLetter == "D:"), "公開間隔内なので、まだ公開されない。");

        while (published.CurrentCount > 0) published.Wait(0);
        time.Advance(p.PublishIntervalForTest);   // tick
        Assert.IsTrue(published.Wait(SafetyBound), "tick で公開されるはず。");
        Assert.IsTrue(p.Sample(TimeSpan.Zero).Any(v => v.DriveLetter == "D:"));
        Assert.IsFalse(round.IsCompleted, "UNC が進行中のため、更新はまだ終わっていない。");

        uncRelease.Set();
        await round;
        Assert.IsTrue(p.Sample(TimeSpan.Zero).Any(v => v.DriveLetter == "Z:" && v.IsReady));
    }

    [TestMethod]
    public async Task DisposeWhileRegistryIsReading_StartsNoUncRead()
    {
        var logs = new ConcurrentQueue<string>();
        int uncCalls = 0;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var p = new VolumeProvider(logs.Enqueue, true)
        {
            ReadDriveNamesForTest = () => ["C:\\"],
            ReadPersistentMappingsForTest = () => { entered.Set(); release.Wait(SafetyBound); return [("Z", Unc)]; },
            ReadUncVolumeForTest = (l, path) => { Interlocked.Increment(ref uncCalls); return UncReady(l, path); },
        };
        p.ReadVolumeForTest = n => new(Ready(n.TrimEnd((char)92), VolumeKind.Fixed), false);
        Task round = Task.Run(() => p.RefreshForTest()); // 同期部分でレジストリを待つため、別スレッドで走らせる
        Wait(entered);
        p.Dispose();
        release.Set();
        await round;
        Assert.AreEqual(0, Volatile.Read(ref uncCalls));
        Assert.AreEqual(0, logs.Count);
        Assert.AreEqual(0, p.Sample(TimeSpan.Zero).Count);
    }

    [TestMethod]
    public async Task ResultCompletingAfterDispose_DoesNotLogOrPublish()
    {
        var logs = new ConcurrentQueue<string>();
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var p = new VolumeProvider(logs.Enqueue, true, new ManualTimeProvider())
        {
            ReadDriveNamesForTest = () => ["C:\\"],
            ReadPersistentMappingsForTest = () => [("Z", Unc)],
            ReadUncVolumeForTest = (l, path) =>
            {
                started.Set();
                release.Wait(SafetyBound);
                return new(new VolumeSnapshot { DriveLetter = l, Kind = VolumeKind.Network, NetworkPath = path, IsAuthFailed = true }, false, 1326);
            },
        };
        p.ReadVolumeForTest = n => new(Ready(n.TrimEnd((char)92), VolumeKind.Fixed), false);
        Task round = p.RefreshForTest();
        Wait(started);
        p.Dispose();
        release.Set();
        await round;
        Assert.AreEqual(0, logs.Count);
        Assert.AreEqual(0, p.Sample(TimeSpan.Zero).Count);
    }

    [TestMethod]
    public async Task SupplementReplacedByVisibleDrive_DropsOldShare_AndPublishesRemovalOnTick()
    {
        var time = new ManualTimeProvider();
        string[] drives = ["C:\\"];
        bool blockLocal = false;
        using var started = new CountdownEvent(2);
        using var release = new ManualResetEventSlim();
        using var published = new SemaphoreSlim(0);
        using var p = new VolumeProvider(null, true, time)
        {
            ReadDriveNamesForTest = () => drives,
            ReadPersistentMappingsForTest = () => [("Z", Unc)],
            ReadUncVolumeForTest = UncReady,
            CachePublishedForTest = () => published.Release(),
        };
        p.ReadVolumeForTest = name =>
        {
            if (blockLocal) { started.Signal(); release.Wait(SafetyBound); }
            return new(Ready(name.TrimEnd((char)92), VolumeKind.Fixed), false);
        };

        var rounds = new Rounds(p, time);
        await rounds.RunAsync(uncBlocked: false);
        Assert.AreEqual(Unc, p.Sample(TimeSpan.Zero).Single(v => v.DriveLetter == "Z:").NetworkPath);

        // Z: が見えるドライブになった。取得が待機中でも、旧共有の行は残らず、tick で除去が公開される。
        drives = ["C:\\", "Z:\\"];
        blockLocal = true;
        time.DrainTimerSignals();
        Task round = p.RefreshForTest();
        Assert.IsTrue(started.Wait(SafetyBound));
        Assert.IsTrue(time.WaitForTimers(2, SafetyBound), "tick と猶予のタイマーが登録されるのを待つ。");
        while (published.CurrentCount > 0) published.Wait(0);
        time.Advance(p.PublishIntervalForTest);
        Assert.IsTrue(published.Wait(SafetyBound), "行を外した差分も tick で公開される。");
        Assert.IsFalse(p.Sample(TimeSpan.Zero).Any(v => v.DriveLetter == "Z:"));
        release.Set();
        await round;
    }

    [TestMethod]
    public async Task InFlightUnc_IsLimitedToOnePerLetter_AndStaleResultIsDiscarded()
    {
        var time = new ManualTimeProvider();
        const string A = @"\\a.local\share";
        const string B = @"\\b.local\share";
        const string C = @"\\c.local\share";
        var calls = new ConcurrentDictionary<string, int>();
        using var gate = new ManualResetEventSlim();
        using var aStarted = new ManualResetEventSlim();
        using var aFinished = new ManualResetEventSlim();
        bool throwRegistry = false;
        string target = A;
        using var p = new VolumeProvider(null, true, time)
        {
            ReadDriveNamesForTest = () => ["C:\\"],
            ReadPersistentMappingsForTest = () => throwRegistry ? throw new InvalidOperationException("registry") : [("Z", target)],
            UncReadCompletedForTest = _ => aFinished.Set(),   // 照会タスク自体の完了後に呼ばれる
            ReadUncVolumeForTest = (l, path) =>
            {
                calls.AddOrUpdate(path, 1, (_, n) => n + 1);
                if (path == A) { aStarted.Set(); gate.Wait(SafetyBound); }
                return UncReady(l, path);
            },
        };
        p.ReadVolumeForTest = n => new(Ready(n.TrimEnd((char)92), VolumeKind.Fixed), false);
        var rounds = new Rounds(p, time);

        await rounds.RunAsync(uncBlocked: true);      // A: 進行中のまま持ち越す
        Wait(aStarted);
        throwRegistry = true;
        await rounds.RunAsync(uncBlocked: true);      // レジストリ読み取り失敗: 消失とは扱わず、起動もしない
        throwRegistry = false;
        target = B;
        await rounds.RunAsync(false);                 // 進行中のあいだにパスが変わっても、新しい照会は起動しない
        target = C;
        await rounds.RunAsync(false);
        Assert.AreEqual(1, calls.Values.Sum(), "文字ごとに同時に 1 本まで。");
        Assert.IsFalse(p.Sample(TimeSpan.Zero).Any(v => v.DriveLetter == "Z:"));

        target = B;
        gate.Set();
        Wait(aFinished);   // タスクが完了してから次の更新を始める
        // A は終わったが現在のパス(B)と一致しないので捨て、次の更新で B の照会を始める。
        for (int i = 0; i < 50 && !p.Sample(TimeSpan.Zero).Any(v => v.DriveLetter == "Z:"); i++)
        {
            await rounds.RunAsync(false);
            Assert.IsFalse(p.Sample(TimeSpan.Zero).Any(v => v.NetworkPath == A), "古いパスの結果は公開しない。");
        }

        Assert.AreEqual(B, p.Sample(TimeSpan.Zero).Single(v => v.DriveLetter == "Z:").NetworkPath);
        Assert.AreEqual(1, calls[A]);
        Assert.AreEqual(1, calls[B]);
    }

    [TestMethod]
    public async Task TrailingBackslashAndCaseChanges_DoNotStartDuplicateReads()
    {
        var time = new ManualTimeProvider();
        int calls = 0;
        using var gate = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        string target = @"\\Srv\Share";
        using var p = new VolumeProvider(null, true, time)
        {
            ReadDriveNamesForTest = () => ["C:\\"],
            ReadPersistentMappingsForTest = () => [("Z", target)],
            ReadUncVolumeForTest = (l, path) => { Interlocked.Increment(ref calls); started.Set(); gate.Wait(SafetyBound); return UncReady(l, path); },
        };
        p.ReadVolumeForTest = n => new(Ready(n.TrimEnd((char)92), VolumeKind.Fixed), false);
        var rounds = new Rounds(p, time);
        await rounds.RunAsync(uncBlocked: true);
        Wait(started);
        target = @"\\srv\share\";
        await rounds.RunAsync(uncBlocked: true);
        target = @"\\SRV\SHARE\\";
        await rounds.RunAsync(uncBlocked: true);
        Assert.AreEqual(1, Volatile.Read(ref calls));
        gate.Set();
    }

    [TestMethod]
    public async Task DisposeBeforeQueuedUncTaskStarts_CallsNoWin32()
    {
        int calls = 0;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var p = new VolumeProvider(null, true, new ManualTimeProvider())
        {
            ReadDriveNamesForTest = () => ["C:\\"],
            ReadPersistentMappingsForTest = () => [("Z", Unc)],
            ReadUncVolumeForTest = (l, path) => { Interlocked.Increment(ref calls); return UncReady(l, path); },
            UncTaskStartingForTest = () => { entered.Set(); release.Wait(SafetyBound); },
        };
        p.QueryUncCapacityForTest = _ => { Interlocked.Increment(ref calls); return new(true, 1, 0, 0); };
        p.ReadVolumeForTest = n => new(Ready(n.TrimEnd((char)92), VolumeKind.Fixed), false);
        Task round = p.RefreshForTest();
        Wait(entered);          // 照会タスクは開始したが、終了確認の前で止まっている
        p.Dispose();
        release.Set();
        await round;
        Assert.AreEqual(0, Volatile.Read(ref calls));
    }

    [TestMethod]
    public async Task Log_IsWrittenOutsideTheStateLock()
    {
        bool reentered = false;
        VolumeProvider? p = null;
        p = new VolumeProvider(_ => reentered = Task.Run(() => p!.Sample(TimeSpan.Zero)).Wait(TimeSpan.FromSeconds(10)), true)
        {
            ReadDriveNamesForTest = () => ["C:\\"],
            ReadPersistentMappingsForTest = () => [("Z", Unc)],
            QueryUncCapacityForTest = _ => Fail(1326),
        };
        using var _ = p;
        p.ReadVolumeForTest = n => new(Ready(n.TrimEnd((char)92), VolumeKind.Fixed), false);
        await p.RefreshForTest();
        Assert.IsTrue(reentered, "ログの出力中に別スレッドが Sample() できる（ロックを持ったままログを呼ばない）。");
    }

    [TestMethod]
    public async Task Log_IsWrittenAfterTheResultIsPublished_NotDuringTheRefresh()
    {
        // B-26: ログが遅くても、結果の公開は同期ログの完了を待たない。ログの時点で取得不能の行が公開済みであること。
        bool publishedAtLogTime = false;
        VolumeProvider? p = null;
        p = new VolumeProvider(_ => publishedAtLogTime = p!.Sample(TimeSpan.Zero).Any(v => v.DriveLetter == "Z:"), true)
        {
            ReadDriveNamesForTest = () => ["C:\\"],
            ReadPersistentMappingsForTest = () => [("Z", Unc)],
            QueryUncCapacityForTest = _ => Fail(1326),
        };
        using var _ = p;
        p.ReadVolumeForTest = n => new(Ready(n.TrimEnd((char)92), VolumeKind.Fixed), false);
        await p.RefreshForTest();
        Assert.IsTrue(publishedAtLogTime, "ログを書く時点で、結果は公開済み（PublishCache のあとにまとめて書く）。");
    }

    [TestMethod]
    public async Task StalledLogWriter_DoesNotDelayOtherDrivesOrTheNextRefresh()
    {
        // B-26: 本番どおり AppLog.Write を渡し、書き込みスレッドを止めても、公開と次の更新は進む。
        using var release = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        AppLog.BeforeWriteForTest = () => { entered.Set(); release.Wait(TimeSpan.FromSeconds(30)); };
        try
        {
            AppLog.Write("stall the writer");
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(10)));
            using var p = new VolumeProvider(AppLog.Write, true)
            {
                ReadDriveNamesForTest = () => ["C:\\", "D:\\"],
                ReadPersistentMappingsForTest = () => [("Z", Unc)],
                QueryUncCapacityForTest = _ => Fail(1326),
                ReadVolumeForTest = n => new(Ready(n.TrimEnd((char)92), VolumeKind.Fixed), false),
            };
            Task round1 = p.RefreshForTest();
            Assert.IsTrue(round1.Wait(TimeSpan.FromSeconds(10)), "ログの書き込みが止まっていても、更新は終わる。");
            Assert.AreEqual(3, p.Sample(TimeSpan.Zero).Count, "Z: も C: / D: も公開される。");
            Task round2 = p.RefreshForTest();
            Assert.IsTrue(round2.Wait(TimeSpan.FromSeconds(10)), "次の更新も遅れない。");
        }
        finally
        {
            AppLog.BeforeWriteForTest = null;
            release.Set();
            AppLog.Flush(TimeSpan.FromSeconds(10));
        }
    }

    [TestMethod]
    public async Task Dispose_DuringBatchLogging_SkipsTheRemainingLogs()
    {
        var logs = new ConcurrentQueue<string>();
        VolumeProvider? p = null;
        p = new VolumeProvider(m => { logs.Enqueue(m); p!.Dispose(); }, true)
        {
            ReadDriveNamesForTest = () => ["C:\\"],
            ReadPersistentMappingsForTest = () => [("Y", Unc), ("Z", @"\\other\share")],
            QueryUncCapacityForTest = _ => Fail(1326),
            ReadVolumeForTest = n => new(Ready(n.TrimEnd((char)92), VolumeKind.Fixed), false),
        };
        await p.RefreshForTest();
        Assert.AreEqual(1, logs.Count, "1 件目のログ中に Dispose が済んだら、残りは出さない。");
    }

    [TestMethod]
    public async Task SupplementFailure_DoesNotFailProvider_AndOtherDrivesStayVisible()
    {
        var logs = new ConcurrentQueue<string>();
        using var p = Create(["C:\\"], [("Z", Unc)],
            (l, path) => new(new VolumeSnapshot { DriveLetter = l, Kind = VolumeKind.Network, NetworkPath = path }, true, 31), logs);
        await p.RefreshForTest();
        await p.RefreshForTest();
        var list = p.Sample(TimeSpan.Zero);
        Assert.IsFalse(p.LastSampleFailed, "補ったドライブの失敗でプロバイダ全体を失敗にしない。");
        Assert.IsTrue(list.Single(v => v.DriveLetter == "C:").IsReady);
        VolumeSnapshot z = list.Single(v => v.DriveLetter == "Z:");
        Assert.IsFalse(z.IsReady);
        Assert.IsTrue(z.IsAuthFailed, "取得不能の行（切断の警告は出さない）。");
        Assert.AreEqual(1, logs.Count);
        StringAssert.Contains(logs.Single(), "Win32=31");
    }

    [TestMethod]
    public async Task ThrowingUncRead_IsConsumedAndRetriedNextRound()
    {
        var logs = new ConcurrentQueue<string>();
        int calls = 0;
        using var p = Create(["C:\\"], [("Z", Unc)], (l, path) =>
        {
            if (Interlocked.Increment(ref calls) == 1) throw new InvalidOperationException("boom");
            return UncReady(l, path);
        }, logs);
        await p.RefreshForTest();
        VolumeSnapshot z = p.Sample(TimeSpan.Zero).Single(v => v.DriveLetter == "Z:");
        Assert.IsTrue(z.IsAuthFailed);
        Assert.IsFalse(p.LastSampleFailed);
        StringAssert.Contains(logs.Single(), "InvalidOperationException");
        await p.RefreshForTest();
        Assert.AreEqual(2, Volatile.Read(ref calls));
        Assert.IsTrue(p.Sample(TimeSpan.Zero).Single(v => v.DriveLetter == "Z:").IsReady);
    }

    /// <summary>不通の UNC の照会が何回の更新をまたいでも、完了通知は照会 1 本につき 1 回だけ登録し、
    /// 完了後の更新で取り込まれる（B-33 のレビュー指摘: 通知が更新のたびに積み上がる）。</summary>
    [TestMethod]
    public async Task StalledUncRead_RegistersOneCompletionNotification_AcrossRefreshes()
    {
        var time = new ManualTimeProvider();
        using var release = new ManualResetEventSlim();
        using var p = new VolumeProvider(null, true, time)
        {
            ReadDriveNamesForTest = () => ["C:\\"],
            ReadPersistentMappingsForTest = () => [("Z", Unc)],
            ReadUncVolumeForTest = (l, path) => { release.Wait(SafetyBound); return UncReady(l, path); },
        };
        p.ReadVolumeForTest = n => new(Ready(n.TrimEnd((char)92), VolumeKind.Fixed), false);

        var rounds = new Rounds(p, time);
        for (int i = 0; i < 6; i++) await rounds.RunAsync(uncBlocked: true);
        Assert.AreEqual(1, p.UncWatchRegistrationsForTest, "同じ照会に更新ごとの通知を足さない。");
        Assert.IsFalse(p.Sample(TimeSpan.Zero).Any(v => v.DriveLetter == "Z:"));

        release.Set();
        await rounds.RunAsync(uncBlocked: false);
        await rounds.RunAsync(uncBlocked: false);
        Assert.IsTrue(p.Sample(TimeSpan.Zero).Single(v => v.DriveLetter == "Z:").IsReady);
        Assert.IsFalse(p.LastSampleFailed);
    }

    /// <summary>手動で進める TimeProvider（Task.Delay のタイマーを含む）。</summary>
    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly object _gate = new();
        private DateTimeOffset _now = new(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);
        private readonly List<ManualTimer> _timers = [];

        public override DateTimeOffset GetUtcNow() { lock (_gate) return _now; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);
            _created.Release();
            return timer;
        }

        private readonly SemaphoreSlim _created = new(0);

        public void DrainTimerSignals() { while (_created.Wait(0)) { } }

        public bool WaitForTimers(int count, TimeSpan timeout)
        {
            for (int i = 0; i < count; i++)
            {
                if (!_created.Wait(timeout)) return false;
            }

            return true;
        }

        public void Advance(TimeSpan by)
        {
            List<ManualTimer> due;
            lock (_gate)
            {
                _now += by;
                due = _timers.Where(t => t.Due is { } d && d <= _now).ToList();
                foreach (ManualTimer t in due) t.Due = null;
            }

            foreach (ManualTimer t in due) t.Fire();
        }

        private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset? Due { get; set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._gate)
                {
                    Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;
                    if (!owner._timers.Contains(this)) owner._timers.Add(this);
                }

                return true;
            }

            public void Fire() => callback(state);

            public void Dispose() { lock (owner._gate) owner._timers.Remove(this); }

            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
