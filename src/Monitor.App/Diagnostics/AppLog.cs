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
    private const int DefaultCapacity = 1024;
    private static readonly object QueueGate = new();
    private static readonly Queue<string> Queue = new();
    private static Thread? s_writer;
    private static int s_dropped;
    private static bool s_writing;
    private static volatile int s_capacity = DefaultCapacity;

    private static readonly string DefaultFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WinMonSidebar",
        "app.log");

    private static volatile string s_filePath = DefaultFilePath;

    public static string FilePath => s_filePath;

    /// <summary>テストでログの出力先を一時フォルダへ差し替える（実際の %LOCALAPPDATA% に書かないため）。</summary>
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
            lock (QueueGate)
            {
                if (Queue.Count >= s_capacity)
                {
                    Queue.Dequeue();
                    s_dropped++;
                }

                Queue.Enqueue(line);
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

    /// <summary>積んだログが書き終わるまで、上限付きで待つ。終了時に呼ぶ。待ちきれなければ false。</summary>
    public static bool Flush(TimeSpan timeout)
    {
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        lock (QueueGate)
        {
            while (Queue.Count > 0 || s_writing || s_dropped > 0)
            {
                long remaining = deadline - Environment.TickCount64;
                if (remaining <= 0)
                {
                    return false;
                }

                System.Threading.Monitor.Wait(QueueGate, (int)Math.Min(remaining, int.MaxValue));
            }
        }

        return true;
    }

    private static void WriterLoop()
    {
        var sb = new StringBuilder();
        while (true)
        {
            sb.Clear();
            lock (QueueGate)
            {
                while (Queue.Count == 0 && s_dropped == 0)
                {
                    System.Threading.Monitor.Wait(QueueGate);
                }

                while (Queue.Count > 0)
                {
                    sb.Append(Queue.Dequeue());
                }

                if (s_dropped > 0)
                {
                    sb.Append(string.Create(CultureInfo.InvariantCulture,
                        $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}  log: キューが満杯のため古いログ {s_dropped} 件を捨てた{Environment.NewLine}"));
                    s_dropped = 0;
                }

                s_writing = true;
            }

            try
            {
                BeforeWriteForTest?.Invoke();
                WriteToFile(sb.ToString());
            }
            catch
            {
                // ログ出力の失敗でアプリを止めない。
            }

            lock (QueueGate)
            {
                s_writing = false;
                System.Threading.Monitor.PulseAll(QueueGate);
            }
        }
    }

    private static void WriteToFile(string text)
    {
        string filePath = FilePath;
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            if (HasReparsePointInDirectoryPath(dir))
            {
                return;
            }

            Directory.CreateDirectory(dir);
            if (HasReparsePointInDirectoryPath(dir))
            {
                return;
            }
        }

        if (IsReparsePoint(filePath))
        {
            return;
        }

        File.AppendAllText(filePath, text, Encoding.UTF8);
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
