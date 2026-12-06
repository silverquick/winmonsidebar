using Monitor.Core.Models;

namespace Monitor.Core.Alerts;

/// <summary>
/// ネットワークのリンク切断（B-12）を判定するステートフル部品。Hub の fast レーンが、ネットワークを取得できたサンプルごとに
/// <see cref="Update"/> を呼び、警告レベルを <see cref="NetworkSnapshot.LinkAlertLevel"/> に付けて返す。
/// 判定: 「使っていた物理のアダプター（有線 LAN・Wi-Fi）が 1 つ以上 Up だった」あとで、物理のアダプターが 1 つも Up でない
/// 状態が <see cref="AlertThresholds.NetworkLinkDownSamples"/> サンプル続いたら注意。物理のアダプターが 1 つでも Up に戻れば解除する。
/// <list type="bullet">
/// <item>仮想のアダプター（Hyper-V・VM・VPN など）は数えない。VPN の接続や切断では警告しない。</item>
/// <item>起動してから一度も Up になっていないアダプター（もともと切断しているもの）は、警告の対象にならない。</item>
/// <item>使っていたアダプターが落ちても、別の物理のアダプターが Up なら通信は続くので警告しない（有線が抜けて Wi-Fi に切り替わる場合など）。</item>
/// <item>サンプルの間隔が許容を超えた（スリープ復帰など）ときは状態を捨て、復帰後の最初に Up になったアダプターから数え直す。</item>
/// </list>
/// スレッドセーフではない。fast レーンから 1 つのスレッドでだけ呼ぶ。毎秒の更新で確保しない（走査は添字で行う）。
/// </summary>
public sealed class NetworkLinkAlertTracker
{
    public static readonly TimeSpan DefaultMaxSampleGap = TimeSpan.FromSeconds(3);

    private readonly bool _enabled;
    private readonly TimeSpan _maxSampleGap;
    private bool _hadPhysicalUp;
    private string? _lastInUse;
    private int _downSamples;
    private AlertLevel _level;

    public NetworkLinkAlertTracker(AlertThresholdSet? thresholds = null, TimeSpan? maxSampleGap = null)
    {
        _enabled = (thresholds ?? AlertThresholdSet.Default).NetworkLinkAlertEnabled;
        _maxSampleGap = maxSampleGap ?? DefaultMaxSampleGap;
    }

    /// <summary>現在の警告レベル（テスト・確認用）。</summary>
    public AlertLevel Level => _level;

    /// <param name="snapshot">取得できたネットワークのスナップショット。</param>
    /// <param name="elapsed">前回のサンプルからの経過時間。</param>
    public NetworkSnapshot Update(NetworkSnapshot snapshot, TimeSpan elapsed)
    {
        if (!_enabled)
        {
            return snapshot;
        }

        if (elapsed <= TimeSpan.Zero || elapsed > _maxSampleGap)
        {
            // スリープ復帰などの長い空白: 復帰直後の一時的な切断を警告しないよう、状態を捨てて数え直す。
            _hadPhysicalUp = false;
            _lastInUse = null;
            _downSamples = 0;
            _level = AlertLevel.None;
        }

        IReadOnlyList<NetworkInterfaceSnapshot> interfaces = snapshot.Interfaces;
        int best = -1;
        double bestTotal = -1;
        for (int i = 0; i < interfaces.Count; i++)
        {
            NetworkInterfaceSnapshot nic = interfaces[i];
            if (!nic.IsPhysical || !nic.IsUp)
            {
                continue;
            }

            double total = nic.ReceiveBytesPerSec + nic.SendBytesPerSec;
            if (total > bestTotal)
            {
                bestTotal = total;
                best = i;
            }
        }

        if (best >= 0)
        {
            _hadPhysicalUp = true;
            _lastInUse = interfaces[best].Name;
            _downSamples = 0;
            _level = AlertLevel.None;
        }
        else if (_hadPhysicalUp)
        {
            if (_downSamples < AlertThresholds.NetworkLinkDownSamples)
            {
                _downSamples++;
            }

            if (_downSamples >= AlertThresholds.NetworkLinkDownSamples)
            {
                _level = AlertLevel.Caution;
            }
        }

        return _level == AlertLevel.None
            ? snapshot
            : snapshot with { LinkAlertLevel = _level, LinkLostName = _lastInUse };
    }
}
