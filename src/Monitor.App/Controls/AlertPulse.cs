using System.Windows;
using System.Windows.Media.Animation;
using Monitor.Core.Alerts;

namespace Monitor.App.Controls;

public static class AlertPulse
{
    /// <summary>パルスの対象の警告レベル（バインド用）。値が変わったときに、前のレベルとの比較で
    /// <see cref="IsArmedProperty"/> を更新する（発報・昇格は true、降格・解除は false）。</summary>
    public static readonly DependencyProperty LevelProperty = DependencyProperty.RegisterAttached(
        "Level", typeof(AlertLevel), typeof(AlertPulse),
        new PropertyMetadata(AlertLevel.None, OnLevelChanged));

    /// <summary>パルスを抑止する（Busy 継続警告の解除待ち、取得不能からの復帰など）。true になると
    /// <see cref="IsArmedProperty"/> を false にし、false に戻っても自動では立てない（次に <see cref="LevelProperty"/>
    /// が上がるまで始めない）。ViewModel は、レベルより先にこの値を更新すること（同じ更新でレベルが上がるとき、
    /// 新しい抑止の状態で判断するため）。</summary>
    public static readonly DependencyProperty IsSuppressedProperty = DependencyProperty.RegisterAttached(
        "IsSuppressed", typeof(bool), typeof(AlertPulse),
        new PropertyMetadata(false, OnIsSuppressedChanged));

    /// <summary>画面に表示済みで、値の変化を実際の発報として扱ってよい。要素が読み込まれる前（テンプレートの
    /// 初期化で、すでにある警告が初めて渡される）の変化は発報ではないので、パルスしない。読み込み済み
    /// （<see cref="FrameworkElement.IsLoaded"/>）の要素では true とみなす。ウィンドウに載せないテストで true にする。</summary>
    public static readonly DependencyProperty IsLiveProperty = DependencyProperty.RegisterAttached(
        "IsLive", typeof(bool), typeof(AlertPulse), new PropertyMetadata(false));

    /// <summary>パルスを許可する状態。発報（なし→注意／危険）と昇格（注意→危険）で true になり、降格・解除・
    /// 抑止で false になる。パルスの開始条件に足し、降格したときは前のパルスを止めて静的な色だけにする。
    /// 値が変わったときだけ動く（毎秒の確保は増えない）。</summary>
    public static readonly DependencyProperty IsArmedProperty = DependencyProperty.RegisterAttached(
        "IsArmed", typeof(bool), typeof(AlertPulse), new PropertyMetadata(false));

    public static AlertLevel GetLevel(DependencyObject d) => (AlertLevel)d.GetValue(LevelProperty);
    public static void SetLevel(DependencyObject d, AlertLevel value) => d.SetValue(LevelProperty, value);
    public static bool GetIsSuppressed(DependencyObject d) => (bool)d.GetValue(IsSuppressedProperty);
    public static void SetIsSuppressed(DependencyObject d, bool value) => d.SetValue(IsSuppressedProperty, value);
    public static bool GetIsLive(DependencyObject d) => (bool)d.GetValue(IsLiveProperty);
    public static void SetIsLive(DependencyObject d, bool value) => d.SetValue(IsLiveProperty, value);
    public static bool GetIsArmed(DependencyObject d) => (bool)d.GetValue(IsArmedProperty);
    public static void SetIsArmed(DependencyObject d, bool value) => d.SetValue(IsArmedProperty, value);

    /// <summary>レベルの変化から <see cref="IsArmedProperty"/> を更新する。</summary>
    internal static void UpdateArmed(DependencyObject d, AlertLevel oldLevel, AlertLevel newLevel)
    {
        bool live = GetIsLive(d) || (d is FrameworkElement element && element.IsLoaded);
        bool armed = live && newLevel > oldLevel && newLevel != AlertLevel.None && !GetIsSuppressed(d);
        SetIsArmed(d, armed);
    }

    private static void OnLevelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        UpdateArmed(d, (AlertLevel)e.OldValue, (AlertLevel)e.NewValue);

    private static void OnIsSuppressedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if ((bool)e.NewValue)
        {
            SetIsArmed(d, false);
        }
    }

    // ストレージ行のスタイルから x:Static で参照する。
    public static Storyboard CautionStoryboard { get; } = CreateStorageStoryboard(AlertLevel.Caution);
    public static Storyboard CriticalStoryboard { get; } = CreateStorageStoryboard(AlertLevel.Critical);

    internal static DoubleAnimation CreateAnimation(AlertLevel level, string? targetName = null)
    {
        (double opacity, int repetitions) = level switch
        {
            AlertLevel.Caution => (0.45, 2),
            AlertLevel.Critical => (0.25, 3),
            _ => throw new ArgumentOutOfRangeException(nameof(level)),
        };

        DoubleAnimation animation = new()
        {
            From = 1.0,
            To = opacity,
            Duration = TimeSpan.FromMilliseconds(600),
            AutoReverse = true,
            RepeatBehavior = new RepeatBehavior(repetitions),
            FillBehavior = FillBehavior.Stop,
        };

        Storyboard.SetTargetProperty(animation, new PropertyPath(nameof(UIElement.Opacity)));
        if (targetName is not null)
        {
            Storyboard.SetTargetName(animation, targetName);
        }

        return animation;
    }

    private static Storyboard CreateStorageStoryboard(AlertLevel level)
    {
        Storyboard storyboard = new() { Children = { CreateAnimation(level) } };
        storyboard.Freeze();
        return storyboard;
    }
}
