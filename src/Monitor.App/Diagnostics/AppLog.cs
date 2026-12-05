using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace Monitor.App.Diagnostics;

/// <summary>
/// 最小限のファイルログ。WPF はレイアウト/描画パスで発生した例外を
/// <c>DispatcherUnhandledException</c> に流すため、そこで握りつぶすと
/// 「ウィンドウは出ているが中身が真っ白」という状態になり原因が一切分からなくなる。
/// その診断のためにファイルへ落とす。
/// </summary>
public static class AppLog
{
    // 呼び出し元ではファイル I/O をせず、上限付きのキューに積むだけにする（B-26 / B-15）。
    // 書き込みは専用のバックグラウンドスレッド 1 本が行う。積みきれないときは古いものを捨て、捨てた件数を後で 1 行記録する。
    // 書き込みに失敗したバッチは、次に書けるときまで保持する（保持も上限付き）。
    private const int DefaultCapacity = 1024;
    private const int WriteAttempts = 4;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan HeldRetryInterval = TimeSpan.FromMilliseconds(500);
    private static readonly object QueueGate = new();
    private static readonly Queue<Entry> Queue = new();
    private static readonly List<Entry> Held = new();   // 書けなかったバッチ（QueueGate の下で触る）
    private static Thread? s_writer;
    private static int s_dropped;
    private static bool s_writing;
    private static bool s_lastBatchUnwritten;
    private static volatile int s_capacity = DefaultCapacity;

    /// <summary>積んだ 1 行と、積んだ時点の出力先。</summary>
    private readonly record struct Entry(string Path, string Line, bool IsDropNote = false);

    private enum WriteResult
    {
        Written,
        /// <summary>再解析ポイントの拒否など、書かないと判断した（再試行しても書けない）。</summary>
        Skipped,
        /// <summary>I/O の失敗（共有違反など）。再試行する。</summary>
        Failed,
    }

    private static readonly string DefaultFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WinMonSidebar",
        "app.log");

    private static volatile string s_filePath = DefaultFilePath;

    public static string FilePath => s_filePath;

    /// <summary>テストでログの出力先を一時フォルダへ差し替える（実際の %LOCALAPPDATA% に書かないため）。
    /// すでに積んだログは、積んだ時点の出力先へ書かれる。</summary>
    internal static void SetFilePathForTest(string path) => s_filePath = path;

    /// <summary>テスト用: キューの上限。既定へ戻すには 0 以下を渡す。</summary>
    internal static void SetCapacityForTest(int capacity) => s_capacity = capacity > 0 ? capacity : DefaultCapacity;

    /// <summary>テスト用: 書き込みスレッドが、1 回分を書く直前に呼ぶ（書き込みを遅らせる）。</summary>
    internal static Action? BeforeWriteForTest { get; set; }

    /// <summary>ログを積む。ファイル I/O はしない（書き込みは専用スレッド）。例外は出さない。</summary>
    public static void Write(string message)
    {
        try
        {
            string line = string.Create(CultureInfo.InvariantCulture,
                $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}  {message}{Environment.NewLine}");
            var entry = new Entry(FilePath, line);
            lock (QueueGate)
            {
                if (Queue.Count + Held.Count >= s_capacity)
                {
                    DropOldestLocked();
                }

                Queue.Enqueue(entry);
                if (s_writer is null)
                {
                    s_writer = new Thread(WriterLoop) { IsBackground = true, Name = "AppLog writer" };
                    s_writer.Start();
                }

                System.Threading.Monitor.PulseAll(QueueGate);
            }
        }
        catch
        {
            // ログ出力の失敗でアプリを止めない。
        }
    }

    public static void Write(string context, Exception ex) => Write($"{context}: {ex}");

    // 保持中（書けなかった）の項目から先に捨てる。なければキューの先頭。QueueGate の下で呼ぶ。
    private static void DropOldestLocked()
    {
        if (Held.Count > 0)
        {
            Held.RemoveAt(0);
        }
        else if (Queue.Count > 0)
        {
            Queue.Dequeue();
        }

        s_dropped++;
    }

    /// <summary>積んだログが実際に書き込まれるまで、上限付きで待つ。終了時に呼ぶ。
    /// 待ちきれない・書けなかった・書かないと判断した（再解析ポイントなど）ときは false。</summary>
    public static bool Flush(TimeSpan timeout)
    {
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        lock (QueueGate)
        {
            while (Queue.Count > 0 || s_writing || Held.Count > 0 || s_dropped > 0)
            {
                long remaining = deadline - Environment.TickCount64;
                if (remaining <= 0)
                {
                    return false;
                }

                System.Threading.Monitor.Wait(QueueGate, (int)Math.Min(remaining, int.MaxValue));
            }

            return !s_lastBatchUnwritten;
        }
    }

    private static void WriterLoop()
    {
        var batch = new List<Entry>();
        while (true)
        {
            int droppedTaken = 0;
            lock (QueueGate)
            {
                while (Queue.Count == 0 && s_dropped == 0 && Held.Count == 0)
                {
                    System.Threading.Monitor.Wait(QueueGate);
                }

                if (Queue.Count == 0 && s_dropped == 0)
                {
                    // 書けなかった保持分だけがある: 一定間隔で再試行する（新しい項目が来たら早めに起きる）。
                    System.Threading.Monitor.Wait(QueueGate, HeldRetryInterval);
                }

                batch.AddRange(Held);
                Held.Clear();
                while (Queue.Count > 0)
                {
                    batch.Add(Queue.Dequeue());
                }

                if (s_dropped > 0)
                {
                    droppedTaken = s_dropped;
                    batch.Add(new Entry(FilePath, string.Create(CultureInfo.InvariantCulture,
                        $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}  log: キューが満杯のため古いログ {s_dropped} 件を捨てた{Environment.NewLine}"), IsDropNote: true));
                    s_dropped = 0;
                }

                s_writing = true;
            }

            WriteResult result = batch.Count == 0 ? WriteResult.Written : TryWriteBatch(batch);
            lock (QueueGate)
            {
                if (result == WriteResult.Failed)
                {
                    // 書けなかった分（TryWriteBatch が書けた先頭を取り除いた残り）を、次に書けるときまで保持する。
                    // 保持も上限付き。超える分は古いものから捨てて件数に加える（次の書き込みで 1 行にして記録）。
                    // 捨てた件数の行は保持せず、件数へ戻す（保持すると上限を消費して連鎖的に捨てる）。
                    if (batch.Exists(static e => e.IsDropNote))
                    {
                        batch.RemoveAll(static e => e.IsDropNote);
                        s_dropped += droppedTaken;
                    }

                    Held.InsertRange(0, batch);
                    int overflow = Held.Count + Queue.Count - Math.Max(1, s_capacity);
                    if (overflow > 0)
                    {
                        int drop = Math.Min(overflow, Held.Count);
                        Held.RemoveRange(0, drop);
                        s_dropped += drop;
                    }

                    s_lastBatchUnwritten = true;
                }
                else
                {
                    s_lastBatchUnwritten = result == WriteResult.Skipped;
                }

                batch.Clear();
                s_writing = false;
                System.Threading.Monitor.PulseAll(QueueGate);
            }
        }
    }

    private static WriteResult TryWriteBatch(List<Entry> batch)
    {
        WriteResult result = WriteResult.Failed;
        for (int attempt = 0; attempt < WriteAttempts; attempt++)
        {
            if (attempt > 0)
            {
                Thread.Sleep(RetryDelay);
            }

            try
            {
                BeforeWriteForTest?.Invoke();
                result = WriteEntries(batch);
            }
            catch
            {
                result = WriteResult.Failed;
            }

            if (result != WriteResult.Failed)
            {
                break;
            }
        }

        return result;
    }

    // 出力先ごとにまとめて、1 回の追記で書く。書けた先頭の分は batch から取り除く（再試行で同じ行を増やさない）。
    private static WriteResult WriteEntries(List<Entry> batch)
    {
        var sb = new StringBuilder();
        WriteResult overall = WriteResult.Written;
        while (batch.Count > 0)
        {
            string path = batch[0].Path;
            sb.Clear();
            int end = 0;
            while (end < batch.Count && batch[end].Path == path)
            {
                sb.Append(batch[end].Line);
                end++;
            }

            WriteResult one = WriteToFile(path, sb.ToString());
            if (one == WriteResult.Failed)
            {
                return WriteResult.Failed;
            }

            if (one == WriteResult.Skipped) overall = WriteResult.Skipped;
            batch.RemoveRange(0, end);
        }

        return overall;
    }

    private static WriteResult WriteToFile(string filePath, string text)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            if (HasReparsePointInDirectoryPath(dir))
            {
                return WriteResult.Skipped;
            }

            Directory.CreateDirectory(dir);
            if (HasReparsePointInDirectoryPath(dir))
            {
                return WriteResult.Skipped;
            }
        }

        if (IsReparsePoint(filePath))
        {
            return WriteResult.Skipped;
        }

        // 新旧のプロセスが同時に追記しても失われないよう、読み書き共有で開いて追記する。
        using var stream = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        if (stream.Length == 0)
        {
            byte[] preamble = Encoding.UTF8.GetPreamble();
            stream.Write(preamble, 0, preamble.Length);
        }

        stream.Write(bytes, 0, bytes.Length);
        return WriteResult.Written;
    }

    // Path checks do not protect against replacement between validation and use.
    internal static bool HasReparsePointInDirectoryPath(string directory)
    {
        string? current = Path.GetFullPath(directory);
        string profile = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        while (current is not null && !string.Equals(current, profile, StringComparison.OrdinalIgnoreCase))
        {
            if (IsReparsePoint(current)) return true;
            current = Path.GetDirectoryName(current);
        }
        return false;
    }

    internal static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }
}
