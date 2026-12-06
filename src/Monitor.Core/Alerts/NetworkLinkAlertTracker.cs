using Monitor.Core.Models;

namespace Monitor.Core.Alerts;

/// <summary>
/// ネットワークのリンク切断（B-12）を判定するステートフル部品。Hub の fast レーンが、ネットワークを取得できたサンプルごとに
/// <see cref="Update"/> を呼び、警告レベルを返す（スナップショットには <see cref="MetricsSnapshot.NetworkAlertLevel"/> として載る）。
/// 判定: 「使っていた物理のアダプター（有線 LAN・Wi-Fi）が 1 つ以上 Up だった」あとで、物理のアダプターが 1 つも Up でない
/// 状態が最初に観測された時点から <see cref="AlertThresholds.NetworkLinkDownDuration"/> 以上続いたら注意（経過時間で数える。
/// サンプル数ではない）。物理のアダプターが 1 つでも Up に戻れば解除する。
/// <list type="bullet">
/// <item>仮想のアダプター（Hyper-V・VM・VPN など）は数えない。VPN の接続や切断では警告しない。</item>
/// <item>起動してから一度も Up になっていないアダプター（もともと切断しているもの）は、警告の対象にならない。</item>
/// <item>使っていたアダプターが落ちても、別の物理のアダプターが Up なら通信は続くので警告しない（有線が抜けて Wi-Fi に切り替わる場合など）。</item>
/// <item>サンプルの間隔が許容を超えた（スリープ復帰など）ときは、切断の観測時間だけを数え直す。「使っていた物理アダプターがあった」
/// 事実と発報済みの警告は保つ（スリープ中の抜線を復帰後に警告できる。復帰後に Up なら解除する）。</item>
/// <item>取得失敗をはさんだ観測は続けて数えない（<see cref="Invalidate"/>）。失敗中にリンクが戻っていた可能性を区別できないため。</item>
/// </list>
/// スレッドセーフではない。fast レーンから 1 つのスレッドでだけ <see cref="Update"/> を呼ぶ。毎秒の更新で確保しない（走査は添字で行う）。
/// </summary>
public sealed class NetworkLinkAlertTracker
{
    public static readonly TimeSpan DefaultMaxSampleGap = TimeSpan.FromSeconds(3);

    private readonly bool _enabled;
    private readonly TimeSpan _maxSampleGap;
    private bool _hadPhysicalUp;
    private volatile string? _lastInUse;
    private bool _downObserved;
    private TimeSpan _downFor;
    private AlertLevel _level;

    public NetworkLinkAlertTracker(AlertThresholdSet? thresholds = null, TimeSpan? maxSampleGap = null)
    {
        _enabled = (thresholds ?? AlertThresholdSet.Default).NetworkLinkAlertEnabled;
        _maxSampleGap = maxSampleGap ?? DefaultMaxSampleGap;
    }

    /// <summary>現在の警告レベル（テスト・確認用）。</summary>
    public AlertLevel Level => _level;

    /// <summary>最後に使っていた物理アダプターの名前（警告のログと表示用。別のスレッドから読める）。</summary>
    public string? LastInUse => _lastInUse;

    /// <summary>取得失敗などで観測が途切れた。切断の観測時間を数え直す（発報済みの警告と「使っていた」事実は保つ）。</summary>
    public void Invalidate() => _downObserved = false;

    /// <param name="snapshot">取得できたネットワークのスナップショット。</param>
    /// <param name="elapsed">前回のサンプルからの経過時間。</param>
    public AlertLevel Update(NetworkSnapshot snapshot, TimeSpan elapsed)
    {
        if (!_enabled)
        {
            return AlertLevel.None;
        }

        bool gap = elapsed <= TimeSpan.Zero || elapsed > _maxSampleGap;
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
            _downObserved = false;
            _level = AlertLevel.None;
        }
        else if (_hadPhysicalUp)
        {
            if (!_downObserved || gap)
            {
                // 切断の最初の観測（または長い空白のあとの最初の観測）。ここを起点に時間を数える。
                _downObserved = true;
                _downFor = TimeSpan.Zero;
            }
            else
            {
                _downFor += elapsed;
            }

            if (_downFor >= AlertThresholds.NetworkLinkDownDuration)
            {
                _level = AlertLevel.Caution;
            }
        }

        return _level;
    }
}
