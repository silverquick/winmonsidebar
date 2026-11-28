namespace Monitor.Core;

internal enum InitializationResult { Ready, Unsupported, Retry }

/// <summary>Retries run outside the lane. Gate serializes initialization, sampling and disposal.</summary>
/// <param name="afterRetry">Runs on the retry worker after Gate is released (e.g. deferred logging).</param>
internal sealed class InitializationRetry(Func<InitializationResult> initialize, TimeProvider? timeProvider = null, Action? afterRetry = null)
{
    internal readonly object Gate = new();
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private long _failedAt;
    private int _delaySeconds = 30;
    private int _stopped;
    private bool _started;
    private bool _queued;
    private volatile bool _pending;
    internal bool Pending => _pending;
    internal Task? Worker { get; private set; }

    internal void Initialize()
    {
        lock (Gate)
        {
            if (_started || Volatile.Read(ref _stopped) != 0) return;
            _started = true;
            Attempt();
        }
    }

    // Called with Gate held; no task/timer allocation on ordinary samples.
    internal void Tick()
    {
        if (!_pending || _queued || Volatile.Read(ref _stopped) != 0 ||
            _time.GetElapsedTime(_failedAt) < TimeSpan.FromSeconds(_delaySeconds)) return;
        _queued = true;
        Worker = Task.Run(Retry);
    }

    private void Retry()
    {
        lock (Gate)
        {
            if (Volatile.Read(ref _stopped) != 0) return;
            _delaySeconds = Math.Min(_delaySeconds * 2, 120);
            Attempt();
            _queued = false;
        }

        afterRetry?.Invoke();
    }

    private void Attempt()
    {
        InitializationResult result;
        try { result = initialize(); }
        catch { result = InitializationResult.Retry; }
        _pending = result == InitializationResult.Retry;
        if (_pending) _failedAt = _time.GetTimestamp();
    }

    internal void Stop() => Interlocked.Exchange(ref _stopped, 1);
}
