using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Monitor.Windows.Native;

namespace Monitor.App.Shell;

/// <summary>
/// Registers a WPF <see cref="Window"/> as a Win32 AppBar (<see cref="Shell32.SHAppBarMessage"/>) so it
/// reserves a strip of the desktop work area that maximized windows avoid, and keeps it positioned as
/// monitors, DPI, and other AppBars (e.g. the taskbar) change.
///
/// Registration lifecycle is strict: <see cref="Register"/> must run after the window's HWND exists
/// (i.e. at or after SourceInitialized), and <see cref="Unregister"/> MUST be called before the process
/// exits or the reserved desktop work area is left permanently shrunk. Both methods are idempotent.
/// </summary>
public sealed class AppBarHost : IDisposable
{
    private const int WM_WINDOWPOSCHANGED = 0x0047;
    private const int WM_DISPLAYCHANGE = 0x007E;
    private const int WM_DPICHANGED = 0x02E0;
    private const int WM_DESTROY = 0x0002;

    private readonly Window _window;

    /// <summary>
    /// フルスクリーンアプリの監視間隔。ABN_FULLSCREENAPP の通知だけに頼れないため自分でも見る。
    /// </summary>
    private static readonly TimeSpan FullscreenPollInterval = TimeSpan.FromSeconds(1);

    private IntPtr _hwnd;
    private uint _callbackMessage;
    // シェルへの登録（ABM_NEW）と解除（ABM_REMOVE）を直列化する。解除が終わる前に同じ HWND の再登録が
    // ABM_NEW を呼ぶと失敗して登録できないまま、解除だけが進むため。
    private readonly object _shellGate = new();

    // 登録ごとの後始末の状態（フック・タイマー）。UI スレッドで 1 回だけ完了させる（B-20）。
    private Registration? _registration;
    private Registration? _pendingCleanup;
    private bool _suppressedForFullscreen;
    private bool _disposed;

    private IntPtr _shellHwnd;
    private IntPtr _cachedSidebarMonitor;
    private RECT _cachedSidebarMonitorRect;
    private IntPtr _lastForegroundHwnd;
    private bool _lastForegroundIsExcludedClass;

    public AppBarHost(Window window)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
    }

    public AppBarEdge Edge { get; set; } = AppBarEdge.Right;

    /// <summary>Thickness of the reserved strip in device-independent pixels. Converted to physical
    /// pixels at the target monitor's DPI whenever the position is (re)computed.</summary>
    public int ThicknessDip { get; set; } = 340;

    /// <summary>
    /// 端と幅を変えて AppBar に反映する。UI スレッドで呼ぶ。端が変わるときは、登録と解除の直列化
    /// （<see cref="Unregister"/> / <see cref="Register"/>、B-20）を使ってシェルに登録し直す。幅だけが変わるときは
    /// 位置の再計算（ABM_QUERYPOS / ABM_SETPOS）だけで足りる。登録していなければ（再登録に失敗したあとなど）登録をやり直す。
    /// 戻り値は、反映後に登録できているか。
    /// </summary>
    public bool Reapply(AppBarEdge edge, int thicknessDip)
    {
        bool edgeChanged = Edge != edge;
        Edge = edge;
        ThicknessDip = thicknessDip;

        if (!IsRegistered)
        {
            // 前回の再登録に失敗した（ABM_NEW が拒否された）あとなどは、有効な HWND があれば登録をやり直す。
            // HWND がまだ無い（SourceInitialized 前）ときや破棄済みのときは Register が何もせず、次の Register で値を使う。
            Register();
            if (IsRegistered)
            {
                RestoreZOrderAfterReregister();
            }

            return IsRegistered;
        }

        if (edgeChanged)
        {
            Unregister();
            Register();
            if (IsRegistered)
            {
                RestoreZOrderAfterReregister();
            }
        }
        else
        {
            UpdatePosition();
        }

        return IsRegistered;
    }

    /// <summary>
    /// 再登録で全画面の抑止状態を初期化したあと、実際の Z 順序を合わせ直す。位置の確定は SWP_NOZORDER なので、
    /// 全画面のあいだに HWND_BOTTOM へ下げた順序は残る。利用者が最前面表示にしているなら最前面へ戻し、
    /// いま全画面のアプリが前面なら改めて下げる。
    /// </summary>
    private void RestoreZOrderAfterReregister()
    {
        if (_window.Topmost && _hwnd != IntPtr.Zero)
        {
            User32.SetWindowPos(_hwnd, User32.HWND_TOPMOST, 0, 0, 0, 0,
                User32.SWP_NOMOVE | User32.SWP_NOSIZE | User32.SWP_NOACTIVATE);
        }

        UpdateFullscreenSuppression();
    }

    public bool IsRegistered => Volatile.Read(ref _registration) is not null;

    /// <summary>
    /// Registers the AppBar with the shell. No-op if already registered. No-op (returns silently) if the
    /// window does not yet have an HWND — call this at or after SourceInitialized.
    /// </summary>
    public void Register()
    {
        lock (_shellGate)
        {
            if (!RegisterCore())
            {
                return;
            }
        }

        UpdatePosition();
    }

    private bool RegisterCore()
    {
        if (IsRegistered || _disposed)
        {
            return false;
        }

        var hwnd = new WindowInteropHelper(_window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        // UI スレッド外の Unregister が予約した前回の後始末が未実行なら、新しい登録の前に済ませる。
        CompletePendingCleanup();

        _hwnd = hwnd;
        ResetCachedState();
        _shellHwnd = User32.GetShellWindow();
        _callbackMessage = User32.RegisterWindowMessageW("WinMonSidebar_AppBarMessage");

        var abd = APPBARDATA.Create(_hwnd);
        abd.uCallbackMessage = _callbackMessage;

        var result = ShellMessage(Shell32.ABM_NEW, ref abd);
        if (result == UIntPtr.Zero)
        {
            // ABM_NEW failed (e.g. shell not ready). Nothing was registered, so there is nothing to
            // undo; leave IsRegistered false so callers/Dispose don't attempt ABM_REMOVE.
            return false;
        }

        // Hide from Alt+Tab and the taskbar.
        var exStyle = User32.GetWindowLongPtrW(_hwnd, User32.GWL_EXSTYLE);
        var newExStyle = (IntPtr)((long)exStyle | User32.WS_EX_TOOLWINDOW);
        User32.SetWindowLongPtrW(_hwnd, User32.GWL_EXSTYLE, newExStyle);

        AttachRegistration();
        return true;
    }

    private UIntPtr ShellMessage(uint message, ref APPBARDATA abd) =>
        ShellMessageForTest is { } fake ? fake(message, abd.hWnd) : Shell32.SHAppBarMessage(message, ref abd);

    /// <summary>テスト用: シェルへのメッセージ（ABM_*）を差し替える。引数はメッセージと HWND、戻り値は 0 で失敗。</summary>
    internal Func<uint, IntPtr, UIntPtr>? ShellMessageForTest { get; set; }

    private void AttachRegistration()
    {
        var registration = new Registration(this, _hwnd, HwndSource.FromHwnd(_hwnd));
        _registration = registration;
        registration.Source?.AddHook(registration.Hook);

        // シェルからの ABN_FULLSCREENAPP は Windows 10/11 では取りこぼしがあり、
        // 特にブラウザのフルスクリーン（YouTube 等）では飛んでこないことがある。
        // 通知だけに頼ると最前面のまま動画に被さるので、定期的に自分でも確認する。
        registration.Timer.Tick += (_, _) => UpdateFullscreenSuppression();
        registration.Timer.Start();
    }

    /// <summary>UI スレッド外の <see cref="Unregister"/> が予約した後始末を、予約の実行を待たずに完了させる。</summary>
    private void CompletePendingCleanup() => Interlocked.Exchange(ref _pendingCleanup, null)?.Complete();

    /// <summary>テスト用: シェルへ登録せずに、登録済みの状態（フックとタイマー）だけを作る。</summary>
    internal void AttachForTest(IntPtr hwnd)
    {
        CompletePendingCleanup();
        _hwnd = hwnd;
        AttachRegistration();
    }

    /// <summary>テスト用: 解除が登録の所有権を取った直後（ABM_REMOVE・後始末の前）に呼ぶ。</summary>
    internal Action? UnregisterTookOwnershipForTest { get; set; }

    /// <summary>テスト用: 予約済みで未実行の後始末が持つタイマー。</summary>
    internal DispatcherTimer? PendingCleanupTimerForTest => Volatile.Read(ref _pendingCleanup)?.Timer;

    /// <summary>テスト用: フック経由で届いたメッセージの数（UI スレッドだけが触る）。</summary>
    internal int HookMessageCountForTest { get; private set; }

    /// <summary>テスト用: 現在の登録のフック（登録ごとに別のデリゲート）と、後始末が完了済みか。</summary>
    internal (HwndSourceHook? Hook, bool TimerEnabled)? CurrentRegistrationForTest =>
        _registration is { } r ? (r.Hook, r.Timer.IsEnabled) : null;

    /// <summary>
    /// Recomputes and applies the AppBar's screen rectangle for its current <see cref="Edge"/> and
    /// <see cref="ThicknessDip"/>. All geometry is computed and applied in physical pixels — WPF's
    /// DIP-based Window.Left/Top/Width/Height are never used.
    /// </summary>
    public void UpdatePosition()
    {
        if (!IsRegistered || _hwnd == IntPtr.Zero)
        {
            return;
        }

        var dpi = User32.GetDpiForWindow(_hwnd);
        if (dpi == 0)
        {
            dpi = 96;
        }

        var thicknessPx = (int)Math.Round(ThicknessDip * dpi / 96.0);

        var monitor = User32.MonitorFromWindow(_hwnd, User32.MONITOR_DEFAULTTONEAREST);
        var monitorInfo = MONITORINFO.Create();
        if (!User32.GetMonitorInfoW(monitor, ref monitorInfo))
        {
            return;
        }

        _cachedSidebarMonitor = monitor;
        _cachedSidebarMonitorRect = monitorInfo.rcMonitor;
        var mon = monitorInfo.rcMonitor;

        var rc = Edge switch
        {
            AppBarEdge.Left => new RECT { Left = mon.Left, Top = mon.Top, Right = mon.Left + thicknessPx, Bottom = mon.Bottom },
            AppBarEdge.Top => new RECT { Left = mon.Left, Top = mon.Top, Right = mon.Right, Bottom = mon.Top + thicknessPx },
            AppBarEdge.Right => new RECT { Left = mon.Right - thicknessPx, Top = mon.Top, Right = mon.Right, Bottom = mon.Bottom },
            AppBarEdge.Bottom => new RECT { Left = mon.Left, Top = mon.Bottom - thicknessPx, Right = mon.Right, Bottom = mon.Bottom },
            _ => new RECT { Left = mon.Right - thicknessPx, Top = mon.Top, Right = mon.Right, Bottom = mon.Bottom },
        };

        var abd = APPBARDATA.Create(_hwnd);
        abd.uCallbackMessage = _callbackMessage;
        abd.uEdge = (uint)Edge;
        abd.rc = rc;

        // ABM_QUERYPOS lets the shell push our rectangle inward to avoid overlapping other AppBars
        // (e.g. the taskbar). It only adjusts to avoid collisions; it does not resize our thickness,
        // so we must re-apply our own thickness against the (possibly moved) edge it gave back.
        ShellMessage(Shell32.ABM_QUERYPOS, ref abd);

        switch (Edge)
        {
            case AppBarEdge.Left:
                abd.rc.Right = abd.rc.Left + thicknessPx;
                break;
            case AppBarEdge.Top:
                abd.rc.Bottom = abd.rc.Top + thicknessPx;
                break;
            case AppBarEdge.Right:
                abd.rc.Left = abd.rc.Right - thicknessPx;
                break;
            case AppBarEdge.Bottom:
                abd.rc.Top = abd.rc.Bottom - thicknessPx;
                break;
        }

        ShellMessage(Shell32.ABM_SETPOS, ref abd);

        // The shell may have adjusted the rectangle further; abd.rc as returned by ABM_SETPOS is final.
        var final = abd.rc;
        User32.SetWindowPos(_hwnd, IntPtr.Zero, final.Left, final.Top, final.Width, final.Height,
            User32.SWP_NOZORDER | User32.SWP_NOACTIVATE);

        ShellMessage(Shell32.ABM_WINDOWPOSCHANGED, ref abd);
    }

    /// <summary>
    /// 同じモニタでフルスクリーンのアプリが前面にあるあいだだけ、最前面表示を降ろす。
    /// 状態が変わったときだけ <see cref="User32.SetWindowPos"/> を呼ぶ。
    /// </summary>
    private void UpdateFullscreenSuppression()
    {
        if (!IsRegistered || _hwnd == IntPtr.Zero)
        {
            return;
        }

        bool fullscreen = IsFullscreenAppInForeground();
        if (fullscreen == _suppressedForFullscreen)
        {
            return;
        }

        _suppressedForFullscreen = fullscreen;

        if (fullscreen)
        {
            User32.SetWindowPos(_hwnd, User32.HWND_BOTTOM, 0, 0, 0, 0,
                User32.SWP_NOMOVE | User32.SWP_NOSIZE | User32.SWP_NOACTIVATE);
        }
        else if (_window.Topmost)
        {
            // 利用者が右クリックメニューで最前面表示を切っている場合は勝手に戻さない。
            User32.SetWindowPos(_hwnd, User32.HWND_TOPMOST, 0, 0, 0, 0,
                User32.SWP_NOMOVE | User32.SWP_NOSIZE | User32.SWP_NOACTIVATE);
        }
    }

    /// <summary>
    /// 前面ウィンドウが、このサイドバーと同じモニタを丸ごと覆っているか。
    /// フルスクリーンのウィンドウは作業領域ではなくモニタ全体を占めるので、
    /// AppBar で領域を確保していてもモニタ矩形との比較で判定できる。
    /// </summary>
    private bool IsFullscreenAppInForeground()
    {
        IntPtr foreground = User32.GetForegroundWindow();
        if (foreground == IntPtr.Zero || foreground == _hwnd)
        {
            return false;
        }

        // デスクトップ本体は常に画面全体を覆っているので除外する。
        if (_shellHwnd == IntPtr.Zero)
        {
            _shellHwnd = User32.GetShellWindow();
        }

        if (_shellHwnd != IntPtr.Zero && foreground == _shellHwnd)
        {
            return false;
        }

        if (foreground != _lastForegroundHwnd)
        {
            _lastForegroundHwnd = foreground;
            string className = User32.GetWindowClassName(foreground);
            _lastForegroundIsExcludedClass = IsExcludedClassName(className);
        }

        if (_lastForegroundIsExcludedClass)
        {
            return false;
        }

        if (!User32.IsWindowVisible(foreground) || !User32.GetWindowRect(foreground, out RECT rect))
        {
            return false;
        }

        if (_cachedSidebarMonitor == IntPtr.Zero)
        {
            var mon = User32.MonitorFromWindow(_hwnd, User32.MONITOR_DEFAULTTONEAREST);
            var info = MONITORINFO.Create();
            if (mon == IntPtr.Zero || !User32.GetMonitorInfoW(mon, ref info))
            {
                return false;
            }

            _cachedSidebarMonitor = mon;
            _cachedSidebarMonitorRect = info.rcMonitor;
        }

        if (User32.MonitorFromWindow(foreground, User32.MONITOR_DEFAULTTONEAREST) != _cachedSidebarMonitor)
        {
            return false;
        }

        return IsWindowCoveringMonitor(rect, _cachedSidebarMonitorRect);
    }

    /// <summary>
    /// デスクトップ（Progman/WorkerW）やタスクバー（Shell_TrayWnd等）など、
    /// フルスクリーン判定から除外すべきウィンドウクラス名かを判定する。
    /// </summary>
    public static bool IsExcludedClassName(string? className) =>
        className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";

    /// <summary>
    /// 前面ウィンドウの矩形が対象モニタの矩形全体を覆っているかを判定する。
    /// </summary>
    public static bool IsWindowCoveringMonitor(RECT windowRect, RECT monitorRect) =>
        windowRect.Left <= monitorRect.Left
        && windowRect.Top <= monitorRect.Top
        && windowRect.Right >= monitorRect.Right
        && windowRect.Bottom >= monitorRect.Bottom;

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        HookMessageCountForTest++;
        if (_callbackMessage != 0 && (uint)msg == _callbackMessage)
        {
            var notification = (uint)wParam.ToInt64();
            switch (notification)
            {
                case Shell32.ABN_POSCHANGED:
                case Shell32.ABN_STATECHANGE:
                case Shell32.ABN_WINDOWARRANGE:
                    UpdatePosition();
                    break;
                case Shell32.ABN_FULLSCREENAPP:
                    // lParam は「フルスクリーンアプリが出た/消えた」を示すが、これを信じて
                    // 状態を切り替えるより、実際の前面ウィンドウを見て判定したほうが確実。
                    // タイマー側と同じ経路に集約して、両者の判断が食い違わないようにする。
                    UpdateFullscreenSuppression();
                    break;
            }

            return IntPtr.Zero;
        }

        switch (msg)
        {
            case WM_WINDOWPOSCHANGED:
                if (IsRegistered)
                {
                    var abd = APPBARDATA.Create(_hwnd);
                    ShellMessage(Shell32.ABM_WINDOWPOSCHANGED, ref abd);
                }
                break;
            case WM_DISPLAYCHANGE:
                _shellHwnd = User32.GetShellWindow();
                UpdatePosition();
                break;
            case WM_DPICHANGED:
                UpdatePosition();
                break;
            case WM_DESTROY:
                Unregister();
                break;
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// Unregisters the AppBar with the shell, releasing the reserved desktop work area, and removes the
    /// message hook. Idempotent — safe to call multiple times (including after Dispose) and safe to call
    /// even if Register never succeeded.
    /// </summary>
    public void Unregister()
    {
        // 解除しようとしている登録を指定して比較交換する。別の登録に替わっていたら何もしない。
        // 所有権を取った 1 回だけが ABM_REMOVE と後始末を行う（重ねて呼んでも、再登録のあとに古い解除が来ても新しい登録に触れない）。
        Registration? registration;
        lock (_shellGate)
        {
            registration = Volatile.Read(ref _registration);
            if (registration is null || !ReferenceEquals(Interlocked.CompareExchange(ref _registration, null, registration), registration))
            {
                return;
            }

            UnregisterTookOwnershipForTest?.Invoke();
            try
            {
                var abd = APPBARDATA.Create(registration.Hwnd);
                ShellMessage(Shell32.ABM_REMOVE, ref abd);
            }
            catch (Exception ex) { Monitor.App.Diagnostics.AppLog.Write("AppBar ABM_REMOVE", ex); }
        }

        {
            // 登録ごとの後始末を 1 回だけ完了させる。UI スレッド外からは UI スレッドへ予約し、
            // 予約の実行前に再登録されたら Register が先に済ませる（予約の実行は何もしない）。
            try
            {
                if (registration.Timer.Dispatcher.CheckAccess())
                {
                    registration.Complete();
                }
                else
                {
                    Volatile.Write(ref _pendingCleanup, registration);
                    registration.Timer.Dispatcher.BeginInvoke(new Action(registration.Complete));
                }
            }
            catch (Exception ex) { Monitor.App.Diagnostics.AppLog.Write("AppBar cleanup", ex); }

            // 再登録が済んでいなければ、キャッシュを初期化する（再登録側は Register で初期化する）。
            if (Volatile.Read(ref _registration) is null)
            {
                ResetCachedState();
            }
        }
    }

    private void ResetCachedState()
    {
        _suppressedForFullscreen = false;
        _shellHwnd = IntPtr.Zero;
        _cachedSidebarMonitor = IntPtr.Zero;
        _cachedSidebarMonitorRect = default;
        _lastForegroundHwnd = IntPtr.Zero;
        _lastForegroundIsExcludedClass = false;
    }

    /// <summary>1 回の登録に対応するフックとタイマー。フックは登録ごとに別のデリゲートで、後始末は UI スレッドで 1 回だけ完了する。</summary>
    private sealed class Registration
    {
        private readonly AppBarHost _host;
        private bool _completed; // UI スレッドだけが触る

        public Registration(AppBarHost host, IntPtr hwnd, HwndSource? source)
        {
            _host = host;
            Hwnd = hwnd;
            Source = source;
            Hook = OnMessage;
            Timer = new DispatcherTimer { Interval = FullscreenPollInterval };
        }

        public IntPtr Hwnd { get; }
        public HwndSource? Source { get; }
        public HwndSourceHook Hook { get; }
        public DispatcherTimer Timer { get; }

        private IntPtr OnMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            _completed ? IntPtr.Zero : _host.WndProc(hwnd, msg, wParam, lParam, ref handled);

        /// <summary>タイマーとフックを外す。UI スレッドで呼ぶ。2 回目以降は何もしない。</summary>
        public void Complete()
        {
            if (_completed) return;
            _completed = true;
            try { Timer.Stop(); }
            catch (Exception ex) { Monitor.App.Diagnostics.AppLog.Write("AppBar timer stop", ex); }
            try { Source?.RemoveHook(Hook); }
            catch (Exception ex) { Monitor.App.Diagnostics.AppLog.Write("AppBar hook removal", ex); }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Unregister();
    }
}
