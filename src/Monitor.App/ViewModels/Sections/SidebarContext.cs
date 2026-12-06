using System.Diagnostics.CodeAnalysis;
using Monitor.App.Settings;
using Monitor.Core;
using Monitor.Core.Alerts;
using Monitor.Core.Models;

namespace Monitor.App.ViewModels;

/// <summary>
/// セクションの VM が共有する状態（B-09）。Hub・閾値・設定と、スナップショットの取得不能の情報源をまとめて持つ。
/// 取得不能の情報源はサイドバー全体で 1 つで、<see cref="UpdateAvailability"/> で更新すると、変わった情報源を
/// <see cref="AvailabilityChanged"/> で各セクションに知らせる（セクションごとの保持中の参照の破棄など）。
/// </summary>
internal sealed class SidebarContext
{
    public SidebarContext(MetricsHub hub, AppSettings settings, Action<AppSettings> saveSettings)
    {
        Hub = hub;
        Settings = settings;
        SaveSettings = saveSettings;
        Thresholds = hub.Thresholds;
    }

    public MetricsHub Hub { get; }

    public AppSettings Settings { get; }

    /// <summary>展開状態などの変更時に呼ぶ保存処理。テストではファイルへ書かない処理に差し替える。</summary>
    public Action<AppSettings> SaveSettings { get; }

    public AlertThresholdSet Thresholds { get; }

    /// <summary>取得不能の情報源が変わったときに、変わった情報源を渡して呼ぶ（サイドバーが一度だけ設定する）。</summary>
    public Action<MetricSources>? AvailabilityChanged { get; set; }

    private MetricSources _unavailableSources;

    public bool IsUnavailable(MetricSources source) => (_unavailableSources & source) != 0;

    /// <summary>スナップショットの取得不能の情報源を取り込む。変わった情報源があれば <see cref="AvailabilityChanged"/> を呼ぶ。</summary>
    public void UpdateAvailability(MetricsSnapshot s)
    {
        MetricSources changed = _unavailableSources ^ s.UnavailableSources;
        _unavailableSources = s.UnavailableSources;
        if (changed != 0)
        {
            AvailabilityChanged?.Invoke(changed);
        }
    }

    /// <summary>Hub の最新のスナップショットがあれば、取得不能の情報源を取り込んでから返す（展開時の即時反映用）。</summary>
    public bool TryRefreshFromLatest([NotNullWhen(true)] out MetricsSnapshot? latest)
    {
        if (Hub.Latest is MetricsSnapshot snapshot)
        {
            UpdateAvailability(snapshot);
            latest = snapshot;
            return true;
        }

        latest = null;
        return false;
    }

    /// <summary>
    /// 履歴の現在の内容を、公開中の <paramref name="current"/> とは別の配列に写して返す（B-07）。
    /// スパークラインの配列は、公開中の 1 本と次に書き込む予備の 1 本を交互に使い、履歴が満杯になった後は毎秒の配列の確保をなくす。
    /// 表示（Sparkline）は公開中の配列だけを読み、予備には触れない。予備が使えないとき（長さが違う・まだ無い）だけ新しい配列を作る。
    /// </summary>
    public float[] NextSparkline(MetricSeries series, float[] current, ref float[]? spare)
    {
        float[] next = Hub.History.Snapshot(series, spare);
        spare = current.Length == 0 ? null : current;
        return next;
    }

    public bool GetExpanded(string key, bool defaultValue) =>
        Settings.ExpandedSections.TryGetValue(key, out bool value) ? value : defaultValue;
}
