using System.Diagnostics;
using System.Threading;

namespace Monitor.App;

/// <summary>単一インスタンス判定の結果。</summary>
internal enum SingleInstanceResult
{
    /// <summary>ミューテックスを取得した。起動を続ける。</summary>
    Acquired,

    /// <summary>別のインスタンスが保持している（アクセス拒否で開けない場合を含む）。終了する。</summary>
    AlreadyRunning,

    /// <summary>ミューテックスを作れない異常な環境。多重起動チェックより起動を優先する。</summary>
    Unavailable,
}

/// <summary>
/// 単一インスタンスのミューテックス。<see cref="UnauthorizedAccessException"/>（昇格したインスタンスが作った
/// ミューテックスを通常の権限から開けない場合など、B-31）は「別のインスタンスが既にある」とみなす。
/// どちらの権限が先に起動していても 2 つ目は起動しない。
/// 権限分離（B-19）で昇格して起動するセンサー ホスト（<c>--sensor-host</c>）は、判定の対象外（<see cref="IsExempt"/>）。
/// <c>Program.Main</c> が同じ判定でホストへ分岐するので、UI の起動処理には来ない。
/// </summary>
internal sealed class SingleInstanceGuard : IDisposable
{
    internal const string SensorHostArgument = "--sensor-host";

    private static readonly TimeSpan DeniedRetryInterval = TimeSpan.FromMilliseconds(250);

    private Mutex? _mutex;
    private bool _owns;

    private SingleInstanceGuard()
    {
    }

    public SingleInstanceResult Result { get; private set; }

    /// <summary>判定の対象外か（センサーのホストとして起動された場合）。</summary>
    public static bool IsExempt(string[]? args)
    {
        if (args is null)
        {
            return false;
        }

        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], SensorHostArgument, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// ミューテックスを取得する。<paramref name="wait"/> は、「終了」の直後に起動し直したときに旧プロセスの終了を待つ上限。
    /// <paramref name="create"/> は既定で <c>new Mutex(false, name)</c>（テストでアクセス拒否などを注入する）。
    /// </summary>
    public static SingleInstanceGuard Acquire(string name, TimeSpan wait, Func<string, Mutex>? create = null, TimeSpan? deniedRetryInterval = null)
    {
        var guard = new SingleInstanceGuard();
        create ??= static n => new Mutex(initiallyOwned: false, n);
        TimeSpan retry = deniedRetryInterval ?? DeniedRetryInterval;
        long start = Stopwatch.GetTimestamp();

        while (true)
        {
            Mutex mutex;
            try
            {
                mutex = create(name);
            }
            catch (UnauthorizedAccessException)
            {
                // 別の権限（昇格した側）のインスタンスが作ったミューテックスを開けない。保持者は存在する。
                // 旧インスタンスが終了して消えるのを待ち、待ち切れなければ多重起動とみなす。
                TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
                if (elapsed >= wait)
                {
                    guard.Result = SingleInstanceResult.AlreadyRunning;
                    return guard;
                }

                TimeSpan remaining = wait - elapsed;
                Thread.Sleep(remaining < retry ? remaining : retry);
                continue;
            }
            catch
            {
                guard.Result = SingleInstanceResult.Unavailable;
                return guard;
            }

            guard._mutex = mutex;
            TimeSpan left = wait - Stopwatch.GetElapsedTime(start);
            if (left < TimeSpan.Zero)
            {
                left = TimeSpan.Zero;
            }

            try
            {
                guard._owns = mutex.WaitOne(left);
            }
            catch (AbandonedMutexException)
            {
                // 前のインスタンスが解放せずに落ちた場合。所有権はこちらに移っている。
                guard._owns = true;
            }
            catch
            {
                guard._mutex = null;
                mutex.Dispose();
                guard.Result = SingleInstanceResult.Unavailable;
                return guard;
            }

            guard.Result = guard._owns ? SingleInstanceResult.Acquired : SingleInstanceResult.AlreadyRunning;
            return guard;
        }
    }

    public void Dispose()
    {
        try
        {
            if (_owns)
            {
                _mutex?.ReleaseMutex();
            }

            _mutex?.Dispose();
        }
        catch
        {
            // ミューテックス解放の失敗は無視する。
        }

        _owns = false;
        _mutex = null;
    }
}
