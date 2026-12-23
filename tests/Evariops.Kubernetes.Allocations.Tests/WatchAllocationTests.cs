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

    private static KubernetesApi Unreachable() => new(new KubernetesApiOptions { Server = new Uri("https://api.invalid"), Handler = new StaticHandler([]), RateLimit = null });

    /// <summary>Events each newer than the last, read before the measure: 200 to warm up, then those of a round.</summary>
    private static WatchEvent<V1Pod>[] Events(Func<int, (string Type, string Name, string Node)> each)
    {
        var events = new WatchEvent<V1Pod>[200 + Measure.Iterations];
        var parser = new SimdJsonParser();
        for (int i = 0; i < events.Length; i++)
        {
            (string type, string name, string node) = each(i);
            events[i] = KubernetesApi.Decode<V1Pod>(parser, Encoding.UTF8.GetBytes("{\"type\":\"" + type + "\",\"object\":" + PodObject
                .Replace("\"123456\"", "\"" + (200_000 + i).ToString(CultureInfo.InvariantCulture) + "\"", StringComparison.Ordinal)
                .Replace("web-0", name, StringComparison.Ordinal)
                .Replace("node-1", node, StringComparison.Ordinal) + "}"));
        }
        return events;
    }

    /// <summary>The bytes an informer with an index allocates for the events of a round, their objects not counted.</summary>
    private static long Distribute(InformerCore<V1Pod> informer, WatchEvent<V1Pod>[] events, int subscribers)
    {
        informer.AddIndex(new ResourceIndex<V1Pod>("node", ResourceIndexers.ByField<V1Pod>(static pod => pod.Spec?.NodeName)));
        int seen = 0;
        for (int i = 0; i < subscribers; i++)
        {
            informer.Subscribe((in ResourceChange<V1Pod> _) => seen++);
        }
        for (int i = 0; i < 200; i++)
        {
            informer.Apply(events[i], null);
        }
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 200; i < events.Length; i++)
        {
            informer.Apply(events[i], null);
        }
        long total = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(events.Length * subscribers, seen);
        return total;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void Distributing_an_event_allocates_nothing(int subscribers)
    {
        using KubernetesApi api = Unreachable();
        var informer = new InformerCore<V1Pod>(api, InformerOptions.Default, default);

        long total = Distribute(informer, Events(static _ => ("MODIFIED", "web-0", "node-1")), subscribers);

        Measure.Report($"MODIFIED distribution (cache, index, {subscribers} subscribers): {total} B in {Measure.Iterations} events");
        Assert.Equal(0, total);

        // Past the events: a bookmark behind them would say that the history was rewritten.
        WatchEvent<V1Pod> bookmark = KubernetesApi.Decode<V1Pod>(new SimdJsonParser(), Encoding.UTF8.GetBytes(
            """{"type":"BOOKMARK","object":{"kind":"Pod","apiVersion":"v1","metadata":{"resourceVersion":"999999"}}}"""));
        Measure.Nothing("BOOKMARK distribution", () => informer.Apply(bookmark, null));
    }

    [Fact]
    public void An_object_that_comes_goes_or_moves_costs_its_places_in_the_cache_and_the_index()
    {
        using KubernetesApi api = Unreachable();
        long added = Distribute(new InformerCore<V1Pod>(api, InformerOptions.Default, default), Events(static i => ("ADDED", "web-" + i, "node-" + i % 50)), 1) / Measure.Iterations;
        long back = Distribute(new InformerCore<V1Pod>(api, InformerOptions.Default, default), Events(static i => (i % 2 == 0 ? "ADDED" : "DELETED", "web-0", "node-1")), 1) / Measure.Iterations;
        long moved = Distribute(new InformerCore<V1Pod>(api, InformerOptions.Default, default), Events(static i => ("MODIFIED", "web-0", "node-" + i % 2)), 1) / Measure.Iterations;

        Measure.Report($"ADDED distribution, a key not seen: {added} B; ADDED then DELETED: {back} B; MODIFIED that moves in the index: {moved} B");
        Assert.InRange(added, 0, WatchBudgets.NewKey);
        Assert.InRange(back, 0, WatchBudgets.KeyBack);
        Assert.InRange(moved, 0, WatchBudgets.IndexMove);
    }
}

/// <summary>
/// Annex C, L2: measured on 2026-12-19 on net10.0 and net11.0. A MODIFIED event costs exactly its object; its
/// distribution, through the cache, an index and its subscribers, nothing; a bookmark costs the string of its version. An
/// object that comes, goes or changes its place in an index costs its entries (2026-12-22).
/// </summary>
internal static class WatchBudgets
{
    public const long EventReadOverhead = 0;
    public const long BookmarkRead = 40;
    public const long NewKey = 512;
    public const long KeyBack = 152;
    public const long IndexMove = 248;
}
