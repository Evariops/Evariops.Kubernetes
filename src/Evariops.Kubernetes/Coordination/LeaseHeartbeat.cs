using System.Buffers;
using System.Collections.Concurrent;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Coordination;

/// <summary>The lease a <see cref="LeaseHeartbeat"/> renews. Every name comes from the application (PLAN §3.1, F2).</summary>
public sealed record LeaseHeartbeatOptions
{
    /// <summary>The namespace of the lease.</summary>
    public required string Namespace { get; init; }

    /// <summary>The name of the lease: one per node, as a rule.</summary>
    public required string LeaseName { get; init; }

    /// <summary>The holder written into the lease: the agent's pod, as a rule.</summary>
    public required string Holder { get; init; }

    /// <summary>The duration written into the lease: after it, a reader of the lease alone counts the node as silent. Default: 40 s.</summary>
    public TimeSpan Duration { get; init; } = TimeSpan.FromSeconds(40);

    /// <summary>The labels of the lease when it is created, which a <see cref="LeaseHeartbeatMonitor"/> selects on.</summary>
    public IReadOnlyDictionary<string, string>? Labels { get; init; }

    /// <summary>The bound of each call to the API. Default: 5 s.</summary>
    public TimeSpan CallTimeout { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// The heartbeat of a node in a Lease of its own (PLAN L3, from spdk-csi): a renewal changes the lease alone, so it wakes
/// the watchers of the lease and nothing else, where a heartbeat in a status shares the version of the state that
/// decides and fails its compare-and-swap.
/// </summary>
/// <remarks>
/// A renewal is a merge patch of <c>spec</c>; the lease is created on its first renewal if it does not exist. A refusal
/// of the right to write it (403) is said once and the renewal returns <see langword="false"/>: a heartbeat is best
/// effort beside whatever else tells the node's health.
/// </remarks>
public sealed class LeaseHeartbeat
{
    private readonly KubernetesApi _api;
    private readonly TimeProvider _time;
    private readonly KubernetesLog _log;
    private readonly int _seconds;
    private DateTimeOffset _lastWritten;
    private int _forbiddenSaid;

    /// <summary>Creates the heartbeat; nothing is written before <see cref="BeatAsync"/>.</summary>
    /// <param name="api">The client.</param>
    /// <param name="options">The lease.</param>
    public LeaseHeartbeat(KubernetesApi api, LeaseHeartbeatOptions options)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(options.Namespace, nameof(options));
        ArgumentException.ThrowIfNullOrEmpty(options.LeaseName, nameof(options));
        ArgumentException.ThrowIfNullOrEmpty(options.Holder, nameof(options));
        _api = api.Unthrottled(); // a lease does not wait behind the reads of a busy pass
        Options = options;
        _time = api.Options.TimeProvider;
        _log = new KubernetesLog(api.Options.Log, "Evariops.Kubernetes.Coordination");
        _seconds = (int)Math.Ceiling(options.Duration.TotalSeconds);
    }

    /// <summary>The lease.</summary>
    public LeaseHeartbeatOptions Options { get; }

    /// <summary>Renews the lease, or creates it.</summary>
    /// <param name="cancellationToken">Cancels the renewal.</param>
    /// <returns>Whether the lease was written; <see langword="false"/> when the right to write it is refused.</returns>
    /// <exception cref="KubernetesTransportException">No answer, <see cref="LeaseHeartbeatOptions.CallTimeout"/> included: the next renewal may succeed.</exception>
    public async ValueTask<bool> BeatAsync(CancellationToken cancellationToken = default)
    {
        using var call = new KubernetesApi.Deadline(Options.CallTimeout, _time, cancellationToken);
        DateTimeOffset now = NextWriteTime();
        try
        {
            try
            {
                await _api.PatchAsync<PartialObjectMetadata<V1Lease>>(Options.Namespace, Options.LeaseName, Renewal(now), null, call.Token).ConfigureAwait(false);
                return true;
            }
            catch (KubernetesApiException exception) when (exception.IsNotFound)
            {
                var lease = new V1Lease
                {
                    Metadata = new V1ObjectMeta
                    {
                        Name = Options.LeaseName,
                        Namespace = Options.Namespace,
                        Labels = Options.Labels is { Count: > 0 } labels ? new Dictionary<string, string>(labels, StringComparer.Ordinal) : null,
                    },
                    Spec = new V1LeaseSpec { HolderIdentity = Options.Holder, RenewTime = now, AcquireTime = now, LeaseDurationSeconds = _seconds },
                };
                // Created meanwhile by another renewal: the next one patches it.
                await _api.CreateIfAbsentAsync(lease, null, call.Token).ConfigureAwait(false);
                return true;
            }
        }
        catch (KubernetesApiException exception) when (exception.IsForbidden)
        {
            if (Interlocked.Exchange(ref _forbiddenSaid, 1) == 0)
            {
                _log.Warning($"The heartbeat lease {Options.Namespace}/{Options.LeaseName} cannot be written ({exception.Reason}): the right to write leases is missing.");
            }
            return false;
        }
        catch (OperationCanceledException exception) when (call.Passed)
        {
            // Not a cancellation: a caller that stops at one would end its heartbeat at the first slow answer.
            throw new KubernetesTransportException($"The heartbeat lease {Options.Namespace}/{Options.LeaseName} was not written within {Options.CallTimeout.TotalSeconds:0.###} s.",
                exception, timeout: true, whileReading: false);
        }
    }

    /// <summary>Renews the lease every <paramref name="interval"/> until <paramref name="cancellationToken"/> is cancelled; a failed renewal is logged and the next one tried.</summary>
    /// <param name="interval">The time between two renewals.</param>
    /// <param name="cancellationToken">Stops the heartbeat.</param>
    /// <returns>A task that completes once stopped.</returns>
    public async Task RunAsync(TimeSpan interval, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await BeatAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
            {
                _log.Warning($"The heartbeat lease {Options.Namespace}/{Options.LeaseName} could not be renewed; trying again in {interval.TotalSeconds:0.###} s.", exception);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            try
            {
                await Task.Delay(interval, _time, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary><c>{"spec":{"holderIdentity":…,"renewTime":…,"leaseDurationSeconds":…}}</c>.</summary>
    private KubernetesPatch Renewal(DateTimeOffset now)
    {
        var buffer = new ArrayBufferWriter<byte>(128 + Options.Holder.Length);
        var writer = new SimdJsonWriter(buffer);
        writer.WriteRaw("{\"spec\":{\"holderIdentity\":"u8);
        writer.WriteString(Options.Holder);
        writer.WriteRaw(",\"renewTime\":"u8);
        MicroTime.WriteJson(ref writer, new MicroTime(now));
        writer.WriteRaw(",\"leaseDurationSeconds\":"u8);
        writer.WriteNumber(_seconds);
        writer.WriteRaw("}}"u8);
        writer.Flush();
        return new KubernetesPatch(PatchType.Merge, buffer.WrittenMemory);
    }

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
}

/// <summary>
/// The heartbeat leases of a namespace, watched by their label (PLAN L3, from spdk-csi): which node renewed its lease
/// lately, as this process saw it change, on its own monotonic clock. The holder's <c>renewTime</c> is a change token,
/// never compared with this process's clock.
/// </summary>
/// <remarks>
/// <para>A lease found at the first list vouches for nothing until its node renews it: a node dead before this process
/// started leaves a lease that never changes.</para>
/// <para>A silence counts only the time this process was watching: while its own watch is down, it says nothing of any
/// node, and an API server out for ten minutes, during which no node could renew its lease either, silences none of
/// them. A connection that died without a word is found out after the client's pings
/// (<see cref="KubernetesApiOptions.KeepAlivePingDelay"/> and <see cref="KubernetesApiOptions.KeepAlivePingTimeout"/>, 45
/// s): until anything is heard from the watch, another node's renewal included, the last 45 s are not counted. On a
/// cluster where one node alone beats, its silence is therefore known 45 s late.</para>
/// </remarks>
public sealed class LeaseHeartbeatMonitor : IAsyncDisposable
{
    private readonly ResourceInformer<V1Lease> _informer;
    private readonly ConcurrentDictionary<string, Seen> _seen = new(StringComparer.Ordinal);
    private readonly IDisposable _subscription;

    /// <summary>The version last seen, and when it was, in time watched; <see langword="null"/> before a change.</summary>
    private readonly record struct Seen(string Version, TimeSpan? ChangedAt);

    /// <summary>Starts watching the heartbeat leases of a namespace.</summary>
    /// <param name="api">The client.</param>
    /// <param name="ns">The namespace of the leases.</param>
    /// <param name="labelSelector">The label every heartbeat lease carries: <c>example.com/heartbeat=node</c>.</param>
    public LeaseHeartbeatMonitor(KubernetesApi api, string ns, string labelSelector)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentException.ThrowIfNullOrEmpty(ns);
        ArgumentException.ThrowIfNullOrEmpty(labelSelector);
        _informer = api.Informer<V1Lease>(new InformerOptions { Namespace = ns, LabelSelector = labelSelector });
        _subscription = _informer.Subscribe(Observe);
    }

    /// <summary>Whether the first list has completed.</summary>
    public bool IsSynced => _informer.IsSynced;

    /// <summary>Waits until the first list has completed.</summary>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>A task that completes once synced.</returns>
    public Task WaitForSyncAsync(CancellationToken cancellationToken = default) => _informer.WaitForSyncAsync(cancellationToken);

    /// <summary>Whether the watch is open now. When it is not, no silence grows, and no renewal is seen: the nodes are as they were.</summary>
    public bool IsWatching => _informer.IsWatching;

    /// <summary>When this process last heard from the API server about these leases; <see langword="null"/> before.</summary>
    public DateTimeOffset? LastObservedAt => _informer.LastObservedAt;

    /// <summary>Whether the lease changed within <paramref name="maxAge"/> of watching, as this process saw it.</summary>
    /// <param name="lease">The lease's name.</param>
    /// <param name="maxAge">How recent the last change must be.</param>
    /// <returns>Whether the node vouches for itself.</returns>
    public bool Vouches(string lease, TimeSpan maxAge) => SilenceOf(lease) is { } silence && silence <= maxAge;

    /// <summary>How long this process has watched since it saw the lease change; <see langword="null"/> before a change was seen.</summary>
    /// <param name="lease">The lease's name.</param>
    /// <returns>The silence, or <see langword="null"/>.</returns>
    public TimeSpan? SilenceOf(string lease)
        => _seen.TryGetValue(lease, out Seen seen) && seen.ChangedAt is { } at ? _informer.SeenFor - at : null;

    /// <summary>The holder's last <c>renewTime</c>, as a change token; <see langword="null"/> when the lease is unknown.</summary>
    /// <param name="lease">The lease's name.</param>
    /// <returns>The renewal, or <see langword="null"/>.</returns>
    public DateTimeOffset? RenewalOf(string lease)
        => _informer.TryGet(_informer.Options.Namespace, lease, out V1Lease? value) ? value?.Spec?.RenewTime?.Value : null;

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        _subscription.Dispose();
        await _informer.DisposeAsync().ConfigureAwait(false);
    }

    private void Observe(in ResourceChange<V1Lease> change)
    {
        string name = change.Key.Name;
        if (change.Kind == ResourceChangeKind.Deleted)
        {
            _seen.TryRemove(name, out _);
            return;
        }
        string version = change.Current.Metadata?.ResourceVersion ?? "";
        TimeSpan now = _informer.SeenFor;
        // Found at the first list: known, not yet vouched for.
        _seen.AddOrUpdate(name,
            static (_, state) => new Seen(state.Version, state.Added ? null : state.Now),
            static (_, current, state) => current.Version == state.Version ? current : new Seen(state.Version, state.Now),
            (Version: version, Now: now, Added: change.Kind == ResourceChangeKind.Added));
    }
}
