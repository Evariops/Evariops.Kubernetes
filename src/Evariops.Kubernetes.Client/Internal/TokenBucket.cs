namespace Evariops.Kubernetes.Internal;

/// <summary>
/// The client-side rate limiter: a token bucket refilled at a steady rate (PLAN invariant 6). A caller that finds the
/// bucket empty reserves the next token and waits for it, so that waiters are served in order and the rate holds.
/// Nothing is allocated unless a caller has to wait.
/// </summary>
internal sealed class TokenBucket
{
    private readonly double _rate;
    private readonly double _burst;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private double _tokens;
    private long _last;

    public TokenBucket(double requestsPerSecond, int burst, TimeProvider time)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requestsPerSecond);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(burst);
        _rate = requestsPerSecond;
        _burst = burst;
        _time = time;
        _tokens = burst;
        _last = time.GetTimestamp();
    }

    public ValueTask WaitAsync(CancellationToken cancellationToken)
    {
        TimeSpan wait = Reserve();
        return wait == TimeSpan.Zero ? default : new ValueTask(Task.Delay(wait, _time, cancellationToken));
    }

    /// <summary>Takes a token, and says how long to wait before using it: zero when one was available.</summary>
    public TimeSpan Reserve()
    {
        lock (_lock)
        {
            long now = _time.GetTimestamp();
            _tokens = Math.Min(_burst, _tokens + _time.GetElapsedTime(_last, now).TotalSeconds * _rate);
            _last = now;
            _tokens -= 1;
            return _tokens >= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(-_tokens / _rate);
        }
    }
}
