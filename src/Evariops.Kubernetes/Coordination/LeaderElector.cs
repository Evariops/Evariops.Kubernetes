using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Internal;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Coordination;

/// <summary>
/// Leader election on a <c>coordination.k8s.io/v1</c> Lease (PLAN L3, from spdk-csi). Fail-stop: a process is a
/// candidate, then the leader, then it stops; it never goes back to being a candidate. <see cref="RunAsync"/> throws
/// <see cref="LeadershipLostException"/> once the leadership is lost, and the process must then stop (PLAN invariant 4).
/// </summary>
/// <remarks>
/// <para><b>Candidate.</b> The lease is read first, created only when absent, and taken by a replace under the
/// <c>resourceVersion</c> read: when it was released (no holder), when its holder has gone silent for a lease duration
/// as this process saw it (<see cref="LeaseSilence"/>, never the holder's <c>renewTime</c>), or when it names this
/// process's identity, left by a previous container of the same pod. Each acquisition counts one more transition: a new
/// <see cref="LeadershipTerm"/>.</para>
/// <para><b>Leader.</b> A renewal is one replace under the version of the leader's last write. A 409 means the lease
/// changed under it: it is read again, and the leader goes on if the lease still names it under the same term, since
/// its own write may have landed without its answer (PLAN invariant 3); otherwise the leadership is lost, as it is on a
/// 404. Each call is bounded. The leader leads until <see cref="LeaderElectorOptions.RenewDeadline"/> after the instant
/// it took before its last successful renewal, on its monotonic clock: <see cref="IsLeader"/> turns false at that very
/// instant and <see cref="LeadershipEnded"/> is cancelled, between two renewals too.</para>
/// <para><b>Stop.</b> Cancelling <see cref="RunAsync"/> ends the leadership without releasing the lease. Once the work
/// done under it has stopped, <see cref="ReleaseAsync"/> hands the lease over at once, as client-go does: an empty
/// holder, a duration of one second.</para>
/// <para>The lease stays readable by client-go and KubernetesClient candidates: a rolling update from one elector to
/// the other keeps one leader.</para>
/// </remarks>
public sealed class LeaderElector : ILeadership, IDisposable
{
    private readonly KubernetesApi _api;
    private readonly TimeProvider _time;
    private readonly KubernetesLog _log;
    private readonly LeaseSilence _silence;
    private readonly CancellationTokenSource _ended = new();
    private readonly TaskCompletionSource _leading = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly CallDeadline _renewal;
    private readonly int _durationSeconds;
    private readonly DateTimeOffset _incarnation;
    private V1Lease? _lease;
    private LeadershipTerm _term;
    private DateTimeOffset _leaderSince;
    private DateTimeOffset _lastWritten;
    private long _renewedAt;
    private volatile bool _holds;
    private volatile bool _lost;
    private volatile string? _endReason;
    private bool _labelOnPod;
    private int _running;
    private int _endedOnce;

    /// <summary>Creates an elector. Nothing is written before <see cref="RunAsync"/>.</summary>
    /// <param name="api">The client.</param>
    /// <param name="options">The lease and its timing.</param>
    /// <exception cref="ArgumentException">The timing is unsafe (<see cref="LeaseTiming.EnsureSafe"/>) or a name is empty.</exception>
    public LeaderElector(KubernetesApi api, LeaderElectorOptions options)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(options.LeaseName, nameof(options));
        ArgumentException.ThrowIfNullOrEmpty(options.Namespace, nameof(options));
        ArgumentException.ThrowIfNullOrEmpty(options.Identity, nameof(options));
        if (options.LeaseDuration < TimeSpan.FromSeconds(1) || options.ClockSkewMargin < TimeSpan.Zero || options.RetryPeriod <= TimeSpan.Zero
            || options.ExitDelay < TimeSpan.Zero || options.RenewDeadline <= options.RetryPeriod)
        {
            throw new ArgumentException(
                "A lease lasts 1 s at least, and its renew deadline (the lease duration less twice the clock skew margin) exceeds the retry period.",
                nameof(options));
        }
        LeaseTiming.EnsureSafe(options.LeaseName, options.LeaseDuration, options.RenewDeadline, options.RetryPeriod, options.ExitDelay);
        _api = api.Unthrottled(); // a lease does not wait behind the reads of a busy pass
        Options = options;
        _time = api.Options.TimeProvider;
        _log = new KubernetesLog(api.Options.Log, "Evariops.Kubernetes.Coordination");
        _silence = new LeaseSilence(_time);
        _durationSeconds = (int)Math.Ceiling(options.LeaseDuration.TotalSeconds);
        _incarnation = options.IncarnationStartedAt ?? _time.GetUtcNow();
        CallTimeout = Clamp(options.RetryPeriod, TimeSpan.FromSeconds(1), options.RenewDeadline);
        _renewal = new CallDeadline(CallTimeout, _time);
        DeadlineCheckPeriod = options.RetryPeriod < TimeSpan.FromMilliseconds(500) ? options.RetryPeriod : TimeSpan.FromMilliseconds(500);
    }

    /// <summary>The lease and its timing.</summary>
    public LeaderElectorOptions Options { get; }

    /// <inheritdoc/>
    public bool IsLeader => _holds && !_ended.IsCancellationRequested && _time.GetElapsedTime(Volatile.Read(ref _renewedAt)) < Options.RenewDeadline;

    /// <inheritdoc/>
    public LeadershipTerm? Term => IsLeader ? _term : null;

    /// <inheritdoc/>
    public DateTimeOffset? LeaderSince => IsLeader ? _leaderSince : null;

    /// <inheritdoc/>
    public CancellationToken LeadershipEnded => _ended.Token;

    /// <summary>Why the leadership ended; <see langword="null"/> while it has not.</summary>
    public string? EndReason => _endReason;

    /// <summary>The bound of each call to the API: the retry period, between 1 s and the renew deadline.</summary>
    internal TimeSpan CallTimeout { get; }

    /// <summary>How often the renew deadline is checked between two renewals.</summary>
    internal TimeSpan DeadlineCheckPeriod { get; }

    /// <summary>Whether this process holds the lease, whatever its deadline: the model test reads it.</summary>
    internal bool Holds => _holds;

    /// <inheritdoc/>
    public Task WaitForLeadershipAsync(CancellationToken cancellationToken = default)
        => _leading.Task.IsCompletedSuccessfully && _ended.IsCancellationRequested
            // It led, and will not again: a loop that waits for the next leadership waits, instead of finding this one.
            ? Task.Delay(Timeout.InfiniteTimeSpan, _time, cancellationToken)
            : _leading.Task.WaitAsync(cancellationToken);

    /// <summary>
    /// Contends for the lease, then leads until <paramref name="cancellationToken"/> is cancelled or the leadership is
    /// lost. An elector runs once.
    /// </summary>
    /// <param name="cancellationToken">Stops: a candidate stops contending, a leader stops leading, without releasing the lease.</param>
    /// <returns>A task that completes once stopped.</returns>
    /// <exception cref="LeadershipLostException">The leadership was lost: the process must stop.</exception>
    /// <exception cref="InvalidOperationException">The elector already ran.</exception>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _running, 1) != 0)
        {
            throw new InvalidOperationException("An elector runs once: a process leads at most once (PLAN invariant 4).");
        }
        try
        {
            // A previous process of this pod may have led, and its strip never landed.
            _labelOnPod = Options.PodLabel is not null;
            while (true)
            {
                if (_labelOnPod)
                {
                    await LabelAsync(leader: false, cancellationToken).ConfigureAwait(false);
                }
                if (_ended.IsCancellationRequested)
                {
                    return;
                }
                if (await TryAcquireAsync(cancellationToken).ConfigureAwait(false))
                {
                    break;
                }
                if (!await SleepAsync(Options.RetryPeriod, cancellationToken).ConfigureAwait(false))
                {
                    return;
                }
            }

            _log.Information($"Lease {Options.Namespace}/{Options.LeaseName}: {Options.Identity} leads, term {_term}.");
            BaseTelemetry.Transition(Options.Namespace, Options.LeaseName, "acquired");
            _leading.TrySetResult();
            using (ITimer watch = _time.CreateTimer(static state => ((LeaderElector)state!).CheckDeadline(), this, DeadlineCheckPeriod, DeadlineCheckPeriod))
            using (var wake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _ended.Token))
            {
                // The end of the leadership cancels a call in flight too: a renewal hung on a dead connection does not
                // hold the process past its deadline.
                await LabelAsync(leader: true, wake.Token).ConfigureAwait(false);
                while (await SleepAsync(Options.RetryPeriod, wake.Token).ConfigureAwait(false))
                {
                    if (Options.PodLabel is not null && !_labelOnPod)
                    {
                        await LabelAsync(leader: true, wake.Token).ConfigureAwait(false);
                    }
                    if (await RenewAsync(wake.Token).ConfigureAwait(false) == RenewOutcome.Lost)
                    {
                        break;
                    }
                    CheckDeadline();
                }
            }

            if (_lost)
            {
                // Off the pod before the process stops: a dying pod that keeps the label keeps receiving traffic.
                await LabelAsync(leader: false, CancellationToken.None).ConfigureAwait(false);
                throw new LeadershipLostException($"Lease {Options.Namespace}/{Options.LeaseName}: {Options.Identity} lost the leadership of term {_term}: {_endReason}.");
            }
            End("stopped", lost: false);
            await LabelAsync(leader: false, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            End("stopped", lost: false);
            if (_labelOnPod)
            {
                await LabelAsync(leader: false, CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            _leading.TrySetCanceled(cancellationToken.IsCancellationRequested ? cancellationToken : new CancellationToken(canceled: true));
        }
    }

    /// <summary>
    /// Ends the leadership, then hands the lease over: an empty holder and a duration of one second, the transitions
    /// kept, under the version of the last write, so that a candidate takes it at its next try. Call it once the work
    /// done under the leadership has stopped. Nothing is written if this process does not hold the lease any more.
    /// </summary>
    /// <param name="cancellationToken">Cancels the release; each call is bounded anyway.</param>
    /// <returns>Whether the lease was released; otherwise it expires on its own.</returns>
    public async Task<bool> ReleaseAsync(CancellationToken cancellationToken = default)
    {
        End("released", lost: false);
        await _writes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            V1Lease? lease = _lease;
            if (lease is null || _lost)
            {
                return false;
            }
            using var call = new KubernetesApi.Deadline(CallTimeout, _time, cancellationToken);
            for (int attempt = 0; ; attempt++)
            {
                DateTimeOffset now = NextWriteTime();
                lease.Spec ??= new V1LeaseSpec();
                lease.Spec.HolderIdentity = "";
                lease.Spec.LeaseDurationSeconds = 1;
                lease.Spec.AcquireTime = now;
                lease.Spec.RenewTime = now;
                try
                {
                    await _api.ReplaceAsync(lease, null, call.Token).ConfigureAwait(false);
                    _lease = null;
                    _log.Information($"Lease {Options.Namespace}/{Options.LeaseName}: {Options.Identity} released it.");
                    BaseTelemetry.Transition(Options.Namespace, Options.LeaseName, "released");
                    return true;
                }
                catch (KubernetesApiException exception) when (exception.IsConflict && attempt == 0)
                {
                    V1Lease? fresh = await _api.GetAsync<V1Lease>(Options.Namespace, Options.LeaseName, call.Token).ConfigureAwait(false);
                    if (fresh is null || !HeldUnderOurTerm(fresh))
                    {
                        return false;
                    }
                    lease = fresh;
                }
                catch (KubernetesApiException exception) when (exception.IsNotFound)
                {
                    return false;
                }
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            _log.Warning($"Lease {Options.Namespace}/{Options.LeaseName}: {Options.Identity} could not release it; it expires on its own.", exception);
            return false;
        }
        finally
        {
            _writes.Release();
        }
    }

    /// <summary>Ends the leadership, if any, without writing anything: the lease expires on its own.</summary>
    public void Dispose() => End("disposed", lost: false);

    /// <summary>One try to take the lease; <see langword="true"/> once this process holds it.</summary>
    internal async Task<bool> TryAcquireAsync(CancellationToken cancellationToken)
    {
        if (_ended.IsCancellationRequested)
        {
            return false;
        }
        using var call = new KubernetesApi.Deadline(CallTimeout, _time, cancellationToken);
        // The instant this process's leadership runs from is taken before the call, never at its return: a candidate
        // measures its wait from when it sees the write, which comes later.
        long anchor = _time.GetTimestamp();
        DateTimeOffset now = NextWriteTime();
        try
        {
            V1Lease? existing = await _api.GetAsync<V1Lease>(Options.Namespace, Options.LeaseName, call.Token).ConfigureAwait(false);
            if (existing is null)
            {
                var lease = new V1Lease
                {
                    Metadata = new V1ObjectMeta
                    {
                        Name = Options.LeaseName,
                        Namespace = Options.Namespace,
                        Labels = Options.LeaseLabels is { Count: > 0 } labels ? new Dictionary<string, string>(labels, StringComparer.Ordinal) : null,
                    },
                    Spec = new V1LeaseSpec
                    {
                        HolderIdentity = Options.Identity,
                        LeaseDurationSeconds = _durationSeconds,
                        AcquireTime = now,
                        RenewTime = now,
                        LeaseTransitions = 0,
                    },
                };
                try
                {
                    Take(await _api.CreateAsync(lease, null, call.Token).ConfigureAwait(false), anchor);
                    return true;
                }
                catch (KubernetesApiException exception) when (exception.IsAlreadyExists || exception.IsConflict)
                {
                    return false;
                }
            }

            V1LeaseSpec spec = existing.Spec ??= new V1LeaseSpec();
            string? holder = spec.HolderIdentity;
            if (holder == Options.Identity && HeldByAPreviousContainer(spec))
            {
                _log.Information($"Lease {Options.Namespace}/{Options.LeaseName} is held by a previous container of this pod ({holder}); {Options.Identity} takes it at once.");
            }
            else if (!string.IsNullOrEmpty(holder))
            {
                // The holder's own duration if it is longer: it promised to stop within it, not within ours.
                TimeSpan duration = spec.LeaseDurationSeconds is int seconds && TimeSpan.FromSeconds(seconds) > Options.LeaseDuration
                    ? TimeSpan.FromSeconds(seconds)
                    : Options.LeaseDuration;
                if (!_silence.Expired(Options.LeaseName, existing.Metadata?.ResourceVersion, duration))
                {
                    return false;
                }
                _log.Information($"Lease {Options.Namespace}/{Options.LeaseName}: {holder} was silent for {duration.TotalSeconds:0.###} s; {Options.Identity} takes it.");
            }
            spec.HolderIdentity = Options.Identity;
            spec.LeaseDurationSeconds = _durationSeconds;
            spec.AcquireTime = now;
            spec.RenewTime = now;
            spec.LeaseTransitions = (spec.LeaseTransitions ?? 0) + 1;
            try
            {
                Take(await _api.ReplaceAsync(existing, null, call.Token).ConfigureAwait(false), anchor);
                _silence.Forget(Options.LeaseName);
                return true;
            }
            catch (KubernetesApiException exception) when (exception.IsConflict || exception.IsNotFound)
            {
                return false;
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            _log.Debug($"Lease {Options.Namespace}/{Options.LeaseName}: {Options.Identity} could not try to take it ({exception.GetType().FullName}: {exception.Message}).");
            return false;
        }
    }

    /// <summary>One renewal.</summary>
    internal async ValueTask<RenewOutcome> RenewAsync(CancellationToken cancellationToken)
    {
        if (!_holds || _ended.IsCancellationRequested)
        {
            return RenewOutcome.Lost;
        }
        await _writes.WaitAsync(cancellationToken).ConfigureAwait(false);
        CancellationToken call = _renewal.Start(cancellationToken);
        try
        {
            V1Lease lease = _lease!;
            for (int attempt = 0; ; attempt++)
            {
                long anchor = _time.GetTimestamp();
                lease.Spec!.RenewTime = NextWriteTime();
                lease.Spec.LeaseDurationSeconds = _durationSeconds;
                try
                {
                    V1Lease renewed = await _api.ReplaceAsync(lease, null, call).ConfigureAwait(false);
                    if (_ended.IsCancellationRequested)
                    {
                        return RenewOutcome.Lost;
                    }
                    _lease = renewed;
                    Volatile.Write(ref _renewedAt, anchor);
                    return RenewOutcome.Renewed;
                }
                catch (KubernetesApiException exception) when (exception.IsConflict && attempt == 0)
                {
                    // The lease changed under this process: its own last write may have landed without its answer, or
                    // another took the lease. Only a read tells (PLAN invariant 3).
                    V1Lease? fresh = await _api.GetAsync<V1Lease>(Options.Namespace, Options.LeaseName, call).ConfigureAwait(false);
                    if (fresh is null)
                    {
                        Lose("the lease was deleted");
                        return RenewOutcome.Lost;
                    }
                    if (!HeldUnderOurTerm(fresh))
                    {
                        Lose($"the lease is held by '{fresh.Spec?.HolderIdentity}' under term {LeadershipTerm.Of(fresh)}");
                        return RenewOutcome.Lost;
                    }
                    lease = fresh;
                    _lease = fresh;
                }
                catch (KubernetesApiException exception) when (exception.IsNotFound)
                {
                    Lose("the lease was deleted");
                    return RenewOutcome.Lost;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return RenewOutcome.Stopped;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A timeout, a lost answer, a server error: the leadership stands until its deadline.
            _log.Warning($"Lease {Options.Namespace}/{Options.LeaseName}: {Options.Identity} could not renew it ({exception.GetType().FullName}); it leads until its renew deadline.", exception);
            return RenewOutcome.Failed;
        }
        finally
        {
            _renewal.Stop();
            _writes.Release();
        }
    }

    /// <summary>Ends the leadership once its renew deadline has passed without a renewal.</summary>
    internal void CheckDeadline()
    {
        if (_holds && !_ended.IsCancellationRequested && _time.GetElapsedTime(Volatile.Read(ref _renewedAt)) >= Options.RenewDeadline)
        {
            Lose($"no renewal landed within the renew deadline ({Options.RenewDeadline.TotalSeconds:0.###} s)");
        }
    }

    // Under this identity, renewed before this process began: a previous container of this pod, which has stopped. Renewed
    // since, another live process holds it under the same identity.
    private bool HeldByAPreviousContainer(V1LeaseSpec spec) => spec.RenewTime is { } renewed && renewed.Value < _incarnation;

    private bool HeldUnderOurTerm(V1Lease lease) => lease.Spec?.HolderIdentity == Options.Identity && LeadershipTerm.Of(lease) == _term;

    private void Take(V1Lease lease, long anchor)
    {
        _lease = lease;
        _term = LeadershipTerm.Of(lease);
        _leaderSince = _time.GetUtcNow();
        Volatile.Write(ref _renewedAt, anchor);
        _holds = true;
    }

    private void Lose(string reason)
    {
        if (End(reason, lost: true))
        {
            BaseTelemetry.Transition(Options.Namespace, Options.LeaseName, "lost");
            _log.Error($"Lease {Options.Namespace}/{Options.LeaseName}: {Options.Identity} lost the leadership of term {_term}: {reason}. The process must stop.");
        }
    }

    private bool End(string reason, bool lost)
    {
        if (Interlocked.Exchange(ref _endedOnce, 1) != 0)
        {
            return false;
        }
        _endReason = reason;
        _lost = lost && _holds;
        _holds = false;
        try
        {
            _ended.Cancel();
        }
        catch (AggregateException exception)
        {
            // A callback registered on the token threw: the end stands.
            _log.Error($"Lease {Options.Namespace}/{Options.LeaseName}: a callback on the end of the leadership threw.", exception);
        }
        return true;
    }

    /// <summary>The next <c>renewTime</c>: the clock's, and always later than the last written, so that each write changes the lease.</summary>
    private DateTimeOffset NextWriteTime()
    {
        DateTimeOffset now = new MicroTime(_time.GetUtcNow()).Value;
        if (now <= _lastWritten)
        {
            now = _lastWritten.AddTicks(10);
        }
        _lastWritten = now;
        return now;
    }

    private async Task LabelAsync(bool leader, CancellationToken cancellationToken)
    {
        if (Options.PodLabel is not { } label)
        {
            return;
        }
        try
        {
            using var call = new KubernetesApi.Deadline(CallTimeout, _time, cancellationToken);
            await _api.PatchAsync<PartialObjectMetadata<V1Pod>>(label.Namespace, label.PodName,
                MetadataPatch.Label(label.Key, leader ? "true" : null), null, call.Token).ConfigureAwait(false);
            _labelOnPod = leader;
        }
        catch (KubernetesApiException exception) when (!leader && exception.IsNotFound)
        {
            // The pod is gone, and its labels with it.
            _labelOnPod = false;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            if (leader)
            {
                _labelOnPod = false;
                _log.Error($"The label {label.Key} could not be put on the pod {label.Namespace}/{label.PodName}; it is tried again at each renewal.", exception);
            }
            else
            {
                _log.Warning($"The label {label.Key} could not be taken off the pod {label.Namespace}/{label.PodName}; it is tried again.", exception);
            }
        }
    }

    private async Task<bool> SleepAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, _time, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private static TimeSpan Clamp(TimeSpan value, TimeSpan min, TimeSpan max) => value < min ? (min < max ? min : max) : value > max ? max : value;
}

/// <summary>What one renewal did.</summary>
internal enum RenewOutcome
{
    Renewed,
    Failed,
    Lost,
    Stopped,
}
