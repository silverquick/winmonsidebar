using System.Windows.Interop;
using System.Windows.Threading;
using Monitor.Windows.Native;

namespace Monitor.App.ViewModels;

/// <summary>
/// ほかのスレッドから、確保せずに UI スレッドへ合図を送る（B-14）。作ったスレッドにメッセージ専用のウィンドウを 1 つ持ち、
/// <see cref="Post"/> は <c>PostMessage</c> で 1 件積むだけ（Dispatcher.BeginInvoke は呼ぶたびに DispatcherOperation などで
/// 約 360 B を確保するが、こちらは送る側で確保しない）。受け取ったら作ったスレッドで <c>signaled</c> を呼ぶ。
/// 合図の合体（同時に積むのは 1 件まで）は呼び出し側が行う。作ったスレッド（UI スレッド）で作り、同じスレッドで破棄する。
/// <para>
/// ウィンドウのハンドルは、明示の <see cref="Dispose"/> に加えて、Dispatcher の終了の開始（<see cref="Dispatcher.ShutdownStarted"/>。
/// WPF はこのあと HwndSource とウィンドウを破棄する）でも無効にする。送信と無効化は同じロックで直列にし、ウィンドウの破棄は
/// 無効化のあとに行うので、破棄済みの（再利用されて別のウィンドウのものになりうる）ハンドルへは送らない。
/// </para>
/// </summary>
internal sealed class UiThreadSignal : IDisposable
{
    private const uint SignalMessage = User32.WM_APP + 0x14;
    private static readonly IntPtr HwndMessage = new(-3);

    private readonly HwndSource _source;
    private readonly HwndSourceHook _hook; // HwndSource はフックを弱参照で持つので、フィールドで保持する
    private readonly Action _signaled;
    private readonly Action? _invalidated;
    private readonly Dispatcher _dispatcher;
    private readonly EventHandler _shutdownStartedHandler;
    private readonly Lock _gate = new();
    private IntPtr _handle;

    /// <param name="signaled">合図を受け取ったとき、作ったスレッドで呼ぶ。</param>
    /// <param name="invalidated">Dispatcher の終了でハンドルを無効にしたとき、作ったスレッドで呼ぶ（積んだ合図は届かなくなる）。</param>
    public UiThreadSignal(Action signaled, Action? invalidated = null)
    {
        _signaled = signaled;
        _invalidated = invalidated;
        _hook = WndProc;
        _source = new HwndSource(new HwndSourceParameters("WinMonSidebar.UiThreadSignal")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ParentWindow = HwndMessage,
        });
        _source.AddHook(_hook);
        _handle = _source.Handle;
        _dispatcher = Dispatcher.CurrentDispatcher;
        _shutdownStartedHandler = OnShutdownStarted;
        _dispatcher.ShutdownStarted += _shutdownStartedHandler;
    }

    /// <summary>ハンドルが有効か（破棄・Dispatcher の終了の開始の前か）。</summary>
    internal bool IsValid
    {
        get
        {
            lock (_gate)
            {
                return _handle != IntPtr.Zero;
            }
        }
    }

    /// <summary>合図を 1 件積む。どのスレッドから呼んでもよい。ハンドルが無効（破棄済み・Dispatcher の終了後）のとき、
    /// または積めなかったときは false を返す。</summary>
    public bool Post()
    {
        // 無効化と直列にする。ロックの中の PostMessage はキューに積むだけで待たない。
        lock (_gate)
        {
            return _handle != IntPtr.Zero && User32.PostMessage(_handle, SignalMessage, IntPtr.Zero, IntPtr.Zero);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == (int)SignalMessage)
        {
            handled = true;
            _signaled();
        }

        return IntPtr.Zero;
    }

    /// <summary>Dispatcher の終了の開始。WPF がウィンドウを破棄する前に、ハンドルを無効にする。</summary>
    private void OnShutdownStarted(object? sender, EventArgs e)
    {
        if (Invalidate())
        {
            _invalidated?.Invoke();
        }
    }

    private bool Invalidate()
    {
        lock (_gate)
        {
            if (_handle == IntPtr.Zero)
            {
                return false;
            }

            _handle = IntPtr.Zero;
            return true;
        }
    }

    public void Dispose()
    {
        // 先に無効にしてからウィンドウを壊す（送信中のスレッドはロックで待ち、破棄済みのハンドルは使わない）。
        Invalidate();
        _dispatcher.ShutdownStarted -= _shutdownStartedHandler;
        _source.RemoveHook(_hook);
        _source.Dispose();
    }
}
