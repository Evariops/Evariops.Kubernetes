namespace Evariops.Kubernetes.Internal;

/// <summary>
/// The deadline of one call at a time, on the client's clock, reused from one call to the next: a renewal every two
/// seconds does not allocate a token source and a timer each time (PLAN annex C, a renewal costs the client's write and
/// nothing more). A source that fired is replaced. Not thread-safe: its owner serializes its calls.
/// </summary>
internal sealed class CallDeadline(TimeSpan timeout, TimeProvider time)
{
    private CancellationTokenSource? _source;
    private CancellationTokenRegistration _caller;

    /// <summary>Arms the deadline, cancelled as well when <paramref name="caller"/> is.</summary>
    public CancellationToken Start(CancellationToken caller)
    {
        if (_source is null || !_source.TryReset())
        {
            _source?.Dispose();
            // Built on the clock, so that CancelAfter moves the clock's timer instead of the system's.
            _source = new CancellationTokenSource(timeout, time);
        }
        else
        {
            _source.CancelAfter(timeout);
        }
        _caller = caller.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), _source);
        return _source.Token;
    }

    /// <summary>
    /// Ends the call: the caller's token no longer reaches the deadline, and the timer is disarmed, so that it does not
    /// fire between two calls and cost a new source at the next.
    /// </summary>
    public void Stop()
    {
        _caller.Dispose();
        _caller = default;
        _source?.TryReset();
    }
}
