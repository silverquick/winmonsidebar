using System.Windows;
using System.Windows.Controls;
using Monitor.App.Diagnostics;
using Monitor.App.SensorHost;
using Monitor.App.Settings;
using Monitor.App.Shell;
using Monitor.App.ViewModels;
using Monitor.Core;

namespace Monitor.App.Views;

/// <summary>
/// AppBar として画面の左端または右端（設定の Edge）に常駐するメインウィンドウ。表示ロジックは <see cref="SidebarViewModel"/> に任せ、
/// このクラスはウィンドウの組み立てと右クリックメニューのハンドリングだけを担う。
/// </summary>
public partial class SidebarWindow : AppBarWindow
{
    private readonly SidebarViewModel _viewModel;
    private readonly AppSettings _settings;
    private readonly RemoteThermalProvider? _sensorHost;

    /// <param name="sensorHost">
    /// 温度を受け取るセンサー ホスト（B-19）。非昇格で起動したときだけ渡す。null（アプリ全体が昇格して起動され、同じプロセスの中で
    /// LHM を使うとき）なら「管理者で温度を取得」を出さない。
    /// </param>
    internal SidebarWindow(MetricsHub hub, AppSettings settings, RemoteThermalProvider? sensorHost)
    {
        InitializeComponent();

        _settings = settings;
        _sensorHost = sensorHost;
        ApplySensorHostButtonAvailability(sensorHost is not null, StartSensorHostButton);

        // 端と幅は設定から復元する。不正な値（Top / Bottom・340 未満・選択肢にない幅）は丸める。
        settings.Edge = AppSettings.NormalizeEdge(settings.Edge);
        settings.ThicknessDip = AppSettings.NormalizeThicknessDip(settings.ThicknessDip);
        Edge = ToAppBarEdge(settings.Edge);
        ThicknessDip = settings.ThicknessDip;

        _viewModel = new SidebarViewModel(hub, Dispatcher, settings);
        DataContext = _viewModel;

        if (sensorHost is not null)
        {
            _viewModel.Thermal.ApplySensorHostState(sensorHost.State);
            sensorHost.StateChanged += OnSensorHostStateChanged;
        }
    }

    /// <summary>センサー ホストの状態の変化（どのスレッドからも来る）を UI スレッドへ移して温度欄へ反映する。</summary>
    private void OnSensorHostStateChanged()
    {
        try
        {
            if (Dispatcher.HasShutdownStarted)
            {
                return;
            }

            Dispatcher.BeginInvoke(() =>
            {
                if (_sensorHost is { } host)
                {
                    _viewModel.Thermal.ApplySensorHostState(host.State);
                }
            });
        }
        catch
        {
            // 終了中の Dispatcher への送信の失敗は無視する。
        }
    }

    private void OnStartSensorHostButtonClick(object sender, RoutedEventArgs e)
    {
        AppLog.Write($"menu: 「管理者で温度を取得」を押した state={_sensorHost?.State}");
        _sensorHost?.TryStart();
    }

    /// <summary>「管理者で温度を取得」は、センサー ホストを使うとき（非昇格で起動したとき）だけ出す。押せるかは温度欄の状態で決める（バインド）。</summary>
    internal static void ApplySensorHostButtonAvailability(bool hasSensorHost, UIElement? button)
    {
        if (button is not null)
        {
            button.Visibility = hasSensorHost ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void OnTopmostMenuItemClick(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
    }

    private void OnExitMenuItemClick(object sender, RoutedEventArgs e)
    {
        ShutdownTrace.Current.Log("menu: 「終了」を選択");
        ShutdownTrace.Current.TrySetReason(ShutdownReason.ExitMenu);
        App.RequestShutdown();
    }

    internal static AppBarEdge ToAppBarEdge(string edge) =>
        string.Equals(edge, "Left", StringComparison.OrdinalIgnoreCase) ? AppBarEdge.Left : AppBarEdge.Right;

    /// <summary>メニューを開くたびに、現在の幅・端・ディスク表示の状態をチェックに反映する。</summary>
    private void OnContextMenuOpened(object sender, RoutedEventArgs e)
    {
        foreach (object item in WidthMenuItem.Items)
        {
            if (item is MenuItem menuItem && int.TryParse(menuItem.Tag as string, out int dip))
            {
                menuItem.IsChecked = dip == _settings.ThicknessDip;
            }
        }

        bool isLeft = ToAppBarEdge(_settings.Edge) == AppBarEdge.Left;
        EdgeLeftMenuItem.IsChecked = isLeft;
        EdgeRightMenuItem.IsChecked = !isLeft;
        HideDisksWithoutVolumesMenuItem.IsChecked = !_settings.ShowAllDisks;
    }

    private void OnWidthMenuItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string tag } && int.TryParse(tag, out int dip))
        {
            ApplyDock(_settings.Edge, dip);
        }
    }

    private void OnResetWidthMenuItemClick(object sender, RoutedEventArgs e) =>
        ApplyDock(_settings.Edge, AppSettings.DefaultThicknessDip);

    private void OnEdgeMenuItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string tag })
        {
            ApplyDock(tag, _settings.ThicknessDip);
        }
    }

    private void OnHideDisksWithoutVolumesMenuItemClick(object sender, RoutedEventArgs e) =>
        _viewModel.Storage.ShowAllDisks = !HideDisksWithoutVolumesMenuItem.IsChecked;

    /// <summary>端と幅を設定へ保存し、AppBar へ反映する（端が変わるときは登録し直す）。</summary>
    private void ApplyDock(string edge, int thicknessDip)
    {
        _settings.Edge = AppSettings.NormalizeEdge(edge);
        _settings.ThicknessDip = AppSettings.NormalizeThicknessDip(thicknessDip);
        if (!ReapplyDock(ToAppBarEdge(_settings.Edge), _settings.ThicknessDip))
        {
            // シェルが登録を拒否した。設定は選んだ値のまま保存し、メニューの次の操作（同じ項目でもよい）で登録をやり直す。
            AppLog.Write($"AppBar の登録に失敗した edge={_settings.Edge} thicknessDip={_settings.ThicknessDip}");
        }

        // UI スレッドでの同期ファイル書き込みを避け、展開トグルと同じ debounce 経路で保存する。
        SettingsStore.SaveDebounced(_settings);
    }

    protected override void OnClosed(EventArgs e)
    {
        // Shutdown を呼ぶ経路（メニューなど）が先に記録されていなければ、最後のウィンドウが閉じたことによる終了になる
        // （ShutdownMode.OnLastWindowClose）。記録済みなら上書きしない。
        ShutdownTrace.Current.TrySetReason(ShutdownReason.LastWindowClosed);
        if (_sensorHost is not null)
        {
            _sensorHost.StateChanged -= OnSensorHostStateChanged;
        }

        _viewModel.Dispose();
        base.OnClosed(e);
    }
}
