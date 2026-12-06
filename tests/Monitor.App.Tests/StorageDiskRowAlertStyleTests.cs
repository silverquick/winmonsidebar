using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.App.Controls;
using Monitor.App.ViewModels;
using Monitor.Core.Alerts;

namespace Monitor.App.Tests;

/// <summary>
/// ストレージ欄の物理ディスク見出し行の警告表示（左端マーカー・原因のバッジ・解除待ちの破線）と、
/// ボリューム行のツリー線、欄全体の高さを検証する（B-27）。
/// </summary>
[TestClass]
public sealed class StorageDiskRowAlertStyleTests
{
    private static readonly Color CautionColor = Color.FromRgb(0xF0, 0xC2, 0x3C);
    private static readonly Color CriticalColor = Color.FromRgb(0xF0, 0x4A, 0x4A);
    private static readonly Color SubTextColor = Color.FromRgb(0x9A, 0xA0, 0xA6);
    private static readonly Color IdleColor = Color.FromRgb(0x56, 0x5B, 0x62);
    private static readonly Color MarkerNormalColor = Color.FromRgb(0x4A, 0x50, 0x58);
    private static readonly Color BadgeNormalColor = Color.FromRgb(0x34, 0x39, 0x3F);

    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static ResourceDictionary LoadDarkTheme() =>
        (ResourceDictionary)Application.LoadComponent(new Uri("/Monitor.App;component/Themes/Dark.xaml", UriKind.Relative));

    private static XElement LoadTemplate(string key)
    {
        var document = XDocument.Load(System.IO.Path.Combine(AppContext.BaseDirectory, "TestData", "SidebarWindow.xaml"));
        return document.Descendants(Presentation + "DataTemplate").Single(dt => (string?)dt.Attribute(Xaml + "Key") == key);
    }

    private static StorageRowViewModel CreateDiskRow(
        AlertLevel busy, AlertLevel temperature, bool holding = false, string busyText = "100%")
    {
        var row = new StorageRowViewModel("#0");
        row.UpdateAsDisk(
            "Test Disk", "SATA HDD", "·", "1.2M", busyText, "40°C", 0, "",
            alertLevel: busy > temperature ? busy : temperature,
            busyAlertLevel: busy,
            temperatureAlertLevel: temperature,
            isBusyAlertHolding: holding);
        return row;
    }

    /// <param name="live">画面に表示済みの要素として扱う（読み込み前の初期化の変化は発報としてパルスしない）。</param>
    private static T Styled<T>(ResourceDictionary resources, string styleKey, object dataContext, bool live = true) where T : FrameworkElement, new()
    {
        var element = new T();
        AlertPulse.SetIsLive(element, live);
        element.DataContext = dataContext;
        element.Style = (Style)resources[styleKey];
        element.ApplyTemplate();
        Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.DataBind);
        return element;
    }

    private static Color ColorOf(Brush brush) => ((SolidColorBrush)brush).Color;

    // ----- 見出し行の背景・マーカー -----

    [STATestMethod]
    public void HeaderStyle_HasNoBorderAndUsesBrighterBackground()
    {
        ResourceDictionary resources = LoadDarkTheme();
        Border header = Styled<Border>(resources, "StorageDiskHeaderStyle", CreateDiskRow(AlertLevel.Critical, AlertLevel.Critical));

        Assert.AreEqual(new Thickness(0), header.BorderThickness, "行全体の枠はやめた");
        Assert.IsNull(header.BorderBrush);
        Assert.IsNull(header.Effect, "グローは使わない");
        Assert.AreEqual(Color.FromArgb(0x0D, 0xFF, 0xFF, 0xFF), ColorOf(header.Background));
        Assert.IsFalse(((Style)resources["StorageDiskHeaderStyle"]).Triggers.Any(), "警告の状態で見出し行の背景を変えない");
    }

    [STATestMethod]
    [DataRow(AlertLevel.None, AlertLevel.None, AlertLevel.None)]
    [DataRow(AlertLevel.Caution, AlertLevel.None, AlertLevel.Caution)]
    [DataRow(AlertLevel.None, AlertLevel.Caution, AlertLevel.Caution)]
    [DataRow(AlertLevel.Caution, AlertLevel.Critical, AlertLevel.Critical)]
    [DataRow(AlertLevel.Critical, AlertLevel.Caution, AlertLevel.Critical)]
    public void Marker_IsAlwaysPresent_AndUsesTheHigherOfBusyAndTemperature(AlertLevel busy, AlertLevel temperature, AlertLevel expected)
    {
        ResourceDictionary resources = LoadDarkTheme();
        Rectangle marker = Styled<Rectangle>(resources, "StorageRowMarkerStyle", CreateDiskRow(busy, temperature));

        Assert.AreEqual(3.0, marker.Width);
        Assert.AreEqual(HorizontalAlignment.Left, marker.HorizontalAlignment);
        Color expectedColor = expected switch
        {
            AlertLevel.Caution => CautionColor,
            AlertLevel.Critical => CriticalColor,
            _ => MarkerNormalColor,
        };
        Assert.AreEqual(expectedColor, ColorOf(marker.Fill));
    }

    [STATestMethod]
    public void Marker_StaysAlertColoredWhileBusyAlertIsHolding()
    {
        ResourceDictionary resources = LoadDarkTheme();
        Rectangle marker = Styled<Rectangle>(resources, "StorageRowMarkerStyle", CreateDiskRow(AlertLevel.Critical, AlertLevel.None, holding: true, busyText: "0%"));
        Assert.AreEqual(CriticalColor, ColorOf(marker.Fill));
    }

    // ----- バッジ -----

    [STATestMethod]
    [DataRow(AlertLevel.None, AlertLevel.None)]
    [DataRow(AlertLevel.Caution, AlertLevel.None)]
    [DataRow(AlertLevel.Critical, AlertLevel.None)]
    [DataRow(AlertLevel.None, AlertLevel.Caution)]
    [DataRow(AlertLevel.None, AlertLevel.Critical)]
    [DataRow(AlertLevel.Caution, AlertLevel.Critical)]
    public void Badges_JudgeBusyAndTemperatureSeparately(AlertLevel busy, AlertLevel temperature)
    {
        ResourceDictionary resources = LoadDarkTheme();
        StorageRowViewModel row = CreateDiskRow(busy, temperature);
        Border busyBadge = Styled<Border>(resources, "StorageBusyBadgeStyle", row);
        Border temperatureBadge = Styled<Border>(resources, "StorageTemperatureBadgeStyle", row);
        TextBlock busyText = Styled<TextBlock>(resources, "StorageBusyStyle", row);

        Assert.AreEqual(ExpectedBadgeColor(busy), ColorOf(busyBadge.BorderBrush), "Busy バッジは BusyAlertLevel だけを見る");
        Assert.AreEqual(ExpectedBadgeColor(temperature), ColorOf(temperatureBadge.BorderBrush), "温度バッジは TemperatureAlertLevel だけを見る");
        Assert.AreEqual(busy == AlertLevel.None ? SubTextColor : ExpectedBadgeColor(busy), ColorOf(busyText.Foreground));
        Assert.AreEqual(new Thickness(1), busyBadge.BorderThickness, "枠の太さは警告の有無で変えない（行の高さ・幅を変えない）");
        Assert.AreEqual(new Thickness(1), temperatureBadge.BorderThickness);
        Assert.IsNull(busyBadge.Background, "半透明の背景は使わない");
        Assert.IsNull(temperatureBadge.Background);
    }

    private static Color ExpectedBadgeColor(AlertLevel level) => level switch
    {
        AlertLevel.Caution => CautionColor,
        AlertLevel.Critical => CriticalColor,
        _ => BadgeNormalColor,
    };

    [STATestMethod]
    [DataRow(AlertLevel.Caution)]
    [DataRow(AlertLevel.Critical)]
    public void Holding_ShowsDashedBusyBadge_AndRestoresTheNumberColor(AlertLevel busy)
    {
        ResourceDictionary resources = LoadDarkTheme();
        StorageRowViewModel row = CreateDiskRow(busy, AlertLevel.None, holding: true, busyText: "0%");
        Border busyBadge = Styled<Border>(resources, "StorageBusyBadgeStyle", row);
        Rectangle dashed = Styled<Rectangle>(resources, "StorageBusyHoldBadgeStyle", row);
        TextBlock busyText = Styled<TextBlock>(resources, "StorageBusyStyle", row);

        Assert.AreEqual(Colors.Transparent, ColorOf(busyBadge.BorderBrush), "解除待ちは実線を消して破線に任せる");
        Assert.AreEqual(Visibility.Visible, dashed.Visibility);
        Assert.IsTrue(dashed.StrokeDashArray.Count > 0, "解除待ちの枠は破線");
        Assert.AreEqual(busy == AlertLevel.Critical ? CriticalColor : CautionColor, ColorOf(dashed.Stroke), "破線の色は発報中のレベルのまま");
        Assert.AreEqual(SubTextColor, ColorOf(busyText.Foreground), "数字は通常色に戻す（0% が赤く見える矛盾をなくす）");
    }

    [STATestMethod]
    public void NotHolding_HidesDashedBadge_AndKeepsAlertColoredNumber()
    {
        ResourceDictionary resources = LoadDarkTheme();
        StorageRowViewModel row = CreateDiskRow(AlertLevel.Caution, AlertLevel.None, holding: false, busyText: "97%");
        Rectangle dashed = Styled<Rectangle>(resources, "StorageBusyHoldBadgeStyle", row);
        TextBlock busyText = Styled<TextBlock>(resources, "StorageBusyStyle", row);

        Assert.AreEqual(Visibility.Collapsed, dashed.Visibility);
        Assert.AreEqual(CautionColor, ColorOf(busyText.Foreground));
    }

    [STATestMethod]
    public void Holding_DoesNotAffectTemperatureBadge()
    {
        ResourceDictionary resources = LoadDarkTheme();
        StorageRowViewModel row = CreateDiskRow(AlertLevel.Critical, AlertLevel.Caution, holding: true, busyText: "0%");
        Border temperatureBadge = Styled<Border>(resources, "StorageTemperatureBadgeStyle", row);
        Rectangle marker = Styled<Rectangle>(resources, "StorageRowMarkerStyle", row);

        Assert.AreEqual(CautionColor, ColorOf(temperatureBadge.BorderBrush), "温度警告は解除待ちと無関係に実線");
        Assert.AreEqual(CriticalColor, ColorOf(marker.Fill));
    }

    [STATestMethod]
    public void ZeroValues_AreDimmed()
    {
        ResourceDictionary resources = LoadDarkTheme();
        var row = new StorageRowViewModel("#0");
        row.UpdateAsDisk("Test", "SATA SSD", "·", "·", "0%", "30°C", 0, "", AlertLevel.None);

        Assert.AreEqual(IdleColor, ColorOf(Styled<TextBlock>(resources, "StorageReadStyle", row).Foreground));
        Assert.AreEqual(IdleColor, ColorOf(Styled<TextBlock>(resources, "StorageWriteStyle", row).Foreground));
        Assert.AreEqual(IdleColor, ColorOf(Styled<TextBlock>(resources, "StorageBusyStyle", row).Foreground));

        row.UpdateAsDisk("Test", "SATA SSD", "12M", "3.4M", "5%", "30°C", 0, "", AlertLevel.None);
        Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.DataBind);
        Assert.AreEqual(ColorOf((Brush)resources["DiskAccentBrush"]), ColorOf(Styled<TextBlock>(resources, "StorageReadStyle", row).Foreground));
        Assert.AreEqual(ColorOf((Brush)resources["DiskWriteAccentBrush"]), ColorOf(Styled<TextBlock>(resources, "StorageWriteStyle", row).Foreground));
        Assert.AreEqual(SubTextColor, ColorOf(Styled<TextBlock>(resources, "StorageBusyStyle", row).Foreground));
    }

    [STATestMethod]
    [DataRow(AlertLevel.None, (byte)0x7C, (byte)0x87, (byte)0x94)]
    [DataRow(AlertLevel.Caution, (byte)0xF0, (byte)0xC2, (byte)0x3C)]
    [DataRow(AlertLevel.Critical, (byte)0xF0, (byte)0x4A, (byte)0x4A)]
    public void GaugeBar_IsBlueGrayUnlessCapacityAlert(AlertLevel level, byte r, byte g, byte b)
    {
        ResourceDictionary resources = LoadDarkTheme();
        var row = new StorageRowViewModel("C:");
        row.UpdateAsVolume(StorageRowKind.Volume, "C:", "System", true, true, 50, "50%", "1 / 2 TB", "", level);
        GaugeBar bar = Styled<GaugeBar>(resources, "StorageGaugeBarStyle", row);
        Assert.AreEqual(Color.FromRgb(r, g, b), ColorOf(bar.Foreground));
    }

    // ----- パルス -----

    [STATestMethod]
    [DataRow("StorageRowMarkerStyle", "AlertLevel")]
    [DataRow("StorageBusyBadgeStyle", "BusyAlertLevel")]
    [DataRow("StorageTemperatureBadgeStyle", "TemperatureAlertLevel")]
    public void Pulse_ReusesSharedStoryboards_RespectsClientAreaAnimation_AndStopsOnExit(string styleKey, string levelPath)
    {
        var style = (Style)LoadDarkTheme()[styleKey];

        AssertPulseTrigger(style, levelPath, AlertLevel.Caution, AlertPulse.CautionStoryboard);
        AssertPulseTrigger(style, levelPath, AlertLevel.Critical, AlertPulse.CriticalStoryboard);
        Assert.AreEqual(2, style.Triggers.OfType<MultiDataTrigger>().Count(), "パルスは注意と危険の 2 つだけ");
    }

    private static void AssertPulseTrigger(Style style, string levelPath, AlertLevel level, Storyboard expected)
    {
        MultiDataTrigger trigger = style.Triggers.OfType<MultiDataTrigger>().Single(t =>
            t.Conditions.Any(c => c.Binding is Binding b && b.Path?.Path == levelPath && Equals(c.Value, level)));

        Assert.AreEqual(3, trigger.Conditions.Count);
        Condition animation = trigger.Conditions.Single(c => !Equals(c.Value, level) && ((Binding)c.Binding).RelativeSource is null);
        Condition armed = trigger.Conditions.Single(c => ((Binding)c.Binding).RelativeSource is not null);
        Assert.AreSame(AlertPulse.IsArmedProperty, ((Binding)armed.Binding).Path.PathParameters[0], "発報・昇格だけパルスする（降格では出さない）");
        AssertClientAreaAnimationBinding((Binding)animation.Binding);
        Assert.AreEqual("True", animation.Value?.ToString());

        var begin = (BeginStoryboard)trigger.EnterActions.Single();
        Assert.AreSame(expected, begin.Storyboard, "共通の AlertPulse の Storyboard を再利用する");
        Assert.IsFalse(string.IsNullOrEmpty(begin.Name));
        Assert.AreEqual(begin.Name, ((StopStoryboard)trigger.ExitActions.Single()).BeginStoryboardName,
            "レベルが変わったら進行中のパルスを止める");
    }

    /// <summary>OS のアニメーション設定は、読み込み時の bool を固定する x:Static ではなく、静的プロパティへの
    /// バインド（StaticPropertyChanged で追従する）で参照する。</summary>
    internal static void AssertClientAreaAnimationBinding(Binding binding)
    {
        Assert.IsNull(binding.Source, "x:Static の値を Source に固定しない");
        PropertyInfo property = binding.Path.PathParameters.OfType<PropertyInfo>().Single();
        Assert.AreEqual(typeof(SystemParameters), property.DeclaringType);
        Assert.AreEqual(nameof(SystemParameters.ClientAreaAnimation), property.Name);
    }

    [TestMethod]
    [DataRow(AlertLevel.Caution, 0.45, 2)]
    [DataRow(AlertLevel.Critical, 0.25, 3)]
    public void SharedPulseStoryboard_AnimatesOnlyTheStyledElementsOpacity(AlertLevel level, double to, int repeats)
    {
        Storyboard storyboard = level == AlertLevel.Caution ? AlertPulse.CautionStoryboard : AlertPulse.CriticalStoryboard;
        Assert.IsTrue(storyboard.IsFrozen, "共通の Storyboard は凍結して共有する");
        var animation = (DoubleAnimation)storyboard.Children.Single();
        Assert.IsNull(Storyboard.GetTargetName(animation), "スタイル適用先そのもの（マーカー・バッジ枠）を動かす");
        Assert.AreEqual(nameof(UIElement.Opacity), Storyboard.GetTargetProperty(animation).Path);
        Assert.AreEqual(1.0, animation.From);
        Assert.AreEqual(to, animation.To);
        Assert.AreEqual(TimeSpan.FromSeconds(0.6), animation.Duration.TimeSpan, "1 周期 1.2 秒（下げ 0.6 秒、戻し 0.6 秒）");
        Assert.IsTrue(animation.AutoReverse);
        Assert.AreEqual(new RepeatBehavior(repeats), animation.RepeatBehavior);
        Assert.AreEqual(FillBehavior.Stop, animation.FillBehavior, "終了後は静的な表示（不透明度 1.0）に戻す");
    }

    /// <summary>実際の要素に、発報 → 昇格 → 解除待ちに入る → 解除待ちから出る → 解除 の順に状態を流し、
    /// マーカーと Busy バッジの枠の Opacity とクロックの状態を確かめる。</summary>
    [STATestMethod]
    public void Pulse_RuntimeSequence_StartsOnAlertAndPromotion_StopsOnHoldingAndClear()
    {
        using var animation = new ClientAreaAnimationOverride(true);
        ResourceDictionary resources = LoadDarkTheme();
        var row = new StorageRowViewModel("#0");
        UpdateBusy(row, AlertLevel.None, holding: false, "10%");
        Rectangle marker = Styled<Rectangle>(resources, "StorageRowMarkerStyle", row);
        Border busyBadge = Styled<Border>(resources, "StorageBusyBadgeStyle", row);
        Border temperatureBadge = Styled<Border>(resources, "StorageTemperatureBadgeStyle", row);
        Storyboard caution = AlertPulse.CautionStoryboard;
        Storyboard critical = AlertPulse.CriticalStoryboard;

        Assert.AreEqual(ClockState.Stopped, StateOf(caution, busyBadge));
        Assert.AreEqual(1.0, busyBadge.Opacity);

        // 発報（注意）: マーカーと Busy バッジがパルスする。温度バッジは動かない。
        UpdateBusy(row, AlertLevel.Caution, holding: false, "97%");
        Assert.AreEqual(ClockState.Active, StateOf(caution, marker));
        Assert.AreEqual(ClockState.Active, StateOf(caution, busyBadge));
        Assert.AreEqual(ClockState.Stopped, StateOf(caution, temperatureBadge));
        AssertTrough(caution, busyBadge, 0.45);
        AssertTrough(caution, marker, 0.45);
        Assert.AreEqual(1.0, temperatureBadge.Opacity);

        // 昇格（危険）: 注意のパルスを止め、危険のパルスを始める。
        UpdateBusy(row, AlertLevel.Critical, holding: false, "100%");
        AlertPulseTestSupport.PumpFrame();
        Assert.AreEqual(ClockState.Stopped, StateOf(caution, busyBadge));
        Assert.AreEqual(ClockState.Stopped, StateOf(caution, marker));
        Assert.AreEqual(ClockState.Active, StateOf(critical, busyBadge));
        Assert.AreEqual(ClockState.Active, StateOf(critical, marker));
        AssertTrough(critical, busyBadge, 0.25);
        AssertTrough(critical, marker, 0.25);

        // 解除待ちに入る: Busy バッジのパルスを止める（実線枠は透明、破線に切り替わる）。原因が Busy の解除待ちだけの
        // マーカーも止める（色は警告色のまま）。
        UpdateBusy(row, AlertLevel.Critical, holding: true, "0%");
        AlertPulseTestSupport.PumpFrame();
        Assert.AreEqual(ClockState.Stopped, StateOf(critical, busyBadge));
        Assert.AreEqual(1.0, busyBadge.Opacity);
        Assert.AreEqual(ClockState.Stopped, StateOf(critical, marker), "原因が Busy の解除待ちだけなら、マーカーもパルスしない");
        Assert.AreEqual(1.0, marker.Opacity);
        Assert.AreEqual(CriticalColor, ColorOf(marker.Fill));

        // 解除待ちから出る: パルスを新しく始めない。実線枠は不透明度 1.0 の静的な警告色で戻る。
        UpdateBusy(row, AlertLevel.Critical, holding: false, "100%");
        AlertPulseTestSupport.PumpFrame();
        Assert.AreEqual(ClockState.Stopped, StateOf(critical, busyBadge));
        Assert.AreEqual(ClockState.Stopped, StateOf(caution, busyBadge));
        Assert.AreEqual(1.0, busyBadge.Opacity);
        Assert.AreEqual(CriticalColor, ColorOf(busyBadge.BorderBrush));

        // 解除: すべて止まり、不透明度 1.0 に戻る。
        UpdateBusy(row, AlertLevel.None, holding: false, "10%");
        AlertPulseTestSupport.PumpFrame();
        Assert.AreEqual(ClockState.Stopped, StateOf(critical, marker));
        Assert.AreEqual(1.0, marker.Opacity);
        Assert.AreEqual(1.0, busyBadge.Opacity);
    }

    /// <summary>降格（危険 → 注意）では前のパルスを止め、注意のパルスは出さない。再び昇格すれば出す（B-29）。</summary>
    [STATestMethod]
    public void Pulse_Demotion_StopsPulseAndShowsStaticCaution()
    {
        using var animation = new ClientAreaAnimationOverride(true);
        ResourceDictionary resources = LoadDarkTheme();
        StorageRowViewModel row = CreateDiskRow(AlertLevel.None, AlertLevel.None, busyText: "10%");
        Rectangle marker = Styled<Rectangle>(resources, "StorageRowMarkerStyle", row);
        Border temperatureBadge = Styled<Border>(resources, "StorageTemperatureBadgeStyle", row);

        void Temperature(AlertLevel level)
        {
            row.UpdateAsDisk("Test Disk", "SATA HDD", "·", "1.2M", "10%", "60°C", 0, "",
                alertLevel: level, busyAlertLevel: AlertLevel.None, temperatureAlertLevel: level);
            AlertPulseTestSupport.PumpBindings();
            AlertPulseTestSupport.PumpFrame();
        }

        Temperature(AlertLevel.Critical);
        Assert.AreEqual(ClockState.Active, StateOf(AlertPulse.CriticalStoryboard, temperatureBadge));
        Assert.AreEqual(ClockState.Active, StateOf(AlertPulse.CriticalStoryboard, marker));

        Temperature(AlertLevel.Caution);
        Assert.AreEqual(ClockState.Stopped, StateOf(AlertPulse.CriticalStoryboard, temperatureBadge));
        Assert.AreEqual(ClockState.Stopped, StateOf(AlertPulse.CautionStoryboard, temperatureBadge), "降格では注意のパルスを始めない");
        Assert.AreEqual(ClockState.Stopped, StateOf(AlertPulse.CautionStoryboard, marker));
        Assert.AreEqual(1.0, temperatureBadge.Opacity);
        Assert.AreEqual(1.0, marker.Opacity);
        Assert.AreEqual(CautionColor, ColorOf(temperatureBadge.BorderBrush), "静的な注意色は表示する");
        Assert.AreEqual(CautionColor, ColorOf(marker.Fill));

        // アニメーション設定を無効 → 有効に戻しても、降格後の注意ではパルスしない。
        animation.Set(false);
        animation.Set(true);
        AlertPulseTestSupport.PumpFrame();
        Assert.AreEqual(ClockState.Stopped, StateOf(AlertPulse.CautionStoryboard, temperatureBadge));

        // 解除 → 発報は注意でもパルスする。
        Temperature(AlertLevel.None);
        Temperature(AlertLevel.Caution);
        Assert.AreEqual(ClockState.Active, StateOf(AlertPulse.CautionStoryboard, temperatureBadge));
    }

    /// <summary>解除待ちの間に OS のアニメーション設定を無効 → 有効へ戻しても、隠れた Busy バッジのパルスは始まらない（B-29）。</summary>
    [STATestMethod]
    public void Pulse_BusyBadge_DoesNotStartWhileHoldingWhenAnimationReenabled()
    {
        using var animation = new ClientAreaAnimationOverride(true);
        ResourceDictionary resources = LoadDarkTheme();
        var row = new StorageRowViewModel("#0");
        UpdateBusy(row, AlertLevel.None, holding: false, "10%");
        Border busyBadge = Styled<Border>(resources, "StorageBusyBadgeStyle", row);

        UpdateBusy(row, AlertLevel.Critical, holding: false, "100%");
        Assert.AreEqual(ClockState.Active, StateOf(AlertPulse.CriticalStoryboard, busyBadge));

        animation.Set(false);
        UpdateBusy(row, AlertLevel.Critical, holding: true, "0%");
        animation.Set(true);
        AlertPulseTestSupport.PumpFrame();
        Assert.AreEqual(ClockState.Stopped, StateOf(AlertPulse.CriticalStoryboard, busyBadge), "解除待ちの裏でパルスを始めない");
        Assert.AreEqual(1.0, busyBadge.Opacity);

        UpdateBusy(row, AlertLevel.Critical, holding: false, "100%");
        Assert.AreEqual(ClockState.Stopped, StateOf(AlertPulse.CriticalStoryboard, busyBadge), "解除待ちから出ただけでは始めない");
    }

    /// <summary>温度が別の原因として同じレベルにあるときは、Busy が解除待ちでもマーカーはパルスできる。</summary>
    [STATestMethod]
    public void Pulse_Marker_StillPulsesWhenTemperatureIsAlsoACause_DuringBusyHolding()
    {
        using var animation = new ClientAreaAnimationOverride(true);
        ResourceDictionary resources = LoadDarkTheme();
        var row = new StorageRowViewModel("#0");
        row.UpdateAsDisk("T", "SATA HDD", "·", "1.2M", "0%", "70°C", 0, "", AlertLevel.None);
        Rectangle marker = Styled<Rectangle>(resources, "StorageRowMarkerStyle", row);

        row.UpdateAsDisk("T", "SATA HDD", "·", "1.2M", "0%", "70°C", 0, "",
            alertLevel: AlertLevel.Critical, busyAlertLevel: AlertLevel.Critical, temperatureAlertLevel: AlertLevel.Critical, isBusyAlertHolding: true);
        AlertPulseTestSupport.PumpBindings();
        AlertPulseTestSupport.PumpFrame();
        Assert.AreEqual(ClockState.Active, StateOf(AlertPulse.CriticalStoryboard, marker));
    }

    /// <summary>同じ更新で、解除待ち（注意）を抜けて危険へ昇格すると、Busy バッジはパルスする（レベルより先に抑止を更新する）。</summary>
    [STATestMethod]
    public void Pulse_BusyBadge_PulsesWhenLeavingHoldingAndPromotingInTheSameUpdate()
    {
        using var animation = new ClientAreaAnimationOverride(true);
        ResourceDictionary resources = LoadDarkTheme();
        var row = new StorageRowViewModel("#0");
        UpdateBusy(row, AlertLevel.None, holding: false, "10%");
        Border busyBadge = Styled<Border>(resources, "StorageBusyBadgeStyle", row);
        UpdateBusy(row, AlertLevel.Caution, holding: false, "97%");
        UpdateBusy(row, AlertLevel.Caution, holding: true, "0%");
        Assert.AreEqual(ClockState.Stopped, StateOf(AlertPulse.CautionStoryboard, busyBadge));

        UpdateBusy(row, AlertLevel.Critical, holding: false, "100%");
        Assert.AreEqual(ClockState.Active, StateOf(AlertPulse.CriticalStoryboard, busyBadge));
    }

    /// <summary>取得不能（—）からの復帰では、同じ警告をパルスさせない。復帰後に上がれば、パルスする。</summary>
    [STATestMethod]
    public void Pulse_RecoveryFromUnavailable_IsNotAnAlert()
    {
        using var animation = new ClientAreaAnimationOverride(true);
        ResourceDictionary resources = LoadDarkTheme();
        StorageRowViewModel row = CreateDiskRow(AlertLevel.None, AlertLevel.None, busyText: "10%");
        Border temperatureBadge = Styled<Border>(resources, "StorageTemperatureBadgeStyle", row);
        Rectangle marker = Styled<Rectangle>(resources, "StorageRowMarkerStyle", row);

        void Temperature(AlertLevel level)
        {
            row.UpdateAsDisk("Test Disk", "SATA HDD", "·", "1.2M", "10%", "60°C", 0, "",
                alertLevel: level, busyAlertLevel: AlertLevel.None, temperatureAlertLevel: level);
            AlertPulseTestSupport.PumpBindings();
            AlertPulseTestSupport.PumpFrame();
        }

        Temperature(AlertLevel.Critical);
        Assert.AreEqual(ClockState.Active, StateOf(AlertPulse.CriticalStoryboard, temperatureBadge));
        row.MarkDiskUnavailable();
        AlertPulseTestSupport.PumpBindings();
        AlertPulseTestSupport.PumpFrame();
        Temperature(AlertLevel.Critical);
        Assert.AreEqual(ClockState.Stopped, StateOf(AlertPulse.CriticalStoryboard, temperatureBadge), "復帰は発報ではない");
        Assert.AreEqual(ClockState.Stopped, StateOf(AlertPulse.CriticalStoryboard, marker));
        Assert.AreEqual(CriticalColor, ColorOf(temperatureBadge.BorderBrush), "色は表示する");

        Temperature(AlertLevel.None);
        Temperature(AlertLevel.Caution);
        Assert.AreEqual(ClockState.Active, StateOf(AlertPulse.CautionStoryboard, temperatureBadge), "復帰後の新しい発報はパルスする");
    }

    /// <summary>要素の初期化で、すでにある警告が初めて渡されても、パルスしない（発報ではない）。</summary>
    [STATestMethod]
    public void Pulse_InitialBindingOfAnExistingAlert_IsNotAnAlert()
    {
        using var animation = new ClientAreaAnimationOverride(true);
        ResourceDictionary resources = LoadDarkTheme();
        StorageRowViewModel row = CreateDiskRow(AlertLevel.Critical, AlertLevel.Critical);
        Border busyBadge = Styled<Border>(resources, "StorageBusyBadgeStyle", row, live: false);
        AlertPulseTestSupport.PumpFrame();
        Assert.AreEqual(ClockState.Stopped, StateOf(AlertPulse.CriticalStoryboard, busyBadge));
        Assert.AreEqual(CriticalColor, ColorOf(busyBadge.BorderBrush));

        // 読み込み後に別の警告が上がれば、パルスする。
        AlertPulse.SetIsLive(busyBadge, true);
        UpdateBusy(row, AlertLevel.None, holding: false, "10%");
        UpdateBusy(row, AlertLevel.Caution, holding: false, "97%");
        Assert.AreEqual(ClockState.Active, StateOf(AlertPulse.CautionStoryboard, busyBadge));
    }

    /// <summary>指摘 7: 個別の温度だけが欠測（—）して戻っても、発報としてパルスしない。行の最初の更新（初回実測）もパルスしない。</summary>
    [STATestMethod]
    public void Pulse_TemperatureDropoutAndFirstMeasurement_AreNotAlerts()
    {
        using var animation = new ClientAreaAnimationOverride(true);
        ResourceDictionary resources = LoadDarkTheme();
        var row = new StorageRowViewModel("#0");
        Border temperatureBadge = Styled<Border>(resources, "StorageTemperatureBadgeStyle", row);
        Rectangle marker = Styled<Rectangle>(resources, "StorageRowMarkerStyle", row);

        void Update(AlertLevel level, bool known)
        {
            row.UpdateAsDisk("Test Disk", "SATA HDD", "·", "1.2M", "10%", known ? "100°C" : "—", 0, "",
                alertLevel: level, busyAlertLevel: AlertLevel.None, temperatureAlertLevel: level, temperatureKnown: known);
            AlertPulseTestSupport.PumpBindings();
            AlertPulseTestSupport.PumpFrame();
        }

        Update(AlertLevel.Critical, known: true); // 初回実測（アプリの起動直後など）
        Assert.AreEqual(ClockState.Stopped, StateOf(AlertPulse.CriticalStoryboard, temperatureBadge), "初回実測は発報ではない");
        Assert.AreEqual(ClockState.Stopped, StateOf(AlertPulse.CriticalStoryboard, marker));
        Update(AlertLevel.None, known: false);
        Update(AlertLevel.Critical, known: true);
        Assert.AreEqual(ClockState.Stopped, StateOf(AlertPulse.CriticalStoryboard, temperatureBadge), "個別の欠測からの復帰は発報ではない");
        Assert.AreEqual(ClockState.Stopped, StateOf(AlertPulse.CriticalStoryboard, marker));

        Update(AlertLevel.None, known: true);
        Update(AlertLevel.Caution, known: true);
        Assert.AreEqual(ClockState.Active, StateOf(AlertPulse.CautionStoryboard, temperatureBadge), "実際の発報はパルスする");
    }

    [STATestMethod]
    public void Pulse_TemperatureBadge_StartsOnTemperatureAlertOnly()
    {
        using var animation = new ClientAreaAnimationOverride(true);
        ResourceDictionary resources = LoadDarkTheme();
        StorageRowViewModel row = CreateDiskRow(AlertLevel.None, AlertLevel.None, busyText: "10%");
        Border busyBadge = Styled<Border>(resources, "StorageBusyBadgeStyle", row);
        Border temperatureBadge = Styled<Border>(resources, "StorageTemperatureBadgeStyle", row);

        row.UpdateAsDisk("Test Disk", "SATA HDD", "·", "1.2M", "10%", "60°C", 0, "",
            AlertLevel.Caution, AlertLevel.None, AlertLevel.Caution);
        AlertPulseTestSupport.PumpBindings();
        AlertPulseTestSupport.PumpFrame();
        Assert.AreEqual(ClockState.Active, StateOf(AlertPulse.CautionStoryboard, temperatureBadge));
        Assert.AreEqual(ClockState.Stopped, StateOf(AlertPulse.CautionStoryboard, busyBadge));
        AssertTrough(AlertPulse.CautionStoryboard, temperatureBadge, 0.45);
        Assert.AreEqual(1.0, busyBadge.Opacity);
    }

    /// <summary>常駐中に OS のアニメーション設定を切り替えたときに、パルスの停止と開始が追従する。</summary>
    [STATestMethod]
    public void Pulse_FollowsClientAreaAnimationChangesWhileRunning()
    {
        using var animation = new ClientAreaAnimationOverride(true);
        ResourceDictionary resources = LoadDarkTheme();
        var row = new StorageRowViewModel("#0");
        UpdateBusy(row, AlertLevel.None, holding: false, "10%");
        Rectangle marker = Styled<Rectangle>(resources, "StorageRowMarkerStyle", row);
        Border busyBadge = Styled<Border>(resources, "StorageBusyBadgeStyle", row);

        UpdateBusy(row, AlertLevel.Caution, holding: false, "97%");
        Assert.AreEqual(ClockState.Active, StateOf(AlertPulse.CautionStoryboard, marker));
        AssertTrough(AlertPulse.CautionStoryboard, marker, 0.45);

        // パルス中に無効にする: ExitActions で止まり、不透明度 1.0 に戻る。
        animation.Set(false);
        AlertPulseTestSupport.PumpFrame();
        Assert.AreEqual(ClockState.Stopped, StateOf(AlertPulse.CautionStoryboard, marker));
        Assert.AreEqual(ClockState.Stopped, StateOf(AlertPulse.CautionStoryboard, busyBadge));
        Assert.AreEqual(1.0, marker.Opacity);
        Assert.AreEqual(1.0, busyBadge.Opacity);

        // 無効の間に昇格しても、パルスは出ない（色だけ変わる）。
        UpdateBusy(row, AlertLevel.Critical, holding: false, "100%");
        Assert.AreEqual(ClockState.Stopped, StateOf(AlertPulse.CriticalStoryboard, marker));
        Assert.AreEqual(ClockState.Stopped, StateOf(AlertPulse.CriticalStoryboard, busyBadge));
        Assert.AreEqual(CriticalColor, ColorOf(marker.Fill));

        // 有効に戻すと、条件が成立したことで現在のレベルのパルスが始まる（読み込み時の値に固定されていない）。
        animation.Set(true);
        AlertPulseTestSupport.PumpFrame();
        Assert.AreEqual(ClockState.Active, StateOf(AlertPulse.CriticalStoryboard, marker));
        Assert.AreEqual(ClockState.Active, StateOf(AlertPulse.CriticalStoryboard, busyBadge));
    }

    private static void UpdateBusy(StorageRowViewModel row, AlertLevel busy, bool holding, string busyText)
    {
        row.UpdateAsDisk("Test Disk", "SATA HDD", "·", "1.2M", busyText, "40°C", 0, "",
            alertLevel: busy, busyAlertLevel: busy, temperatureAlertLevel: AlertLevel.None, isBusyAlertHolding: holding);
        AlertPulseTestSupport.PumpBindings();
        AlertPulseTestSupport.PumpFrame();
    }

    /// <summary>クロックの状態。開始・停止はクロックの次のティックで状態に反映されるため、呼び出し側で
    /// <see cref="AlertPulseTestSupport.PumpFrame"/> してから読む。一度も適用していない Storyboard は Stopped とみなす
    /// （WPF の GetCurrentState は未適用だと InvalidOperationException を投げる）。</summary>
    private static ClockState StateOf(Storyboard storyboard, FrameworkElement element)
    {
        try
        {
            return storyboard.GetCurrentState(element);
        }
        catch (InvalidOperationException)
        {
            return ClockState.Stopped;
        }
    }

    /// <summary>パルスの谷（0.6 秒）へ移動し、対象の不透明度が振幅どおりになることを確かめる。</summary>
    private static void AssertTrough(Storyboard storyboard, FrameworkElement element, double expected)
    {
        storyboard.SeekAlignedToLastTick(element, TimeSpan.FromMilliseconds(600), TimeSeekOrigin.BeginTime);
        Assert.AreEqual(expected, element.Opacity, 1e-8);
    }

    // ----- ゼロ値の判定（文字列を購読しない） -----

    [TestMethod]
    public void ZeroValueTriggers_BindToBoolsInsteadOfTheDisplayedText()
    {
        var document = XDocument.Load(System.IO.Path.Combine(AppContext.BaseDirectory, "TestData", "Dark.xaml"));
        string[] textBindings = ["{Binding ReadText}", "{Binding WriteText}", "{Binding BusyPercentText}"];
        foreach (string key in new[] { "StorageReadStyle", "StorageWriteStyle", "StorageBusyStyle" })
        {
            XElement style = document.Descendants(Presentation + "Style").Single(e => (string?)e.Attribute(Xaml + "Key") == key);
            string?[] bindings = style.Descendants(Presentation + "DataTrigger").Select(t => (string?)t.Attribute("Binding")).ToArray();
            Assert.IsFalse(bindings.Any(b => textBindings.Contains(b)), $"{key} のトリガーが表示文字列を購読している");
        }
    }

    [STATestMethod]
    public void Pulse_IsNotConfiguredOnDashedBadgeOrHeaderBackground()
    {
        ResourceDictionary resources = LoadDarkTheme();
        Assert.IsFalse(((Style)resources["StorageBusyHoldBadgeStyle"]).Triggers.OfType<MultiDataTrigger>().Any());
        Assert.IsFalse(((Style)resources["StorageDiskHeaderStyle"]).Triggers.Any());
    }

    // ----- テンプレートの構造 -----

    [TestMethod]
    public void DiskRowTemplate_LayersMarkerAndBadgesSeparatelyFromText()
    {
        XElement template = LoadTemplate("StorageDiskRowTemplate");

        string?[] columns = template.Descendants(Presentation + "ColumnDefinition").Select(c => (string?)c.Attribute("Width")).ToArray();
        CollectionAssert.AreEqual(new[] { "*", "50", "32", "32", "35", "39" }, columns,
            "バス種別は 50px に詰め、空いた幅を型番に回す（固定列の合計 188px + 左余白 5px）");

        XElement marker = template.Descendants(Presentation + "Rectangle").Single(e => (string?)e.Attribute("Style") == "{StaticResource StorageRowMarkerStyle}");
        Assert.IsFalse(marker.HasElements);

        // パルスで文字が薄くならないよう、アニメーションする要素（マーカー・バッジ枠）は文字を子に持たない。
        foreach (string styleKey in new[] { "StorageDiskHeaderStyle", "StorageBusyBadgeStyle", "StorageTemperatureBadgeStyle" })
        {
            XElement border = template.Descendants(Presentation + "Border").Single(e => (string?)e.Attribute("Style") == "{StaticResource " + styleKey + "}");
            Assert.AreEqual(0, border.Descendants(Presentation + "TextBlock").Count(), styleKey);
        }

        XElement busyText = template.Descendants(Presentation + "TextBlock").Single(e => (string?)e.Attribute("Text") == "{Binding BusyPercentText}");
        Assert.AreEqual("{StaticResource StorageBusyStyle}", (string?)busyText.Attribute("Style"));
        Assert.IsNull(busyText.Attribute("Foreground"), "Busy の色はスタイルのトリガーで決める（解除待ちで通常色に戻すため）");
        Assert.AreEqual("4", (string?)busyText.Attribute("Grid.Column"));

        XElement temperatureText = template.Descendants(Presentation + "TextBlock").Single(e => (string?)e.Attribute("Text") == "{Binding TemperatureText}");
        StringAssert.Contains((string?)temperatureText.Attribute("Foreground"), "TemperatureAlertLevel");

        XElement sparkline = template.Descendants(Presentation + "Grid").Elements().Single(e => e.Name.LocalName == "Sparkline");
        Assert.AreEqual("0.22", (string?)sparkline.Attribute("Opacity"));
    }

    [TestMethod]
    public void VolumeRowTemplate_DrawsTreeLinesAndUsesNormalWeightDriveLetter()
    {
        XElement template = LoadTemplate("StorageVolumeRowTemplate");

        Assert.AreEqual(1, template.Descendants(Presentation + "Rectangle").Count(e => (string?)e.Attribute("Style") == "{StaticResource StorageTreeStemStyle}"));
        Assert.AreEqual(1, template.Descendants(Presentation + "Rectangle").Count(e => (string?)e.Attribute("Style") == "{StaticResource StorageTreeBranchStyle}"));

        XElement letter = template.Descendants(Presentation + "TextBlock").Single(e => (string?)e.Attribute("Text") == "{Binding DriveLetterText}");
        Assert.IsNull(letter.Attribute("FontWeight"), "ドライブ文字は通常の太さ");
    }

    [STATestMethod]
    public void TreeStem_IsHiddenOutsideDiskGroups_AndShortForLastVolume()
    {
        ResourceDictionary resources = LoadDarkTheme();
        var row = new StorageRowViewModel("C:");

        Rectangle stem = Styled<Rectangle>(resources, "StorageTreeStemStyle", row);
        Rectangle branch = Styled<Rectangle>(resources, "StorageTreeBranchStyle", row);
        Assert.AreEqual(Visibility.Collapsed, stem.Visibility, "未解決ボリューム・ネットワーク行には描かない");
        Assert.AreEqual(Visibility.Collapsed, branch.Visibility);

        row.SetTreePosition(isInDiskGroup: true, isLastInGroup: false);
        Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.DataBind);
        Assert.AreEqual(Visibility.Visible, stem.Visibility);
        Assert.AreEqual(Visibility.Visible, branch.Visibility);
        Assert.AreEqual(VerticalAlignment.Stretch, stem.VerticalAlignment, "├ は縦線を行いっぱいに伸ばす");

        row.SetTreePosition(isInDiskGroup: true, isLastInGroup: true);
        Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.DataBind);
        Assert.AreEqual(VerticalAlignment.Top, stem.VerticalAlignment, "└ は縦線を上半分だけにする");
        Assert.AreEqual(8.0, stem.Height);
    }

    // ----- 高さ -----

    /// <summary>製品の XAML からストレージ欄を描き、行数・各行の高さ・欄の高さが変更前と同じであることを確かめる。
    /// 基準は変更前に同じ条件（8 台・9 ボリューム、幅 340px）で測った値（欄 346px、ディスク行 18.63px、ボリューム行 15px）。</summary>
    [STATestMethod]
    public void StorageSection_OffscreenRender_KeepsRowAndSectionHeights()
    {
        var sidebar = new StorageSectionSample();
        string[] models = ["TOSHIBA MN08ACA16T", "INTEL SSDSC2CT120A3", "HGST HDN726040ALE614", "WDC WD40EZAX-00C8UB0",
            "SanDisk SDSSDA120G", "Crucial_CT525MX300SSD1", "WDC WD80EFPX-68C4ZN0", "WD Blue SN580 1TB"];
        AlertLevel[] busyLevels = [AlertLevel.Caution, AlertLevel.None, AlertLevel.Caution, AlertLevel.Critical,
            AlertLevel.None, AlertLevel.None, AlertLevel.None, AlertLevel.None];
        bool[] holding = [false, false, true, true, false, false, false, false];
        var expectedRows = new List<double>();
        char letter = 'C';
        for (int i = 0; i < models.Length; i++)
        {
            var disk = new StorageRowViewModel("#" + i);
            disk.UpdateAsDisk(models[i], i == 7 ? "NVMe SSD" : "SATA HDD", "·", "178M", holding[i] ? "0%" : "100%", "34°C",
                1_000_000, models[i], busyLevels[i], busyLevels[i], AlertLevel.None, holding[i]);
            sidebar.Storage.Rows.Add(disk);
            expectedRows.Add(18.63);

            int volumeCount = i == 0 ? 2 : 1;
            for (int v = 0; v < volumeCount; v++)
            {
                string key = (letter++).ToString() + ":";
                var volume = new StorageRowViewModel(key);
                volume.UpdateAsVolume(StorageRowKind.Volume, key, "Label", true, true, 50, "50%", "1.6 / 7.3 TB", "", AlertLevel.None);
                volume.SetTreePosition(true, v == volumeCount - 1);
                sidebar.Storage.Rows.Add(volume);
                expectedRows.Add(15.0);
            }
        }

        (FrameworkElement section, ItemsControl rows) = RenderStorageSection(sidebar);

        Assert.AreEqual(expectedRows.Count, rows.Items.Count);
        for (int i = 0; i < rows.Items.Count; i++)
        {
            var container = (FrameworkElement)rows.ItemContainerGenerator.ContainerFromIndex(i);
            Assert.AreEqual(expectedRows[i], container.ActualHeight, 0.01, $"row {i}");
        }

        Assert.AreEqual(346.0, section.ActualHeight, 0.01, "ストレージ欄の高さは変更前と同じ");
    }

    private static (FrameworkElement Section, ItemsControl Rows) RenderStorageSection(StorageSectionSample sidebar)
    {
        var document = XDocument.Load(System.IO.Path.Combine(AppContext.BaseDirectory, "TestData", "SidebarWindow.xaml"));
        XNamespace controls = "clr-namespace:Monitor.App.Controls";
        XElement sectionElement = document.Descendants(controls + "SectionExpander").Single(e => (string?)e.Attribute("SectionKey") == "storage");

        // StaticResource を解決できるよう、Dark.xaml を持つ Border の子として読む。
        var host = new XElement(Presentation + "Border",
            new XAttribute(XNamespace.Xmlns + "x", Xaml.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "controls", "clr-namespace:Monitor.App.Controls"),
            new XAttribute(XNamespace.Xmlns + "vm", "clr-namespace:Monitor.App.ViewModels"),
            new XElement(Presentation + "Border.Resources",
                new XElement(Presentation + "ResourceDictionary", new XAttribute("Source", "/Monitor.App;component/Themes/Dark.xaml"))),
            new XElement(sectionElement));
        foreach (XAttribute ns in document.Root!.Attributes().Where(a => a.IsNamespaceDeclaration && a.Name.LocalName is not "x" and not "controls" and not "vm" and not "xmlns"))
        {
            host.SetAttributeValue(ns.Name, ns.Value);
        }

        string xaml = host.ToString()
            .Replace("\"clr-namespace:Monitor.App.Controls\"", "\"clr-namespace:Monitor.App.Controls;assembly=Monitor.App\"")
            .Replace("\"clr-namespace:Monitor.App.ViewModels\"", "\"clr-namespace:Monitor.App.ViewModels;assembly=Monitor.App\"")
            .Replace("\"clr-namespace:Monitor.App.Converters\"", "\"clr-namespace:Monitor.App.Converters;assembly=Monitor.App\"")
            .Replace("\"clr-namespace:Monitor.App.Shell\"", "\"clr-namespace:Monitor.App.Shell;assembly=Monitor.App\"");

        var root = (Border)XamlReader.Parse(xaml);
        root.Width = 340;
        var section = (FrameworkElement)root.Child;
        section.DataContext = sidebar;
        TextElement.SetForeground(root, Brushes.White);

        double height = 0;
        for (int pass = 0; pass < 5; pass++)
        {
            root.Measure(new Size(340, double.PositiveInfinity));
            double next = Math.Ceiling(root.DesiredSize.Height);
            root.Arrange(new Rect(0, 0, 340, next));
            root.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.Loaded);
            if (Math.Abs(next - height) < 0.5)
            {
                break;
            }

            height = next;
        }

        ItemsControl rows = FindDescendants<ItemsControl>(section).Last();
        return (section, rows);
    }

    private static IEnumerable<T> FindDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                yield return match;
            }

            foreach (T nested in FindDescendants<T>(child))
            {
                yield return nested;
            }
        }
    }

    /// <summary>ストレージ欄が参照する SidebarViewModel のプロパティ（<see cref="SidebarViewModel.Storage"/>）だけを持つサンプル。行は本物の
    /// <see cref="StorageRowViewModel"/> を使う。</summary>
    public sealed class StorageSectionSample
    {
        public StorageSample Storage { get; } = new();
    }

    /// <summary><see cref="StorageSectionViewModel"/> のうち、ストレージ欄が参照するプロパティだけを持つサンプル。</summary>
    public sealed class StorageSample
    {
        public string Summary { get; set; } = "10 ドライブ · 52% · R 1.5M W 180M";
        public bool IsExpanded { get; set; } = true;
        public AlertLevel AlertLevel { get; set; } = AlertLevel.Critical;
        public bool PulseSuppressed { get; set; }
        public string ReadLineText { get; set; } = "R 1.5 MB/s";
        public string WriteLineText { get; set; } = "W 180 MB/s";
        public float[] ReadSparkline { get; set; } = [1, 2, 3, 2, 1];
        public float[] WriteSparkline { get; set; } = [3, 1, 2, 5, 1];
        public List<StorageRowViewModel> Rows { get; } = [];
    }
}
