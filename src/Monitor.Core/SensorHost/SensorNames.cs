using System.Buffers.Binary;
using System.Text;
using Monitor.Core.Models;

namespace Monitor.Core.SensorHost;

/// <summary>
/// ホスト側のセンサー名の表（名前 → 番号）。<see cref="ThermalWire.EncodeThermalSample"/> が名前を番号に変えるのに使う。
/// 表は追記のみで、変わるたびに <see cref="Version"/> を進める。<see cref="ThermalWire.MaxNames"/> を超えたら作り直す
/// （実際には起こらない想定）。LHM の <c>ISensor.Name</c> は同じインスタンスが返るのが普通で、新しい名前のときだけ表に足す。
/// 1 つのスレッド（ホストのループ）から使う。
/// </summary>
public sealed class SensorNameTable
{
    private readonly Dictionary<string, int> _indices = new(StringComparer.Ordinal);
    private readonly List<string> _names = new();
    private int _sentCount;

    /// <summary>表のバージョン。0 は空の表（UI の初期状態と同じ）。</summary>
    public uint Version { get; private set; }

    public IReadOnlyList<string> Names => _names;

    public int Count => _names.Count;

    /// <summary>まだ UI へ送っていない名前の先頭。0 なら UI は表を作り直す（作り直したあとや、最初の送信）。</summary>
    public int PendingStart => _sentCount;

    /// <summary>UI へ送っていない名前があるか。</summary>
    public bool HasPending => _sentCount < _names.Count;

    /// <summary><paramref name="snapshot"/> の一覧の名前を表に足す。足したら（または作り直したら）true。</summary>
    public bool Register(ThermalSnapshot snapshot)
    {
        int added = CountUnknown(snapshot.CpuCoreTemperatures) + CountUnknown(snapshot.Fans) +
                    CountUnknown(snapshot.OtherTemperatures) + CountUnknown(snapshot.StorageTemperatures);
        if (added == 0)
        {
            return false;
        }

        if (_names.Count + added > ThermalWire.MaxNames)
        {
            _indices.Clear();
            _names.Clear();
            _sentCount = 0;
        }

        AddAll(snapshot.CpuCoreTemperatures);
        AddAll(snapshot.Fans);
        AddAll(snapshot.OtherTemperatures);
        AddAll(snapshot.StorageTemperatures);
        Version++;
        return true;
    }

    /// <summary><see cref="PendingStart"/> から <paramref name="count"/> 件を UI へ送った。</summary>
    public void MarkSent(int count) => _sentCount = Math.Min(_names.Count, _sentCount + count);

    public bool TryGetIndex(string name, out int index) => _indices.TryGetValue(name, out index);

    private int CountUnknown(IReadOnlyList<SensorReading> readings)
    {
        int count = 0;
        for (int i = 0; i < readings.Count; i++)
        {
            if (!_indices.ContainsKey(readings[i].Name))
            {
                count++;
            }
        }

        return count;
    }

    private void AddAll(IReadOnlyList<SensorReading> readings)
    {
        for (int i = 0; i < readings.Count && _names.Count < ThermalWire.MaxNames; i++)
        {
            string name = readings[i].Name;
            if (!_indices.ContainsKey(name))
            {
                _indices.Add(name, _names.Count);
                _names.Add(name);
            }
        }
    }
}

/// <summary>
/// UI 側のセンサー名の表（番号 → 名前）。<see cref="WireMessageType.Names"/> を受けたときだけ文字列を作り、
/// <see cref="ThermalWire.TryDecodeThermalSample"/> はこの文字列を使い回す。受信のスレッド 1 本から使う。
/// </summary>
public sealed class SensorNameList
{
    private string[] _names = new string[16];

    public uint Version { get; private set; }

    public int Count { get; private set; }

    public string this[int index] => (uint)index < (uint)Count ? _names[index] : throw new ArgumentOutOfRangeException(nameof(index));

    /// <summary>
    /// <see cref="WireMessageType.Names"/> のペイロードを表に反映する。先頭の番号が 0 なら作り直し、それ以外は今の件数と
    /// 一致しなければならない（追記のみ）。件数・長さ・上限が合わなければ false（呼び出し側は切断する）。
    /// </summary>
    public bool TryApply(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 8)
        {
            return false;
        }

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(payload);
        int start = BinaryPrimitives.ReadUInt16LittleEndian(payload[4..]);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(payload[6..]);
        if ((start != 0 && start != Count) || start + count > ThermalWire.MaxNames)
        {
            return false;
        }

        // 先に全体を検査してから反映する（途中で壊れた表を残さない）。
        int position = 8;
        for (int i = 0; i < count; i++)
        {
            if (payload.Length - position < 2)
            {
                return false;
            }

            int length = BinaryPrimitives.ReadUInt16LittleEndian(payload[position..]);
            if (length > ThermalWire.MaxStringChars || payload.Length - position - 2 < length * 2)
            {
                return false;
            }

            position += 2 + length * 2;
        }

        if (position != payload.Length)
        {
            return false;
        }

        if (start == 0)
        {
            Array.Clear(_names, 0, Count);
            Count = 0;
        }

        if (_names.Length < start + count)
        {
            Array.Resize(ref _names, Math.Max(start + count, _names.Length * 2));
        }

        position = 8;
        for (int i = 0; i < count; i++)
        {
            int length = BinaryPrimitives.ReadUInt16LittleEndian(payload[position..]);
            _names[Count++] = Encoding.Unicode.GetString(payload.Slice(position + 2, length * 2));
            position += 2 + length * 2;
        }

        Version = version;
        return true;
    }
}
