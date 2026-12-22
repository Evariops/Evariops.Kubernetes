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
        "k8s.client.informer.relists", "{list}", "Lists made again by the informers whose version the API server no longer knows, by resource.");

    // The informers that run, for the staleness gauge: time since each one last heard from the API server.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<IInformerHealth, byte> s_informers = new();

    internal static readonly ObservableGauge<double> InformerStaleness = Meter.CreateObservableGauge(
        "k8s.client.informer.staleness", Staleness, "s", "Time since each informer last heard from the API server (an event or a bookmark).");

    internal static readonly ObservableGauge<int> InformerUnreadable = Meter.CreateObservableGauge(
        "k8s.client.informer.unreadable", Unreadable, "{object}", "Objects that do not read as the type of their informer.");

    internal static void Track(IInformerHealth informer) => s_informers.TryAdd(informer, 0);

    internal static void Untrack(IInformerHealth informer) => s_informers.TryRemove(informer, out _);

    private static List<Measurement<double>> Staleness() => Measure(static i => i.SinceLastObserved?.TotalSeconds, Math.Max);

    private static List<Measurement<int>> Unreadable() => Measure<int>(static i => i.Unreadable, static (a, b) => a + b);

    // One measurement per resource: two informers of one (one per namespace, say) would otherwise give two series with the
    // same tags, which an exporter keeps one of, or refuses.
    private static List<Measurement<TValue>> Measure<TValue>(Func<IInformerHealth, TValue?> read, Func<TValue, TValue, TValue> combine)
        where TValue : struct
    {
        var resources = new Dictionary<string, TValue>(StringComparer.Ordinal);
        foreach (KeyValuePair<IInformerHealth, byte> pair in s_informers)
        {
            if (read(pair.Key) is { } value)
            {
                resources[pair.Key.Resource] = resources.TryGetValue(pair.Key.Resource, out TValue seen) ? combine(seen, value) : value;
            }
        }
        var measurements = new List<Measurement<TValue>>(resources.Count);
        foreach (KeyValuePair<string, TValue> resource in resources)
        {
            measurements.Add(new Measurement<TValue>(resource.Value, new KeyValuePair<string, object?>("k8s.resource", resource.Key)));
        }
        return measurements;
    }

    internal static readonly Counter<long> RequestRetries = Meter.CreateCounter<long>(
        "k8s.client.request.retries", "{retry}", "Requests sent again after a throttling, a server error or a lost connection.");
}

/// <summary>What the gauges read of an informer.</summary>
internal interface IInformerHealth
{
    string Resource { get; }

    TimeSpan? SinceLastObserved { get; }

    int Unreadable { get; }
}
