using System.Globalization;
using System.IO;
using System.Text;

namespace Monitor.App.Diagnostics;

/// <summary>
/// 最小限のファイルログ。WPF はレイアウト/描画パスで発生した例外を
/// <c>DispatcherUnhandledException</c> に流すため、そこで握りつぶすと
/// 「ウィンドウは出ているが中身が真っ白」という状態になり原因が一切分からなくなる。
/// その診断のためにファイルへ落とす。
/// </summary>
public static class AppLog
{
    private static readonly object Gate = new();

    private static readonly string DefaultFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WinMonSidebar",
        "app.log");

    private static volatile string s_filePath = DefaultFilePath;

    public static string FilePath => s_filePath;

    /// <summary>テストでログの出力先を一時フォルダへ差し替える（実際の %LOCALAPPDATA% に書かないため）。</summary>
    internal static void SetFilePathForTest(string path) => s_filePath = path;

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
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

                var line = string.Create(CultureInfo.InvariantCulture,
                    $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}  {message}{Environment.NewLine}");
                File.AppendAllText(filePath, line, Encoding.UTF8);
            }
        }
        catch
        {
            // ログ出力の失敗でアプリを止めない。
        }
    }

    public static void Write(string context, Exception ex) => Write($"{context}: {ex}");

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
