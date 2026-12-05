using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.App.Diagnostics;

namespace Monitor.App.Tests;

/// <summary>B-26 / B-15: AppLog は呼び出し元でファイル I/O をせず、専用スレッドが書く。上限付きキュー・終了時の上限付き書き出し。</summary>
[TestClass]
public sealed class AppLogAsyncTests
{
    [TestCleanup]
    public void Cleanup()
    {
        AppLog.BeforeWriteForTest = null;
        AppLog.SetCapacityForTest(0);
        AppLog.Flush(TimeSpan.FromSeconds(10));
    }

    [TestMethod]
    public void Write_DoesNotBlockWhileTheWriterIsStalled_AndFlushWritesLater()
    {
        using var release = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        AppLog.BeforeWriteForTest = () => { entered.Set(); release.Wait(TimeSpan.FromSeconds(20)); };
        string marker = "async-" + Guid.NewGuid().ToString("N");

        AppLog.Write("first " + marker);
        Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(10)), "書き込みスレッドが止まった状態にする。");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 50; i++) AppLog.Write($"queued {i} {marker}");
        Assert.IsTrue(sw.Elapsed < TimeSpan.FromSeconds(2), "書き込みが止まっていても、Write は待たされない。");
        Assert.IsFalse(AppLog.Flush(TimeSpan.FromMilliseconds(100)), "止まっている間の Flush は上限で戻る。");

        release.Set();
        Assert.IsTrue(AppLog.Flush(TimeSpan.FromSeconds(10)));
        string text = File.ReadAllText(AppLog.FilePath);
        StringAssert.Contains(text, "first " + marker);
        StringAssert.Contains(text, "queued 49 " + marker);
    }

    [TestMethod]
    public void QueueOverflow_DropsOldest_AndLogsTheDroppedCount()
    {
        using var release = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        AppLog.BeforeWriteForTest = () => { entered.Set(); release.Wait(TimeSpan.FromSeconds(20)); };
        AppLog.SetCapacityForTest(4);
        string marker = "overflow-" + Guid.NewGuid().ToString("N");

        AppLog.Write("head " + marker);
        Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(10)));
        for (int i = 0; i < 10; i++) AppLog.Write($"m{i} {marker}");

        AppLog.BeforeWriteForTest = null;
        release.Set();
        Assert.IsTrue(AppLog.Flush(TimeSpan.FromSeconds(10)));
        string text = File.ReadAllText(AppLog.FilePath);
        StringAssert.Contains(text, $"m9 {marker}");
        StringAssert.Contains(text, $"m6 {marker}");
        Assert.IsFalse(text.Contains($"m5 {marker}"), "古いものは捨てる。");
        StringAssert.Contains(text, "古いログ 6 件を捨てた");
    }
}
