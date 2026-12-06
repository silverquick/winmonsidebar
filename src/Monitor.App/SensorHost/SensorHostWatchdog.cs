namespace Monitor.App.SensorHost;

/// <summary>
/// センサー ホストの見張り（B-19、§4.4）。LHM の呼び出し（初期化・サンプル・破棄）が <c>limit</c>（既定 60 秒）を超えて
/// 戻らないときに <c>onTimeout</c> を呼ぶ（本番は終了コード 7 で終わる）。呼び出しの前後で <see cref="Enter"/> と
/// <see cref="Exit"/> を呼ぶ。
/// </summary>
internal sealed class SensorHostWatchdog : IDisposable
{
    public static readonly TimeSpan DefaultLimit = TimeSpan.FromSeconds(60);

    private readonly TimeSpan _limit;
    private readonly TimeProvider _time;
    private readonly Action<string> _onTimeout;
    private readonly ITimer? _timer;
    private readonly object _gate = new();
    private long _enteredAt;
    private string? _current;
    private int _fired;

    public SensorHostWatchdog(TimeSpan limit, TimeProvider time, Action<string> onTimeout, TimeSpan? checkInterval = null)
    {
        _limit = limit;
        _time = time;
        _onTimeout = onTimeout;
        TimeSpan interval = checkInterval ?? TimeSpan.FromSeconds(5);
        if (interval > TimeSpan.Zero)
        {
            _timer = time.CreateTimer(static state => ((SensorHostWatchdog)state!).CheckNow(), this, interval, interval);
        }
    }

    /// <summary>LHM の呼び出しを始める。<paramref name="what"/> は時間切れのときの説明に使う（定数を渡す）。</summary>
    public void Enter(string what)
    {
        lock (_gate)
        {
            _current = what;
            _enteredAt = _time.GetTimestamp();
        }
    }

    public void Exit()
    {
        lock (_gate)
        {
            _current = null;
        }
    }

    /// <summary>今の呼び出しが上限を超えていれば <c>onTimeout</c> を 1 回だけ呼ぶ。</summary>
    internal void CheckNow()
    {
        string? what;
        lock (_gate)
        {
            what = _current;
            if (what is null || _time.GetElapsedTime(_enteredAt) <= _limit)
            {
                return;
            }
        }

        if (Interlocked.Exchange(ref _fired, 1) == 0)
        {
            try
            {
                _onTimeout(what);
            }
            catch
            {
                // 見張りの処理の失敗は無視する。
            }
        }
    }

    public void Dispose() => _timer?.Dispose();
}
