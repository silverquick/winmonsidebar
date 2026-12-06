using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.App.Settings;
using Monitor.App.Shell;
using Monitor.App.ViewModels;
using Monitor.App.Views;
using Monitor.Core;
using Monitor.Core.Alerts;
using Monitor.Core.Models;
using Monitor.Windows.Native;

namespace Monitor.App.Tests;

/// <summary>B-11: 幅・表示する端・ボリュームのないディスクの非表示を設定から使えるようにする。</summary>
[TestClass]
public sealed class B11SettingsTests
{
    // ----- 設定の丸め -----

    [TestMethod]
    [DataRow(340, 340)]
    [DataRow(380, 380)]
    [DataRow(420, 420)]
    [DataRow(480, 480)]
    [DataRow(339, 340)]
    [DataRow(0, 340)]
    [DataRow(-1, 340)]
    [DataRow(int.MinValue, 340)]
    [DataRow(400, 340)]
    [DataRow(481, 340)]
    [DataRow(999, 340)]
    [DataRow(int.MaxValue, 340)]
    public void Normalize_ThicknessDip_KeepsChoicesAndRoundsEverythingElseTo340(int input, int expected)
    {
        var settings = new AppSettings { ThicknessDip = input };
        settings.Normalize();
        Assert.AreEqual(expected, settings.ThicknessDip);
    }

    [TestMethod]
    [DataRow("Left", "Left")]
    [DataRow("left", "Left")]
    [DataRow("RIGHT", "Right")]
    [DataRow("Right", "Right")]
    [DataRow("Top", "Right")]
    [DataRow("Bottom", "Right")]
    [DataRow("Diagonal", "Right")]
    [DataRow("", "Right")]
    [DataRow(null, "Right")]
    public void Normalize_Edge_AcceptsOnlyLeftAndRight(string? input, string expected)
    {
        var settings = new AppSettings { Edge = input! };
        settings.Normalize();
        Assert.AreEqual(expected, settings.Edge);
    }

    [TestMethod]
    public void Defaults_KeepCurrentBehavior()
    {
        var settings = new AppSettings();
        settings.Normalize();
        Assert.AreEqual(340, settings.ThicknessDip);
        Assert.AreEqual("Right", settings.Edge);
        Assert.IsTrue(settings.ShowAllDisks, "既定は全部表示。");
        Assert.AreEqual(AppBarEdge.Left, SidebarWindow.ToAppBarEdge("Left"));
        Assert.AreEqual(AppBarEdge.Right, SidebarWindow.ToAppBarEdge("Right"));
    }

    // ----- AppBar の再登録 -----

    [STATestMethod]
    public void Reapply_EdgeChangeReRegisters_WidthChangeOnlyRepositions()
    {
        var window = new Window();
        IntPtr hwnd = new WindowInteropHelper(window).EnsureHandle();
        using var host = new AppBarHost(window);
        var messages = new List<uint>();
        host.ShellMessageForTest = (message, _) => { messages.Add(message); return (UIntPtr)1; };
        try
        {
            host.Register();
            Assert.IsTrue(host.IsRegistered);
            messages.Clear();

            host.Reapply(AppBarEdge.Right, 480);
            Assert.AreEqual(480, host.ThicknessDip);
            Assert.IsTrue(host.IsRegistered);
            CollectionAssert.DoesNotContain(messages, Shell32.ABM_REMOVE, "幅だけの変更では登録し直さない。");
            CollectionAssert.DoesNotContain(messages, Shell32.ABM_NEW);
            CollectionAssert.Contains(messages, Shell32.ABM_SETPOS);

            messages.Clear();
            host.Reapply(AppBarEdge.Left, 480);
            Assert.AreEqual(AppBarEdge.Left, host.Edge);
            Assert.IsTrue(host.IsRegistered);
            int remove = messages.IndexOf(Shell32.ABM_REMOVE);
            int created = messages.IndexOf(Shell32.ABM_NEW);
            Assert.IsTrue(remove >= 0 && created > remove, "端の変更は解除してから登録し直す。");
            CollectionAssert.Contains(messages, Shell32.ABM_SETPOS);
        }
        finally
        {
            host.Unregister();
            window.Close();
        }
    }

    // ----- ShowAllDisks のフィルター -----

    [STATestMethod]
    public void ShowAllDisks_True_ShowsEveryDiskHeader()
    {
        var (_, vm, _) = CreateViewModel(showAllDisks: true, expanded: true);
        using (vm)
        {
            CollectionAssert.AreEqual(new[] { "#0", "C:", "#1", "#2" }, vm.StorageRows.Select(r => r.Key).ToArray());
        }
    }

    [STATestMethod]
    public void ShowAllDisks_False_HidesDisksWithoutVolumes_KeepsOthers()
    {
        var (_, vm, _) = CreateViewModel(showAllDisks: false, expanded: true);
        using (vm)
        {
            CollectionAssert.AreEqual(new[] { "#0", "C:" }, vm.StorageRows.Select(r => r.Key).ToArray());
            Assert.IsTrue(vm.StorageRows[1].IsInDiskGroup);
            Assert.IsTrue(vm.StorageRows[1].IsLastInGroup);
        }
    }

    [STATestMethod]
    public void ShowAllDisks_False_KeepsVolumesThatHaveNoPhysicalDisk()
    {
        var hub = MetricsHub.CreateForTest();
        MetricsSnapshot snapshot = Snapshot(volumeless: Array.Empty<DiskDeviceSnapshot>()) with
        {
            Volumes = new[] { Volume("C:", 0), Volume("Z:", null) },
        };
        hub.PublishSnapshotForTest(snapshot);
        var settings = Settings(showAllDisks: false, expanded: true);
        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, settings, _ => { });
        CollectionAssert.AreEqual(new[] { "#0", "C:", "Z:" }, vm.StorageRows.Select(r => r.Key).ToArray());
    }

    [STATestMethod]
    public void ShowAllDisks_Toggle_SavesAndRebuildsRows()
    {
        var (_, vm, saved) = CreateViewModel(showAllDisks: true, expanded: true);
        using (vm)
        {
            vm.ShowAllDisks = false;
            Assert.AreEqual(2, vm.StorageRows.Count);
            Assert.AreEqual(1, saved.Count);
            Assert.IsFalse(saved[0].ShowAllDisks);

            vm.ShowAllDisks = false; // 変化なしは保存しない
            Assert.AreEqual(1, saved.Count);

            vm.ShowAllDisks = true;
            Assert.AreEqual(4, vm.StorageRows.Count);
            Assert.AreEqual(2, saved.Count);
        }
    }

    [STATestMethod]
    public void ShowAllDisks_Toggle_DoesNotDuplicateSparklineSamples_OrTouchExistingRows()
    {
        var (_, vm, _) = CreateViewModel(showAllDisks: true, expanded: true);
        using (vm)
        {
            StorageRowViewModel disk0 = vm.StorageRows.Single(r => r.Key == "#0");
            StorageRowViewModel disk1 = vm.StorageRows.Single(r => r.Key == "#1");
            Assert.AreEqual(1, disk0.WriteHistory.Length);
            bool pulseSuppressed = vm.StoragePulseSuppressed;

            vm.ShowAllDisks = false;
            Assert.AreSame(disk0, vm.StorageRows.Single(r => r.Key == "#0"), "既存の行はそのまま。");
            Assert.AreEqual(1, disk0.WriteHistory.Length, "切り替えで同じサンプルを積まない。");

            vm.ShowAllDisks = true;
            Assert.AreSame(disk0, vm.StorageRows.Single(r => r.Key == "#0"));
            Assert.AreEqual(1, disk0.WriteHistory.Length, "再表示でも積まない。");
            StorageRowViewModel shown = vm.StorageRows.Single(r => r.Key == "#1");
            Assert.AreNotSame(disk1, shown, "隠していた行は作り直す。");
            Assert.AreEqual("Test Disk 1", shown.ModelText, "新しく出す行は値が入っている。");
            Assert.AreEqual(pulseSuppressed, vm.StoragePulseSuppressed);
        }
    }

    // ----- レビュー指摘の修正 -----

    /// <summary>切替は画面に反映済みのサンプルで行だけを組み替える。未反映のサンプルを混ぜると昇格のパルスを落とす。</summary>
    [STATestMethod]
    public void ShowAllDisks_Toggle_BeforeNewSampleIsApplied_DoesNotSwallowEscalationPulse()
    {
        var (hub, vm, _) = CreateViewModel(showAllDisks: true, expanded: true, hiddenBusy: AlertLevel.Caution, hiddenTemperatureC: 75);
        using (vm)
        {
            Assert.AreEqual(AlertLevel.Caution, vm.StorageAlertLevel);
            bool suppressedBefore = vm.StoragePulseSuppressed;

            // 温度が危険へ上がったサンプルを公開するが、UI にはまだ反映しない。
            hub.PublishSnapshotForTest(Snapshot(AlertLevel.Caution, 85) with { Timestamp = DateTimeOffset.UtcNow.AddSeconds(1) });
            vm.ShowAllDisks = false;

            Assert.AreEqual(AlertLevel.Caution, vm.StorageAlertLevel, "未反映のサンプルの警告は見出しへ混ぜない。");
            Assert.AreEqual(suppressedBefore, vm.StoragePulseSuppressed, "パルス抑止も反映済みのサンプルのまま。");

            vm.ApplyLatestSnapshot();
            Assert.AreEqual(AlertLevel.Critical, vm.StorageAlertLevel);
            Assert.IsFalse(vm.StoragePulseSuppressed, "次の更新で危険への昇格はパルスする。");
        }
    }

    [STATestMethod]
    public void ShowAllDisks_False_DoesNotHideDisksThatHaveVolumes_OfAnyKind()
    {
        // リムーバブルの E: は物理ディスク #1 に結び付く場合（プロバイダーが番号を返す）。
        MetricsSnapshot grouped = Snapshot() with { Volumes = new[] { Volume("C:", 0), Volume("E:", 1, kind: VolumeKind.Removable) } };
        Assert.AreEqual("#0,C:,#1,E:", RowKeys(grouped));

        // 番号を取れなかったメディアありのリムーバブル: どのディスクのものか分からないので、ディスクを隠さない。
        MetricsSnapshot unresolvedRemovable = Snapshot() with { Volumes = new[] { Volume("C:", 0), Volume("E:", null, kind: VolumeKind.Removable) } };
        Assert.AreEqual("#0,C:,#1,#2,E:", RowKeys(unresolvedRemovable));

        // ディスク側の割り当て（DiskDeviceSnapshot.Volumes）にあるディスクは隠さない。
        DiskDeviceSnapshot withMapping = Disk(1) with { Volumes = new[] { new LogicalVolumeSnapshot { DriveLetter = "E:" } } };
        MetricsSnapshot mapped = Snapshot() with
        {
            Disk = new DiskSnapshot { Devices = new[] { Disk(0), withMapping, Disk(2) } },
            Volumes = new[] { Volume("C:", 0), Volume("E:", null, kind: VolumeKind.Removable) },
        };
        mapped = mapped with { Volumes = new[] { Volume("C:", 0) } };
        Assert.AreEqual("#0,C:,#1", RowKeys(mapped));

        // 光学ドライブやメディアのないリムーバブルは、対応付けが無くて普通なので、ディスクを隠すのを妨げない。
        MetricsSnapshot cdRom = Snapshot() with
        {
            Volumes = new[] { Volume("C:", 0), Volume("D:", null, kind: VolumeKind.CdRom), Volume("F:", null, kind: VolumeKind.Removable, ready: false) },
        };
        Assert.AreEqual("#0,C:,D:,F:", RowKeys(cdRom));

        // 固定ディスクのボリュームの対応付けが取れていないときも隠さない。
        MetricsSnapshot unresolvedFixed = Snapshot() with { Volumes = new[] { Volume("C:", 0), Volume("G:", null) } };
        Assert.AreEqual("#0,C:,#1,#2,G:", RowKeys(unresolvedFixed));
    }

    private static string RowKeys(MetricsSnapshot snapshot)
    {
        var hub = MetricsHub.CreateForTest();
        hub.PublishSnapshotForTest(snapshot);
        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, Settings(showAllDisks: false, expanded: true), _ => { });
        return string.Join(",", vm.StorageRows.Select(r => r.Key));
    }

    [STATestMethod]
    public void Reapply_RecoversAfterRegistrationFailure()
    {
        var window = new Window();
        new WindowInteropHelper(window).EnsureHandle();
        using var host = new AppBarHost(window);
        bool rejectNew = false;
        var messages = new List<uint>();
        host.ShellMessageForTest = (message, _) =>
        {
            messages.Add(message);
            return message == Shell32.ABM_NEW && rejectNew ? UIntPtr.Zero : (UIntPtr)1;
        };
        try
        {
            host.Register();
            Assert.IsTrue(host.IsRegistered);

            rejectNew = true;
            Assert.IsFalse(host.Reapply(AppBarEdge.Left, 380), "再登録を拒否されたので失敗を返す。");
            Assert.IsFalse(host.IsRegistered);

            rejectNew = false;
            messages.Clear();
            Assert.IsTrue(host.Reapply(AppBarEdge.Left, 420), "シェルが復帰したら、次の操作で登録し直せる。");
            Assert.IsTrue(host.IsRegistered);
            Assert.AreEqual(AppBarEdge.Left, host.Edge);
            Assert.AreEqual(420, host.ThicknessDip);
            CollectionAssert.Contains(messages, Shell32.ABM_NEW);
        }
        finally
        {
            host.Unregister();
            window.Close();
        }
    }

    [STATestMethod]
    public void Reapply_EdgeChange_RestoresTopmostOrderLoweredForFullscreen()
    {
        var window = new Window { Topmost = true };
        IntPtr hwnd = new WindowInteropHelper(window).EnsureHandle();
        using var host = new AppBarHost(window);
        host.ShellMessageForTest = (_, _) => (UIntPtr)1;
        try
        {
            host.Register();
            // 全画面のアプリが前面にあるあいだ、HWND_BOTTOM へ下げられている状態。
            User32.SetWindowPos(hwnd, User32.HWND_BOTTOM, 0, 0, 0, 0, User32.SWP_NOMOVE | User32.SWP_NOSIZE | User32.SWP_NOACTIVATE);
            Assert.AreEqual(0, (long)User32.GetWindowLongPtrW(hwnd, User32.GWL_EXSTYLE) & User32.WS_EX_TOPMOST, "前提: 最前面ではない。");

            Assert.IsTrue(host.Reapply(AppBarEdge.Left, 340));
            Assert.AreNotEqual(0, (long)User32.GetWindowLongPtrW(hwnd, User32.GWL_EXSTYLE) & User32.WS_EX_TOPMOST,
                "端を変えて再登録しても、最前面へ戻る。");
        }
        finally
        {
            host.Unregister();
            window.Close();
        }
    }

    // ----- 隠したディスクの警告 -----

    [STATestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void HiddenDiskAlert_ReachesSectionHeader_BusyAlert(bool expanded)
    {
        AlertLevel[] expected = { AlertLevel.Critical, AlertLevel.Critical };
        var (_, vm, _) = CreateViewModel(showAllDisks: false, expanded: expanded, hiddenBusy: AlertLevel.Critical);
        using (vm)
        {
            Assert.AreEqual(expected[0], vm.StorageAlertLevel);
            if (expanded)
            {
                Assert.IsFalse(vm.StorageRows.Any(r => r.Key == "#1"), "行は隠れている。");
                Assert.IsTrue(vm.StorageRows.All(r => r.AlertLevel == AlertLevel.None), "表示中の行に警告はない。");
            }
        }
    }

    [STATestMethod]
    public void HiddenDiskAlert_ReachesSectionHeader_TemperatureAlert_AndClears()
    {
        var (hub, vm, _) = CreateViewModel(showAllDisks: false, expanded: true, hiddenTemperatureC: 95);
        using (vm)
        {
            Assert.AreEqual(AlertLevel.Critical, vm.StorageAlertLevel, "温度の警告も見出しに出る。");

            hub.PublishSnapshotForTest(Snapshot(hiddenTemperatureC: 30) with { Timestamp = DateTimeOffset.UtcNow.AddSeconds(1) });
            vm.ApplyLatestSnapshot();
            Assert.AreEqual(AlertLevel.None, vm.StorageAlertLevel, "解消すれば見出しの警告も消える。");
        }
    }

    [STATestMethod]
    public void HiddenDiskAlert_IsIgnoredWhenDiskSourceUnavailable()
    {
        var (hub, vm, _) = CreateViewModel(showAllDisks: false, expanded: true, hiddenBusy: AlertLevel.Critical);
        using (vm)
        {
            hub.PublishSnapshotForTest(Snapshot(hiddenBusy: AlertLevel.Critical) with
            {
                Timestamp = DateTimeOffset.UtcNow.AddSeconds(1),
                UnavailableSources = MetricSources.Disk,
            });
            vm.ApplyLatestSnapshot();
            Assert.AreEqual(AlertLevel.None, vm.StorageAlertLevel);
        }
    }

    // ----- 幅を変えたときの列の崩れ（オフスクリーン描画） -----

    [STATestMethod]
    public void Layout_ColumnsStayIntactAt340And480()
    {
        EnsureApplicationResources();

        var hub = MetricsHub.CreateForTest();
        hub.PublishSnapshotForTest(Snapshot(hiddenBusy: AlertLevel.None, longNames: true));
        var settings = Settings(showAllDisks: true, expanded: true);
        foreach (string key in new[] { "cpu", "gpu", "memory", "network", "network-all", "thermal", "process" })
        {
            settings.ExpandedSections[key] = true;
        }

        var window = new SidebarWindow(hub, settings, isElevated: true);
        try
        {
            var content = (ScrollViewer)window.Content;
            LayoutResult narrow = LayoutAt(content, 340);
            LayoutResult wide = LayoutAt(content, 480);

            Assert.IsTrue(narrow.Grids.Count > 20, "ストレージ・プロセスなどの行が生成されている。");
            Assert.AreEqual(narrow.Grids.Count, wide.Grids.Count, "幅が変わっても行の数は同じ。");

            // 固定幅の列は幅が動かない。
            foreach (LayoutResult result in new[] { narrow, wide })
            {
                foreach (GridSnapshot grid in result.Grids)
                {
                    for (int i = 0; i < grid.Widths.Length; i++)
                    {
                        if (grid.Absolute[i] is double fixedWidth)
                        {
                            Assert.AreEqual(fixedWidth, grid.Widths[i], 0.5, $"{result.Width}px: 固定幅の列が崩れた。");
                        }
                    }
                }
            }

            // 広げた分は * 列が受け取る。
            double narrowStar = 0, wideStar = 0;
            for (int g = 0; g < narrow.Grids.Count; g++)
            {
                for (int i = 0; i < narrow.Grids[g].Widths.Length; i++)
                {
                    if (narrow.Grids[g].IsStar[i])
                    {
                        narrowStar += narrow.Grids[g].Widths[i];
                        wideStar += wide.Grids[g].Widths[i];
                        Assert.IsTrue(wide.Grids[g].Widths[i] >= narrow.Grids[g].Widths[i] - 0.5, "広げて * 列が縮むことはない。");
                    }
                }
            }

            Assert.IsTrue(wideStar > narrowStar + 140, $"可変幅の列が広がった分を使う（{narrowStar} → {wideStar}）。");

            // 行の高さは変わらない（高さの予算 1392px を使い切っている）。
            Assert.AreEqual(narrow.ExtentHeight, wide.ExtentHeight, 0.5, "幅を変えても全体の高さは同じ。");

            // どの要素も右端からはみ出さない。
            Assert.IsTrue(narrow.Examined > 100 && wide.Examined > 100, $"はみ出しの検査が要素を調べている（{narrow.Examined} / {wide.Examined}）。");
            Assert.IsTrue(narrow.ExtentHeight <= 1392 && wide.ExtentHeight <= 1392, $"高さの予算 1392px に収まる（{narrow.ExtentHeight}）。");
            Assert.AreEqual(0, narrow.OverflowCount, "340px で右端からはみ出す要素がある。");
            Assert.AreEqual(0, wide.OverflowCount, "480px で右端からはみ出す要素がある。");

            Assert.IsTrue(narrow.PngBytes > 0 && wide.PngBytes > 0, "オフスクリーン描画ができる。");
        }
        finally
        {
            window.Close();
        }
    }

    // ----- ヘルパー -----

    private sealed record GridSnapshot(double[] Widths, double?[] Absolute, bool[] IsStar);

    private sealed record LayoutResult(double Width, List<GridSnapshot> Grids, double ExtentHeight, int OverflowCount, long PngBytes, int Examined);

    private static void EnsureApplicationResources()
    {
        // 1 つのプロセスに Application は 1 つだけ。SidebarWindow の StaticResource（Dark.xaml）を解決するために作る。
        if (Application.Current is null)
        {
            _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        }

        Application.Current!.Resources.MergedDictionaries.Clear();
        Application.Current.Resources.MergedDictionaries.Add(
            (ResourceDictionary)Application.LoadComponent(new Uri("/Monitor.App;component/Themes/Dark.xaml", UriKind.Relative)));
    }

    private static LayoutResult LayoutAt(ScrollViewer content, double width)
    {
        const double height = 1392;
        content.Width = width;
        content.Height = height;
        content.Measure(new Size(width, height));
        content.Arrange(new Rect(0, 0, width, height));
        content.UpdateLayout();

        var grids = new List<GridSnapshot>();
        int overflow = 0;
        int examined = 0;
        Walk(content);

        void Walk(DependencyObject node)
        {
            if (node is Grid grid && grid.ColumnDefinitions.Count > 0)
            {
                int n = grid.ColumnDefinitions.Count;
                var snap = new GridSnapshot(new double[n], new double?[n], new bool[n]);
                for (int i = 0; i < n; i++)
                {
                    ColumnDefinition column = grid.ColumnDefinitions[i];
                    snap.Widths[i] = column.ActualWidth;
                    snap.Absolute[i] = column.Width.IsAbsolute ? column.Width.Value : null;
                    snap.IsStar[i] = column.Width.IsStar;
                }

                grids.Add(snap);
            }

            if (node is FrameworkElement { Visibility: Visibility.Visible } element && element != content && element.ActualWidth > 0 && element is not ScrollViewer)
            {
                examined++;
                Rect bounds = element.TransformToAncestor(content).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
                if (bounds.Right > width + 0.5 && element is TextBlock or Border or Grid)
                {
                    overflow++;
                }
            }

            int count = VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < count; i++)
            {
                Walk(VisualTreeHelper.GetChild(node, i));
            }
        }

        var rtb = new RenderTargetBitmap((int)width, (int)height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var stream = new MemoryStream();
        encoder.Save(stream);

        return new LayoutResult(width, grids, content.ExtentHeight, overflow, stream.Length, examined);
    }

    private static AppSettings Settings(bool showAllDisks, bool expanded)
    {
        var settings = new AppSettings { ShowAllDisks = showAllDisks };
        settings.ExpandedSections["storage"] = expanded;
        return settings;
    }

    private static (MetricsHub Hub, SidebarViewModel Vm, List<AppSettings> Saved) CreateViewModel(
        bool showAllDisks, bool expanded, AlertLevel hiddenBusy = AlertLevel.None, double hiddenTemperatureC = 30)
    {
        var hub = MetricsHub.CreateForTest();
        hub.PublishSnapshotForTest(Snapshot(hiddenBusy, hiddenTemperatureC));
        var saved = new List<AppSettings>();
        var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, Settings(showAllDisks, expanded), saved.Add);
        return (hub, vm, saved);
    }

    private static DiskDeviceSnapshot Disk(int number, AlertLevel busy = AlertLevel.None, double temperatureC = 30, string? model = null) => new()
    {
        PhysicalDriveNumber = number,
        Model = model ?? $"Test Disk {number}",
        BusType = "NVMe",
        IsSsd = true,
        CapacityBytes = 1000UL * 1024 * 1024 * 1024,
        BusyAlertLevel = busy,
        TemperatureC = temperatureC,
        WarningTemperatureC = 70,
        CriticalTemperatureC = 80,
    };

    private static VolumeSnapshot Volume(string letter, int? disk, string? label = null, VolumeKind kind = VolumeKind.Fixed, bool ready = true) => new()
    {
        DriveLetter = letter,
        Label = label ?? "Data",
        FileSystem = "NTFS",
        Kind = kind,
        PhysicalDriveNumber = disk,
        TotalBytes = 500UL * 1024 * 1024 * 1024,
        UsedBytes = 100UL * 1024 * 1024 * 1024,
        FreeBytes = 400UL * 1024 * 1024 * 1024,
        UsedPercent = 20,
        IsReady = ready,
    };

    /// <summary>ディスク 0（ボリューム C:）、ボリュームのないディスク 1 と 2。ディスク 1 の警告を引数で与える。</summary>
    private static MetricsSnapshot Snapshot(
        AlertLevel hiddenBusy = AlertLevel.None,
        double hiddenTemperatureC = 30,
        bool longNames = false,
        IReadOnlyList<DiskDeviceSnapshot>? volumeless = null)
    {
        string longModel = longNames ? "Very Long Vendor Model Name 4TB PCIe Gen5 NVMe SSD" : null!;
        var devices = new List<DiskDeviceSnapshot> { Disk(0, model: longModel) };
        if (volumeless is null)
        {
            devices.Add(Disk(1, hiddenBusy, hiddenTemperatureC, longModel));
            devices.Add(Disk(2, model: longModel));
        }
        else
        {
            devices.AddRange(volumeless);
        }

        return MetricsSnapshot.Empty with
        {
            Timestamp = DateTimeOffset.UtcNow,
            Disk = new DiskSnapshot { Devices = devices },
            Volumes = new[] { Volume("C:", 0, longNames ? "A Very Long Volume Label For Testing" : "System") },
            Processes = new ProcessSnapshot(new ProcessInfo[]
            {
                new(1001, longNames ? "a_really_long_process_name_for_layout.exe" : "proc_a.exe", 25.0, 500UL * 1024 * 1024),
                new(1002, "proc_b.exe", 15.0, 300UL * 1024 * 1024),
                new(1003, "proc_c.exe", 14.0, 290UL * 1024 * 1024),
                new(1004, "proc_d.exe", 13.0, 280UL * 1024 * 1024),
                new(1005, "proc_e.exe", 12.0, 270UL * 1024 * 1024),
                new(1006, "proc_f.exe", 11.0, 260UL * 1024 * 1024),
                new(1007, "proc_g.exe", 10.0, 250UL * 1024 * 1024),
                new(1008, "proc_h.exe", 9.0, 240UL * 1024 * 1024),
            }),
        };
    }
}
