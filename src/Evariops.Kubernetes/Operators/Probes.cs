using System.Globalization;
using System.Net;

namespace Evariops.Kubernetes.Operators;

/// <summary>What a probe found.</summary>
public enum ProbeStatus
{
    /// <summary>All is well.</summary>
    Healthy,

    /// <summary>It works, late or slow: worth a look, not a restart nor a removal from service.</summary>
    Degraded,

    /// <summary>It does not work: on liveness the pod restarts, on readiness it leaves the service.</summary>
    Unhealthy,
}

/// <summary>What a probe found, and why.</summary>
/// <param name="Status">The status.</param>
/// <param name="Description">Why, for a person.</param>
public readonly record struct ProbeResult(ProbeStatus Status, string Description);

/// <summary>
/// A check of the engine (PLAN L4), which <c>Evariops.Kubernetes.Hosting</c> exposes (L7). A liveness probe says whether
/// restarting the process would help; a readiness probe, whether it can do its work now.
/// </summary>
public interface IProbe
{
    /// <summary>The probe's name: <c>gadgets-queue</c>.</summary>
    string Name { get; }

    /// <summary>Checks.</summary>
    /// <param name="cancellationToken">Gives up the check.</param>
    /// <returns>What the probe found.</returns>
    ValueTask<ProbeResult> CheckAsync(CancellationToken cancellationToken = default);
}

/// <summary>The probes of the engine.</summary>
public static class Probes
{
    /// <summary>
    /// A liveness probe of a work queue: unhealthy when a pass stays in flight past <paramref name="stuckAfter"/>, a
    /// worker stuck that only a restart frees; degraded when a key waits past <paramref name="backlogAfter"/>, a backlog
    /// that a restart would not drain.
    /// </summary>
    /// <typeparam name="TKey">The queue's key.</typeparam>
    /// <param name="name">The probe's name.</param>
    /// <param name="queue">The queue.</param>
    /// <param name="stuckAfter">How long a pass may stay in flight: longer than its own timeout.</param>
    /// <param name="backlogAfter">How long a key may wait before the probe says so; 5 minutes by default.</param>
    /// <returns>The probe.</returns>
    public static IProbe Queue<TKey>(string name, WorkQueue<TKey> queue, TimeSpan stuckAfter, TimeSpan? backlogAfter = null)
        where TKey : notnull, IEquatable<TKey>
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(queue);
        TimeSpan backlog = backlogAfter ?? TimeSpan.FromMinutes(5);
        return new DelegateProbe(name, _ =>
        {
            TimeSpan inFlight = queue.OldestInFlight;
            if (inFlight > stuckAfter)
            {
                return new(new ProbeResult(ProbeStatus.Unhealthy, $"A pass has been in flight for {Seconds(inFlight)}, past {Seconds(stuckAfter)}."));
            }
            TimeSpan waiting = queue.OldestWaiting;
            return new(waiting > backlog
                ? new ProbeResult(ProbeStatus.Degraded, $"{queue.Depth} keys wait, the oldest for {Seconds(waiting)}.")
                : new ProbeResult(ProbeStatus.Healthy, $"{queue.Depth} keys wait, {queue.InFlight} in flight."));
        });
    }

    /// <summary>
    /// A readiness probe of an informer: unhealthy until it has synced, unless its resource is optional and not there.
    /// Degraded once synced when its resource is not served any more, when it has observed nothing (no event, no
    /// bookmark, which the API server sends about every minute) for <paramref name="staleAfter"/>, or when objects do not
    /// read: the cache is late or partial, and taking the pod out of its Service would only take its webhooks with it, on
    /// every replica at once.
    /// </summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="name">The probe's name.</param>
    /// <param name="informer">The informer, or <see langword="null"/> while it is not started.</param>
    /// <param name="staleAfter">How long the informer may observe nothing; 5 minutes by default.</param>
    /// <param name="time">The clock; the system's by default.</param>
    /// <returns>The probe.</returns>
    public static IProbe Informer<T>(string name, Func<ResourceInformer<T>?> informer, TimeSpan? staleAfter = null, TimeProvider? time = null)
        where T : class, IKubernetesResource<T>
        => Informer(name, informer, staleAfter, time, null);

    /// <summary>The probe of an informer, degraded too by what <paramref name="fault"/> says beside it.</summary>
    internal static IProbe Informer<T>(string name, Func<ResourceInformer<T>?> informer, TimeSpan? staleAfter, TimeProvider? time, Func<string?>? fault)
        where T : class, IKubernetesResource<T>
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(informer);
        TimeSpan stale = staleAfter ?? TimeSpan.FromMinutes(5);
        TimeProvider clock = time ?? TimeProvider.System;
        return new DelegateProbe(name, _ =>
        {
            if (informer() is not { } current)
            {
                return new(new ProbeResult(ProbeStatus.Unhealthy, $"The informer of {T.Descriptor} is not started."));
            }
            // Two informers of a kind, one per namespace, have probes of the same name.
            string where = string.IsNullOrEmpty(current.Options.Namespace) ? "" : " in " + current.Options.Namespace;
            if (current.IsUnavailable)
            {
                return new(new ProbeResult(current.IsSynced || current.Options.Optional ? ProbeStatus.Degraded : ProbeStatus.Unhealthy,
                    $"{T.Descriptor} is refused or not served by the API server{(current.IsSynced ? $": {current.Count} cached, no longer kept up to date" : "")}."));
            }
            if (!current.IsSynced)
            {
                return new(new ProbeResult(ProbeStatus.Unhealthy, $"The informer of {T.Descriptor} has not synced."));
            }
            if (current.LastObservedAt is { } observed && clock.GetUtcNow() - observed is var silence && silence > stale)
            {
                return new(new ProbeResult(ProbeStatus.Degraded, $"The watch of {T.Descriptor} has been silent for {Seconds(silence)}."));
            }
            if (current.Unreadable is { Count: > 0 } unreadable)
            {
                return new(new ProbeResult(ProbeStatus.Degraded, $"{unreadable.Count} {T.Descriptor.Plural} do not read ({unreadable[0].Key}: {unreadable[0].Reason}); {current.Count} cached."));
            }
            if (fault?.Invoke() is { } said)
            {
                return new(new ProbeResult(ProbeStatus.Degraded, $"{current.Count} {T.Descriptor.Plural} cached{where}; {said}."));
            }
            return new(new ProbeResult(ProbeStatus.Healthy, $"{current.Count} {T.Descriptor.Plural} cached{where}."));
        });
    }

    /// <summary>
    /// A readiness probe of the API server: its <c>/readyz</c>, which any identity may read, asked at most each
    /// <paramref name="cacheFor"/>, in one try of 800 ms outside the client's rate limit, so that it answers within the
    /// second a kubelet waits. Unhealthy until the API server answered once; degraded when it no longer does: a pod out
    /// of its Service takes its admission webhooks with it, and they would refuse the writes of the whole cluster while
    /// the pod can still answer them. Never a liveness probe: an API server down would restart every replica, which helps
    /// nothing.
    /// </summary>
    /// <param name="name">The probe's name.</param>
    /// <param name="api">The client.</param>
    /// <param name="cacheFor">How long an answer stands; 10 seconds by default.</param>
    /// <returns>The probe.</returns>
    public static IProbe ApiServer(string name, KubernetesApi api, TimeSpan? cacheFor = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(api);
        return new ApiServerProbe(name, api, cacheFor ?? TimeSpan.FromSeconds(10));
    }

    private static string Seconds(TimeSpan span) => span.TotalSeconds.ToString("0", CultureInfo.InvariantCulture) + " s";

    private sealed class DelegateProbe(string name, Func<CancellationToken, ValueTask<ProbeResult>> check) : IProbe
    {
        public string Name => name;

        public ValueTask<ProbeResult> CheckAsync(CancellationToken cancellationToken = default) => check(cancellationToken);
    }

    private sealed class ApiServerProbe(string name, KubernetesApi api, TimeSpan cacheFor) : IProbe
    {
        private static readonly TimeSpan Patience = TimeSpan.FromMilliseconds(800);

        // The connections of the client, and nothing of what makes its requests wait.
        private readonly KubernetesApi _probing = api.With(static options => options with { RateLimit = null, ReadRetries = 0, RequestTimeout = Patience });
        private readonly SemaphoreSlim _gate = new(1, 1);
        private ProbeResult _last;
        private long? _askedAt;
        private bool _reached;

        public string Name => name;

        public async ValueTask<ProbeResult> CheckAsync(CancellationToken cancellationToken = default)
        {
            TimeProvider time = api.Options.TimeProvider;
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_askedAt is { } at && time.GetElapsedTime(at) < cacheFor)
                {
                    return _last;
                }
                string? fault;
                try
                {
                    HttpStatusCode status = await _probing.ReadyzAsync(cancellationToken).ConfigureAwait(false);
                    fault = status == HttpStatusCode.OK ? null : $"The API server answers {(int)status} on /readyz.";
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
                {
                    fault = $"The API server cannot be reached: {exception.Message}";
                }
                _reached |= fault is null;
                _last = fault is null
                    ? new ProbeResult(ProbeStatus.Healthy, "The API server is ready.")
                    : new ProbeResult(_reached ? ProbeStatus.Degraded : ProbeStatus.Unhealthy, fault);
                _askedAt = time.GetTimestamp();
                return _last;
            }
            finally
            {
                _gate.Release();
            }
        }
    }
}
