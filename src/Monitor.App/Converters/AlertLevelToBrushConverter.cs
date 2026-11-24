using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Monitor.Core.Alerts;

namespace Monitor.App.Converters;

/// <summary>
/// <see cref="AlertLevel"/> を警告色または正常色の <see cref="Brush"/> へ変換する。
///
/// 以前の実装では <see cref="AlertLevel.None"/> 時に <see cref="Binding.DoNothing"/> を返していたが、
/// これにより以下の問題が生じていた:
/// 1. 初回評価時にローカル値が設定されず、TextBlock のメタデータ既定値（黒: #000000）で描画されてしまう。
/// 2. 警告状態（Caution / Critical）から正常（None）に復帰した際、DoNothing がローカル値を保持するため
///    警告色が解除されず残り続けてしまう（stale alert）。
///
/// 本実装では、None または未定義レベルの場合に正常時用の Brush（既定は <c>SidebarForegroundBrush</c>、
/// または <see cref="NormalBrush"/> / ConverterParameter で指定された Brush またはリソース名）を返す。
/// 警告時（Caution / Critical）はそれぞれ <c>AlertCautionBrush</c> / <c>AlertCriticalBrush</c> を返す。
///
/// 毎秒サンプリング経路でのアロケーションを避けるため、静的フォールバック Brush は作成時に Freeze し、
/// リソース解決も既存インスタンスを再利用する。
/// </summary>
public sealed class AlertLevelToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush FallbackForegroundBrush = CreateFrozenBrush(Color.FromRgb(0xF0, 0xF0, 0xF0));
    private static readonly SolidColorBrush FallbackSubTextBrush = CreateFrozenBrush(Color.FromRgb(0x9A, 0xA0, 0xA6));
    private static readonly SolidColorBrush FallbackCautionBrush = CreateFrozenBrush(Color.FromRgb(0xF0, 0xC2, 0x3C));
    private static readonly SolidColorBrush FallbackCriticalBrush = CreateFrozenBrush(Color.FromRgb(0xF0, 0x4A, 0x4A));

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>正常時（<see cref="AlertLevel.None"/>）に使用する既定 Brush（未設定時は SidebarForegroundBrush）。</summary>
    public Brush? NormalBrush { get; set; }

    /// <summary>注意時（<see cref="AlertLevel.Caution"/>）に使用する Brush（未設定時は AlertCautionBrush）。</summary>
    public Brush? CautionBrush { get; set; }

    /// <summary>危険時（<see cref="AlertLevel.Critical"/>）に使用する Brush（未設定時は AlertCriticalBrush）。</summary>
    public Brush? CriticalBrush { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not AlertLevel level || level == AlertLevel.None)
        {
            return ResolveNormalBrush(parameter);
        }

        return level switch
        {
            AlertLevel.Critical => CriticalBrush ?? ResolveResourceBrush("AlertCriticalBrush", FallbackCriticalBrush),
            AlertLevel.Caution => CautionBrush ?? ResolveResourceBrush("AlertCautionBrush", FallbackCautionBrush),
            _ => ResolveNormalBrush(parameter),
        };
    }

    private object ResolveNormalBrush(object? parameter)
    {
        if (parameter is Brush brush)
        {
            return brush;
        }

        if (parameter is string resourceKey)
        {
            return ResolveResourceBrush(resourceKey, FallbackForegroundBrush);
        }

        if (NormalBrush is not null)
        {
            return NormalBrush;
        }

        return ResolveResourceBrush("SidebarForegroundBrush", FallbackForegroundBrush);
    }

    private static Brush ResolveResourceBrush(string resourceKey, SolidColorBrush fallback)
    {
        if (Application.Current is not null &&
            Application.Current.TryFindResource(resourceKey) is Brush resBrush)
        {
            return resBrush;
        }

        return resourceKey switch
        {
            "SidebarForegroundBrush" => FallbackForegroundBrush,
            "SidebarSubTextBrush" => FallbackSubTextBrush,
            "AlertCautionBrush" => FallbackCautionBrush,
            "AlertCriticalBrush" => FallbackCriticalBrush,
            _ => fallback,
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
