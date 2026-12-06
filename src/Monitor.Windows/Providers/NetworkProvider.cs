using Monitor.Core.Abstractions;
using Monitor.Core.Models;
using Monitor.Windows.Native;

namespace Monitor.Windows.Providers;

/// <summary>
/// IP Helper API (GetIfTable2) を使ってネットワーク インターフェースごとの送受信スループットを計測する。
/// PDH ではなくこちらを使うのは、NIC の表示名 (Alias) が素直に取れるため。
/// </summary>
public sealed class NetworkProvider : IMetricProvider<NetworkSnapshot>
{
    private readonly Func<List<MIB_IF_ROW2>, bool> _readInterfaceTable;

    public NetworkProvider() : this(IpHlpApi.ReadInterfaceTable) { }

    internal NetworkProvider(Func<List<MIB_IF_ROW2>, bool> readInterfaceTable) => _readInterfaceTable = readInterfaceTable;

    private readonly Dictionary<ulong, (ulong In, ulong Out)> _previous = new();
    private readonly List<MIB_IF_ROW2> _interfaceRowsBuffer = new();
    private readonly HashSet<ulong> _seenLuidsBuffer = new();
    private readonly List<ulong> _staleLuidsBuffer = new();
    // 並べ替え用の作業バッファ。公開するスナップショットには、確定した内容だけを正確な長さの配列へ写して渡す（B-07）。
    private readonly List<NetworkInterfaceSnapshot> _interfacesBuffer = new();
    private readonly Dictionary<ulong, NicText> _nicTextCache = new();

    private readonly record struct NicText(string Alias, string Description);

    public string Name => "Network";

    public bool IsAvailable { get; private set; }

    public bool LastSampleFailed { get; private set; }

    public void Initialize()
    {
        try
        {
            // GetIfTable2 が使えるかどうかを軽く確認しておく。失敗してもここで例外は外に漏らさない。
            LastSampleFailed = !_readInterfaceTable(_interfaceRowsBuffer);
            IsAvailable = true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            IsAvailable = false;
        }
        catch
        {
            // API は存在する。初期取得の一時的な失敗でも毎 tick 再試行する。
            IsAvailable = true;
            LastSampleFailed = true;
        }
    }

    public NetworkSnapshot Sample(TimeSpan elapsed)
    {
        LastSampleFailed = false;
        if (!IsAvailable)
        {
            return NetworkSnapshot.Empty;
        }

        try
        {
            if (!_readInterfaceTable(_interfaceRowsBuffer))
            {
                LastSampleFailed = true;
                _previous.Clear();
                return NetworkSnapshot.Empty;
            }
            // 1 行が約 1.3 KB あるので、コピーも列挙子の確保もしないよう、バッファを直接参照して走査する。
            Span<MIB_IF_ROW2> rows = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_interfaceRowsBuffer);
            if (rows.Length == 0)
            {
                return NetworkSnapshot.Empty;
            }

            double elapsedSeconds = elapsed.TotalSeconds;
            _seenLuidsBuffer.Clear();
            List<NetworkInterfaceSnapshot> interfaces = _interfacesBuffer;
            interfaces.Clear();

            for (int rowIndex = 0; rowIndex < rows.Length; rowIndex++)
            {
                ref readonly MIB_IF_ROW2 row = ref rows[rowIndex];
                if (row.Type == IpHlpApi.IF_TYPE_SOFTWARE_LOOPBACK)
                {
                    continue;
                }

                if (row.OperStatus != IpHlpApi.IfOperStatusUp)
                {
                    continue;
                }

                if (row.IsFilterInterface)
                {
                    continue;
                }

                bool hasCachedText = _nicTextCache.TryGetValue(row.InterfaceLuid, out NicText cachedText);
                string alias = hasCachedText && row.AliasEquals(cachedText.Alias)
                    ? cachedText.Alias
                    : row.GetAlias();
                if (string.IsNullOrEmpty(alias))
                {
                    continue;
                }

                string description = hasCachedText && row.DescriptionEquals(cachedText.Description)
                    ? cachedText.Description
                    : row.GetDescription();
                if (!hasCachedText || !ReferenceEquals(alias, cachedText.Alias) || !ReferenceEquals(description, cachedText.Description))
                {
                    _nicTextCache[row.InterfaceLuid] = new NicText(alias, description);
                }

                _seenLuidsBuffer.Add(row.InterfaceLuid);

                double receiveBytesPerSec = 0;
                double sendBytesPerSec = 0;

                if (elapsedSeconds > 0 && _previous.TryGetValue(row.InterfaceLuid, out (ulong In, ulong Out) prev))
                {
                    receiveBytesPerSec = row.InOctets >= prev.In
                        ? (row.InOctets - prev.In) / elapsedSeconds
                        : 0;
                    sendBytesPerSec = row.OutOctets >= prev.Out
                        ? (row.OutOctets - prev.Out) / elapsedSeconds
                        : 0;
                }

                _previous[row.InterfaceLuid] = (row.InOctets, row.OutOctets);

                ulong linkSpeed = row.ReceiveLinkSpeed;
                if (linkSpeed == 0 || linkSpeed == ulong.MaxValue)
                {
                    linkSpeed = row.TransmitLinkSpeed;
                }
                if (linkSpeed == ulong.MaxValue)
                {
                    linkSpeed = 0;
                }

                interfaces.Add(new NetworkInterfaceSnapshot(
                    Name: alias,
                    Description: description,
                    LinkSpeedBitsPerSec: linkSpeed,
                    ReceiveBytesPerSec: receiveBytesPerSec,
                    SendBytesPerSec: sendBytesPerSec,
                    IsUp: true));
            }

            // フィルタで除外されなくなった (抜けた) インターフェースの前回値は捨てておく。
            if (_previous.Count > 0)
            {
                _staleLuidsBuffer.Clear();
                foreach (ulong luid in _previous.Keys)
                {
                    if (!_seenLuidsBuffer.Contains(luid))
                    {
                        _staleLuidsBuffer.Add(luid);
                    }
                }
                foreach (ulong luid in _staleLuidsBuffer)
                {
                    _previous.Remove(luid);
                    _nicTextCache.Remove(luid);
                }
            }

            interfaces.Sort(CompareByThroughputDescending);

            double totalReceive = 0;
            double totalSend = 0;
            for (int i = 0; i < interfaces.Count; i++)
            {
                totalReceive += interfaces[i].ReceiveBytesPerSec;
                totalSend += interfaces[i].SendBytesPerSec;
            }

            return new NetworkSnapshot(
                Interfaces: interfaces.ToArray(),
                TotalReceiveBytesPerSec: totalReceive,
                TotalSendBytesPerSec: totalSend);
        }
        catch
        {
            LastSampleFailed = true;
            // 次の成功は新しい基準値にする。失敗期間の累積バイトを 1 tick 分と誤認しない。
            _previous.Clear();
            return NetworkSnapshot.Empty;
        }
    }

    private static readonly Comparison<NetworkInterfaceSnapshot> CompareByThroughputDescending = static (a, b) =>
        (b.ReceiveBytesPerSec + b.SendBytesPerSec).CompareTo(a.ReceiveBytesPerSec + a.SendBytesPerSec);

    public void Dispose()
    {
    }
}
