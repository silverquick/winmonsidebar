using System.Windows;
using System.Windows.Media.Animation;
using Monitor.Core.Alerts;

namespace Monitor.App.Controls;

public static class AlertPulse
{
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
