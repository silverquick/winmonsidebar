using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Monitor.App.Diagnostics;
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
    private readonly bool _isElevated;

    /// <param name="isElevated">管理者として昇格して動いているか。昇格しているときは「管理者で再起動」を出さない。</param>
    public SidebarWindow(MetricsHub hub, AppSettings settings, bool isElevated)
    {
        InitializeComponent();

        _settings = settings;
        _isElevated = isElevated;
        ApplyRestartAsAdminAvailability(isElevated, RestartAsAdminMenuItem, RestartAsAdminButton);

        // 端と幅は設定から復元する。不正な値（Top / Bottom・340 未満・選択肢にない幅）は丸める。
        settings.Edge = AppSettings.NormalizeEdge(settings.Edge);
        settings.ThicknessDip = AppSettings.NormalizeThicknessDip(settings.ThicknessDip);
        Edge = ToAppBarEdge(settings.Edge);
        ThicknessDip = settings.ThicknessDip;

        _viewModel = new SidebarViewModel(hub, Dispatcher, settings);
        DataContext = _viewModel;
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

    /// <summary>
    /// 昇格しているときは「管理者で再起動」の入口（右クリックメニューと温度欄のボタン）を隠して押せなくする。
    /// 昇格した状態で選ぶと UAC を出さずに新しいプロセスを起動し、旧プロセスの終了が新プロセスのミューテックス待ち（15 秒）を
    /// 超えると新旧どちらも消えるため、そもそも選べないようにする。
    /// </summary>
    internal static void ApplyRestartAsAdminAvailability(bool isElevated, params UIElement?[] entryPoints)
    {
        foreach (UIElement? element in entryPoints)
        {
            if (element is null)
            {
                continue;
            }

            element.Visibility = isElevated ? Visibility.Collapsed : Visibility.Visible;
            element.IsEnabled = !isElevated;
        }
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

    private void OnRestartAsAdminMenuItemClick(object sender, RoutedEventArgs e)
    {
        RestartAsAdmin("menu");
    }

    private void OnRestartAsAdminButtonClick(object sender, RoutedEventArgs e)
    {
        RestartAsAdmin("button");
    }

    /// <summary>
    /// 自身を管理者権限で起動し直し、現在のインスタンスを終了する。<see cref="AppBarWindow.OnClosed"/>
    /// 経由で AppBar の解除処理が走ってから終了するよう、<see cref="App.RequestShutdown"/>（最後に Shutdown() を呼ぶ）を使う（プロセスを直接殺さない）。
    /// 新プロセスの起動自体に失敗した場合（UAC 拒否含む）は現在のインスタンスを終了させない。
    /// </summary>
    private void RestartAsAdmin(string source)
    {
        ShutdownTrace.Current.Log($"menu: 「管理者で再起動」を選択 source={source} elevated={_isElevated}");
        if (_isElevated)
        {
            // 入口は隠しているが、念のため昇格済みなら何もしない。
            return;
        }

        // 終了の開始を昇格プロセスの起動より前に一度だけ確保する（2 回目以降や別の入口からの押下は無視。入力も止まる）。
        if (!App.TryBeginShutdown())
        {
            return;
        }

        try
        {
            string? exePath = Process.GetCurrentProcess().MainModule?.FileName;
            if (string.IsNullOrEmpty(exePath))
            {
                App.CancelShutdown();
                return;
            }

            var startInfo = new ProcessStartInfo(exePath)
            {
                UseShellExecute = true,
                Verb = "runas",
            };

            Process.Start(startInfo);
        }
        catch (Exception ex)
        {
            // UAC のキャンセルや起動失敗はここで握りつぶし、現在のインスタンスは動作を継続する。
            ShutdownTrace.Current.Log($"restart: 管理者での起動に失敗したため継続する exception={ex.GetType().Name}");
            App.CancelShutdown();
            return;
        }

        ShutdownTrace.Current.TrySetReason(ShutdownReason.RestartAsAdmin);
        App.CompleteShutdown();
    }

    protected override void OnClosed(EventArgs e)
    {
        // Shutdown を呼ぶ経路（メニューなど）が先に記録されていなければ、最後のウィンドウが閉じたことによる終了になる
        // （ShutdownMode.OnLastWindowClose）。記録済みなら上書きしない。
        ShutdownTrace.Current.TrySetReason(ShutdownReason.LastWindowClosed);
        _viewModel.Dispose();
        base.OnClosed(e);
    }
}
