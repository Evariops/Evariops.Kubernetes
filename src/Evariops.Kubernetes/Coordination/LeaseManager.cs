using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Coordination;

/// <summary>Where a <see cref="LeaseManager"/> keeps its leases, and who holds them.</summary>
public sealed record LeaseManagerOptions
{
    /// <summary>The namespace of the leases.</summary>
    public required string Namespace { get; init; }

    /// <summary>
    /// The identity this process holds leases under: its pod's incarnation, <c>{name}_{uid}</c>
    /// (<see cref="Pods.PodIdentity.Incarnation"/>), as a rule. Two live processes must never share one: a lease held
    /// under it is taken over as a previous container's (<see cref="IncarnationStartedAt"/>). A pod's name alone is shared
    /// by a StatefulSet's pod and the one recreated after it, which may run beside it after a forced deletion.
    /// </summary>
    public required string Identity { get; init; }

    /// <summary>The labels of the leases this process creates; none by default.</summary>
    public IReadOnlyDictionary<string, string>? Labels { get; init; }

    /// <summary>
    /// When this process began. A lease held under <see cref="Identity"/> and renewed before it was held by a previous
    /// container of the same pod, which is dead: it is taken over at once. Default: when the manager is created.
    /// </summary>
    public DateTimeOffset? IncarnationStartedAt { get; init; }

    /// <summary>
    /// The namespace of the holders' pods, when <see cref="Identity"/> is a pod's name: a lease whose holder's pod is
    /// gone is taken over without waiting for it to expire. <see langword="null"/> (the default): no pod is read.
    /// </summary>
    public string? PodNamespace { get; init; }

    /// <summary>
    /// The largest difference allowed between two clocks over a lease's duration. A lease is valid for its duration less
    /// twice this margin, and half its duration at least. Default: 2 s.
    /// </summary>
    public TimeSpan ClockSkewMargin { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>The bound of each call to the API. Default: 5 s.</summary>
    public TimeSpan CallTimeout { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// Leases on resources (PLAN L3, from spdk-csi's state store): one <c>coordination.k8s.io/v1</c> Lease per resource, to
/// do one operation on it at a time across processes. The names come from the application (PLAN §3.1, F2).
/// </summary>
/// <remarks>
/// A lease is free when it is absent, released (no holder), silent for its duration as this process saw it
/// (<see cref="LeaseSilence"/>), held by a previous container of this pod, held by a process whose pod is gone, or held
/// by a process the caller knows has ended. It is taken by a replace under the version read: a race makes one of the
/// takers fail with a conflict. Each taking counts one more transition, the term of the holding.
/// </remarks>
public sealed class LeaseManager
{
    private readonly KubernetesApi _api;
    private readonly TimeProvider _time;
    private readonly KubernetesLog _log;
    private readonly LeaseSilence _silence;
    private readonly DateTimeOffset _incarnation;

    /// <summary>Creates a manager. Nothing is written before a lease is acquired.</summary>
    /// <param name="api">The client.</param>
    /// <param name="options">Where the leases are, and who holds them.</param>
    public LeaseManager(KubernetesApi api, LeaseManagerOptions options)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(options.Namespace, nameof(options));
        ArgumentException.ThrowIfNullOrEmpty(options.Identity, nameof(options));
        _api = api.Unthrottled(); // a lease does not wait behind the reads of a busy pass
        Options = options;
        _time = api.Options.TimeProvider;
        _log = new KubernetesLog(api.Options.Log, "Evariops.Kubernetes.Coordination");
        _silence = new LeaseSilence(_time);
        _incarnation = options.IncarnationStartedAt ?? _time.GetUtcNow();
    }

    /// <summary>Where the leases are, and who holds them.</summary>
    public LeaseManagerOptions Options { get; }

    internal KubernetesApi Api => _api;

    internal TimeProvider Time => _time;

    internal KubernetesLog Log => _log;

    /// <summary>Tries to acquire a lease.</summary>
    /// <param name="name">The lease's name.</param>
    /// <param name="duration">How long the lease lasts without a renewal; whole seconds.</param>
    /// <param name="otherHoldersEnded">
    /// The caller knows that no other process acts under this lease any more (a previous leader, ended): another
    /// holder's lease is taken without waiting for it to expire. This process's own lease is never taken again.
    /// </param>
    /// <param name="cancellationToken">Cancels the acquisition.</param>
    /// <returns>The lease; <see langword="null"/> when another holds it.</returns>
    public async ValueTask<ResourceLease?> TryAcquireAsync(string name, TimeSpan duration, bool otherHoldersEnded = false, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (duration < TimeSpan.FromSeconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(duration), duration, "A lease lasts 1 s at least.");
        }
        int seconds = (int)Math.Ceiling(duration.TotalSeconds);
        using var call = new KubernetesApi.Deadline(Options.CallTimeout, _time, cancellationToken);
        long anchor = _time.GetTimestamp();
        DateTimeOffset now = new MicroTime(_time.GetUtcNow()).Value;
        var lease = new V1Lease
        {
            Metadata = new V1ObjectMeta
            {
                Name = name,
                Namespace = Options.Namespace,
                Labels = Options.Labels is { Count: > 0 } labels ? new Dictionary<string, string>(labels, StringComparer.Ordinal) : null,
            },
            Spec = new V1LeaseSpec { HolderIdentity = Options.Identity, LeaseDurationSeconds = seconds, AcquireTime = now, RenewTime = now, LeaseTransitions = 0 },
        };
        try
        {
            V1Lease? created = await _api.CreateIfAbsentAsync(lease, null, call.Token).ConfigureAwait(false);
            if (created is not null)
            {
                return new ResourceLease(this, created, duration, anchor);
            }

            V1Lease? existing = await _api.GetAsync<V1Lease>(Options.Namespace, name, call.Token).ConfigureAwait(false);
            if (existing is null)
            {
                return null;
            }
            V1LeaseSpec spec = existing.Spec ??= new V1LeaseSpec();
            if (!await IsFreeAsync(name, existing, otherHoldersEnded, call.Token).ConfigureAwait(false))
            {
                return null;
            }
            anchor = _time.GetTimestamp();
            now = new MicroTime(_time.GetUtcNow()).Value;
            spec.HolderIdentity = Options.Identity;
            spec.LeaseDurationSeconds = seconds;
            spec.AcquireTime = now;
            spec.RenewTime = now;
            spec.LeaseTransitions = (spec.LeaseTransitions ?? 0) + 1;
            try
            {
                V1Lease taken = await _api.ReplaceAsync(existing, null, call.Token).ConfigureAwait(false);
                _silence.Forget(name);
                return new ResourceLease(this, taken, duration, anchor);
            }
            catch (KubernetesApiException exception) when (exception.IsConflict || exception.IsNotFound)
            {
                // Another took it, or released it, between the read and the replace.
                return null;
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException and not KubernetesApiException { IsForbidden: true })
        {
            _log.Warning($"Lease {Options.Namespace}/{name}: {Options.Identity} could not try to acquire it.", exception);
            return null;
        }
    }

    /// <summary>
    /// Whether a lease is held: present, with a holder that is not a previous container of this pod, and not silent for
    /// its duration as this process saw it. A lease seen for the first time reads held.
    /// </summary>
    /// <param name="name">The lease's name.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Whether it is held; <see langword="null"/> when the API could not tell, which a caller treats as held.</returns>
    public async ValueTask<bool?> IsHeldAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        try
        {
            using var call = new KubernetesApi.Deadline(Options.CallTimeout, _time, cancellationToken);
            V1Lease? lease = await _api.GetAsync<V1Lease>(Options.Namespace, name, call.Token).ConfigureAwait(false);
            if (lease?.Spec is not { } spec || string.IsNullOrEmpty(spec.HolderIdentity) || HeldByAPreviousContainer(spec))
            {
                return false;
            }
            return !_silence.Expired(name, lease.Metadata?.ResourceVersion, DurationOf(spec));
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            _log.Warning($"Lease {Options.Namespace}/{name}: whether it is held could not be read; the answer is unknown.", exception);
            return null;
        }
    }

    private async ValueTask<bool> IsFreeAsync(string name, V1Lease existing, bool otherHoldersEnded, CancellationToken cancellationToken)
    {
        V1LeaseSpec spec = existing.Spec!;
        string? holder = spec.HolderIdentity;
        if (string.IsNullOrEmpty(holder) || _silence.Expired(name, existing.Metadata?.ResourceVersion, DurationOf(spec)))
        {
            return true;
        }
        if (holder == Options.Identity)
        {
            if (HeldByAPreviousContainer(spec))
            {
                _log.Information($"Lease {Options.Namespace}/{name} is held by a previous container of this pod ({holder}); taken over.");
                return true;
            }
            return false;
        }
        if (otherHoldersEnded)
        {
            _log.Information($"Lease {Options.Namespace}/{name} is held by {holder}, which has ended; taken over.");
            return true;
        }
        if (Options.PodNamespace is { } podNamespace
            && await _api.GetMetadataAsync<V1Pod>(podNamespace, holder, cancellationToken).ConfigureAwait(false) is null)
        {
            _log.Information($"Lease {Options.Namespace}/{name} is held by {holder}, whose pod is gone; taken over.");
            return true;
        }
        return false;
    }

    private bool HeldByAPreviousContainer(V1LeaseSpec spec)
        => spec.HolderIdentity == Options.Identity && spec.RenewTime is { } renewed && renewed.Value < _incarnation;

    private static TimeSpan DurationOf(V1LeaseSpec spec) => TimeSpan.FromSeconds(spec.LeaseDurationSeconds is > 0 and int seconds ? seconds : 30);
}

/// <summary>
/// A lease this process holds on a resource: renewed by <see cref="RenewAsync"/>, released by
/// <see cref="ReleaseAsync"/> or <see cref="DisposeAsync"/>.
/// </summary>
public sealed class ResourceLease : IAsyncDisposable
{
    private readonly LeaseManager _manager;
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly TimeSpan _validFor;
    private V1Lease _lease;
    private long _renewedAt;
    private DateTimeOffset _lastWritten;
    private volatile bool _lost;
    private volatile bool _released;

    internal ResourceLease(LeaseManager manager, V1Lease lease, TimeSpan duration, long anchor)
    {
        _manager = manager;
        _lease = lease;
        Name = lease.Metadata!.Name!;
        Duration = duration;
        Term = LeadershipTerm.Of(lease);
        _renewedAt = anchor;
        _lastWritten = lease.Spec?.RenewTime?.Value ?? default;
        TimeSpan margin = manager.Options.ClockSkewMargin + manager.Options.ClockSkewMargin;
        _validFor = duration - margin > duration / 2 ? duration - margin : duration / 2;
    }

    /// <summary>The lease's name.</summary>
    public string Name { get; }

    /// <summary>How long the lease lasts without a renewal.</summary>
    public TimeSpan Duration { get; }

    /// <summary>The term of this holding: the lease's creation and the transition that gave it to this process.</summary>
    /// <remarks>
    /// A release deletes the lease, and the API server dates a lease to the second: two holdings of a lock taken, released
    /// and taken again within one second have the same term, and a receiver cannot tell the late order of the first from
    /// the second's. What such a short lock protects is guarded by a precondition (<c>resourceVersion</c>), not by its term.
    /// </remarks>
    public LeadershipTerm Term { get; }

    /// <summary>
    /// Whether the lease still protects: neither lost nor released, and renewed within its duration less the clock
    /// margin, on this process's monotonic clock, from the instant taken before the renewal was sent.
    /// </summary>
    public bool IsValid => !_lost && !_released && _manager.Time.GetElapsedTime(Volatile.Read(ref _renewedAt)) < _validFor;

    /// <summary>Whether another took the lease or it was deleted: it will not come back.</summary>
    public bool IsLost => _lost;

    /// <summary>
    /// Renews the lease: one replace under the version of the last write. A 409 is read again: the lease still names
    /// this process under the same term (its own write landed without its answer, or a label moved), and the renewal is
    /// sent again; otherwise the lease is lost.
    /// </summary>
    /// <param name="cancellationToken">Cancels the renewal.</param>
    /// <returns>Whether it was renewed. <see cref="IsLost"/> tells a loss from a failure that the next renewal may overcome.</returns>
    public async ValueTask<bool> RenewAsync(CancellationToken cancellationToken = default)
    {
        if (_lost || _released)
        {
            return false;
        }
        LeaseManagerOptions options = _manager.Options;
        await _writes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var call = new KubernetesApi.Deadline(options.CallTimeout, _manager.Time, cancellationToken);
            V1Lease lease = _lease;
            for (int attempt = 0; ; attempt++)
            {
                long anchor = _manager.Time.GetTimestamp();
                lease.Spec!.RenewTime = NextWriteTime();
                try
                {
                    _lease = await _manager.Api.ReplaceAsync(lease, null, call.Token).ConfigureAwait(false);
                    Volatile.Write(ref _renewedAt, anchor);
                    return true;
                }
                catch (KubernetesApiException exception) when (exception.IsConflict && attempt == 0)
                {
                    V1Lease? fresh = await _manager.Api.GetAsync<V1Lease>(options.Namespace, Name, call.Token).ConfigureAwait(false);
                    if (fresh is null || fresh.Spec?.HolderIdentity != options.Identity || LeadershipTerm.Of(fresh) != Term)
                    {
                        Lose(fresh is null ? "it was deleted" : $"it is held by '{fresh.Spec?.HolderIdentity}' under term {LeadershipTerm.Of(fresh)}");
                        return false;
                    }
                    lease = fresh;
                    _lease = fresh;
                }
                catch (KubernetesApiException exception) when (exception.IsNotFound)
                {
                    Lose("it was deleted");
                    return false;
                }
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            _manager.Log.Warning($"Lease {options.Namespace}/{Name}: the renewal failed; the lease stands until its duration runs out.", exception);
            return false;
        }
        finally
        {
            _writes.Release();
        }
    }

    /// <summary>
    /// Deletes the lease if this process still holds it, under the version read with the holder: a holder that took it
    /// over meanwhile keeps it.
    /// </summary>
    /// <param name="cancellationToken">Cancels the release.</param>
    /// <returns>Whether the lease is no longer this process's; <see langword="false"/> when the release failed, and the lease stands until it expires.</returns>
    public async ValueTask<bool> ReleaseAsync(CancellationToken cancellationToken = default)
    {
        if (_released || _lost)
        {
            _released = true;
            return true;
        }
        LeaseManagerOptions options = _manager.Options;
        await _writes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var call = new KubernetesApi.Deadline(options.CallTimeout, _manager.Time, cancellationToken);
            string? version = _lease.Metadata?.ResourceVersion;
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    await _manager.Api.DeleteAsync<V1Lease>(options.Namespace, Name, new DeleteOptions { ResourceVersion = version }, call.Token).ConfigureAwait(false);
                    _released = true;
                    return true;
                }
                catch (KubernetesApiException exception) when (exception.IsConflict && attempt == 0)
                {
                    V1Lease? fresh = await _manager.Api.GetAsync<V1Lease>(options.Namespace, Name, call.Token).ConfigureAwait(false);
                    if (fresh is null || fresh.Spec?.HolderIdentity != options.Identity || LeadershipTerm.Of(fresh) != Term)
                    {
                        // Taken over: not this process's to delete.
                        _released = true;
                        return true;
                    }
                    version = fresh.Metadata?.ResourceVersion;
                }
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            _manager.Log.Warning($"Lease {options.Namespace}/{Name}: the release failed; it stands until its duration runs out ({Duration.TotalSeconds:0} s).", exception);
            return false;
        }
        finally
        {
            _writes.Release();
        }
    }

    /// <summary>Releases the lease.</summary>
    /// <returns>A task that completes once released, or once the release failed.</returns>
    public async ValueTask DisposeAsync() => await ReleaseAsync().ConfigureAwait(false);

    private void Lose(string reason)
    {
        _lost = true;
        _manager.Log.Warning($"Lease {_manager.Options.Namespace}/{Name}: lost, {reason}.");
    }

    private DateTimeOffset NextWriteTime()
    {
        DateTimeOffset now = new MicroTime(_manager.Time.GetUtcNow()).Value;
        if (now <= _lastWritten)
        {
            now = _lastWritten.AddTicks(10);
        }
        _lastWritten = now;
        return now;
    }
}
