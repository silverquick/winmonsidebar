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

    private static string NewTempLog() => Path.Combine(Path.GetTempPath(), "WinMonSidebarLogTests_" + Guid.NewGuid().ToString("N"), "app.log");

    [TestMethod]
    public void WriteFailure_KeepsTheBatchAndDroppedCount_ThenWritesWhenTheFileIsFree()
    {
        string previous = AppLog.FilePath;
        string path = NewTempLog();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            AppLog.SetFilePathForTest(path);
            AppLog.SetCapacityForTest(4);
            string marker = "locked-" + Guid.NewGuid().ToString("N");
            AppLog.Write("seed " + marker);
            Assert.IsTrue(AppLog.Flush(TimeSpan.FromSeconds(10)));

            // 共有なしで開いて、追記を失敗させる。
            using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                for (int i = 0; i < 10; i++) AppLog.Write($"k{i} {marker}");
                Assert.IsFalse(AppLog.Flush(TimeSpan.FromMilliseconds(700)), "書けていないので Flush は true を返さない。");
            }

            Assert.IsTrue(AppLog.Flush(TimeSpan.FromSeconds(10)), "ロック解除後に保持分が書かれる。");
            string text = File.ReadAllText(path);
            StringAssert.Contains(text, $"k9 {marker}");
            int kept = Enumerable.Range(0, 10).Count(i => text.Contains($"k{i} {marker}"));
            int dropped = System.Text.RegularExpressions.Regex.Matches(text, @"古いログ (\d+) 件を捨てた")
                .Sum(m => int.Parse(m.Groups[1].Value));
            Assert.IsTrue(kept <= 4 + 1, "上限を超えて保持しない。");
            Assert.AreEqual(10, kept + dropped, "書けなかったバッチと捨てた件数を失わない（書いた行 + 捨てた件数 = 積んだ行）。");
        }
        finally
        {
            AppLog.SetFilePathForTest(previous);
            AppLog.SetCapacityForTest(0);
            AppLog.Flush(TimeSpan.FromSeconds(10));
            try { Directory.Delete(Path.GetDirectoryName(path)!, true); } catch { }
        }
    }

    [TestMethod]
    public void FileIsOpenedWithReadWriteSharing_SoAnotherAppenderDoesNotLoseLines()
    {
        string previous = AppLog.FilePath;
        string path = NewTempLog();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            AppLog.SetFilePathForTest(path);
            File.WriteAllText(path, "");
            // 別のプロセスが読み書き共有で開いている状態。
            using var other = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            AppLog.Write("shared-line");
            Assert.IsTrue(AppLog.Flush(TimeSpan.FromSeconds(10)), "共有で開いていても追記できる。");
            other.Write("other-line"u8);
            other.Flush();
            using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            string text = reader.ReadToEnd();
            StringAssert.Contains(text, "shared-line");
            StringAssert.Contains(text, "other-line");
        }
        finally
        {
            AppLog.SetFilePathForTest(previous);
            try { Directory.Delete(Path.GetDirectoryName(path)!, true); } catch { }
        }
    }

    [TestMethod]
    public void EntriesKeepTheDestinationFromWhenTheyWereQueued()
    {
        string previous = AppLog.FilePath;
        string a = NewTempLog(), b = NewTempLog();
        using var release = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        try
        {
            AppLog.SetFilePathForTest(previous);
            AppLog.BeforeWriteForTest = () => { entered.Set(); release.Wait(TimeSpan.FromSeconds(20)); };
            AppLog.Write("stall");
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(10)));
            AppLog.SetFilePathForTest(a);
            AppLog.Write("for-a");
            AppLog.SetFilePathForTest(b);
            AppLog.BeforeWriteForTest = null;
            release.Set();
            Assert.IsTrue(AppLog.Flush(TimeSpan.FromSeconds(10)));
            StringAssert.Contains(File.ReadAllText(a), "for-a");
            Assert.IsFalse(File.Exists(b));
        }
        finally
        {
            AppLog.SetFilePathForTest(previous);
            AppLog.BeforeWriteForTest = null;
            release.Set();
            AppLog.Flush(TimeSpan.FromSeconds(10));
            foreach (string p in new[] { a, b }) try { Directory.Delete(Path.GetDirectoryName(p)!, true); } catch { }
        }
    }
}
