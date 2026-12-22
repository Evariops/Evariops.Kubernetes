using Evariops.Kubernetes.Coordination;

namespace Evariops.Kubernetes.Testing;

/// <summary>
/// A leadership a test grants and revokes by hand, for code that acts under an <see cref="ILeadership"/> (PLAN L3). Once
/// revoked, it is what a <see cref="LeaderElector"/> that lost its lease is: <see cref="LeadershipEnded"/> stays cancelled
/// and <see cref="WaitForLeadershipAsync"/> pending. Unlike it, it can be granted again, as if the process had started
/// anew: a new term, with a new <see cref="LeadershipEnded"/> token.
/// </summary>
public sealed class FakeLeadership : ILeadership
{
    private readonly Lock _gate = new();
    private readonly TimeProvider _time;
    private TaskCompletionSource _leading = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource _ended = new();
    private LeadershipTerm? _term;
    private DateTimeOffset? _since;
    private long _next = 1;

    /// <summary>A leadership that does not lead yet.</summary>
    /// <param name="time">The clock <see cref="LeaderSince"/> is read on; the system's by default.</param>
    public FakeLeadership(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <inheritdoc/>
    public bool IsLeader
    {
        get
        {
            lock (_gate)
            {
                return _term is not null;
            }
        }
    }

    /// <inheritdoc/>
    public LeadershipTerm? Term
    {
        get
        {
            lock (_gate)
            {
                return _term;
            }
        }
    }

    /// <inheritdoc/>
    public DateTimeOffset? LeaderSince
    {
        get
        {
            lock (_gate)
            {
                return _since;
            }
        }
    }

    /// <inheritdoc/>
    public CancellationToken LeadershipEnded
    {
        get
        {
            lock (_gate)
            {
                return _ended.Token;
            }
        }
    }

    /// <inheritdoc/>
    public Task WaitForLeadershipAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return _leading.Task.WaitAsync(cancellationToken);
        }
    }

    /// <summary>Starts leading, under the next term or <paramref name="term"/>; a leadership already granted is revoked first.</summary>
    /// <param name="term">The term; one more than the last by default.</param>
    /// <returns>The term granted.</returns>
    public LeadershipTerm Grant(LeadershipTerm? term = null)
    {
        Revoke();
        lock (_gate)
        {
            if (_ended.IsCancellationRequested)
            {
                _ended = new CancellationTokenSource();
            }
            LeadershipTerm granted = term ?? new LeadershipTerm(_next);
            _next = granted.Value + 1;
            _term = granted;
            _since = _time.GetUtcNow();
            _leading.TrySetResult();
            return granted;
        }
    }

    /// <summary>Stops leading: <see cref="LeadershipEnded"/> is cancelled, and stays so until the next grant.</summary>
    public void Revoke()
    {
        CancellationTokenSource ended;
        lock (_gate)
        {
            if (_term is null)
            {
                return;
            }
            _term = null;
            _since = null;
            ended = _ended;
            _leading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        ended.Cancel();
    }
}
