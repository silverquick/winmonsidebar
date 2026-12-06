using System.Windows.Interop;
using Monitor.Windows.Native;

namespace Monitor.App.ViewModels;

/// <summary>
/// ほかのスレッドから、確保せずに UI スレッドへ合図を送る（B-14）。作ったスレッドにメッセージ専用のウィンドウを 1 つ持ち、
/// <see cref="Post"/> は <c>PostMessage</c> で 1 件積むだけ（Dispatcher.BeginInvoke は呼ぶたびに DispatcherOperation などで
/// 約 360 B を確保するが、こちらは送る側で確保しない）。受け取ったら作ったスレッドで <c>signaled</c> を呼ぶ。
/// 合図の合体（同時に積むのは 1 件まで）は呼び出し側が行う。作ったスレッド（UI スレッド）で作り、同じスレッドで破棄する。
/// </summary>
internal sealed class UiThreadSignal : IDisposable
{
    private const uint SignalMessage = User32.WM_APP + 0x14;
    private static readonly IntPtr HwndMessage = new(-3);

    private readonly HwndSource _source;
    private readonly HwndSourceHook _hook; // HwndSource はフックを弱参照で持つので、フィールドで保持する
    private readonly Action _signaled;
    private IntPtr _handle;

    public UiThreadSignal(Action signaled)
    {
        _signaled = signaled;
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
    }

    /// <summary>合図を 1 件積む。どのスレッドから呼んでもよい。ウィンドウが無い（破棄済み・スレッドの終了）など、
    /// 積めなかったときは false を返す。</summary>
    public bool Post()
    {
        IntPtr handle = Volatile.Read(ref _handle);
        return handle != IntPtr.Zero && User32.PostMessage(handle, SignalMessage, IntPtr.Zero, IntPtr.Zero);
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

    public void Dispose()
    {
        Volatile.Write(ref _handle, IntPtr.Zero);
        _source.RemoveHook(_hook);
        _source.Dispose();
    }
}
