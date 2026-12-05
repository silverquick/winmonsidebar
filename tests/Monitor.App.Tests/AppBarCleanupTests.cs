using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.App.Shell;

namespace Monitor.App.Tests;

/// <summary>B-20: AppBar の後始末は登録ごとの状態を持ち、UI スレッドで 1 回だけ完了する。</summary>
[TestClass]
public sealed class AppBarCleanupTests
{
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private const uint WM_NULL = 0;

    private static (AppBarHost Host, Window Window, IntPtr Hwnd) CreateHost()
    {
        var window = new Window();
        IntPtr hwnd = new WindowInteropHelper(window).EnsureHandle();
        return (new AppBarHost(window), window, hwnd);
    }

    private static void RunOffDispatcher(Action action)
    {
        Exception? failure = null;
        var caller = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        caller.Start();
        Assert.IsTrue(caller.Join(TimeSpan.FromSeconds(5)), "UI スレッド外の後始末は、待たずに予約だけする。");
        Assert.IsNull(failure);
    }

    private static void PumpDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static int Ping(AppBarHost host, IntPtr hwnd)
    {
        int before = host.HookMessageCountForTest;
        SendMessageW(hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);
        return host.HookMessageCountForTest - before;
    }

    [STATestMethod]
    public void Unregister_OffDispatcher_RetainsTimerUntilOwnerStopsIt()
    {
        var (host, window, hwnd) = CreateHost();
        try
        {
            host.AttachForTest(hwnd);
            DispatcherTimer timer = host.CurrentRegistrationForTest is { TimerEnabled: true } ? GetTimer(host) : throw new AssertFailedException("タイマーが動いていない。");
            RunOffDispatcher(host.Unregister);
            Assert.IsNull(host.CurrentRegistrationForTest, "解除後は登録なし。");
            Assert.AreSame(timer, host.PendingCleanupTimerForTest, "UI スレッドが実行するまで、後始末の状態を保持する。");
            Assert.IsTrue(timer.IsEnabled);
            Assert.AreEqual(1, Ping(host, hwnd), "予約の実行前はフックが残る。");
            PumpDispatcher();
            Assert.IsFalse(timer.IsEnabled);
            Assert.AreEqual(0, Ping(host, hwnd), "予約の実行でフックが外れる。");
            host.Unregister();
        }
        finally
        {
            host.Dispose();
            window.Close();
        }
    }

    [STATestMethod]
    public void DuplicateOffDispatcherUnregister_ThenReRegister_ThenReservedRun_KeepsNewRegistration()
    {
        var (host, window, hwnd) = CreateHost();
        try
        {
            host.AttachForTest(hwnd);
            var firstHook = host.CurrentRegistrationForTest!.Value.Hook;
            DispatcherTimer firstTimer = GetTimer(host);

            // 重複した解除の予約（2 回目は登録が無いので何も予約しない）。
            RunOffDispatcher(() => { host.Unregister(); host.Unregister(); });
            host.AttachForTest(hwnd); // 再登録: 前回の後始末を先に済ませる
            Assert.IsFalse(firstTimer.IsEnabled, "再登録の前に、前回のタイマーが止まる。");
            var secondHook = host.CurrentRegistrationForTest!.Value.Hook;
            Assert.AreNotEqual(firstHook, secondHook, "登録ごとに別のデリゲート（等価にならない）。");
            Assert.AreEqual(1, Ping(host, hwnd), "フックは 1 つだけ（重複しない）。");

            PumpDispatcher(); // 予約の実行: 完了済みなので何もしない

            Assert.IsTrue(host.CurrentRegistrationForTest!.Value.TimerEnabled, "新しい登録のタイマーは動き続ける。");
            Assert.AreEqual(1, Ping(host, hwnd), "新しい登録のフックは外れない。");
            host.Unregister();
            Assert.AreEqual(0, Ping(host, hwnd));
        }
        finally
        {
            host.Dispose();
            window.Close();
        }
    }

    [STATestMethod]
    public void ReRegistrationDuringUnregister_IsNotRemovedByTheStaleUnregister()
    {
        // 古い解除が所有権を取ったあと（ABM_REMOVE・後始末の前）で、UI スレッドが再登録する順序。
        var (host, window, hwnd) = CreateHost();
        try
        {
            host.AttachForTest(hwnd);
            DispatcherTimer firstTimer = GetTimer(host);
            using var tookOwnership = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            host.UnregisterTookOwnershipForTest = () => { tookOwnership.Set(); Assert.IsTrue(resume.Wait(TimeSpan.FromSeconds(10))); };

            Exception? failure = null;
            var stale = new Thread(() => { try { host.Unregister(); } catch (Exception ex) { failure = ex; } });
            stale.Start();
            Assert.IsTrue(tookOwnership.Wait(TimeSpan.FromSeconds(10)));

            host.UnregisterTookOwnershipForTest = null;
            host.AttachForTest(hwnd); // 解除の途中で再登録
            var secondHook = host.CurrentRegistrationForTest!.Value.Hook;

            resume.Set();
            Assert.IsTrue(stale.Join(TimeSpan.FromSeconds(10)));
            Assert.IsNull(failure);
            PumpDispatcher();

            Assert.IsFalse(firstTimer.IsEnabled, "古い登録の後始末は済む。");
            Assert.IsTrue(host.IsRegistered, "新しい登録は外れない。");
            Assert.AreSame(secondHook, host.CurrentRegistrationForTest!.Value.Hook);
            Assert.IsTrue(host.CurrentRegistrationForTest!.Value.TimerEnabled);
            Assert.AreEqual(1, Ping(host, hwnd));
            host.Unregister();
            Assert.AreEqual(0, Ping(host, hwnd));
        }
        finally
        {
            host.Dispose();
            window.Close();
        }
    }

    [STATestMethod]
    public void Register_DuringUnregister_WaitsForTheRemoveBeforeCallingAbmNew()
    {
        // ABM_NEW を省かず、模擬シェル（同じ HWND の二重登録は失敗）で順序を検証する。
        var (host, window, hwnd) = CreateHost();
        var shell = new FakeShell();
        host.ShellMessageForTest = shell.Handle;
        try
        {
            host.Register();
            Assert.IsTrue(host.IsRegistered);
            using var tookOwnership = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            host.UnregisterTookOwnershipForTest = () => { tookOwnership.Set(); Assert.IsTrue(resume.Wait(TimeSpan.FromSeconds(10))); };
            var stale = new Thread(host.Unregister);
            stale.Start();
            Assert.IsTrue(tookOwnership.Wait(TimeSpan.FromSeconds(10)));
            host.UnregisterTookOwnershipForTest = null;

            using var releaser = new Timer(_ => resume.Set(), null, 300, Timeout.Infinite);
            host.Register(); // 解除の完了を待ってから ABM_NEW を呼ぶ
            Assert.IsTrue(stale.Join(TimeSpan.FromSeconds(10)));

            Assert.IsTrue(host.IsRegistered, "再登録できている。");
            Assert.IsTrue(shell.IsRegistered(hwnd), "シェル側も登録済み（旧解除が新しい登録を消さない）。");
            Assert.AreEqual(0, shell.FailedNewCount, "ABM_NEW は一度も失敗しない。");
            var order = shell.Calls.Where(c => c is "NEW" or "REMOVE").ToArray();
            CollectionAssert.AreEqual(new[] { "NEW", "REMOVE", "NEW" }, order);
        }
        finally
        {
            host.Dispose();
            window.Close();
        }
    }

    private sealed class FakeShell
    {
        private readonly HashSet<IntPtr> _registered = new();
        private readonly object _gate = new();
        public List<string> Calls { get; } = new();
        public int FailedNewCount { get; private set; }
        public bool IsRegistered(IntPtr hwnd) { lock (_gate) return _registered.Contains(hwnd); }

        public UIntPtr Handle(uint message, IntPtr hwnd)
        {
            lock (_gate)
            {
                if (message == Monitor.Windows.Native.Shell32.ABM_NEW)
                {
                    if (!_registered.Add(hwnd)) { FailedNewCount++; return UIntPtr.Zero; }
                    Calls.Add("NEW");
                }
                else if (message == Monitor.Windows.Native.Shell32.ABM_REMOVE)
                {
                    _registered.Remove(hwnd);
                    Calls.Add("REMOVE");
                }

                return (UIntPtr)1;
            }
        }
    }

    [STATestMethod]
    public void Unregister_OnDispatcher_CompletesOnceSynchronously()
    {
        var (host, window, hwnd) = CreateHost();
        try
        {
            host.AttachForTest(hwnd);
            host.Unregister();
            host.Unregister();
            host.Dispose();
            Assert.IsNull(host.PendingCleanupTimerForTest);
            Assert.AreEqual(0, Ping(host, hwnd));
        }
        finally
        {
            window.Close();
        }
    }

    private static DispatcherTimer GetTimer(AppBarHost host)
    {
        var field = typeof(AppBarHost).GetField("_registration", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        object registration = field.GetValue(host)!;
        return (DispatcherTimer)registration.GetType().GetProperty("Timer")!.GetValue(registration)!;
    }
}
