using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Core.Models;
using Monitor.Core.SensorHost;

namespace Monitor.Core.Tests;

/// <summary>B-19 の段階 1: センサー ホストとの通信の符号化と復号。</summary>
[TestClass]
public sealed class ThermalWireTests
{
    private readonly byte[] _buffer = new byte[ThermalWire.BufferSize];

    private static ThermalSnapshot Sample(double cpu = 55.5) => new()
    {
        IsElevated = true,
        IsAvailable = true,
        Source = "LibreHardwareMonitor",
        CpuPackageTemperatureC = cpu,
        CpuPackagePowerWatts = 42.25,
        MotherboardTemperatureC = null,
        VrmTemperatureC = 61,
        CpuCoreTemperatures = [new("Core #1", 50), new("Core #2", 51)],
        Fans = [new("Fan #1", 1200)],
        OtherTemperatures = [new("Temperature #3", 40)],
        StorageTemperatures = [new("WD Blue SN580", 38)],
    };

    private ReadOnlySpan<byte> Payload(int frameLength)
    {
        Assert.IsTrue(frameLength >= ThermalWire.HeaderSize, "フレームが書けていない");
        Assert.IsTrue(ThermalWire.TryReadHeader(_buffer, out int length, out _));
        Assert.AreEqual(frameLength - ThermalWire.HeaderSize, length);
        return _buffer.AsSpan(ThermalWire.HeaderSize, length);
    }

    /// <summary>ホストの表を UI の表へ送る（必要なら複数フレーム）。</summary>
    private void Sync(SensorNameTable table, SensorNameList list)
    {
        while (table.HasPending)
        {
            int frame = ThermalWire.EncodeNames(_buffer, table.Version, table.Names, table.PendingStart, out int encoded);
            Assert.IsTrue(encoded > 0);
            Assert.IsTrue(list.TryApply(Payload(frame)));
            table.MarkSent(encoded);
        }
    }

    // ================= ヘッダー =================

    [TestMethod]
    public void Header_RoundTrip_AndRejectsBadValues()
    {
        ThermalWire.WriteHeader(_buffer, ThermalWire.MaxPayload, WireMessageType.ThermalSample);
        Assert.IsTrue(ThermalWire.TryReadHeader(_buffer, out int length, out WireMessageType type));
        Assert.AreEqual(ThermalWire.MaxPayload, length);
        Assert.AreEqual(WireMessageType.ThermalSample, type);

        // 上限を 1 バイト超える。
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer, ThermalWire.MaxPayload + 1);
        Assert.IsFalse(ThermalWire.TryReadHeader(_buffer, out _, out _));

        // 予約が 0 でない。
        ThermalWire.WriteHeader(_buffer, 4, WireMessageType.Log);
        _buffer[6] = 1;
        Assert.IsFalse(ThermalWire.TryReadHeader(_buffer, out _, out _));

        // 未知の種別。
        ThermalWire.WriteHeader(_buffer, 4, WireMessageType.Log);
        BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(4), 99);
        Assert.IsFalse(ThermalWire.TryReadHeader(_buffer, out _, out _));
        BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(4), 0);
        Assert.IsFalse(ThermalWire.TryReadHeader(_buffer, out _, out _));

        // 途中で切れたヘッダー。
        Assert.IsFalse(ThermalWire.TryReadHeader(_buffer.AsSpan(0, 7), out _, out _));
    }

    // ================= Hello =================

    [TestMethod]
    public void Hello_RoundTrip_AndMatchesOnlyTheSameBuild()
    {
        var build = Guid.NewGuid();
        int frame = ThermalWire.EncodeHello(_buffer, WireRole.SensorHost, 1234, build, "0.2.0");
        Assert.IsTrue(ThermalWire.TryDecodeHello(Payload(frame), out HelloMessage hello));
        Assert.AreEqual(ThermalWire.Magic, hello.Magic);
        Assert.AreEqual(ThermalWire.ProtocolVersion, hello.ProtocolVersion);
        Assert.AreEqual(WireRole.SensorHost, hello.Role);
        Assert.AreEqual(1234, hello.ProcessId);
        Assert.AreEqual(build, hello.BuildId);
        Assert.AreEqual("0.2.0", hello.Version);

        var expected = new HelloMessage(ThermalWire.Magic, ThermalWire.ProtocolVersion, WireRole.Ui, 1, build, "x");
        Assert.IsTrue(hello.Matches(expected));
        Assert.IsFalse(hello.Matches(expected with { BuildId = Guid.NewGuid() }));
        Assert.IsFalse(hello.Matches(expected with { ProtocolVersion = 2 }));
        Assert.IsFalse(hello.Matches(expected with { Magic = 0 }));
    }

    [TestMethod]
    public void Hello_TruncatedOrTrailingBytes_AreRejected()
    {
        int frame = ThermalWire.EncodeHello(_buffer, WireRole.Ui, 1, Guid.NewGuid(), "v");
        ReadOnlySpan<byte> payload = Payload(frame);
        Assert.IsFalse(ThermalWire.TryDecodeHello(payload[..^1], out _));
        byte[] longer = new byte[payload.Length + 1];
        payload.CopyTo(longer);
        Assert.IsFalse(ThermalWire.TryDecodeHello(longer, out _));

        // 未知の役割。
        byte[] badRole = payload.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(badRole.AsSpan(6), 9);
        Assert.IsFalse(ThermalWire.TryDecodeHello(badRole, out _));
    }

    // ================= Configure =================

    [TestMethod]
    public void Configure_RoundTrip()
    {
        var aliases = new Dictionary<string, string> { ["Temperature #3"] = "VRM", ["Temperature #1"] = "System" };
        var hidden = new List<string> { "Temperature #5", "/lpc/nct6798d/0/temperature/6" };
        int frame = ThermalWire.EncodeConfigure(_buffer, aliases, hidden, out int dropped);
        Assert.AreEqual(0, dropped);
        Assert.IsTrue(ThermalWire.TryDecodeConfigure(Payload(frame), out Dictionary<string, string> a, out List<string> h));
        CollectionAssert.AreEquivalent(aliases.ToList(), a.ToList());
        CollectionAssert.AreEqual(hidden, h);
    }

    [TestMethod]
    public void Configure_OverLimits_AreDroppedOnEncode_AndRejectedOnDecode()
    {
        var aliases = new Dictionary<string, string>();
        for (int i = 0; i < ThermalWire.MaxAliases + 3; i++)
        {
            aliases["k" + i] = "v";
        }

        aliases["long"] = new string('x', ThermalWire.MaxStringChars + 1);
        var hidden = Enumerable.Range(0, ThermalWire.MaxHiddenSensors + 2).Select(i => "h" + i).ToList();
        int frame = ThermalWire.EncodeConfigure(_buffer, aliases, hidden, out int dropped);
        Assert.AreEqual(3 + 1 + 2, dropped);
        Assert.IsTrue(ThermalWire.TryDecodeConfigure(Payload(frame), out Dictionary<string, string> a, out List<string> h));
        Assert.AreEqual(ThermalWire.MaxAliases, a.Count);
        Assert.AreEqual(ThermalWire.MaxHiddenSensors, h.Count);

        // 件数が上限を超えたペイロードは拒否する。
        byte[] tooMany = new byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(tooMany, ThermalWire.MaxAliases + 1);
        Assert.IsFalse(ThermalWire.TryDecodeConfigure(tooMany, out _, out _));

        // 文字列の長さが上限を超える。
        byte[] longString = new byte[2 + 2 + (ThermalWire.MaxStringChars + 1) * 2];
        BinaryPrimitives.WriteUInt16LittleEndian(longString, 1);
        BinaryPrimitives.WriteUInt16LittleEndian(longString.AsSpan(2), ThermalWire.MaxStringChars + 1);
        Assert.IsFalse(ThermalWire.TryDecodeConfigure(longString, out _, out _));

        // 途中で切れた。
        frame = ThermalWire.EncodeConfigure(_buffer, new Dictionary<string, string> { ["a"] = "b" }, ["c"], out _);
        Assert.IsFalse(ThermalWire.TryDecodeConfigure(Payload(frame)[..^1], out _, out _));
    }

    [TestMethod]
    public void Configure_AliasesExceedingFrameLimit_AreDroppedByEncodedSize()
    {
        // 256 組 x (256 + 256 文字) x 2 バイトは 64 KiB を超える。
        var aliases = new Dictionary<string, string>();
        for (int i = 0; i < ThermalWire.MaxAliases; i++)
        {
            aliases[i.ToString("D3") + new string('k', ThermalWire.MaxStringChars - 3)] = new string('v', ThermalWire.MaxStringChars);
        }

        var hidden = Enumerable.Range(0, ThermalWire.MaxHiddenSensors).Select(i => i.ToString("D3") + new string('h', ThermalWire.MaxStringChars - 3)).ToList();
        int frame = ThermalWire.EncodeConfigure(_buffer, aliases, hidden, out int dropped);
        Assert.IsTrue(frame > 0, "フレームに収まる分だけ送る");
        Assert.IsTrue(dropped > 0);
        Assert.IsTrue(ThermalWire.TryDecodeConfigure(Payload(frame), out Dictionary<string, string> a, out List<string> h));
        Assert.IsTrue(a.Count < ThermalWire.MaxAliases);
        Assert.AreEqual(ThermalWire.MaxAliases + ThermalWire.MaxHiddenSensors, a.Count + h.Count + dropped);
    }

    // ================= Names / ThermalSample =================

    [TestMethod]
    public void ThermalSample_RoundTrip_UsesTheNameTable()
    {
        var table = new SensorNameTable();
        var list = new SensorNameList();
        ThermalSnapshot source = Sample();
        Assert.IsTrue(table.Register(source));
        Sync(table, list);

        int frame = ThermalWire.EncodeThermalSample(_buffer, 7, ThermalSampleFlags.IsAvailable | ThermalSampleFlags.IsElevated, source, table);
        Assert.IsTrue(ThermalWire.TryDecodeThermalSample(Payload(frame), list, out ThermalSampleHeader header, out ThermalSnapshot? decoded));
        Assert.AreEqual(7u, header.Sequence);
        Assert.IsNotNull(decoded);
        Assert.IsTrue(decoded.IsAvailable);
        Assert.IsTrue(decoded.IsElevated);
        Assert.AreEqual(ThermalWire.RemoteSource, decoded.Source);
        Assert.AreEqual(55.5, decoded.CpuPackageTemperatureC!.Value, 1e-4);
        Assert.AreEqual(42.25, decoded.CpuPackagePowerWatts!.Value, 1e-4);
        Assert.IsNull(decoded.MotherboardTemperatureC, "null は NaN で送り、null に戻る");
        Assert.AreEqual(61, decoded.VrmTemperatureC!.Value, 1e-4);
        CollectionAssert.AreEqual(source.CpuCoreTemperatures.ToArray(), decoded.CpuCoreTemperatures.ToArray());
        CollectionAssert.AreEqual(source.Fans.ToArray(), decoded.Fans.ToArray());
        CollectionAssert.AreEqual(source.OtherTemperatures.ToArray(), decoded.OtherTemperatures.ToArray());
        CollectionAssert.AreEqual(source.StorageTemperatures.ToArray(), decoded.StorageTemperatures.ToArray());
        // 名前は表の文字列を使い回す。
        Assert.AreSame(list[0], decoded.CpuCoreTemperatures[0].Name);
    }

    [TestMethod]
    public void ThermalSample_NewNamesAreAppended_AndOldNamesAreNotResent()
    {
        var table = new SensorNameTable();
        var list = new SensorNameList();
        Assert.IsTrue(table.Register(Sample()));
        Sync(table, list);
        Assert.IsFalse(table.Register(Sample(60)), "同じ名前なら表は変わらない");
        Assert.IsFalse(table.HasPending);

        ThermalSnapshot more = Sample() with { Fans = [new("Fan #1", 1200), new("Fan #2", 800)] };
        Assert.IsTrue(table.Register(more));
        Assert.AreEqual(5, table.PendingStart);
        Sync(table, list);
        Assert.AreEqual(6, list.Count);
        Assert.AreEqual("Fan #2", list[5]);
    }

    [TestMethod]
    public void ThermalSample_NaNAndInfinity_BecomeNull_AndNonFiniteReadingsAreNotSent()
    {
        var table = new SensorNameTable();
        var list = new SensorNameList();
        ThermalSnapshot source = Sample() with
        {
            CpuPackageTemperatureC = double.NaN,
            CpuPackagePowerWatts = double.PositiveInfinity,
            Fans = [new("Fan #1", double.NaN), new("Fan #2", 900)],
        };
        table.Register(source);
        Sync(table, list);
        int frame = ThermalWire.EncodeThermalSample(_buffer, 1, ThermalSampleFlags.IsAvailable, source, table);
        Assert.IsTrue(ThermalWire.TryDecodeThermalSample(Payload(frame), list, out _, out ThermalSnapshot? decoded));
        Assert.IsNull(decoded!.CpuPackageTemperatureC);
        Assert.IsNull(decoded.CpuPackagePowerWatts);
        Assert.AreEqual(1, decoded.Fans.Count);
        Assert.AreEqual("Fan #2", decoded.Fans[0].Name);
    }

    [TestMethod]
    public void ThermalSample_IndexOutOfTable_OrVersionMismatch_IsRejected()
    {
        var table = new SensorNameTable();
        var list = new SensorNameList();
        ThermalSnapshot source = Sample();
        table.Register(source);
        // 表を送らずにサンプルだけ届いた（バージョン違い）。
        int frame = ThermalWire.EncodeThermalSample(_buffer, 1, ThermalSampleFlags.IsAvailable, source, table);
        Assert.IsFalse(ThermalWire.TryDecodeThermalSample(Payload(frame), list, out _, out _));

        Sync(table, list);
        frame = ThermalWire.EncodeThermalSample(_buffer, 2, ThermalSampleFlags.IsAvailable, source, table);
        byte[] payload = Payload(frame).ToArray();
        // 先頭の一覧（コア温度）の最初の番号を表の範囲外にする: 10（先頭）+ 16（値 4 つ）+ 2（件数）。
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(28), 999);
        Assert.IsFalse(ThermalWire.TryDecodeThermalSample(payload, list, out _, out _));

        // 途中で切れた・余計なバイトがある。
        Assert.IsFalse(ThermalWire.TryDecodeThermalSample(Payload(frame)[..^1], list, out _, out _));
        byte[] longer = new byte[Payload(frame).Length + 2];
        Payload(frame).CopyTo(longer);
        Assert.IsFalse(ThermalWire.TryDecodeThermalSample(longer, list, out _, out _));
    }

    [TestMethod]
    public void Names_RejectsGapsAndOverLimit_AndResetsAtZero()
    {
        var list = new SensorNameList();
        string[] names = ["a", "b", "c"];
        int frame = ThermalWire.EncodeNames(_buffer, 1, names, 0, out int encoded);
        Assert.AreEqual(3, encoded);
        Assert.IsTrue(list.TryApply(Payload(frame)));
        Assert.AreEqual(3, list.Count);

        // 追記の先頭が今の件数と合わない（隙間）。
        frame = ThermalWire.EncodeNames(_buffer, 2, ["a", "b", "c", "d", "e"], 4, out _);
        Assert.IsFalse(list.TryApply(Payload(frame)));
        Assert.AreEqual(3, list.Count, "失敗したら表を変えない");

        // 0 からなら作り直す。
        frame = ThermalWire.EncodeNames(_buffer, 3, ["x"], 0, out _);
        Assert.IsTrue(list.TryApply(Payload(frame)));
        Assert.AreEqual(1, list.Count);
        Assert.AreEqual("x", list[0]);
        Assert.AreEqual(3u, list.Version);

        // 上限を超える件数。
        byte[] tooMany = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(tooMany.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(tooMany.AsSpan(6), ThermalWire.MaxNames);
        Assert.IsFalse(list.TryApply(tooMany));
    }

    [TestMethod]
    public void NameTable_OverMaxNames_IsRebuilt()
    {
        var table = new SensorNameTable();
        var list = new SensorNameList();
        ThermalSnapshot first = Sample() with { Fans = Enumerable.Range(0, ThermalWire.MaxNames - 10).Select(i => new SensorReading("F" + i, 1)).ToArray() };
        table.Register(first);
        Sync(table, list);
        ThermalSnapshot second = Sample() with { Fans = Enumerable.Range(0, 20).Select(i => new SensorReading("G" + i, 1)).ToArray() };
        Assert.IsTrue(table.Register(second));
        Assert.AreEqual(0, table.PendingStart, "作り直したら 0 から送る");
        Sync(table, list);
        Assert.AreEqual(table.Count, list.Count);
        int frame = ThermalWire.EncodeThermalSample(_buffer, 3, ThermalSampleFlags.IsAvailable, second, table);
        Assert.IsTrue(ThermalWire.TryDecodeThermalSample(Payload(frame), list, out _, out ThermalSnapshot? decoded));
        Assert.AreEqual(20, decoded!.Fans.Count);
    }

    [TestMethod]
    public void Names_LongTable_IsSplitIntoFramesThatFit()
    {
        var table = new SensorNameTable();
        var list = new SensorNameList();
        string longName = new('n', ThermalWire.MaxStringChars - 5);
        ThermalSnapshot many = Sample() with { Fans = Enumerable.Range(0, 300).Select(i => new SensorReading(longName + i.ToString("D3"), 1)).ToArray() };
        table.Register(many);
        int frames = 0;
        while (table.HasPending)
        {
            int frame = ThermalWire.EncodeNames(_buffer, table.Version, table.Names, table.PendingStart, out int encoded);
            Assert.IsTrue(frame <= ThermalWire.BufferSize);
            Assert.IsTrue(list.TryApply(Payload(frame)));
            table.MarkSent(encoded);
            frames++;
        }

        Assert.IsTrue(frames >= 2, "64 KiB に収まらない表は複数のフレームに分ける");
        Assert.AreEqual(table.Count, list.Count);
    }

    // ================= Status / Log / Goodbye / Shutdown =================

    [TestMethod]
    public void StatusLogGoodbyeShutdown_RoundTrip()
    {
        int frame = ThermalWire.EncodeStatus(_buffer, SensorHostInitState.RetryPending, "running");
        Assert.IsTrue(ThermalWire.TryDecodeStatus(Payload(frame), out SensorHostInitState state, out string pawnIo));
        Assert.AreEqual(SensorHostInitState.RetryPending, state);
        Assert.AreEqual("running", pawnIo);

        frame = ThermalWire.EncodeLog(_buffer, SensorHostLogLevel.Warning, new string('a', ThermalWire.MaxLogChars + 10));
        Assert.IsTrue(ThermalWire.TryDecodeLog(Payload(frame), out SensorHostLogLevel level, out string message));
        Assert.AreEqual(SensorHostLogLevel.Warning, level);
        Assert.AreEqual(ThermalWire.MaxLogChars, message.Length, "4 KiB を超えるログは切り詰める");

        frame = ThermalWire.EncodeGoodbye(_buffer, SensorHostExitCode.VersionMismatch, "ui=0.1 host=0.2");
        Assert.IsTrue(ThermalWire.TryDecodeGoodbye(Payload(frame), out SensorHostExitCode reason, out string detail));
        Assert.AreEqual(SensorHostExitCode.VersionMismatch, reason);
        Assert.AreEqual("ui=0.1 host=0.2", detail);

        frame = ThermalWire.EncodeShutdown(_buffer);
        Assert.AreEqual(ThermalWire.HeaderSize, frame);
        Assert.IsTrue(ThermalWire.TryReadHeader(_buffer, out int length, out WireMessageType type));
        Assert.AreEqual(0, length);
        Assert.AreEqual(WireMessageType.Shutdown, type);

        // 未知の状態・レベルは拒否する。
        byte[] badStatus = [9, 0, 0, 0];
        Assert.IsFalse(ThermalWire.TryDecodeStatus(badStatus, out _, out _));
        byte[] badLog = [9, 0, 0, 0];
        Assert.IsFalse(ThermalWire.TryDecodeLog(badLog, out _, out _));
    }

    // ================= 確保 =================

    /// <summary>名前の表が変わらない間、ホストの <c>ThermalSample</c> の符号化は確保しない。UI の復号は一覧の配列 4 つと
    /// スナップショットだけを確保し、名前の文字列は作らない（今の <c>LhmThermalProvider.SampleCore</c> と同じかそれ以下）。</summary>
    [TestMethod]
    public void ThermalSample_EncodeDoesNotAllocate_DecodeAllocatesOnlyTheSnapshot()
    {
        var table = new SensorNameTable();
        var list = new SensorNameList();
        ThermalSnapshot source = Sample();
        table.Register(source);
        Sync(table, list);
        int frame = 0;

        long encode = Measure(() =>
        {
            table.Register(source);
            frame = ThermalWire.EncodeThermalSample(_buffer, 1, ThermalSampleFlags.IsAvailable, source, table);
        });
        Assert.AreEqual(0, encode, $"符号化で {encode} B/回 確保した");

        byte[] payload = _buffer.AsSpan(ThermalWire.HeaderSize, frame - ThermalWire.HeaderSize).ToArray();
        ThermalSnapshot? decoded = null;
        long decode = Measure(() => ThermalWire.TryDecodeThermalSample(payload, list, out _, out decoded));
        Assert.IsNotNull(decoded);
        // スナップショット（約 100 B）+ 配列 4 つ（各 24 B + 16 B × 件数）。名前の文字列を作れば大きく超える。
        Assert.IsTrue(decode <= 400, $"復号で {decode} B/回 確保した（上限 400 B）");
    }

    private static long Measure(Action action)
    {
        for (int i = 0; i < 10; i++) action();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++) action();
        return (GC.GetAllocatedBytesForCurrentThread() - before) / 100;
    }
}
