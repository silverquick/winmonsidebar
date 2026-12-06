using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.App.Diagnostics;
using Monitor.App.Shell;
using Monitor.App.Views;

namespace Monitor.App.Tests;

/// <summary>
/// B-30: 管理者起動後の終了経路を app.log に残すことと、昇格しているときは「管理者で再起動」を出さないことの検証。
/// ログはメモリ上の sink か、テスト用に一時フォルダへ差し替えた AppLog にだけ書く。
/// </summary>
[TestClass]
public sealed class B30ShutdownTraceTests
{
    private const int WM_DESTROY = 0x0002;
    private const int WM_CLOSE = 0x0010;
    private const int WM_QUERYENDSESSION = 0x0011;
    private const int WM_ENDSESSION = 0x0016;
    private const int WM_SYSCOMMAND = 0x0112;
    private const int SC_CLOSE = 0xF060;
    private const int SC_MINIMIZE = 0xF020;

    [TestMethod]
    public void 終了経路の識別子は経路ごとに決まった値になる()
    {
        Assert.AreEqual("exit-menu", ShutdownTrace.ToId(ShutdownReason.ExitMenu));
        Assert.AreEqual("restart-as-admin", ShutdownTrace.ToId(ShutdownReason.RestartAsAdmin));
        Assert.AreEqual("mutex-not-acquired", ShutdownTrace.ToId(ShutdownReason.MutexNotAcquired));
        Assert.AreEqual("startup-failure", ShutdownTrace.ToId(ShutdownReason.StartupFailure));
        Assert.AreEqual("last-window-closed", ShutdownTrace.ToId(ShutdownReason.LastWindowClosed));
        Assert.AreEqual("session-ending", ShutdownTrace.ToId(ShutdownReason.SessionEnding));
        Assert.AreEqual("unknown", ShutdownTrace.ToId(ShutdownReason.Unknown));

        var ids = Enum.GetValues<ShutdownReason>().Select(ShutdownTrace.ToId).ToArray();
        Assert.AreEqual(ids.Length, ids.Distinct().Count(), "経路ごとに識別子が重ならないこと");
    }

    [TestMethod]
    public void 経路が記録されないまま終了したらunknownと終了コードを残す()
    {
        var lines = new List<string>();
        var trace = new ShutdownTrace(lines.Add, processId: 42);

        trace.LogExit(-1);

        CollectionAssert.AreEqual(new[] { "exit: OnExit pid=42 code=-1 reason=unknown" }, lines);
    }

    [TestMethod]
    [DataRow(ShutdownReason.ExitMenu, "exit-menu")]
    [DataRow(ShutdownReason.RestartAsAdmin, "restart-as-admin")]
    [DataRow(ShutdownReason.MutexNotAcquired, "mutex-not-acquired")]
    [DataRow(ShutdownReason.StartupFailure, "startup-failure")]
    [DataRow(ShutdownReason.LastWindowClosed, "last-window-closed")]
    [DataRow(ShutdownReason.SessionEnding, "session-ending")]
    public void OnExitには記録した経路の識別子を残す(ShutdownReason reason, string expectedId)
    {
        var lines = new List<string>();
        var trace = new ShutdownTrace(lines.Add, processId: 7);

        Assert.IsTrue(trace.TrySetReason(reason));
        trace.LogExit(0);

        CollectionAssert.AreEqual(new[] { $"exit: OnExit pid=7 code=0 reason={expectedId}" }, lines);
    }

    [TestMethod]
    public void 最初に記録した経路を残し_あとから届いたウィンドウの閉鎖で上書きしない()
    {
        var lines = new List<string>();
        var trace = new ShutdownTrace(lines.Add, processId: 1);

        Assert.IsFalse(trace.HasReason);
        Assert.IsTrue(trace.TrySetReason(ShutdownReason.ExitMenu));
        // メニューの「終了」は Shutdown の中でウィンドウを閉じるため、SidebarWindow.OnClosed からも記録が届く。
        Assert.IsFalse(trace.TrySetReason(ShutdownReason.LastWindowClosed));
        Assert.IsTrue(trace.HasReason);
        Assert.AreEqual(ShutdownReason.ExitMenu, trace.Reason);

        trace.LogExit(0);
        trace.LogExit(0);

        CollectionAssert.AreEqual(new[] { "exit: OnExit pid=1 code=0 reason=exit-menu" }, lines, "OnExit の記録は 1 回だけ");
    }

    [TestMethod]
    public void ProcessExitにはOnExitを通ったかどうかを残す()
    {
        var notPassed = new List<string>();
        var bypassed = new ShutdownTrace(notPassed.Add, processId: 3);
        bypassed.LogProcessExit();
        bypassed.LogProcessExit();
        CollectionAssert.AreEqual(new[] { "exit: ProcessExit pid=3 onExit=not-passed reason=unknown" }, notPassed);

        var passed = new List<string>();
        var normal = new ShutdownTrace(passed.Add, processId: 4);
        normal.TrySetReason(ShutdownReason.RestartAsAdmin);
        normal.LogExit(0);
        normal.LogProcessExit();
        CollectionAssert.AreEqual(
            new[]
            {
                "exit: OnExit pid=4 code=0 reason=restart-as-admin",
                "exit: ProcessExit pid=4 onExit=passed reason=restart-as-admin",
            },
            passed);
    }

    [TestMethod]
    public void ログの出力先が例外を投げても終了処理を止めない()
    {
        var trace = new ShutdownTrace(_ => throw new IOException("disk full"), processId: 5);

        trace.Log("menu: 「終了」を選択");
        trace.TrySetReason(ShutdownReason.ExitMenu);
        trace.LogExit(0);
        trace.LogProcessExit();
    }

    [TestMethod]
    public void 既定の出力先はテスト用の一時フォルダのAppLogになる()
    {
        string realLog = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinMonSidebar", "app.log");
        Assert.AreNotEqual(Path.GetFullPath(realLog), Path.GetFullPath(AppLog.FilePath), "テストでは実際の app.log に書かない");
        StringAssert.StartsWith(Path.GetFullPath(AppLog.FilePath), Path.GetFullPath(Path.GetTempPath()));

        string marker = "B30-" + Guid.NewGuid().ToString("N");
        var trace = new ShutdownTrace(log: null, processId: 99);
        trace.Log("menu: " + marker);

        Assert.IsTrue(AppLog.Flush(TimeSpan.FromSeconds(10)));
        string text = File.ReadAllText(AppLog.FilePath);
        StringAssert.Contains(text, $"menu: {marker} pid=99");
    }

    [TestMethod]
    public void 閉じる経路のメッセージだけを記録の対象にする()
    {
        Assert.IsTrue(AppBarWindow.IsCloseRelatedMessage(WM_CLOSE, IntPtr.Zero));
        Assert.IsTrue(AppBarWindow.IsCloseRelatedMessage(WM_DESTROY, IntPtr.Zero));
        Assert.IsTrue(AppBarWindow.IsCloseRelatedMessage(WM_QUERYENDSESSION, IntPtr.Zero));
        Assert.IsTrue(AppBarWindow.IsCloseRelatedMessage(WM_ENDSESSION, new IntPtr(1)));
        Assert.IsTrue(AppBarWindow.IsCloseRelatedMessage(WM_SYSCOMMAND, new IntPtr(SC_CLOSE)));
        // SC_* の下位 4 ビットはシステムが使うため、マスクして判定する。
        Assert.IsTrue(AppBarWindow.IsCloseRelatedMessage(WM_SYSCOMMAND, new IntPtr(SC_CLOSE | 0x2)));
        Assert.IsFalse(AppBarWindow.IsCloseRelatedMessage(WM_SYSCOMMAND, new IntPtr(SC_MINIMIZE)));
        Assert.IsFalse(AppBarWindow.IsCloseRelatedMessage(0x0047 /* WM_WINDOWPOSCHANGED */, IntPtr.Zero));
    }

    [TestMethod]
    public void 閉じる経路のメッセージを名前とパラメーターで記録する()
    {
        Assert.AreEqual("WM_CLOSE received wParam=0x0 lParam=0x0",
            AppBarWindow.DescribeCloseMessage(WM_CLOSE, IntPtr.Zero, IntPtr.Zero));
        Assert.AreEqual("WM_SYSCOMMAND(SC_CLOSE) received wParam=0xF060 lParam=0x0",
            AppBarWindow.DescribeCloseMessage(WM_SYSCOMMAND, new IntPtr(SC_CLOSE), IntPtr.Zero));
        Assert.AreEqual("WM_QUERYENDSESSION received wParam=0x0 lParam=0x0 flags=shutdown",
            AppBarWindow.DescribeCloseMessage(WM_QUERYENDSESSION, IntPtr.Zero, IntPtr.Zero));
        Assert.AreEqual("WM_QUERYENDSESSION received wParam=0x0 lParam=0x80000000 flags=logoff",
            AppBarWindow.DescribeCloseMessage(WM_QUERYENDSESSION, IntPtr.Zero, new IntPtr(0x80000000L)));
        Assert.AreEqual("WM_ENDSESSION received wParam=0x1 lParam=0x40000001 ending=true flags=closeapp|critical",
            AppBarWindow.DescribeCloseMessage(WM_ENDSESSION, new IntPtr(1), new IntPtr(0x40000001L)));
        Assert.AreEqual("WM_DESTROY received wParam=0x0 lParam=0x0",
            AppBarWindow.DescribeCloseMessage(WM_DESTROY, IntPtr.Zero, IntPtr.Zero));
    }

    [STATestMethod]
    public void 昇格しているときは管理者で再起動のメニューを隠して押せなくする()
    {
        var menuItem = new MenuItem { Header = "管理者で再起動" };

        SidebarWindow.ApplyRestartAsAdminAvailability(isElevated: true, menuItem);

        Assert.AreEqual(Visibility.Collapsed, menuItem.Visibility);
        Assert.IsFalse(menuItem.IsEnabled);
    }

    [STATestMethod]
    public void 昇格していないときは管理者で再起動のメニューを出す()
    {
        var menuItem = new MenuItem { Header = "管理者で再起動", Visibility = Visibility.Collapsed, IsEnabled = false };

        SidebarWindow.ApplyRestartAsAdminAvailability(isElevated: false, menuItem, null);

        Assert.AreEqual(Visibility.Visible, menuItem.Visibility);
        Assert.IsTrue(menuItem.IsEnabled);
    }

    /// <summary>B-19: 温度欄のボタンは「管理者で温度を取得」（センサー ホストの起動）。センサー ホストを使うとき（非昇格）だけ出し、
    /// 押せるかはバインド（<c>Thermal.CanStartSensorHost</c>）に任せる（IsEnabled のローカル値でバインドを壊さない）。</summary>
    [STATestMethod]
    public void 管理者で温度を取得のボタンはセンサーホストを使うときだけ出す()
    {
        var button = new Button { Content = "管理者で温度を取得" };
        SidebarWindow.ApplySensorHostButtonAvailability(hasSensorHost: false, button);
        Assert.AreEqual(Visibility.Collapsed, button.Visibility);
        SidebarWindow.ApplySensorHostButtonAvailability(hasSensorHost: true, button);
        Assert.AreEqual(Visibility.Visible, button.Visibility);
        Assert.IsFalse(button.ReadLocalValue(UIElement.IsEnabledProperty) is bool, "IsEnabled のローカル値を設定しない");
    }

    [TestMethod]
    public void 管理者で再起動と管理者で温度を取得の入口はすべて名前付きでSidebarWindowから操作できる()
    {
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var document = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "TestData", "SidebarWindow.xaml"));

        // 右クリックメニューの「管理者で再起動」。新しい入口を足したら、ここと SidebarWindow の呼び出しを揃える。
        var restartEntries = document.Descendants()
            .Where(e => (string?)e.Attribute("Header") == "管理者で再起動" || (string?)e.Attribute("Content") == "管理者で再起動")
            .Select(e => (e.Name.LocalName, Name: (string?)e.Attribute(xaml + "Name")))
            .ToArray();
        CollectionAssert.AreEqual(new[] { ("MenuItem", (string?)"RestartAsAdminMenuItem") }, restartEntries);

        // 温度欄のボタン（B-19）。押せるかはバインドで決める。
        XElement button = document.Descendants().Single(e => (string?)e.Attribute("Content") == "管理者で温度を取得");
        Assert.AreEqual("StartSensorHostButton", (string?)button.Attribute(xaml + "Name"));
        Assert.AreEqual("{Binding Thermal.CanStartSensorHost}", (string?)button.Attribute("IsEnabled"));

        foreach (string field in new[] { "RestartAsAdminMenuItem", "StartSensorHostButton" })
        {
            Assert.IsNotNull(
                typeof(SidebarWindow).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public),
                $"SidebarWindow に {field} のフィールドがあること");
        }
    }
}
