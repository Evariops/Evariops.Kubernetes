using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Client.Tests.Watch;

/// <summary>The informer against the fake API server, on the system clock (a manual clock's AutoAdvance would fire the watchdog at once).</summary>
public sealed class InformerTests : IDisposable
{
    private readonly FakeApiServer _server = new() { BookmarkInterval = null };
    private readonly KubernetesApi _api;

    public InformerTests() => _api = _server.CreateClient(o => o with { RequestTimeout = TimeSpan.FromSeconds(10), TimeProvider = TimeProvider.System });

    public void Dispose()
    {
        _api.Dispose();
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static V1ConfigMap Map(string name, Dictionary<string, string>? labels = null, string value = "v")
        => new() { Metadata = new V1ObjectMeta { Name = name, Namespace = "default", Labels = labels }, Data = new() { ["k"] = value } };

    internal static async Task Eventually(Func<bool> condition, string what)
    {
        for (int i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.True(condition(), what);
    }

    [Theory]
    [InlineData(InformerListMode.Streamed)]
    [InlineData(InformerListMode.Paginated)]
    public async Task It_syncs_then_follows_every_change(InformerListMode mode)
    {
        _server.Seed(Map("a"));
        _server.Seed(Map("b"));
        await using ResourceInformer<V1ConfigMap> informer = _api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "default", ListMode = mode, PageSize = 1 });
        await informer.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(2, informer.Count);
        Assert.True(informer.TryGet("default", "a", out V1ConfigMap? a));
        Assert.Equal("v", a.Data!["k"]);
        Assert.NotNull(informer.LastObservedAt);

        var changes = new ConcurrentQueue<string>();
        using IDisposable subscription = informer.Subscribe((in ResourceChange<V1ConfigMap> change)
            => changes.Enqueue($"{change.Kind} {change.Key.Name} {change.Previous?.Data?["k"]}>{change.Current.Data?["k"]}"));
        await Eventually(() => changes.Count == 2, "the late subscriber gets what the cache holds");

        await _api.CreateAsync(Map("c"), cancellationToken: Ct);
        await _api.PatchAsync<V1ConfigMap>("default", "a", KubernetesPatch.FromJson(PatchType.Merge, """{"data":{"k":"w"}}"""), cancellationToken: Ct);
        await _api.DeleteAsync<V1ConfigMap>("default", "b", cancellationToken: Ct);
        await Eventually(() => changes.Count == 5, "three changes");
        string[] all = [.. changes];
        Assert.Equal(["Added c >v", "Updated a v>w", "Deleted b >v"], all[2..]);
        Assert.Equal(2, informer.Count);
        Assert.Equal(_server.ResourceVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), informer.ResourceVersion);
    }

    [Fact]
    public async Task A_relist_that_finds_nothing_new_tells_nothing()
    {
        _server.Seed(Map("a"));
        await using ResourceInformer<V1ConfigMap> informer = _api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "default" });
        await informer.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        int changes = 0;
        using IDisposable subscription = informer.Subscribe((in ResourceChange<V1ConfigMap> _) => Interlocked.Increment(ref changes));
        Assert.Equal(1, changes);
        await Eventually(() => _server.ActiveWatches == 1, "watching");
        _server.SendWatchError(); // 410: list again; the same objects at the same versions are no change
        await Eventually(() => _server.ActiveWatches == 1, "watching again");
        await _api.CreateAsync(Map("b"), cancellationToken: Ct);
        await Eventually(() => changes == 2, "the next real change");
        Assert.Equal(2, changes);
    }

    [Fact]
    public async Task A_deletion_missed_during_a_gap_is_found_with_the_last_state()
    {
        _server.Seed(Map("a", value: "last"));
        _server.Seed(Map("b"));
        await using ResourceInformer<V1ConfigMap> informer = _api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "default" });
        await informer.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var deleted = new ConcurrentQueue<ResourceChange<V1ConfigMap>>();
        using IDisposable subscription = informer.Subscribe((in ResourceChange<V1ConfigMap> change) =>
        {
            if (change.Kind == ResourceChangeKind.Deleted)
            {
                deleted.Enqueue(change);
            }
        });
        await Eventually(() => _server.ActiveWatches == 1, "watching");
        // The gap: the watch drops, the object goes, and the history is compacted, so the watch cannot resume.
        _server.Compact();
        using (var other = _server.CreateClient())
        {
            _server.BreakWatches();
            await other.DeleteAsync<V1ConfigMap>("default", "a", cancellationToken: Ct);
            _server.Compact();
        }
        await Eventually(() => deleted.Count == 1, "the missed deletion");
        Assert.True(deleted.TryPeek(out ResourceChange<V1ConfigMap> change));
        Assert.Equal("a", change.Key.Name);
        Assert.Equal("last", change.Current.Data?["k"]);
        Assert.False(informer.TryGet("default", "a", out _));
        Assert.True(informer.TryGet("default", "b", out _));
    }

    [Fact]
    public async Task A_subscriber_that_throws_harms_no_other()
    {
        await using ResourceInformer<V1ConfigMap> informer = _api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "default" });
        await informer.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        int seen = 0;
        using IDisposable bad = informer.Subscribe((in ResourceChange<V1ConfigMap> _) => throw new InvalidOperationException("boom"));
        using IDisposable good = informer.Subscribe((in ResourceChange<V1ConfigMap> _) => Interlocked.Increment(ref seen));
        await _api.CreateAsync(Map("a"), cancellationToken: Ct);
        await _api.CreateAsync(Map("b"), cancellationToken: Ct);
        await Eventually(() => seen == 2 && informer.Count == 2, "the good subscriber and the cache go on");
    }

    [Fact]
    public async Task Indexes_follow_the_objects()
    {
        _server.Seed(Map("a", new() { ["tier"] = "web" }));
        await using ResourceInformer<V1ConfigMap> informer = _api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "default" });
        await informer.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        informer.AddIndex("tier", ResourceIndexers.ByLabel<V1ConfigMap>("tier"));
        Assert.Single(informer.GetByIndex("tier", "web"));
        await _api.CreateAsync(Map("b", new() { ["tier"] = "web" }), cancellationToken: Ct);
        await _api.PatchAsync<V1ConfigMap>("default", "a", KubernetesPatch.FromJson(PatchType.Merge, """{"metadata":{"labels":{"tier":"db"}}}"""), cancellationToken: Ct);
        await Eventually(() => informer.GetByIndex("tier", "db").Count == 1, "a moved to db");
        Assert.Equal("b", Assert.Single(informer.GetByIndex("tier", "web")).Metadata!.Name);
        await _api.DeleteAsync<V1ConfigMap>("default", "b", cancellationToken: Ct);
        await Eventually(() => informer.GetByIndex("tier", "web").Count == 0, "b gone from the index");
        Assert.Throws<KeyNotFoundException>(() => informer.GetByIndex("nope", "x"));
    }

    [Fact]
    public async Task One_watch_per_scope_and_selector_shared_until_the_last_release()
    {
        ResourceInformer<V1ConfigMap> first = _api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "default", LabelSelector = "app=x" });
        ResourceInformer<V1ConfigMap> second = _api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "default", LabelSelector = "app=x" });
        ResourceInformer<V1ConfigMap> other = _api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "default", LabelSelector = "app=y" });
        Assert.Same(first, second);
        Assert.NotSame(first, other);
        await Eventually(() => _server.ActiveWatches == 2, "two watches");
        await first.DisposeAsync();
        await Task.Delay(100, Ct);
        Assert.Equal(2, _server.ActiveWatches);
        await second.DisposeAsync();
        await Eventually(() => _server.ActiveWatches == 1, "the shared one stopped with its last holder");
        await other.DisposeAsync();
        await Eventually(() => _server.ActiveWatches == 0, "none left");
        Assert.NotSame(first, _api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "default", LabelSelector = "app=x" }));
    }

    [Fact]
    public async Task Managed_fields_are_dropped_unless_kept()
    {
        await _api.ApplyAsync(Map("a"), fieldManager: "tests", cancellationToken: Ct); // the server records who manages what
        await using ResourceInformer<V1ConfigMap> lean = _api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "default" });
        await using ResourceInformer<V1ConfigMap> full = _api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "default", KeepManagedFields = true });
        await lean.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await full.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.True(lean.TryGet("default", "a", out V1ConfigMap? withoutFields));
        Assert.Null(withoutFields.Metadata!.ManagedFields);
        Assert.True(full.TryGet("default", "a", out V1ConfigMap? withFields));
        Assert.NotNull(withFields.Metadata!.ManagedFields);
    }

    [Fact]
    public async Task An_optional_resource_that_is_not_served_stops_the_informer()
    {
        await using ResourceInformer<Unserved> informer = _api.Informer<Unserved>(new InformerOptions { Optional = true });
        await Assert.ThrowsAsync<InvalidOperationException>(() => informer.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.True(informer.IsUnavailable);
    }

    [Fact]
    public async Task A_disposed_client_stops_its_informers()
    {
        KubernetesApi api = _server.CreateClient(o => o with { TimeProvider = TimeProvider.System });
        ResourceInformer<V1ConfigMap> informer = api.Informer<V1ConfigMap>();
        await informer.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await Eventually(() => _server.ActiveWatches == 1, "watching");
        api.Dispose();
        await Eventually(() => _server.ActiveWatches == 0, "stopped with its client");
    }

    [Fact]
    public async Task A_cluster_scoped_resource_takes_no_namespace()
        => Assert.Throws<ArgumentException>(() => _api.Informer<V1Namespace>(new InformerOptions { Namespace = "default" }));

    [Fact]
    public void A_spec_change_is_one_a_controller_acts_on()
    {
        V1ConfigMap before = Map("a", new() { ["x"] = "1" });
        before.Metadata!.Generation = 1;
        V1ConfigMap statusOnly = Map("a", new() { ["x"] = "1" }, value: "other");
        statusOnly.Metadata!.Generation = 1;
        V1ConfigMap relabelled = Map("a", new() { ["x"] = "2" });
        relabelled.Metadata!.Generation = 1;
        V1ConfigMap deleting = Map("a", new() { ["x"] = "1" });
        deleting.Metadata!.Generation = 1;
        deleting.Metadata.DeletionTimestamp = new KubeTime(DateTimeOffset.UnixEpoch);
        var key = new ResourceKey("default", "a");
        Assert.False(ResourcePredicates.IsSpecChange(new ResourceChange<V1ConfigMap>(ResourceChangeKind.Updated, key, before, statusOnly, false)));
        Assert.True(ResourcePredicates.IsSpecChange(new ResourceChange<V1ConfigMap>(ResourceChangeKind.Updated, key, before, relabelled, false)));
        Assert.True(ResourcePredicates.IsSpecChange(new ResourceChange<V1ConfigMap>(ResourceChangeKind.Updated, key, before, deleting, false)));
        Assert.True(ResourcePredicates.IsSpecChange(new ResourceChange<V1ConfigMap>(ResourceChangeKind.Added, key, null, before, false)));
    }
}

/// <summary>A resource the fake does not serve: a CRD that is not installed.</summary>
[KubernetesResource(Group = "absent.evariops.io", Version = "v1", Plural = "unserveds")]
public sealed partial class Unserved : CustomResource<Models.GadgetSpec, Models.GadgetStatus>;

/// <summary>
/// The informer against a scripted API server: one list answer, then exactly the watch lines given, for the cases a
/// real server and the fake do not produce on demand.
/// </summary>
public sealed class ScriptedInformerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Line(string type, string name, string version, string? uid = "u1", string value = "v")
        => "{\"type\":\"" + type + "\",\"object\":{\"apiVersion\":\"v1\",\"kind\":\"ConfigMap\",\"metadata\":{\"name\":\"" + name
            + "\",\"namespace\":\"default\",\"uid\":\"" + uid + "\",\"resourceVersion\":\"" + version + "\"},\"data\":{\"k\":\"" + value + "\"}}}";

    [Fact]
    public async Task An_older_event_and_an_old_incarnation_s_deletion_change_nothing()
    {
        var server = new ScriptedServer(
            list: """{"apiVersion":"v1","kind":"ConfigMapList","metadata":{"resourceVersion":"10"},"items":[{"metadata":{"name":"a","namespace":"default","uid":"u2","resourceVersion":"10"},"data":{"k":"new"}}]}""",
            watch: [Line("MODIFIED", "a", "5", "u2", "old"), Line("DELETED", "a", "11", "u1", "x"), Line("ADDED", "b", "12")]);
        using KubernetesApi api = server.Client();
        await using ResourceInformer<V1ConfigMap> informer = api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "default", ListMode = InformerListMode.Paginated });
        await informer.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await InformerTests.Eventually(() => informer.TryGet("default", "b", out _), "the stream read to its end");
        Assert.True(informer.TryGet("default", "a", out V1ConfigMap? a));
        Assert.Equal("new", a.Data!["k"]);
        Assert.Equal("12", informer.ResourceVersion);
    }

    [Fact]
    public async Task A_refused_streamed_list_falls_back_to_pages()
    {
        var server = new ScriptedServer(
            list: """{"apiVersion":"v1","kind":"ConfigMapList","metadata":{"resourceVersion":"10"},"items":[{"metadata":{"name":"a","namespace":"default","uid":"u1","resourceVersion":"10"}}]}""",
            watch: [], refuseStreamedList: true);
        using KubernetesApi api = server.Client();
        await using ResourceInformer<V1ConfigMap> informer = api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "default" });
        await informer.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(1, informer.Count);
        Assert.Contains(server.Requests, r => r.Contains("sendInitialEvents=true", StringComparison.Ordinal));
        Assert.Contains(server.Requests, r => !r.Contains("watch=1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_silent_watch_is_resumed_from_the_last_version()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var server = new ScriptedServer(
            list: """{"apiVersion":"v1","kind":"ConfigMapList","metadata":{"resourceVersion":"10"},"items":[]}""",
            watch: [Line("ADDED", "a", "11")]);
        using KubernetesApi api = server.Client(clock);
        await using ResourceInformer<V1ConfigMap> informer = api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "default", ListMode = InformerListMode.Paginated });
        await informer.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await InformerTests.Eventually(() => informer.Count == 1, "the first watch's event");
        Assert.Equal(1, server.Watches);
        clock.Advance(TimeSpan.FromMinutes(3)); // three bookmark intervals without a byte
        await InformerTests.Eventually(() => server.Watches == 2, "a second watch");
        Assert.EndsWith("resourceVersion=11&allowWatchBookmarks=true", server.LastWatch[..server.LastWatch.IndexOf("&timeoutSeconds", StringComparison.Ordinal)], StringComparison.Ordinal);
        Assert.Equal(1, server.Lists);
    }

    /// <summary>One list answer; each watch sends the lines, then stays open, silent, until the client leaves.</summary>
    private sealed class ScriptedServer(string list, string[] watch, bool refuseStreamedList = false) : HttpMessageHandler
    {
        private int _watches;
        private int _lists;

        public ConcurrentQueue<string> Requests { get; } = new();

        public int Watches => _watches;

        public int Lists => _lists;

        public string LastWatch { get; private set; } = "";

        public KubernetesApi Client(TimeProvider? time = null) => new(new KubernetesApiOptions
        {
            Server = new Uri("https://scripted.invalid"),
            Handler = this,
            RateLimit = null,
            TimeProvider = time ?? TimeProvider.System,
            RequestTimeout = Timeout.InfiniteTimeSpan,
        });

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string query = request.RequestUri!.Query;
            Requests.Enqueue(query);
            if (query.Contains("sendInitialEvents=true", StringComparison.Ordinal) && refuseStreamedList)
            {
                return Task.FromResult(Json(HttpStatusCode.UnprocessableEntity, """{"kind":"Status","apiVersion":"v1","status":"Failure","reason":"Invalid","code":422}"""));
            }
            if (!query.Contains("watch=1", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _lists);
                return Task.FromResult(Json(HttpStatusCode.OK, list));
            }
            Interlocked.Increment(ref _watches);
            LastWatch = query;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new OpenStream(string.Concat(watch.Select(l => l + "\n")))) };
            return Task.FromResult(response);
        }

        private static HttpResponseMessage Json(HttpStatusCode code, string body)
            => new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    /// <summary>Its bytes, then silence until the reader gives up.</summary>
    private sealed class OpenStream(string text) : Stream
    {
        private readonly byte[] _bytes = Encoding.UTF8.GetBytes(text);
        private int _offset;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset < _bytes.Length)
            {
                int count = Math.Min(buffer.Length, _bytes.Length - _offset);
                _bytes.AsMemory(_offset, count).CopyTo(buffer);
                _offset += count;
                return count;
            }
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
