using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.App.Settings;
using Monitor.App.ViewModels;
using Monitor.App.Views;
using Monitor.Core;
using Monitor.Core.Models;

namespace Monitor.App.Tests;

/// <summary>
/// B-09: SidebarViewModel をセクションごとの VM に分けたあとも、SidebarWindow.xaml のバインディングがすべて解決できること。
/// パスの誤りは実行時に黙って失敗する（表示が空になるだけ）ので、WPF のデータバインディングのトレースを拾って確かめる。
/// </summary>
[TestClass]
public sealed class B09SectionBindingTests
{
    private static readonly string[] AllSections = ["cpu", "gpu", "memory", "memory-modules", "storage", "network", "network-all", "thermal", "process"];

    private sealed class BindingErrorListener : TraceListener
    {
        public readonly List<string> Messages = new();
        private string _pending = string.Empty;

        public override void Write(string? message) => _pending += message;

        public override void WriteLine(string? message)
        {
            Messages.Add(_pending + message);
            _pending = string.Empty;
        }
    }

    [STATestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void SidebarWindow_HasNoBindingErrors(bool expanded)
    {
        if (Application.Current is null)
        {
            _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        }

        Application.Current!.Resources.MergedDictionaries.Clear();
        Application.Current.Resources.MergedDictionaries.Add(
            (ResourceDictionary)Application.LoadComponent(new Uri("/Monitor.App;component/Themes/Dark.xaml", UriKind.Relative)));

        var listener = new BindingErrorListener();
        PresentationTraceSources.Refresh();
        TraceSource source = PresentationTraceSources.DataBindingSource;
        SourceLevels previousLevel = source.Switch.Level;
        source.Listeners.Add(listener);
        source.Switch.Level = SourceLevels.Warning;
        try
        {
            var hub = MetricsHub.CreateForTest();
            IReadOnlyList<ProcessInfo> processes = HotPathAllocationTests.Scenario.Processes(0);
            ThermalSnapshot thermal = HotPathAllocationTests.Scenario.Thermal(0);
            hub.PublishSnapshotForTest(HotPathAllocationTests.Scenario.Build(
                0, processes, thermal, HotPathAllocationTests.Scenario.PageFiles, HotPathAllocationTests.Scenario.Modules));
            var settings = new AppSettings();
            foreach (string key in AllSections)
            {
                settings.ExpandedSections[key] = expanded;
            }

            var window = new SidebarWindow(hub, settings, isElevated: true, sensorHost: null);
            try
            {
                var content = (ScrollViewer)window.Content;
                Layout(content);

                // 2 回目の公開で、値の更新（PropertyChanged）でもエラーが出ないことを見る。
                hub.PublishSnapshotForTest(HotPathAllocationTests.Scenario.Build(
                    1, processes, thermal, HotPathAllocationTests.Scenario.PageFiles, HotPathAllocationTests.Scenario.Modules));
                ((SidebarViewModel)window.DataContext).ApplyLatestSnapshot();
                Layout(content);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            source.Listeners.Remove(listener);
            source.Switch.Level = previousLevel;
        }

        Assert.AreEqual(0, listener.Messages.Count, string.Join(Environment.NewLine, listener.Messages));
    }

    private static void Layout(ScrollViewer content)
    {
        content.Width = 340;
        content.Height = 1392;
        content.Measure(new Size(340, 1392));
        content.Arrange(new Rect(0, 0, 340, 1392));
        content.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.ContextIdle);
    }
}
