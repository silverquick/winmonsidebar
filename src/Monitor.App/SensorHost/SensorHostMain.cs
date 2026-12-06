using System.IO.Pipes;
using Microsoft.Win32.SafeHandles;
using Monitor.Core.Abstractions;
using Monitor.Core.SensorHost;
using Monitor.Optional.Lhm;

namespace Monitor.App.SensorHost;

/// <summary>
/// センサー ホストの入口（B-19、§4.4・§4.6）。引数の検査 → 昇格の確認 → 親（UI）のプロセスを開いて作成時刻を照合 →
/// パイプへ <c>Identification</c> で接続 → サーバーの PID が親と一致するかを照合 → ループ、の順に進む。
/// どの段階で失敗しても終了コードで終わる（0 正常、2 引数の誤り、3 バージョンの不一致、4 昇格していない、5 接続または照合の失敗、
/// 6 親の終了、7 見張りによる終了、10 想定外の例外）。ファイルを読まず書かない（ログは UI へ送って UI が書く）。
/// </summary>
internal static class SensorHostMain
{
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    public static int Run(string[] args) => Run(
        args,
        LhmThermalProvider.IsRunningElevated,
        static (aliases, hidden) => new LhmThermalProvider(aliases, hidden),
        static _ => Environment.Exit((int)SensorHostExitCode.Watchdog));

    /// <param name="isElevated">昇格しているか（テストで差し替える）。</param>
    /// <param name="createProvider">温度のプロバイダ（本番は <see cref="LhmThermalProvider"/>）。</param>
    /// <param name="onWatchdog">見張りが時間切れを見つけたとき（本番は終了コード 7 でプロセスを終える）。</param>
    internal static int Run(
        string[] args,
        Func<bool> isElevated,
        Func<IReadOnlyDictionary<string, string>, IReadOnlyList<string>, IThermalProvider> createProvider,
        Action<string> onWatchdog,
        SensorHostLoop.Options? options = null)
    {
        try
        {
            if (!SensorHostArguments.TryParse(args, out SensorHostArguments arguments))
            {
                return (int)SensorHostExitCode.InvalidArguments;
            }

            if (!isElevated())
            {
                return (int)SensorHostExitCode.NotElevated;
            }

            using SafeWaitHandle? parent = SensorHostNative.OpenProcessForExitWait(arguments.ParentProcessId, arguments.ParentStartTime);
            if (parent is null)
            {
                return (int)SensorHostExitCode.ConnectionFailed;
            }

            using NamedPipeClientStream client = SensorHostPipe.CreateClient(arguments.PipeName);
            try
            {
                client.Connect(ConnectTimeout);
            }
            catch
            {
                return (int)SensorHostExitCode.ConnectionFailed;
            }

            if (SensorHostNative.GetServerProcessId(client) != arguments.ParentProcessId)
            {
                return (int)SensorHostExitCode.ConnectionFailed;
            }

            using var stop = new CancellationTokenSource();
            using var parentExit = new ProcessExitWaitHandle(parent);
            RegisteredWaitHandle registration = ThreadPool.RegisterWaitForSingleObject(
                parentExit, static (state, _) => ((CancellationTokenSource)state!).Cancel(), stop, Timeout.Infinite, executeOnlyOnce: true);
            try
            {
                using var watchdog = new SensorHostWatchdog(SensorHostWatchdog.DefaultLimit, options?.Time ?? TimeProvider.System, onWatchdog);
                var loop = new SensorHostLoop(client, createProvider, options, watchdog);
                SensorHostExitCode code = loop.RunAsync(stop.Token).GetAwaiter().GetResult();
                if (code == SensorHostExitCode.ConnectionFailed && parentExit.WaitOne(0))
                {
                    code = SensorHostExitCode.ParentExited;
                }

                return (int)code;
            }
            finally
            {
                registration.Unregister(null);
            }
        }
        catch
        {
            return (int)SensorHostExitCode.Unexpected;
        }
    }

    /// <summary>プロセスのハンドルを待機可能にする（親の終了を待つ）。</summary>
    private sealed class ProcessExitWaitHandle : WaitHandle
    {
        public ProcessExitWaitHandle(SafeWaitHandle handle)
        {
            SafeWaitHandle = handle;
        }
    }
}
