using System.Collections.Concurrent;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Core.Alerts;
using Monitor.Core.Models;
using Monitor.Windows.Providers;

namespace Monitor.App.Tests;

[TestClass]
public sealed class B25ElevatedNetworkDriveTests
{
    private const string Unc = @"\\yuzu.local\share";

    private static VolumeSnapshot Ready(string letter, VolumeKind kind, string? path = null) => new()
    {
        DriveLetter = letter, Kind = kind, NetworkPath = path, IsReady = true, TotalBytes = 1000, UsedBytes = 250, FreeBytes = 750, UsedPercent = 25,
    };

    private static VolumeProvider Create(string[] drives, (string, string?)[] mappings, Func<string, string, VolumeProvider.VolumeReadResult> unc,
        ConcurrentQueue<string>? logs = null)
    {
        var p = new VolumeProvider(logs is null ? null : logs.Enqueue)
        {
            ReadDriveNamesForTest = () => drives,
            ReadPersistentMappingsForTest = () => mappings,
            ReadUncVolumeForTest = unc,
        };
        p.ReadVolumeForTest = name => new(Ready(name.TrimEnd((char)92), VolumeKind.Fixed), false);
        return p;
    }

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
    public async Task LetterAlreadyVisible_IsNotDuplicatedOrReadViaUnc()
    {
        int uncCalls = 0;
        using var p = Create(["C:\\", "Z:\\"], [("Z", Unc)], (l, path) => { Interlocked.Increment(ref uncCalls); return new(Ready(l, VolumeKind.Network, path), false); });
        await p.RefreshForTest();
        Assert.AreEqual(1, p.Sample(TimeSpan.Zero).Count(v => v.DriveLetter == "Z:"));
        Assert.AreEqual(0, uncCalls);
    }

    [TestMethod]
    public async Task AuthFailure_IsNotDisconnectAlert_AndLogsOnlyOnce()
    {
        var logs = new ConcurrentQueue<string>();
        var notReady = new VolumeSnapshot { DriveLetter = "Z:", Kind = VolumeKind.Network, NetworkPath = Unc, IsReady = false, IsAuthFailed = true };
        using var p = Create(["C:\\"], [("Z", Unc)], (_, _) => new(notReady, false, 1326), logs);
        await p.RefreshForTest();
        await p.RefreshForTest();
        VolumeSnapshot z = p.Sample(TimeSpan.Zero).Single(v => v.DriveLetter == "Z:");
        Assert.IsTrue(z.IsAuthFailed);
        Assert.IsFalse(z.IsReady);
        Assert.IsFalse(p.LastSampleFailed);
        Assert.AreEqual(1, logs.Count);
        StringAssert.Contains(logs.Single(), "Win32=1326");
    }

    [TestMethod]
    public async Task AuthFailureLog_FiresAgainAfterRecovery()
    {
        var logs = new ConcurrentQueue<string>();
        bool fail = true;
        using var p = Create(["C:\\"], [("Z", Unc)], (l, path) => fail
            ? new(new VolumeSnapshot { DriveLetter = l, Kind = VolumeKind.Network, NetworkPath = path, IsAuthFailed = true }, false, 5)
            : new(Ready(l, VolumeKind.Network, path), false), logs);
        await p.RefreshForTest();
        fail = false; await p.RefreshForTest();
        fail = true; await p.RefreshForTest();
        Assert.AreEqual(2, logs.Count);
    }

    [TestMethod]
    [DataRow(5, true)] [DataRow(86, true)] [DataRow(1219, true)] [DataRow(1326, true)]
    [DataRow(53, false)] [DataRow(67, false)] [DataRow(1231, false)] [DataRow(64, false)]
    public void AuthenticationErrorClassification(int error, bool expected) =>
        Assert.AreEqual(expected, VolumeProvider.IsAuthenticationError(error));

    [TestMethod]
    public void DisconnectedSupplementedDrive_StillAlertsAsDisconnected_AuthFailureDoesNot()
    {
        // 不通(53 など)は IsAuthFailed=false の IsReady=false → 既存どおり切断の警告。
        Assert.AreEqual(AlertLevel.Caution, AlertEvaluator.NetworkDriveDisconnected(false));
        Assert.IsTrue(VolumeProvider.IsExpectedNotReady(VolumeKind.Network, 53));
        Assert.IsFalse(VolumeProvider.IsAuthenticationError(53));
    }

    [TestMethod]
    public async Task UnreachableSupplementedDrive_IsNotReadyWithoutAuthFlag()
    {
        var down = new VolumeSnapshot { DriveLetter = "Z:", Kind = VolumeKind.Network, NetworkPath = Unc, IsReady = false };
        using var p = Create(["C:\\"], [("Z", Unc)], (_, _) => new(down, false, 53));
        await p.RefreshForTest();
        VolumeSnapshot z = p.Sample(TimeSpan.Zero).Single(v => v.DriveLetter == "Z:");
        Assert.IsFalse(z.IsReady);
        Assert.IsFalse(z.IsAuthFailed);
    }

    [TestMethod]
    public async Task RegistryReadThrows_OtherDrivesStillRefresh()
    {
        using var p = new VolumeProvider
        {
            ReadDriveNamesForTest = () => ["C:\\"],
            ReadPersistentMappingsForTest = () => throw new InvalidOperationException("registry"),
        };
        p.ReadVolumeForTest = n => new(Ready(n.TrimEnd((char)92), VolumeKind.Fixed), false);
        await p.RefreshForTest();
        Assert.AreEqual("C:", p.Sample(TimeSpan.Zero).Single().DriveLetter);
        Assert.IsFalse(p.LastSampleFailed);
    }

    [TestMethod]
    [DataRow("Z", null)] [DataRow("Z", "")] [DataRow("Z", "   ")] [DataRow("Z", "not-unc")] [DataRow("Z", @"\\")]
    [DataRow("Z", @"\\\x")] [DataRow("", Unc)] [DataRow(null, Unc)] [DataRow("ZZ", Unc)] [DataRow("1", Unc)]
    public async Task InvalidMapping_IsIgnoredWithoutThrowing(string? letter, string? path)
    {
        using var p = Create(["C:\\"], [(letter!, path)], (l, pa) => new(Ready(l, VolumeKind.Network, pa), false));
        await p.RefreshForTest();
        Assert.AreEqual(1, p.Sample(TimeSpan.Zero).Count);
        Assert.IsFalse(p.LastSampleFailed);
    }

    [TestMethod]
    public async Task LowercaseLetterIsNormalized()
    {
        using var p = Create([], [("z", Unc)], (l, path) => new(Ready(l, VolumeKind.Network, path), false));
        await p.RefreshForTest();
        Assert.AreEqual("Z:", p.Sample(TimeSpan.Zero).Single().DriveLetter);
    }
}
