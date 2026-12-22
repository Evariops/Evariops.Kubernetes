using System.Globalization;
using System.Text;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Internal;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Allocations.Tests;

/// <summary>The budgets of L2 (annex C): a watch event's reading and its distribution, a bookmark.</summary>
public sealed class WatchAllocationTests
{
    private static readonly string PodObject = """
        {"apiVersion":"v1","kind":"Pod","metadata":{"name":"web-0","namespace":"default","uid":"3f6c1d2e-5b7a-4c8d-9e0f-1a2b3c4d5e6f",
        "resourceVersion":"123456","generation":1,"creationTimestamp":"2026-12-19T10:00:00Z","labels":{"app":"web","tier":"front"}},
        "spec":{"containers":[{"name":"web","image":"registry.example/web:1.2.3"}],"nodeName":"node-1"},
        "status":{"phase":"Running","podIP":"10.0.0.12"}}
        """.ReplaceLineEndings("");

    private static readonly byte[] Modified = Encoding.UTF8.GetBytes("{\"type\":\"MODIFIED\",\"object\":" + PodObject + "}");

    private static readonly byte[] Bookmark = Encoding.UTF8.GetBytes(
        """{"type":"BOOKMARK","object":{"kind":"Pod","apiVersion":"v1","metadata":{"resourceVersion":"123999","creationTimestamp":null}}}""");

    [Fact]
    public void Reading_an_event_costs_its_object_alone()
    {
        var parser = new SimdJsonParser();
        byte[] podBytes = Encoding.UTF8.GetBytes(PodObject);
        long podOnly = Measure.Bytes(() => JsonCodec.Deserialize<V1Pod>(podBytes));
        long modified = Measure.Bytes(() => KubernetesApi.Decode<V1Pod>(parser, Modified));
        long overhead = modified - podOnly;
        Measure.Report($"MODIFIED V1Pod read: {modified} B = object {podOnly} + overhead {overhead}");
        Assert.InRange(overhead, 0, WatchBudgets.EventReadOverhead);
    }

    [Fact]
    public void Reading_a_bookmark_costs_its_version_alone()
    {
        var parser = new SimdJsonParser();
        long bytes = Measure.Bytes(() => KubernetesApi.Decode<V1Pod>(parser, Bookmark));
        Measure.Report($"BOOKMARK read: {bytes} B");
        Assert.InRange(bytes, 0, WatchBudgets.BookmarkRead);
    }

    [Fact]
    public void Distributing_an_event_allocates_nothing()
    {
        using var api = new KubernetesApi(new KubernetesApiOptions { Server = new Uri("https://api.invalid"), Handler = new StaticHandler([]), RateLimit = null });
        var informer = new InformerCore<V1Pod>(api, InformerOptions.Default, default);
        informer.AddIndex(new ResourceIndex<V1Pod>("node", ResourceIndexers.ByField<V1Pod>(static pod => pod.Spec?.NodeName)));
        int seen = 0;
        informer.Subscribe((in ResourceChange<V1Pod> _) => seen++);
        // One event per call, each newer than the last: an object per version, made before the measure.
        const int Count = 200 + Measure.Iterations;
        var events = new WatchEvent<V1Pod>[Count];
        var parser = new SimdJsonParser();
        for (int i = 0; i < Count; i++)
        {
            byte[] line = Encoding.UTF8.GetBytes("{\"type\":\"MODIFIED\",\"object\":" + PodObject.Replace("\"123456\"", "\"" + (200_000 + i).ToString(CultureInfo.InvariantCulture) + "\"", StringComparison.Ordinal) + "}");
            events[i] = KubernetesApi.Decode<V1Pod>(parser, line);
        }
        for (int i = 0; i < 200; i++)
        {
            informer.Apply(events[i], null);
        }
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 200; i < Count; i++)
        {
            informer.Apply(events[i], null);
        }
        long bytes = (GC.GetAllocatedBytesForCurrentThread() - before) / Measure.Iterations;
        Measure.Report($"MODIFIED distribution (cache, index, one subscriber): {bytes} B");
        Assert.Equal(Count, seen);
        Assert.InRange(bytes, 0, WatchBudgets.EventDistribution);

        // Past the events: a bookmark behind them would say that the history was rewritten.
        WatchEvent<V1Pod> bookmark = KubernetesApi.Decode<V1Pod>(parser, Encoding.UTF8.GetBytes(
            """{"type":"BOOKMARK","object":{"kind":"Pod","apiVersion":"v1","metadata":{"resourceVersion":"999999"}}}"""));
        long bookmarkBytes = Measure.Bytes(() => informer.Apply(bookmark, null));
        Measure.Report($"BOOKMARK distribution: {bookmarkBytes} B");
        Assert.Equal(0, bookmarkBytes);
    }
}

/// <summary>
/// Annex C, L2: measured on 2026-12-19 on net10.0 and net11.0. A MODIFIED event costs exactly its object; its
/// distribution, through the cache, an index and a subscriber, nothing; a bookmark costs the string of its version.
/// </summary>
internal static class WatchBudgets
{
    public const long EventReadOverhead = 0;
    public const long BookmarkRead = 40;
    public const long EventDistribution = 0;
}
