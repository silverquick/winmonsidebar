using System.Buffers.Binary;
using System.Text;
using Monitor.Core.Models;

namespace Monitor.Core.SensorHost;

/// <summary>センサー ホストとの通信のメッセージの種別（B-19、docs/privilege-separation-design.md §4.2）。</summary>
public enum WireMessageType : ushort
{
    /// <summary>双方。接続時に 1 回。魔法数・プロトコルのバージョン・役割・PID・ビルド ID・表示用のバージョン。</summary>
    Hello = 1,

    /// <summary>UI → ホスト。センサーの別名と非表示の一覧。<see cref="Hello"/> の直後に 1 回。</summary>
    Configure = 2,

    /// <summary>ホスト → UI。センサー名の表（追記のみ）。新しい名前が出たときだけ。</summary>
    Names = 3,

    /// <summary>ホスト → UI。温度・ファン・電力の値（名前は番号）。温度レーンと同じ 5 秒ごと。</summary>
    ThermalSample = 4,

    /// <summary>ホスト → UI。PawnIO の状態と初期化の状態。変わったときだけ。</summary>
    Status = 5,

    /// <summary>ホスト → UI。UI が app.log に書く 1 行。</summary>
    Log = 6,

    /// <summary>UI → ホスト。UI の終了時。</summary>
    Shutdown = 7,

    /// <summary>ホスト → UI。終了の直前に理由を伝える。</summary>
    Goodbye = 8,
}

/// <summary><see cref="WireMessageType.Hello"/> を送った側の役割。</summary>
public enum WireRole : ushort
{
    Ui = 1,
    SensorHost = 2,
}

/// <summary>センサー ホストの終了コード。<see cref="WireMessageType.Goodbye"/> の理由にも使う（§4.4）。</summary>
public enum SensorHostExitCode
{
    Normal = 0,
    InvalidArguments = 2,
    VersionMismatch = 3,
    NotElevated = 4,
    ConnectionFailed = 5,
    ParentExited = 6,
    Watchdog = 7,
    Unexpected = 10,
}

/// <summary>ホストの中の LHM の初期化の状態（<see cref="WireMessageType.Status"/>）。</summary>
public enum SensorHostInitState : ushort
{
    NotInitialized = 0,
    Ready = 1,
    Unsupported = 2,
    RetryPending = 3,
}

/// <summary>ホストのログの重さ（<see cref="WireMessageType.Log"/>）。</summary>
public enum SensorHostLogLevel : ushort
{
    Info = 0,
    Warning = 1,
    Error = 2,
}

/// <summary><see cref="WireMessageType.ThermalSample"/> のフラグ。</summary>
[Flags]
public enum ThermalSampleFlags : ushort
{
    None = 0,
    IsAvailable = 1,
    LastSampleFailed = 2,
    InitializationPending = 4,
    IsElevated = 8,
}

/// <summary><see cref="WireMessageType.Hello"/> の中身。</summary>
public readonly record struct HelloMessage(uint Magic, ushort ProtocolVersion, WireRole Role, int ProcessId, Guid BuildId, string Version)
{
    /// <summary>魔法数・プロトコルのバージョン・ビルド ID が <paramref name="expected"/> と完全に一致するか（§4.5。互換は作らない）。</summary>
    public bool Matches(HelloMessage expected) =>
        Magic == expected.Magic && ProtocolVersion == expected.ProtocolVersion && BuildId == expected.BuildId;
}

/// <summary><see cref="WireMessageType.ThermalSample"/> の先頭（値の一覧より前）。</summary>
public readonly record struct ThermalSampleHeader(uint Sequence, uint NamesVersion, ThermalSampleFlags Flags);

/// <summary>
/// センサー ホストと UI の間のフレームの符号化と復号（B-19 の段階 1）。I/O から切り離した純粋な関数で、OS に依存しない。
/// <para>
/// フレーム = ヘッダー 8 バイト（<c>u32</c> ペイロード長、<c>u16</c> 種別、<c>u16</c> 予約 0。リトル エンディアン）+ ペイロード。
/// ペイロードの上限は <see cref="MaxPayload"/>。文字列は <c>u16</c> の長さ（UTF-16 の文字数）と UTF-16LE の本体。
/// 値は <c>f32</c>（NaN が null）。センサー名は <see cref="WireMessageType.Names"/> で 1 回だけ送り、
/// <see cref="WireMessageType.ThermalSample"/> は名前の番号だけを持つ（サンプルごとに文字列を作らない）。
/// </para>
/// <para>
/// 符号化は呼び出し側のバッファ（両側とも <see cref="BufferSize"/> の配列を 1 つ使い回す）に書き、確保しない。
/// 復号は長さ・件数・番号の範囲を検査し、異常なら <c>false</c> を返す（呼び出し側は切断する）。例外は投げない。
/// </para>
/// </summary>
public static class ThermalWire
{
    public const int HeaderSize = 8;
    public const int MaxPayload = 64 * 1024;
    public const int BufferSize = HeaderSize + MaxPayload;

    /// <summary>名前・別名・非表示などの文字列の上限（UTF-16 の文字数）。</summary>
    public const int MaxStringChars = 256;

    /// <summary>ログの 1 行の上限（UTF-16 の文字数。4 KiB）。</summary>
    public const int MaxLogChars = 2048;

    public const int MaxAliases = 256;
    public const int MaxHiddenSensors = 128;

    /// <summary>名前の表の上限。超えたらホストが表を作り直す（実際には起こらない想定）。</summary>
    public const int MaxNames = 1024;

    /// <summary>1 つの一覧（コア・ファン・その他・ストレージ）の件数の上限。</summary>
    public const int MaxReadingsPerList = MaxNames;

    /// <summary>"WMSH"（リトル エンディアンで読んだ値）。</summary>
    public const uint Magic = 'W' | ('M' << 8) | ('S' << 16) | ((uint)'H' << 24);

    public const ushort ProtocolVersion = 1;

    /// <summary>UI 側の値の出どころ（<see cref="ThermalSnapshot.Source"/>）。</summary>
    public const string RemoteSource = "LibreHardwareMonitor (sensor host)";

    private const int BuildIdSize = 16;

    // ================= ヘッダー =================

    /// <summary>ヘッダーを書く。<paramref name="payloadLength"/> は 0〜<see cref="MaxPayload"/>。</summary>
    public static void WriteHeader(Span<byte> destination, int payloadLength, WireMessageType type)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(destination, (uint)payloadLength);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[4..], (ushort)type);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[6..], 0);
    }

    /// <summary>ヘッダーを読む。長さが上限を超える・予約が 0 でない・種別が未知なら <c>false</c>（即座に切断する）。</summary>
    public static bool TryReadHeader(ReadOnlySpan<byte> source, out int payloadLength, out WireMessageType type)
    {
        payloadLength = 0;
        type = 0;
        if (source.Length < HeaderSize)
        {
            return false;
        }

        uint length = BinaryPrimitives.ReadUInt32LittleEndian(source);
        ushort rawType = BinaryPrimitives.ReadUInt16LittleEndian(source[4..]);
        ushort reserved = BinaryPrimitives.ReadUInt16LittleEndian(source[6..]);
        if (length > MaxPayload || reserved != 0 || rawType < (ushort)WireMessageType.Hello || rawType > (ushort)WireMessageType.Goodbye)
        {
            return false;
        }

        payloadLength = (int)length;
        type = (WireMessageType)rawType;
        return true;
    }

    // ================= Hello =================

    /// <summary><see cref="WireMessageType.Hello"/> のフレームを書き、フレーム全体のバイト数を返す（収まらなければ 0）。</summary>
    public static int EncodeHello(Span<byte> frame, WireRole role, int processId, Guid buildId, string version)
    {
        var writer = new WireWriter(frame[HeaderSize..]);
        writer.WriteUInt32(Magic);
        writer.WriteUInt16(ProtocolVersion);
        writer.WriteUInt16((ushort)role);
        writer.WriteUInt32((uint)processId);
        Span<byte> id = stackalloc byte[BuildIdSize];
        buildId.TryWriteBytes(id);
        writer.WriteBytes(id);
        writer.WriteString(Truncate(version, MaxStringChars));
        return Finish(frame, ref writer, WireMessageType.Hello);
    }

    public static bool TryDecodeHello(ReadOnlySpan<byte> payload, out HelloMessage hello)
    {
        hello = default;
        var reader = new WireReader(payload);
        if (!reader.TryReadUInt32(out uint magic) ||
            !reader.TryReadUInt16(out ushort protocol) ||
            !reader.TryReadUInt16(out ushort role) ||
            !reader.TryReadUInt32(out uint pid) ||
            !reader.TryReadBytes(BuildIdSize, out ReadOnlySpan<byte> id) ||
            !reader.TryReadString(MaxStringChars, out string? version) ||
            !reader.AtEnd ||
            (role != (ushort)WireRole.Ui && role != (ushort)WireRole.SensorHost) ||
            pid > int.MaxValue)
        {
            return false;
        }

        hello = new HelloMessage(magic, protocol, (WireRole)role, (int)pid, new Guid(id), version);
        return true;
    }

    // ================= Configure =================

    /// <summary>
    /// <see cref="WireMessageType.Configure"/> のフレームを書き、フレーム全体のバイト数を返す。上限（別名 <see cref="MaxAliases"/> 組、
    /// 非表示 <see cref="MaxHiddenSensors"/> 件、各 <see cref="MaxStringChars"/> 文字、フレーム全体 <see cref="MaxPayload"/> バイト）を超える項目は送らず、
    /// その件数を <paramref name="dropped"/> に返す（UI がログに残す）。
    /// </summary>
    public static int EncodeConfigure(
        Span<byte> frame,
        IReadOnlyDictionary<string, string>? aliases,
        IReadOnlyList<string>? hiddenSensors,
        out int dropped)
    {
        dropped = 0;
        var writer = new WireWriter(frame[HeaderSize..]);

        int aliasCountPosition = writer.Position;
        writer.WriteUInt16(0);
        int aliasCount = 0;
        if (aliases is not null)
        {
            foreach (KeyValuePair<string, string> pair in aliases)
            {
                if (aliasCount >= MaxAliases || pair.Key is null || pair.Value is null ||
                    pair.Key.Length > MaxStringChars || pair.Value.Length > MaxStringChars ||
                    writer.Remaining - (4 + (pair.Key.Length + pair.Value.Length) * 2) < 2)
                {
                    // 最後の条件は、フレームの上限（MaxPayload）に収まらない分。非表示の件数（2 バイト）の分を残す。
                    dropped++;
                    continue;
                }

                writer.WriteString(pair.Key);
                writer.WriteString(pair.Value);
                aliasCount++;
            }
        }

        writer.PatchUInt16(aliasCountPosition, (ushort)aliasCount);

        int hiddenCountPosition = writer.Position;
        writer.WriteUInt16(0);
        int hiddenCount = 0;
        if (hiddenSensors is not null)
        {
            for (int i = 0; i < hiddenSensors.Count; i++)
            {
                string entry = hiddenSensors[i];
                if (hiddenCount >= MaxHiddenSensors || entry is null || entry.Length > MaxStringChars ||
                    writer.Remaining < 2 + entry.Length * 2)
                {
                    dropped++;
                    continue;
                }

                writer.WriteString(entry);
                hiddenCount++;
            }
        }

        writer.PatchUInt16(hiddenCountPosition, (ushort)hiddenCount);
        return Finish(frame, ref writer, WireMessageType.Configure);
    }

    public static bool TryDecodeConfigure(ReadOnlySpan<byte> payload, out Dictionary<string, string> aliases, out List<string> hiddenSensors)
    {
        aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        hiddenSensors = new List<string>();
        var reader = new WireReader(payload);
        if (!reader.TryReadUInt16(out ushort aliasCount) || aliasCount > MaxAliases)
        {
            return false;
        }

        for (int i = 0; i < aliasCount; i++)
        {
            if (!reader.TryReadString(MaxStringChars, out string? key) || !reader.TryReadString(MaxStringChars, out string? value))
            {
                return false;
            }

            aliases[key] = value;
        }

        if (!reader.TryReadUInt16(out ushort hiddenCount) || hiddenCount > MaxHiddenSensors)
        {
            return false;
        }

        for (int i = 0; i < hiddenCount; i++)
        {
            if (!reader.TryReadString(MaxStringChars, out string? entry))
            {
                return false;
            }

            hiddenSensors.Add(entry);
        }

        return reader.AtEnd;
    }

    // ================= Names =================

    /// <summary>
    /// <see cref="WireMessageType.Names"/> のフレームを書く。<paramref name="names"/> の <paramref name="startIndex"/> から、
    /// フレームに収まるだけ書き、書いた件数を <paramref name="encodedCount"/> に返す。<paramref name="startIndex"/> が 0 なら
    /// 受け手は表を作り直す。返り値はフレーム全体のバイト数。
    /// </summary>
    public static int EncodeNames(Span<byte> frame, uint tableVersion, IReadOnlyList<string> names, int startIndex, out int encodedCount)
    {
        encodedCount = 0;
        var writer = new WireWriter(frame[HeaderSize..]);
        writer.WriteUInt32(tableVersion);
        writer.WriteUInt16((ushort)startIndex);
        int countPosition = writer.Position;
        writer.WriteUInt16(0);
        for (int i = startIndex; i < names.Count && i < MaxNames; i++)
        {
            string name = Truncate(names[i], MaxStringChars);
            if (writer.Remaining < 2 + name.Length * 2)
            {
                break;
            }

            writer.WriteString(name);
            encodedCount++;
        }

        writer.PatchUInt16(countPosition, (ushort)encodedCount);
        return Finish(frame, ref writer, WireMessageType.Names);
    }

    // ================= ThermalSample =================

    /// <summary>
    /// <see cref="WireMessageType.ThermalSample"/> のフレームを書き、フレーム全体のバイト数を返す（確保しない）。
    /// 名前は <paramref name="names"/> で番号に変える（事前に <see cref="SensorNameTable.Register"/> しておく）。
    /// 表に無い名前の値と、有限でない値は送らない。
    /// </summary>
    public static int EncodeThermalSample(Span<byte> frame, uint sequence, ThermalSampleFlags flags, ThermalSnapshot snapshot, SensorNameTable names)
    {
        var writer = new WireWriter(frame[HeaderSize..]);
        writer.WriteUInt32(sequence);
        writer.WriteUInt32(names.Version);
        writer.WriteUInt16((ushort)flags);
        writer.WriteSingle(snapshot.CpuPackageTemperatureC);
        writer.WriteSingle(snapshot.CpuPackagePowerWatts);
        writer.WriteSingle(snapshot.MotherboardTemperatureC);
        writer.WriteSingle(snapshot.VrmTemperatureC);
        WriteReadings(ref writer, snapshot.CpuCoreTemperatures, names);
        WriteReadings(ref writer, snapshot.Fans, names);
        WriteReadings(ref writer, snapshot.OtherTemperatures, names);
        WriteReadings(ref writer, snapshot.StorageTemperatures, names);
        return Finish(frame, ref writer, WireMessageType.ThermalSample);
    }

    private static void WriteReadings(ref WireWriter writer, IReadOnlyList<SensorReading> readings, SensorNameTable names)
    {
        int countPosition = writer.Position;
        writer.WriteUInt16(0);
        int count = 0;
        for (int i = 0; i < readings.Count && count < MaxReadingsPerList; i++)
        {
            SensorReading reading = readings[i];
            if (!double.IsFinite(reading.Value) || !names.TryGetIndex(reading.Name, out int index))
            {
                continue;
            }

            writer.WriteUInt16((ushort)index);
            writer.WriteSingle(reading.Value);
            count++;
        }

        writer.PatchUInt16(countPosition, (ushort)count);
    }

    /// <summary><see cref="WireMessageType.ThermalSample"/> の先頭だけを読む。</summary>
    public static bool TryReadThermalSampleHeader(ReadOnlySpan<byte> payload, out ThermalSampleHeader header)
    {
        header = default;
        var reader = new WireReader(payload);
        if (!reader.TryReadUInt32(out uint sequence) || !reader.TryReadUInt32(out uint namesVersion) || !reader.TryReadUInt16(out ushort flags))
        {
            return false;
        }

        header = new ThermalSampleHeader(sequence, namesVersion, (ThermalSampleFlags)flags);
        return true;
    }

    /// <summary>
    /// <see cref="WireMessageType.ThermalSample"/> を <see cref="ThermalSnapshot"/> に組み立てる。名前は <paramref name="names"/>
    /// の文字列を使い回す（サンプルごとに文字列を作らない）。確保は一覧の配列 4 つ（件数ちょうど）とスナップショットだけ。
    /// 名前の表のバージョンが違う・番号が表の範囲外・件数や長さが合わないなら <c>false</c>。
    /// </summary>
    public static bool TryDecodeThermalSample(ReadOnlySpan<byte> payload, SensorNameList names, out ThermalSampleHeader header, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ThermalSnapshot? snapshot)
    {
        snapshot = null;
        if (!TryReadThermalSampleHeader(payload, out header) || header.NamesVersion != names.Version)
        {
            return false;
        }

        var reader = new WireReader(payload[10..]);
        if (!reader.TryReadSingle(out double? cpuPackage) ||
            !reader.TryReadSingle(out double? cpuPower) ||
            !reader.TryReadSingle(out double? motherboard) ||
            !reader.TryReadSingle(out double? vrm) ||
            !TryReadReadings(ref reader, names, out SensorReading[] cores) ||
            !TryReadReadings(ref reader, names, out SensorReading[] fans) ||
            !TryReadReadings(ref reader, names, out SensorReading[] others) ||
            !TryReadReadings(ref reader, names, out SensorReading[] storage) ||
            !reader.AtEnd)
        {
            return false;
        }

        snapshot = new ThermalSnapshot
        {
            IsElevated = (header.Flags & ThermalSampleFlags.IsElevated) != 0,
            IsAvailable = (header.Flags & ThermalSampleFlags.IsAvailable) != 0,
            Source = RemoteSource,
            CpuPackageTemperatureC = cpuPackage,
            CpuPackagePowerWatts = cpuPower,
            MotherboardTemperatureC = motherboard,
            VrmTemperatureC = vrm,
            CpuCoreTemperatures = cores,
            Fans = fans,
            OtherTemperatures = others,
            StorageTemperatures = storage,
        };
        return true;
    }

    private static bool TryReadReadings(ref WireReader reader, SensorNameList names, out SensorReading[] readings)
    {
        readings = Array.Empty<SensorReading>();
        if (!reader.TryReadUInt16(out ushort count) || count > MaxReadingsPerList || reader.Remaining < count * 6)
        {
            return false;
        }

        if (count == 0)
        {
            return true;
        }

        var result = new SensorReading[count];
        for (int i = 0; i < count; i++)
        {
            reader.TryReadUInt16(out ushort index);
            reader.TryReadSingle(out double? value);
            if (index >= names.Count || value is not double v)
            {
                return false;
            }

            result[i] = new SensorReading(names[index], v);
        }

        readings = result;
        return true;
    }

    // ================= Status / Log / Goodbye / Shutdown =================

    public static int EncodeStatus(Span<byte> frame, SensorHostInitState state, string pawnIoStatus)
    {
        var writer = new WireWriter(frame[HeaderSize..]);
        writer.WriteUInt16((ushort)state);
        writer.WriteString(Truncate(pawnIoStatus, MaxStringChars));
        return Finish(frame, ref writer, WireMessageType.Status);
    }

    public static bool TryDecodeStatus(ReadOnlySpan<byte> payload, out SensorHostInitState state, out string pawnIoStatus)
    {
        state = default;
        pawnIoStatus = "";
        var reader = new WireReader(payload);
        if (!reader.TryReadUInt16(out ushort raw) || raw > (ushort)SensorHostInitState.RetryPending ||
            !reader.TryReadString(MaxStringChars, out string? pawnIo) || !reader.AtEnd)
        {
            return false;
        }

        state = (SensorHostInitState)raw;
        pawnIoStatus = pawnIo;
        return true;
    }

    public static int EncodeLog(Span<byte> frame, SensorHostLogLevel level, string message)
    {
        var writer = new WireWriter(frame[HeaderSize..]);
        writer.WriteUInt16((ushort)level);
        writer.WriteString(Truncate(message, MaxLogChars));
        return Finish(frame, ref writer, WireMessageType.Log);
    }

    public static bool TryDecodeLog(ReadOnlySpan<byte> payload, out SensorHostLogLevel level, out string message)
    {
        level = default;
        message = "";
        var reader = new WireReader(payload);
        if (!reader.TryReadUInt16(out ushort raw) || raw > (ushort)SensorHostLogLevel.Error ||
            !reader.TryReadString(MaxLogChars, out string? text) || !reader.AtEnd)
        {
            return false;
        }

        level = (SensorHostLogLevel)raw;
        message = text;
        return true;
    }

    public static int EncodeGoodbye(Span<byte> frame, SensorHostExitCode reason, string detail)
    {
        var writer = new WireWriter(frame[HeaderSize..]);
        writer.WriteUInt16((ushort)reason);
        writer.WriteString(Truncate(detail, MaxStringChars));
        return Finish(frame, ref writer, WireMessageType.Goodbye);
    }

    public static bool TryDecodeGoodbye(ReadOnlySpan<byte> payload, out SensorHostExitCode reason, out string detail)
    {
        reason = default;
        detail = "";
        var reader = new WireReader(payload);
        if (!reader.TryReadUInt16(out ushort raw) || !reader.TryReadString(MaxStringChars, out string? text) || !reader.AtEnd)
        {
            return false;
        }

        reason = (SensorHostExitCode)raw;
        detail = text;
        return true;
    }

    public static int EncodeShutdown(Span<byte> frame)
    {
        WriteHeader(frame, 0, WireMessageType.Shutdown);
        return HeaderSize;
    }

    // ================= 共通 =================

    private static int Finish(Span<byte> frame, ref WireWriter writer, WireMessageType type)
    {
        if (writer.Overflow)
        {
            return 0;
        }

        WriteHeader(frame, writer.Position, type);
        return HeaderSize + writer.Position;
    }

    private static string Truncate(string? value, int maxChars)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        return value.Length <= maxChars ? value : value[..maxChars];
    }

    /// <summary>位置を持つ書き込み。容量を超えたら以降は書かず <see cref="Overflow"/> を立てる。</summary>
    private ref struct WireWriter(Span<byte> buffer)
    {
        private readonly Span<byte> _buffer = buffer.Length > MaxPayload ? buffer[..MaxPayload] : buffer;

        public int Position { get; private set; }

        public bool Overflow { get; private set; }

        public readonly int Remaining => _buffer.Length - Position;

        private bool Reserve(int count)
        {
            if (Overflow || Remaining < count)
            {
                Overflow = true;
                return false;
            }

            return true;
        }

        public void WriteUInt16(ushort value)
        {
            if (Reserve(2))
            {
                BinaryPrimitives.WriteUInt16LittleEndian(_buffer[Position..], value);
                Position += 2;
            }
        }

        public void WriteUInt32(uint value)
        {
            if (Reserve(4))
            {
                BinaryPrimitives.WriteUInt32LittleEndian(_buffer[Position..], value);
                Position += 4;
            }
        }

        public void WriteSingle(double? value) => WriteSingle(value is double v ? (float)v : float.NaN);

        public void WriteSingle(double value) => WriteSingle((float)value);

        private void WriteSingle(float value)
        {
            if (Reserve(4))
            {
                BinaryPrimitives.WriteSingleLittleEndian(_buffer[Position..], value);
                Position += 4;
            }
        }

        public void WriteBytes(scoped ReadOnlySpan<byte> bytes)
        {
            if (Reserve(bytes.Length))
            {
                bytes.CopyTo(_buffer[Position..]);
                Position += bytes.Length;
            }
        }

        public void WriteString(scoped ReadOnlySpan<char> value)
        {
            if (!Reserve(2 + value.Length * 2))
            {
                return;
            }

            BinaryPrimitives.WriteUInt16LittleEndian(_buffer[Position..], (ushort)value.Length);
            Position += 2;
            for (int i = 0; i < value.Length; i++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(_buffer[Position..], value[i]);
                Position += 2;
            }
        }

        public readonly void PatchUInt16(int position, ushort value)
        {
            if (!Overflow)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(_buffer[position..], value);
            }
        }
    }

    /// <summary>位置を持つ読み取り。足りなければ <c>false</c>。</summary>
    private ref struct WireReader(ReadOnlySpan<byte> buffer)
    {
        private readonly ReadOnlySpan<byte> _buffer = buffer;
        private int _position;

        public readonly int Remaining => _buffer.Length - _position;

        public readonly bool AtEnd => _position == _buffer.Length;

        public bool TryReadUInt16(out ushort value)
        {
            if (Remaining < 2)
            {
                value = 0;
                return false;
            }

            value = BinaryPrimitives.ReadUInt16LittleEndian(_buffer[_position..]);
            _position += 2;
            return true;
        }

        public bool TryReadUInt32(out uint value)
        {
            if (Remaining < 4)
            {
                value = 0;
                return false;
            }

            value = BinaryPrimitives.ReadUInt32LittleEndian(_buffer[_position..]);
            _position += 4;
            return true;
        }

        /// <summary><c>f32</c> を読む。NaN と無限大は null（取れない値）として返す。</summary>
        public bool TryReadSingle(out double? value)
        {
            value = null;
            if (Remaining < 4)
            {
                return false;
            }

            float raw = BinaryPrimitives.ReadSingleLittleEndian(_buffer[_position..]);
            _position += 4;
            if (float.IsFinite(raw))
            {
                value = raw;
            }

            return true;
        }

        public bool TryReadBytes(int count, out ReadOnlySpan<byte> bytes)
        {
            if (Remaining < count)
            {
                bytes = default;
                return false;
            }

            bytes = _buffer.Slice(_position, count);
            _position += count;
            return true;
        }

        public bool TryReadString(int maxChars, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value)
        {
            value = null;
            if (!TryReadUInt16(out ushort length) || length > maxChars || !TryReadBytes(length * 2, out ReadOnlySpan<byte> bytes))
            {
                return false;
            }

            value = length == 0 ? "" : Encoding.Unicode.GetString(bytes);
            return true;
        }
    }
}
