using System.ComponentModel;
using System.Runtime.CompilerServices;
using Monitor.App.Settings;
using Monitor.Core;
using Monitor.Core.Alerts;
using Monitor.Core.Formatting;
using Monitor.Core.Models;

namespace Monitor.App.ViewModels;

/// <summary>
/// サイドバーの 1 セクション（見出しと詳細）の表示状態の基底（B-09）。展開状態の永続化、見出しの要約・警告レベル・
/// パルスの抑止（B-29）を共通で持つ。展開状態は <see cref="AppSettings.ExpandedSections"/> の <c>key</c> に保存し、
/// 変わったときだけ保存処理を呼んで <see cref="OnExpandedChanged"/> に知らせる。
/// </summary>
public abstract class SectionViewModel : INotifyPropertyChanged
{
    private protected const string SummarySeparator = " · ";

    private readonly string _expandedKey;
    private bool _isExpanded;

    private protected SectionViewModel(SidebarContext context, string expandedKey, bool defaultExpanded = true)
    {
        Context = context;
        _expandedKey = expandedKey;
        // 設定から復元する。setter を経由すると保存を誘発するため、フィールドへ直接代入する。
        _isExpanded = context.GetExpanded(expandedKey, defaultExpanded);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private protected SidebarContext Context { get; }

    /// <summary>セクションを展開しているか（設定へ永続化）。折りたたみ中は詳細のプロパティを更新しない。</summary>
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (SetExpanded(_expandedKey, value, ref _isExpanded))
            {
                OnExpandedChanged(value);
            }
        }
    }

    // ----- 見出し（折りたたみ時も更新） -----
    private string _summary = string.Empty;
    public string Summary { get => _summary; private protected set => SetProperty(ref _summary, value); }

    private AlertLevel _alertLevel;
    public AlertLevel AlertLevel { get => _alertLevel; private protected set => SetProperty(ref _alertLevel, value); }

    // セクション見出しのパルスの抑止（B-29）。計測が取得不能の間と、その復帰の最初の更新は true。レベルより先に更新する。
    private bool _pulseSuppressed;
    public bool PulseSuppressed { get => _pulseSuppressed; private protected set => SetProperty(ref _pulseSuppressed, value); }

    /// <summary>展開状態が変わった直後に呼ぶ（保存と通知の後）。</summary>
    private protected virtual void OnExpandedChanged(bool expanded)
    {
    }

    /// <summary>取得不能の情報源が変わったときに呼ぶ（スナップショットの反映より前）。</summary>
    internal virtual void OnAvailabilityChanged(MetricSources changed)
    {
    }

    private protected bool IsUnavailable(MetricSources source) => Context.IsUnavailable(source);

    /// <summary>展開状態のフィールドを更新し、設定へ書いて保存を予約する。変わったときだけ true を返す。
    /// セクション内の入れ子の展開状態（ネットワークの「すべての NIC」など）もこれを使う。</summary>
    private protected bool SetExpanded(string key, bool value, ref bool field, [CallerMemberName] string? propertyName = null)
    {
        if (field == value)
        {
            return false;
        }

        field = value;
        Context.Settings.ExpandedSections[key] = value;
        RaisePropertyChanged(propertyName);
        // UI スレッドでは JSON のスナップショット化だけを行い、ファイル書き込みは debounce してバックグラウンドで行う。
        Context.SaveSettings(Context.Settings);
        return true;
    }

    private protected void SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        RaisePropertyChanged(propertyName);
    }

    private protected void RaisePropertyChanged(string? propertyName) =>
        PropertyChanged?.Invoke(this, PropertyChangedEventArgsCache.Get(propertyName));

    /// <summary>取得不能の間と、その復帰の最初の更新では、レベルが戻っても発報としてパルスしない。</summary>
    private protected static bool NextPulseSuppressed(bool unavailable, ref bool wasUnavailable)
    {
        bool suppressed = unavailable || wasUnavailable;
        wasUnavailable = unavailable;
        return suppressed;
    }

    /// <summary>2つの <see cref="AlertLevel"/> のうち高い方を返す。列挙値は None &lt; Caution &lt; Critical の
    /// 深刻度順に並んでいるため、素直な比較で「高い方」を判定できる。</summary>
    private protected static AlertLevel MaxLevel(AlertLevel a, AlertLevel b) => a >= b ? a : b;

    /// <summary>要約を " · " で区切って連結する。2 番目以降が <c>null</c> のものは省く。</summary>
    private protected static string JoinSummary(string first, string? second, string? third) =>
        TextInterner.Concat(
            first,
            second is null ? null : SummarySeparator,
            second,
            third is null ? null : SummarySeparator,
            third);
}
