using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Evariops.Kubernetes.Diagnostics;

/// <summary>
/// The library's meter and activity source, both named <c>Evariops.Kubernetes</c> (PLAN §4.6). Spans are started only
/// when something listens (PLAN ALLOC-9).
/// </summary>
public static class KubernetesTelemetry
{
    /// <summary>The name of the meter and of the activity source.</summary>
    public const string Name = "Evariops.Kubernetes";

    /// <summary>The activity source.</summary>
    public static ActivitySource ActivitySource { get; } = new(Name);

    /// <summary>The meter.</summary>
    public static Meter Meter { get; } = new(Name);

    internal static readonly Histogram<double> RequestDuration = Meter.CreateHistogram<double>(
        "k8s.client.request.duration", "s", "Duration of the requests to the API server, by verb, resource and status.");

    internal static readonly Histogram<double> RateLimiterWait = Meter.CreateHistogram<double>(
        "k8s.client.rate_limiter.duration", "s", "Time the requests waited in the client's rate limiter.");

    internal static readonly Counter<long> WatchEvents = Meter.CreateCounter<long>(
        "k8s.client.watch.events", "{event}", "Events received by the watches, by resource and type.");

    internal static readonly Counter<long> InformerRelists = Meter.CreateCounter<long>(
        "k8s.client.informer.relists", "{list}", "Lists made again by the informers after a 410, by resource.");

    internal static readonly Counter<long> RequestRetries = Meter.CreateCounter<long>(
        "k8s.client.request.retries", "{retry}", "Requests sent again after a throttling, a server error or a lost connection.");
}
