using System.Collections.ObjectModel;
using System.Globalization;
using Monitor.Core;
using Monitor.Core.Alerts;
using Monitor.Core.Formatting;
using Monitor.Core.Models;

namespace Monitor.App.ViewModels;

/// <summary>「ネットワーク」セクション。主表示の NIC（受信+送信が最大）と、入れ子の「すべての NIC」（残りの NIC の一覧）を持つ。
/// 見出しの警告はリンク切断（B-12）。</summary>
public sealed class NetworkSectionViewModel : SectionViewModel
{
    private const string AllExpandedKey = "network-all";
    private const string NetworkLinkDownSummary = "リンク切断";

    private float[]? _downSparklineSpare;
    private float[]? _upSparklineSpare;
    // パルスの抑止は B-29 と同じ規則（取得不能の間と復帰の最初の更新）。
    private bool _wasUnavailable = true; // 最初の更新は、すでにある警告を初めて見るだけなので発報としない

    internal NetworkSectionViewModel(SidebarContext context)
        : base(context, "network")
    {
        _isAllExpanded = context.GetExpanded(AllExpandedKey, defaultValue: false);
    }

    private bool _isAllExpanded;
    /// <summary>「すべての NIC」を展開しているか（設定へ永続化）。</summary>
    public bool IsAllExpanded
    {
        get => _isAllExpanded;
        set
        {
            if (SetExpanded(AllExpandedKey, value, ref _isAllExpanded) && value && Context.TryRefreshFromLatest(out MetricsSnapshot? latest))
            {
                int primaryIndex = FindPrimaryNicIndex(latest.Network.Interfaces);
                UpdateAllRows(latest.Network.Interfaces, primaryIndex);
            }
        }
    }

    private string _allSummary = string.Empty;
    public string AllSummary { get => _allSummary; private set => SetProperty(ref _allSummary, value); }

    private string _nicName = string.Empty;
    public string NicName { get => _nicName; private set => SetProperty(ref _nicName, value); }

    private string _downText = string.Empty;
    public string DownText { get => _downText; private set => SetProperty(ref _downText, value); }

    private string _upText = string.Empty;
    public string UpText { get => _upText; private set => SetProperty(ref _upText, value); }

    private float[] _downSparkline = Array.Empty<float>();
    public float[] DownSparkline { get => _downSparkline; private set => SetProperty(ref _downSparkline, value); }

    private float[] _upSparkline = Array.Empty<float>();
    public float[] UpSparkline { get => _upSparkline; private set => SetProperty(ref _upSparkline, value); }

    /// <summary>主表示 NIC（受信+送信が最大）を除いた残りの NIC 一覧。仮想 NIC が多い環境向けの折りたたみ表示用。</summary>
    private readonly ObservableCollection<NetworkInterfaceRowViewModel> _allRows = new();
    public IReadOnlyList<NetworkInterfaceRowViewModel> AllRows => _allRows;

    private protected override void OnExpandedChanged(bool expanded)
    {
        if (expanded && Context.TryRefreshFromLatest(out MetricsSnapshot? latest))
        {
            Apply(latest.Network, latest.NetworkAlertLevel);
        }
    }

    internal void Apply(NetworkSnapshot network, AlertLevel linkAlertLevel)
    {
        PulseSuppressed = NextPulseSuppressed(IsUnavailable(MetricSources.Network), ref _wasUnavailable);
        AlertLevel = IsUnavailable(MetricSources.Network) ? AlertLevel.None : linkAlertLevel;
        if (IsUnavailable(MetricSources.Network))
        {
            Summary = AllSummary = NicName = DownText = UpText = "—";
            DownSparkline = UpSparkline = Array.Empty<float>();
            if (IsExpanded && IsAllExpanded)
                UpdateAllRows(network.Interfaces, FindPrimaryNicIndex(network.Interfaces));
            return;
        }

        string downText = TextInterner.Concat("↓ ", ByteFormatter.Bits(network.TotalReceiveBytesPerSec));
        string upText = TextInterner.Concat("↑ ", ByteFormatter.Bits(network.TotalSendBytesPerSec));
        Summary = linkAlertLevel != AlertLevel.None
            ? NetworkLinkDownSummary
            : TextInterner.Concat(downText, " ", upText);

        if (!IsExpanded)
        {
            return;
        }

        int primaryIndex = FindPrimaryNicIndex(network.Interfaces);
        NetworkInterfaceSnapshot nic = primaryIndex >= 0 ? network.Interfaces[primaryIndex] : NetworkInterfaceSnapshot.Empty;

        NicName = nic.Name.Length > 0 ? nic.Name : "ネットワーク未接続";
        DownText = downText;
        UpText = upText;
        DownSparkline = Context.NextSparkline(MetricSeries.NetReceiveBytesPerSec, _downSparkline, ref _downSparklineSpare);
        UpSparkline = Context.NextSparkline(MetricSeries.NetSendBytesPerSec, _upSparkline, ref _upSparklineSpare);

        int secondaryCount = Math.Max(0, network.Interfaces.Count - 1);
        AllSummary = TextInterner.Format(CultureInfo.InvariantCulture, $"{secondaryCount} 個");

        if (IsAllExpanded)
        {
            UpdateAllRows(network.Interfaces, primaryIndex);
        }
    }

    private static int FindPrimaryNicIndex(IReadOnlyList<NetworkInterfaceSnapshot> interfaces)
    {
        int primaryIndex = -1;
        double primaryTotal = -1;
        for (int i = 0; i < interfaces.Count; i++)
        {
            NetworkInterfaceSnapshot candidate = interfaces[i];
            double total = candidate.ReceiveBytesPerSec + candidate.SendBytesPerSec;
            if (total > primaryTotal)
            {
                primaryTotal = total;
                primaryIndex = i;
            }
        }

        return primaryIndex;
    }

    private void UpdateAllRows(IReadOnlyList<NetworkInterfaceSnapshot> interfaces, int primaryIndex)
    {

        // 副 NIC から外れた行（削除された NIC または主表示へ移った NIC）だけを削除する。
        for (int i = _allRows.Count - 1; i >= 0; i--)
        {
            bool stillPresent = false;
            for (int j = 0; j < interfaces.Count; j++)
            {
                if (j != primaryIndex && _allRows[i].Matches(interfaces[j]))
                {
                    stillPresent = true;
                    break;
                }
            }

            if (!stillPresent)
            {
                _allRows.RemoveAt(i);
            }
        }

        int desiredIndex = 0;
        for (int i = 0; i < interfaces.Count; i++)
        {
            if (i == primaryIndex)
            {
                continue;
            }

            NetworkInterfaceSnapshot nic = interfaces[i];
            int existingIndex = -1;
            for (int j = 0; j < _allRows.Count; j++)
            {
                if (_allRows[j].Matches(nic))
                {
                    existingIndex = j;
                    break;
                }
            }

            if (existingIndex < 0)
            {
                var row = new NetworkInterfaceRowViewModel(nic, IsUnavailable(MetricSources.Network));
                _allRows.Insert(Math.Min(desiredIndex, _allRows.Count), row);
            }
            else
            {
                _allRows[existingIndex].Update(nic, IsUnavailable(MetricSources.Network));
                if (existingIndex != desiredIndex)
                {
                    _allRows.Move(existingIndex, desiredIndex);
                }
            }

            desiredIndex++;
        }
    }
}
