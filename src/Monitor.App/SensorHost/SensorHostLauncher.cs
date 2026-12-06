using System.ComponentModel;
using System.Diagnostics;

namespace Monitor.App.SensorHost;

/// <summary>起動したセンサー ホストのプロセス。</summary>
internal interface ISensorHostProcess : IDisposable
{
    /// <summary>プロセス ID。パイプの相手の PID と照合する。</summary>
    int Id { get; }

    /// <summary>終了を <paramref name="wait"/> まで待ち、終了コードを読む。読めなければ false。</summary>
    bool TryGetExitCode(TimeSpan wait, out int exitCode);
}

/// <summary>センサー ホストを起動する（本番は UAC を出して昇格する。テストは同じプロセスの中の偽のホストに差し替える）。</summary>
internal interface ISensorHostLauncher
{
    /// <summary>
    /// 引数 <paramref name="arguments"/> でセンサー ホストを起動する。UAC の応答まで戻らないので、UI スレッドから呼ばない。
    /// UAC が拒否されたら <see cref="Win32Exception"/>（<see cref="ErrorCancelled"/>）を投げる。
    /// </summary>
    ISensorHostProcess Launch(string arguments);

    public const int ErrorCancelled = 1223;
}

/// <summary>自分の exe を <c>Verb = "runas"</c> で起動する（§4.4）。</summary>
internal sealed class ElevatedSensorHostLauncher : ISensorHostLauncher
{
    public ISensorHostProcess Launch(string arguments)
    {
        string path = Environment.ProcessPath ?? throw new InvalidOperationException("process path is unavailable");
        var startInfo = new ProcessStartInfo(path, arguments)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        Process process = Process.Start(startInfo) ?? throw new InvalidOperationException("sensor host did not start");
        return new ProcessHandle(process);
    }

    private sealed class ProcessHandle(Process process) : ISensorHostProcess
    {
        public int Id => process.Id;

        public bool TryGetExitCode(TimeSpan wait, out int exitCode)
        {
            exitCode = 0;
            try
            {
                if (!process.WaitForExit(wait))
                {
                    return false;
                }

                exitCode = process.ExitCode;
                return true;
            }
            catch
            {
                // 昇格したプロセスのハンドルの権限が足りない場合など。
                return false;
            }
        }

        public void Dispose() => process.Dispose();
    }
}
