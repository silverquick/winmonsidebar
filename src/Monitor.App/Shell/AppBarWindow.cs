using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Interop;
using Monitor.App.Diagnostics;
using Monitor.Windows.Native;

namespace Monitor.App.Shell;

/// <summary>
/// Base class for a WPF window that behaves as a Win32 AppBar: chromeless, non-resizable, hidden from
/// the taskbar/Alt+Tab, always on top, docked to a screen edge, and reserving its own strip of the
/// desktop work area via <see cref="AppBarHost"/>.
/// </summary>
public class AppBarWindow : Window
{
    private const int WM_DESTROY = 0x0002;
    private const int WM_CLOSE = 0x0010;
    private const int WM_QUERYENDSESSION = 0x0011;
    private const int WM_ENDSESSION = 0x0016;
    private const int WM_SYSCOMMAND = 0x0112;
    private const int SC_CLOSE = 0xF060;
    private const long ENDSESSION_CLOSEAPP = 0x00000001;
    private const long ENDSESSION_CRITICAL = 0x40000000;
    private const long ENDSESSION_LOGOFF = 0x80000000;

    private readonly AppBarHost _appBarHost;
    private bool _safetyNetsHooked;
    private HwndSource? _closeTraceSource;
    private HwndSourceHook? _closeTraceHook;

    public AppBarWindow()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        // AllowsTransparency = true would disable the DWM backdrop applied in OnSourceInitialized; the
        // two are mutually exclusive, so this must stay false.
        AllowsTransparency = false;
        WindowStartupLocation = WindowStartupLocation.Manual;

        _appBarHost = new AppBarHost(this);
    }

    /// <summary>Screen edge to dock to. Forwarded to the underlying <see cref="AppBarHost"/>.</summary>
    public AppBarEdge Edge
    {
        get => _appBarHost.Edge;
        set => _appBarHost.Edge = value;
    }

    /// <summary>Reserved strip thickness in device-independent pixels. Forwarded to the underlying
    /// <see cref="AppBarHost"/>.</summary>
    public int ThicknessDip
    {
        get => _appBarHost.ThicknessDip;
        set => _appBarHost.ThicknessDip = value;
    }

    /// <summary>端と幅を変えて AppBar に反映する（<see cref="AppBarHost.Reapply"/>）。UI スレッドで呼ぶ。</summary>
    public bool ReapplyDock(AppBarEdge edge, int thicknessDip) => _appBarHost.Reapply(edge, thicknessDip);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var hwnd = new WindowInteropHelper(this).Handle;
        DwmApi.ApplyModernFrame(
            hwnd,
            DwmSystemBackdropType.TransientWindow,
            darkMode: true,
            DwmWindowCornerPreference.DoNotRound);

        // Multiple safety nets around AppBar unregistration: failing to call SHAppBarMessage(ABM_REMOVE)
        // leaves the desktop work area permanently shrunk for the user, so every plausible teardown path
        // (normal close, logoff/shutdown, process exit, an unhandled exception) must attempt it.
        HookSafetyNets();

        // 閉じる経路の診断用。終了に関わるメッセージを受け取った事実だけを app.log に残す。
        _closeTraceSource = HwndSource.FromHwnd(hwnd);
        if (_closeTraceSource is not null)
        {
            _closeTraceHook = CloseTraceHook;
            _closeTraceSource.AddHook(_closeTraceHook);
        }

        _appBarHost.Register();
    }

    // OnClosing では AppBar の解除をしない: 閉じる処理は取り消せる（e.Cancel = true）ため、ここで解除すると
    // 帯を確保しないまま生きているウィンドウが残る。解除は、閉じる処理が確定してから走る WM_DESTROY（AppBarHost の中）と
    // OnClosed で行う。ここでは診断のログだけを残す。
    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        ShutdownTrace.Current.Log($"window: {GetType().Name} OnClosing cancel={e.Cancel} shutdownReason={ShutdownTrace.ToId(ShutdownTrace.Current.Reason)}");
    }

    protected override void OnClosed(EventArgs e)
    {
        ShutdownTrace.Current.Log($"window: {GetType().Name} OnClosed shutdownReason={ShutdownTrace.ToId(ShutdownTrace.Current.Reason)}");
        if (_closeTraceSource is not null && _closeTraceHook is not null)
        {
            try { _closeTraceSource.RemoveHook(_closeTraceHook); }
            catch { /* 終了処理を止めない */ }
        }

        _closeTraceSource = null;
        _closeTraceHook = null;
        _appBarHost.Unregister();
        UnhookSafetyNets();
        _appBarHost.Dispose();
        base.OnClosed(e);
    }

    private void HookSafetyNets()
    {
        if (_safetyNetsHooked)
        {
            return;
        }

        _safetyNetsHooked = true;

        if (Application.Current is not null)
        {
            Application.Current.SessionEnding += OnSessionEnding;
        }

        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
    }

    private void UnhookSafetyNets()
    {
        if (!_safetyNetsHooked)
        {
            return;
        }

        _safetyNetsHooked = false;

        if (Application.Current is not null)
        {
            Application.Current.SessionEnding -= OnSessionEnding;
        }

        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
    }

    private void OnSessionEnding(object? sender, SessionEndingCancelEventArgs e) => _appBarHost.Unregister();

    private IntPtr CloseTraceHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // 対象外のメッセージは文字列を作らずに抜ける（WndProc はすべてのメッセージで通る）。
        if (!IsCloseRelatedMessage(msg, wParam))
        {
            return IntPtr.Zero;
        }

        // WM_CLOSE の送り主（どのプロセスやウィンドウか）は Win32 では取得できない。分かるのは、別スレッド（他プロセスを含む）から
        // SendMessage で送られたかどうか（InSendMessageEx）だけ。なお、このアプリ自身の Window.Close() や Application.Shutdown() でも
        // WM_CLOSE は届くので、shutdownReason（先に記録された終了経路）と合わせて読む。昇格しているときは、UIPI により
        // 同じかそれ以上の整合性レベルのプロセスしか送れない。
        string origin;
        try
        {
            origin = (User32.InSendMessageEx(IntPtr.Zero) & User32.ISMEX_SEND) != 0 ? "other-thread" : "same-thread-or-posted";
        }
        catch
        {
            origin = "unknown";
        }

        ShutdownTrace.Current.Log(
            $"window: {DescribeCloseMessage(msg, wParam, lParam)} origin={origin} shutdownReason={ShutdownTrace.ToId(ShutdownTrace.Current.Reason)}");
        return IntPtr.Zero;
    }

    /// <summary>閉じる経路の診断で記録するメッセージか。WM_SYSCOMMAND は SC_CLOSE のときだけ対象にする。</summary>
    internal static bool IsCloseRelatedMessage(int msg, IntPtr wParam) => msg switch
    {
        WM_CLOSE or WM_QUERYENDSESSION or WM_ENDSESSION or WM_DESTROY => true,
        WM_SYSCOMMAND => ((int)(wParam.ToInt64() & 0xFFF0)) == SC_CLOSE,
        _ => false,
    };

    /// <summary>閉じる経路のメッセージを、名前とパラメーターの 1 行にする。</summary>
    internal static string DescribeCloseMessage(int msg, IntPtr wParam, IntPtr lParam)
    {
        long w = wParam.ToInt64();
        long l = lParam.ToInt64();
        string name = msg switch
        {
            WM_CLOSE => "WM_CLOSE",
            WM_SYSCOMMAND => "WM_SYSCOMMAND(SC_CLOSE)",
            WM_QUERYENDSESSION => "WM_QUERYENDSESSION",
            WM_ENDSESSION => "WM_ENDSESSION",
            WM_DESTROY => "WM_DESTROY",
            _ => string.Create(CultureInfo.InvariantCulture, $"0x{msg:X4}"),
        };

        string detail = msg switch
        {
            WM_QUERYENDSESSION => " flags=" + DescribeEndSessionFlags(l),
            WM_ENDSESSION => (w != 0 ? " ending=true" : " ending=false") + " flags=" + DescribeEndSessionFlags(l),
            _ => "",
        };

        return string.Create(CultureInfo.InvariantCulture, $"{name} received wParam=0x{w:X} lParam=0x{l:X}{detail}");
    }

    private static string DescribeEndSessionFlags(long lParam)
    {
        if ((lParam & (ENDSESSION_CLOSEAPP | ENDSESSION_CRITICAL | ENDSESSION_LOGOFF)) == 0)
        {
            return "shutdown";
        }

        var parts = new List<string>(3);
        if ((lParam & ENDSESSION_LOGOFF) != 0) parts.Add("logoff");
        if ((lParam & ENDSESSION_CLOSEAPP) != 0) parts.Add("closeapp");
        if ((lParam & ENDSESSION_CRITICAL) != 0) parts.Add("critical");
        return string.Join("|", parts);
    }

    private void OnProcessExit(object? sender, EventArgs e) => _appBarHost.Unregister();

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            AppLog.Write("AppDomain.UnhandledException", ex);
        }
        else if (e.ExceptionObject is not null)
        {
            AppLog.Write($"AppDomain.UnhandledException: {e.ExceptionObject}");
        }

        _appBarHost.Unregister();
    }
}
