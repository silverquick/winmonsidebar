using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.App.Converters;
using Monitor.App.ViewModels;
using Monitor.Core.Alerts;

namespace Monitor.App.Tests;

[TestClass]
public sealed class AlertLevelToBrushConverterTests
{
    private static ResourceDictionary LoadDarkTheme()
    {
        return (ResourceDictionary)Application.LoadComponent(
            new Uri("/Monitor.App;component/Themes/Dark.xaml", UriKind.Relative));
    }

    [STATestMethod]
    public void Convert_DefaultConverter_ReturnsForegroundOnNone()
    {
        var converter = new AlertLevelToBrushConverter();

        object result = converter.Convert(AlertLevel.None, typeof(Brush), null, CultureInfo.InvariantCulture);

        Assert.IsInstanceOfType<SolidColorBrush>(result);
        var brush = (SolidColorBrush)result;
        Assert.AreEqual(Color.FromRgb(0xF0, 0xF0, 0xF0), brush.Color);
    }

    [STATestMethod]
    public void Convert_SubTextConverter_ReturnsSubTextOnNone()
    {
        var subTextBrush = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xA6));
        subTextBrush.Freeze();
        var converter = new AlertLevelToBrushConverter { NormalBrush = subTextBrush };

        object result = converter.Convert(AlertLevel.None, typeof(Brush), null, CultureInfo.InvariantCulture);

        Assert.IsInstanceOfType<SolidColorBrush>(result);
        var brush = (SolidColorBrush)result;
        Assert.AreEqual(Color.FromRgb(0x9A, 0xA0, 0xA6), brush.Color);
    }

    [STATestMethod]
    public void Convert_WithConverterParameter_ReturnsSpecifiedBrushOnNone()
    {
        var converter = new AlertLevelToBrushConverter();
        var customBrush = new SolidColorBrush(Colors.Cyan);
        customBrush.Freeze();

        object result = converter.Convert(AlertLevel.None, typeof(Brush), customBrush, CultureInfo.InvariantCulture);

        Assert.AreSame(customBrush, result);
    }

    [STATestMethod]
    public void Convert_CautionAndCritical_ReturnExpectedAlertBrushes()
    {
        var converter = new AlertLevelToBrushConverter();

        object cautionResult = converter.Convert(AlertLevel.Caution, typeof(Brush), null, CultureInfo.InvariantCulture);
        object criticalResult = converter.Convert(AlertLevel.Critical, typeof(Brush), null, CultureInfo.InvariantCulture);

        Assert.IsInstanceOfType<SolidColorBrush>(cautionResult);
        Assert.IsInstanceOfType<SolidColorBrush>(criticalResult);
        Assert.AreEqual(Color.FromRgb(0xF0, 0xC2, 0x3C), ((SolidColorBrush)cautionResult).Color);
        Assert.AreEqual(Color.FromRgb(0xF0, 0x4A, 0x4A), ((SolidColorBrush)criticalResult).Color);
    }

    [STATestMethod]
    public void TextBlock_InitialBinding_DoesNotDefaultToBlack()
    {
        var converter = new AlertLevelToBrushConverter();
        var host = new AlertSource(AlertLevel.None);
        var textBlock = new TextBlock { DataContext = host };

        var binding = new Binding(nameof(AlertSource.Level))
        {
            Converter = converter,
            Mode = BindingMode.OneWay,
        };
        textBlock.SetBinding(TextBlock.ForegroundProperty, binding);

        Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.DataBind);

        Assert.IsInstanceOfType<SolidColorBrush>(textBlock.Foreground);
        var brush = (SolidColorBrush)textBlock.Foreground;
        Assert.AreNotEqual(Colors.Black, brush.Color, "None 時に黒（未設定既定値）になってはならない");
        Assert.AreEqual(Color.FromRgb(0xF0, 0xF0, 0xF0), brush.Color);
    }

    [STATestMethod]
    public void TextBlock_AlertClearTransition_RestoresNormalColor()
    {
        var subTextBrush = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xA6));
        subTextBrush.Freeze();
        var converter = new AlertLevelToBrushConverter { NormalBrush = subTextBrush };

        var host = new AlertSource(AlertLevel.Caution);
        var textBlock = new TextBlock { DataContext = host };

        var binding = new Binding(nameof(AlertSource.Level))
        {
            Converter = converter,
            Mode = BindingMode.OneWay,
        };
        textBlock.SetBinding(TextBlock.ForegroundProperty, binding);
        Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.DataBind);

        // Caution 状態の確認
        Assert.AreEqual(Color.FromRgb(0xF0, 0xC2, 0x3C), ((SolidColorBrush)textBlock.Foreground).Color);

        // 正常（None）へ復帰
        host.Level = AlertLevel.None;
        Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.DataBind);

        // 警告色が解除され、正常色に戻ることを検証（stale alert の解消）
        Assert.AreEqual(Color.FromRgb(0x9A, 0xA0, 0xA6), ((SolidColorBrush)textBlock.Foreground).Color);
    }

    [STATestMethod]
    public void ThemeResources_ContainBothConverters()
    {
        ResourceDictionary dark = LoadDarkTheme();

        Assert.IsTrue(dark.Contains("AlertLevelToBrushConverter"));
        Assert.IsTrue(dark.Contains("AlertLevelToSubTextBrushConverter"));

        var foregroundConv = (AlertLevelToBrushConverter)dark["AlertLevelToBrushConverter"];
        var subTextConv = (AlertLevelToBrushConverter)dark["AlertLevelToSubTextBrushConverter"];

        Assert.IsNull(foregroundConv.NormalBrush, "デフォルトコンバータは SidebarForegroundBrush 解決へフォールバックする");
        Assert.IsNotNull(subTextConv.NormalBrush, "サブテキスト用コンバータは SidebarSubTextBrush が設定されている");
        Assert.AreEqual(Color.FromRgb(0x9A, 0xA0, 0xA6), ((SolidColorBrush)subTextConv.NormalBrush).Color);
    }

    [TestMethod]
    public void StorageDiskRowLayout_HasSufficientColumnWidths()
    {
        var document = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "TestData", "SidebarWindow.xaml"));
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        // StorageDiskRowTemplate 内の Grid.ColumnDefinitions を取得
        var diskTemplate = document
            .Descendants(presentation + "DataTemplate")
            .First(dt => (string?)dt.Attribute(XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml") + "Key") == "StorageDiskRowTemplate");

        var colDefs = diskTemplate
            .Descendants(presentation + "ColumnDefinition")
            .Select(c => (string?)c.Attribute("Width"))
            .ToArray();

        Assert.AreEqual(6, colDefs.Length);
        Assert.AreEqual("*", colDefs[0]);
        Assert.AreEqual("50", colDefs[1], "バス種別列は 9.5px の 'NVMe SSD' (約46px) が欠けないよう 50px");
        Assert.AreEqual("32", colDefs[2], "読み込み列は '999K' (約26px) + マージンで 32px");
        Assert.AreEqual("32", colDefs[3], "書き込み列は '1.2G' (約26px) + マージンで 32px");
        Assert.AreEqual("35", colDefs[4], "Busy% 列は '100%' (約26px) をバッジで囲み、右の隙間込みで 35px");
        Assert.AreEqual("39", colDefs[5], "温度列は '100°C' (約32px) をバッジで囲み 39px");

        // Busy% はスタイル（StorageBusyStyle）のトリガーで色を決め（解除待ちで通常色に戻すため）、
        // 温度は TemperatureAlertLevel をコンバータで色にする。
        var busyBlock = diskTemplate.Descendants(presentation + "TextBlock")
            .First(tb => (string?)tb.Attribute("Text") == "{Binding BusyPercentText}");
        var tempBlock = diskTemplate.Descendants(presentation + "TextBlock")
            .First(tb => (string?)tb.Attribute("Text") == "{Binding TemperatureText}");

        Assert.AreEqual("{StaticResource StorageBusyStyle}", (string?)busyBlock.Attribute("Style"));
        Assert.IsNull(busyBlock.Attribute("Foreground"));
        StringAssert.Contains((string?)tempBlock.Attribute("Foreground"), "AlertLevelToSubTextBrushConverter");
    }

    [STATestMethod]
    public void RenderStorageSectionOffscreen_GeneratesPng()
    {
        string xamlPath = Path.Combine(AppContext.BaseDirectory, "TestData", "SidebarWindow.xaml");
        var doc = XDocument.Load(xamlPath);
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        var templateElement = doc
            .Descendants(presentation + "DataTemplate")
            .First(dt => (string?)dt.Attribute(x + "Key") == "StorageDiskRowTemplate");

        string templateXml = templateElement.ToString()
            .Replace("\"clr-namespace:Monitor.App.Controls\"", "\"clr-namespace:Monitor.App.Controls;assembly=Monitor.App\"")
            .Replace("\"clr-namespace:Monitor.App.Converters\"", "\"clr-namespace:Monitor.App.Converters;assembly=Monitor.App\"");

        string resourceDictionaryXml = $@"
<ResourceDictionary xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation""
                    xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml""
                    xmlns:controls=""clr-namespace:Monitor.App.Controls;assembly=Monitor.App""
                    xmlns:conv=""clr-namespace:Monitor.App.Converters;assembly=Monitor.App"">
    <ResourceDictionary.MergedDictionaries>
        <ResourceDictionary Source=""/Monitor.App;component/Themes/Dark.xaml"" />
    </ResourceDictionary.MergedDictionaries>
    {templateXml}
</ResourceDictionary>";

        var parserContext = new System.Windows.Markup.ParserContext();
        parserContext.XmlnsDictionary.Add("", "http://schemas.microsoft.com/winfx/2006/xaml/presentation");
        parserContext.XmlnsDictionary.Add("x", "http://schemas.microsoft.com/winfx/2006/xaml");
        parserContext.XmlnsDictionary.Add("controls", "clr-namespace:Monitor.App.Controls;assembly=Monitor.App");
        parserContext.XmlnsDictionary.Add("conv", "clr-namespace:Monitor.App.Converters;assembly=Monitor.App");

        var resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(resourceDictionaryXml, parserContext);
        var dataTemplate = (DataTemplate)resources["StorageDiskRowTemplate"];

        var rows = new List<StorageRowViewModel>();

        // 行1: 長いモデル名、NVMe SSD、高レート、100%、100°C、Critical警告
        var row1 = new StorageRowViewModel("#0");
        row1.UpdateAsDisk(
            modelText: "Samsung SSD 980 PRO with Heatsink 2TB",
            busTypeText: "NVMe SSD",
            readText: "999K",
            writeText: "1.2G",
            busyPercentText: "100%",
            temperatureText: "100°C",
            writeBytesPerSec: 1.2 * 1024 * 1024 * 1024,
            tooltipText: "NVMe Critical Alert",
            alertLevel: AlertLevel.Critical,
            busyAlertLevel: AlertLevel.Critical,
            temperatureAlertLevel: AlertLevel.Critical);
        rows.Add(row1);

        // 行2: 通常の SATA SSD、低レート、0%、44°C、None（正常色：グレー、黒にならない）
        var row2 = new StorageRowViewModel("#1");
        row2.UpdateAsDisk(
            modelText: "Crucial CT1000MX500SSD1",
            busTypeText: "SATA SSD",
            readText: "232K",
            writeText: "2.3M",
            busyPercentText: "0%",
            temperatureText: "44°C",
            writeBytesPerSec: 2.3 * 1024 * 1024,
            tooltipText: "SATA Normal",
            alertLevel: AlertLevel.None,
            busyAlertLevel: AlertLevel.None,
            temperatureAlertLevel: AlertLevel.None);
        rows.Add(row2);

        // 行3: SATA HDD、724K、Busy 85% Caution、温度 35°C None
        var row3 = new StorageRowViewModel("#2");
        row3.UpdateAsDisk(
            modelText: "WDC WD40EZAZ-00SF3B0",
            busTypeText: "SATA HDD",
            readText: "·",
            writeText: "724K",
            busyPercentText: "85%",
            temperatureText: "35°C",
            writeBytesPerSec: 724 * 1024,
            tooltipText: "HDD Caution Busy",
            alertLevel: AlertLevel.Caution,
            busyAlertLevel: AlertLevel.Caution,
            temperatureAlertLevel: AlertLevel.None);
        rows.Add(row3);

        // 行4: NVMe SSD、警告解除後 None（stale color が解消されグレーになる）
        var row4 = new StorageRowViewModel("#3");
        row4.UpdateAsDisk(
            modelText: "KIOXIA-EXCERIA G2 SSD",
            busTypeText: "NVMe SSD",
            readText: "12M",
            writeText: "·",
            busyPercentText: "0%",
            temperatureText: "37°C",
            writeBytesPerSec: 0,
            tooltipText: "NVMe Cleared Alert",
            alertLevel: AlertLevel.None,
            busyAlertLevel: AlertLevel.None,
            temperatureAlertLevel: AlertLevel.None);
        rows.Add(row4);

        var itemsControl = new ItemsControl
        {
            ItemTemplate = dataTemplate,
            ItemsSource = rows,
        };

        var header = new TextBlock
        {
            Text = "ストレージ",
            FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)resources["DiskAccentBrush"],
            Margin = new Thickness(0, 0, 0, 6),
        };

        var stack = new StackPanel();
        stack.Children.Add(header);
        stack.Children.Add(itemsControl);

        var border = new Border
        {
            Width = 340,
            Background = (Brush)resources["SidebarBackgroundBrush"],
            Padding = new Thickness(12, 10, 12, 10),
            Child = stack,
        };
        border.Resources.MergedDictionaries.Add(resources);

        border.Measure(new Size(340, double.PositiveInfinity));
        double desiredHeight = Math.Ceiling(border.DesiredSize.Height);
        border.Arrange(new Rect(0, 0, 340, desiredHeight));
        border.UpdateLayout();

        int width = 340;
        int height = (int)desiredHeight;
        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(border);

        string tempDir = Path.Combine(Path.GetTempPath(), "WinMonSidebarTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string outputPath = Path.Combine(tempDir, "storage_disk_rows.png");

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            using (var fs = File.Create(outputPath))
            {
                encoder.Save(fs);
            }

            Assert.IsTrue(File.Exists(outputPath), $"PNG output must exist at {outputPath}");
            Assert.IsTrue(new FileInfo(outputPath).Length > 0, $"PNG output must not be empty at {outputPath}");
            TestContext.WriteLine($"Rendered offscreen PNG to: {outputPath}");
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Ignore cleanup IO errors
            }
        }
    }

    public TestContext TestContext { get; set; } = null!;

    private sealed class AlertSource(AlertLevel initial) : INotifyPropertyChanged
    {
        private AlertLevel _level = initial;

        public AlertLevel Level
        {
            get => _level;
            set
            {
                if (_level != value)
                {
                    _level = value;
                    OnPropertyChanged();
                }
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
