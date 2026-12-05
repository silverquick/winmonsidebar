using System.IO;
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

    private static T Styled<T>(ResourceDictionary resources, string styleKey, object dataContext) where T : FrameworkElement, new()
    {
        var element = new T { DataContext = dataContext, Style = (Style)resources[styleKey] };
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

        Assert.AreEqual(2, trigger.Conditions.Count);
        Condition animation = trigger.Conditions.Single(c => !Equals(c.Value, level));
        var animationBinding = (Binding)animation.Binding;
        Assert.IsInstanceOfType<bool>(animationBinding.Source, "ClientAreaAnimation（x:Static の bool）を条件にする");
        Assert.AreEqual("True", animation.Value?.ToString());

        var begin = (BeginStoryboard)trigger.EnterActions.Single();
        Assert.AreSame(expected, begin.Storyboard, "共通の AlertPulse の Storyboard を再利用する");
        Assert.IsFalse(string.IsNullOrEmpty(begin.Name));
        Assert.AreEqual(begin.Name, ((StopStoryboard)trigger.ExitActions.Single()).BeginStoryboardName,
            "レベルが変わったら進行中のパルスを止める");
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
            sidebar.StorageRows.Add(disk);
            expectedRows.Add(18.63);

            int volumeCount = i == 0 ? 2 : 1;
            for (int v = 0; v < volumeCount; v++)
            {
                string key = (letter++).ToString() + ":";
                var volume = new StorageRowViewModel(key);
                volume.UpdateAsVolume(StorageRowKind.Volume, key, "Label", true, true, 50, "50%", "1.6 / 7.3 TB", "", AlertLevel.None);
                volume.SetTreePosition(true, v == volumeCount - 1);
                sidebar.StorageRows.Add(volume);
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

    /// <summary>ストレージ欄が参照する SidebarViewModel のプロパティだけを持つサンプル。行は本物の
    /// <see cref="StorageRowViewModel"/> を使う。</summary>
    public sealed class StorageSectionSample
    {
        public string StorageSummary { get; set; } = "10 ドライブ · 52% · R 1.5M W 180M";
        public bool IsStorageExpanded { get; set; } = true;
        public AlertLevel StorageAlertLevel { get; set; } = AlertLevel.Critical;
        public string DiskReadLineText { get; set; } = "R 1.5 MB/s";
        public string DiskWriteLineText { get; set; } = "W 180 MB/s";
        public float[] DiskReadSparkline { get; set; } = [1, 2, 3, 2, 1];
        public float[] DiskWriteSparkline { get; set; } = [3, 1, 2, 5, 1];
        public List<StorageRowViewModel> StorageRows { get; } = [];
    }
}
