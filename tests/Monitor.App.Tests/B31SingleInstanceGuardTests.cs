using System.IO;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Monitor.App.Tests;

/// <summary>B-31: アクセス拒否で多重起動の判定を素通りしないことの検証（名前は一意にして実際のミューテックスとは衝突させない）。</summary>
[TestClass]
public sealed class B31SingleInstanceGuardTests
{
    private static string UniqueName() => @"Local\WinMonSidebar_Test_" + Guid.NewGuid().ToString("N");

    [TestMethod]
    public void 空いていれば取得できる()
    {
        using var guard = SingleInstanceGuard.Acquire(UniqueName(), TimeSpan.FromMilliseconds(200));
        Assert.AreEqual(SingleInstanceResult.Acquired, guard.Result);
    }

    [TestMethod]
    public void 別のインスタンスが保持していれば既に起動中になる()
    {
        string name = UniqueName();
        using var first = SingleInstanceGuard.Acquire(name, TimeSpan.FromMilliseconds(200));
        SingleInstanceResult second = default;
        var t = new Thread(() =>
        {
            using var g = SingleInstanceGuard.Acquire(name, TimeSpan.FromMilliseconds(200));
            second = g.Result;
        });
        t.Start();
        t.Join();
        Assert.AreEqual(SingleInstanceResult.AlreadyRunning, second);
    }

    [TestMethod]
    public void アクセス拒否が続けば既に起動中になる()
    {
        int calls = 0;
        using var guard = SingleInstanceGuard.Acquire(
            UniqueName(),
            TimeSpan.FromMilliseconds(200),
            _ => { calls++; throw new UnauthorizedAccessException(); },
            TimeSpan.FromMilliseconds(20));
        Assert.AreEqual(SingleInstanceResult.AlreadyRunning, guard.Result);
        Assert.IsTrue(calls >= 2, "待つ間は再試行する");
    }

    [TestMethod]
    public void アクセス拒否のあと相手が終了すれば取得できる_昇格しての再起動の引き継ぎ()
    {
        int calls = 0;
        using var guard = SingleInstanceGuard.Acquire(
            UniqueName(),
            TimeSpan.FromSeconds(5),
            n =>
            {
                if (++calls < 3)
                {
                    throw new UnauthorizedAccessException();
                }

                return new Mutex(false, n);
            },
            TimeSpan.FromMilliseconds(20));
        Assert.AreEqual(SingleInstanceResult.Acquired, guard.Result);
    }

    [TestMethod]
    public void アクセス拒否以外で作れなければ起動を優先する()
    {
        using var guard = SingleInstanceGuard.Acquire(
            UniqueName(), TimeSpan.FromMilliseconds(200), _ => throw new IOException());
        Assert.AreEqual(SingleInstanceResult.Unavailable, guard.Result);
    }

    [TestMethod]
    [DataRow(new string[0], false)]
    [DataRow(new[] { "--sensor-host" }, true)]
    [DataRow(new[] { "x", "--SENSOR-HOST" }, true)]
    [DataRow(new[] { "--other" }, false)]
    public void センサーのホストは判定の対象外(string[] args, bool exempt)
    {
        Assert.AreEqual(exempt, SingleInstanceGuard.IsExempt(args));
    }
}
