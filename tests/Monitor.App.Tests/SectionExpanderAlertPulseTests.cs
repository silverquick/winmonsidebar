using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.App.Controls;
using Monitor.Core.Alerts;

namespace Monitor.App.Tests;

[TestClass]
public sealed class SectionExpanderAlertPulseTests
{
    [STATestMethod]
    [DataRow(AlertLevel.Caution, "AlertCautionBrush")]
    [DataRow(AlertLevel.Critical, "AlertCriticalBrush")]
    public void Template_UsesSharedPulseAndKeepsAlertColors(AlertLevel level, string brushKey)
    {
        var section = new SectionExpander();
        var template = section.Template;
        var pulseTrigger = FindPulseTrigger(template, level);
        Assert.HasCount(3, pulseTrigger.Conditions);

        var alertCondition = pulseTrigger.Conditions.Single(condition => Equals(condition.Value, level));
        var alertBinding = (Binding)alertCondition.Binding;
        Assert.AreEqual(nameof(SectionExpander.AlertLevel), alertBinding.Path.Path);
        Assert.AreEqual(RelativeSourceMode.Self, alertBinding.RelativeSource.Mode);

        var animationCondition = pulseTrigger.Conditions.Single(condition => Equals(condition.Value, true) && ((Binding)condition.Binding).RelativeSource is null);
        StorageDiskRowAlertStyleTests.AssertClientAreaAnimationBinding((Binding)animationCondition.Binding);
        var armedCondition = pulseTrigger.Conditions.Single(condition => Equals(condition.Value, true) && ((Binding)condition.Binding).RelativeSource is not null);
        Assert.AreSame(AlertPulse.IsArmedProperty, ((Binding)armedCondition.Binding).Path.PathParameters[0], "発報・昇格だけパルスする（降格では出さない）");

        var begin = (BeginStoryboard)pulseTrigger.EnterActions.Single();
        var stop = (StopStoryboard)pulseTrigger.ExitActions.Single();
        Assert.IsFalse(string.IsNullOrEmpty(begin.Name));
        Assert.AreEqual(begin.Name, stop.BeginStoryboardName);
        Assert.AreSame(begin, ((INameScope)template).FindName(stop.BeginStoryboardName));

        var expected = (DoubleAnimation)(level == AlertLevel.Caution
            ? AlertPulse.CautionStoryboard
            : AlertPulse.CriticalStoryboard).Children.Single();
        var animations = begin.Storyboard.Children.Cast<DoubleAnimation>().ToArray();
        CollectionAssert.AreEquivalent(
            new[] { "PART_AccentBar", "PART_Summary" }, animations.Select(Storyboard.GetTargetName).ToArray());
        foreach (var animation in animations)
        {
            Assert.AreEqual(nameof(UIElement.Opacity), Storyboard.GetTargetProperty(animation).Path);
            Assert.AreEqual(expected.From, animation.From);
            Assert.AreEqual(expected.To, animation.To);
            Assert.AreEqual(expected.Duration, animation.Duration);
            Assert.AreEqual(expected.RepeatBehavior, animation.RepeatBehavior);
            Assert.AreEqual(expected.AutoReverse, animation.AutoReverse);
            Assert.AreEqual(expected.FillBehavior, animation.FillBehavior);
        }

        var colorTrigger = template.Triggers.OfType<Trigger>()
            .Single(trigger => trigger.Property == SectionExpander.AlertLevelProperty && Equals(trigger.Value, level));
        var accentSetter = colorTrigger.Setters.OfType<Setter>().Single(setter => setter.TargetName == "PART_AccentBar");
        Assert.AreEqual(Shape.FillProperty, accentSetter.Property);
        Assert.AreEqual(brushKey, ((DynamicResourceExtension)accentSetter.Value).ResourceKey);
        var summarySetter = colorTrigger.Setters.OfType<Setter>().Single(setter => setter.TargetName == "PART_Summary");
        Assert.AreEqual(TextBlock.ForegroundProperty, summarySetter.Property);
        Assert.AreEqual(brushKey, ((DynamicResourceExtension)summarySetter.Value).ResourceKey);
    }

    [STATestMethod]
    public void Template_AlertLevelChangesPulseOnlyAccentAndSummary()
    {
        var section = new SectionExpander { IsExpanded = false };
        AlertPulse.SetIsLive(section, true);
        section.ApplyTemplate();

        var template = section.Template;
        var accent = (UIElement)template.FindName("PART_AccentBar", section);
        var summary = (UIElement)template.FindName("PART_Summary", section);
        var header = (UIElement)template.FindName("PART_Header", section);
        var content = (UIElement)template.FindName("PART_Content", section);

        bool animationsEnabled = SystemParameters.ClientAreaAnimation;
        Storyboard? previousStoryboard = null;
        foreach (var level in new[] { AlertLevel.Caution, AlertLevel.Critical })
        {
            section.AlertLevel = level;
            var trigger = FindPulseTrigger(template, level);
            var storyboard = ((BeginStoryboard)trigger.EnterActions.Single()).Storyboard;

            // 次の描画フレームを待たずにパルスの谷で不透明度を確かめる。
            double expectedOpacity = 1.0;
            if (animationsEnabled)
            {
                if (previousStoryboard is not null)
                {
                    AssertStopsOnNextFrame(previousStoryboard, section);
                }

                storyboard.SeekAlignedToLastTick(section, TimeSpan.FromMilliseconds(600), TimeSeekOrigin.BeginTime);
                expectedOpacity = level == AlertLevel.Caution ? 0.45 : 0.25;
                previousStoryboard = storyboard;
            }

            Assert.AreEqual(expectedOpacity, accent.Opacity, 1e-8);
            Assert.AreEqual(expectedOpacity, summary.Opacity, 1e-8);
            Assert.AreEqual(1.0, header.Opacity);
            Assert.AreEqual(1.0, content.Opacity);
        }

        // 降格（危険 → 注意）: 前のパルスを止め、注意のパルスは出さない（静的な注意色のまま）（B-29）。
        section.AlertLevel = AlertLevel.Caution;
        if (previousStoryboard is not null)
        {
            AssertStopsOnNextFrame(previousStoryboard, section);
            Storyboard cautionStoryboard = ((BeginStoryboard)FindPulseTrigger(template, AlertLevel.Caution).EnterActions.Single()).Storyboard;
            Assert.AreEqual(ClockState.Stopped, cautionStoryboard.GetCurrentState(section), "降格では注意のパルスを始めない");
        }

        Assert.AreEqual(1.0, accent.Opacity);
        Assert.AreEqual(1.0, summary.Opacity);

        // 再び昇格すれば、パルスする。
        section.AlertLevel = AlertLevel.Critical;
        section.AlertLevel = AlertLevel.None;
        if (previousStoryboard is not null)
        {
            AssertStopsOnNextFrame(previousStoryboard, section);
        }

        Assert.AreEqual(1.0, accent.Opacity);
        Assert.AreEqual(1.0, summary.Opacity);
    }

    /// <summary>常駐中に OS のアニメーション設定を切り替えたときに、見出しのパルスの停止と開始が追従する（B-27 のレビュー対応）。</summary>
    [STATestMethod]
    public void Template_PulseFollowsClientAreaAnimationChanges()
    {
        using var animation = new ClientAreaAnimationOverride(true);
        var section = new SectionExpander { IsExpanded = false };
        AlertPulse.SetIsLive(section, true);
        section.ApplyTemplate();
        var accent = (UIElement)section.Template.FindName("PART_AccentBar", section);
        Storyboard caution = ((BeginStoryboard)FindPulseTrigger(section.Template, AlertLevel.Caution).EnterActions.Single()).Storyboard;
        Storyboard critical = ((BeginStoryboard)FindPulseTrigger(section.Template, AlertLevel.Critical).EnterActions.Single()).Storyboard;

        section.AlertLevel = AlertLevel.Caution;
        AlertPulseTestSupport.PumpFrame();
        Assert.AreEqual(ClockState.Active, caution.GetCurrentState(section));
        caution.SeekAlignedToLastTick(section, TimeSpan.FromMilliseconds(600), TimeSeekOrigin.BeginTime);
        Assert.AreEqual(0.45, accent.Opacity, 1e-8);

        // パルス中に無効にすると止まる。
        animation.Set(false);
        AssertStopsOnNextFrame(caution, section);
        Assert.AreEqual(1.0, accent.Opacity);

        // 無効の間の昇格ではパルスしない。
        section.AlertLevel = AlertLevel.Critical;
        AlertPulseTestSupport.PumpFrame();
        Assert.AreEqual(ClockState.Stopped, StateOrStopped(critical, section));

        // 有効に戻すと、現在のレベルのパルスが始まる。
        animation.Set(true);
        AlertPulseTestSupport.PumpFrame();
        Assert.AreEqual(ClockState.Active, critical.GetCurrentState(section));

        section.AlertLevel = AlertLevel.None;
        AssertStopsOnNextFrame(critical, section);
    }

    private static ClockState StateOrStopped(Storyboard storyboard, FrameworkElement element)
    {
        try
        {
            return storyboard.GetCurrentState(element);
        }
        catch (InvalidOperationException)
        {
            return ClockState.Stopped; // 一度も開始していない
        }
    }

    private static MultiDataTrigger FindPulseTrigger(ControlTemplate template, AlertLevel level)
    {
        return template.Triggers.OfType<MultiDataTrigger>()
            .Single(trigger => trigger.Conditions.Any(condition => Equals(condition.Value, level)));
    }

    private static void AssertStopsOnNextFrame(Storyboard storyboard, SectionExpander section)
    {
        // StopStoryboard を反映するため、描画を1フレーム要求する。
        EventHandler requestFrame = static (_, _) => { };
        CompositionTarget.Rendering += requestFrame;
        try
        {
            Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.Background);
        }
        finally
        {
            CompositionTarget.Rendering -= requestFrame;
        }

        Assert.AreEqual(ClockState.Stopped, storyboard.GetCurrentState(section));
    }
}
