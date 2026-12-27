using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using Evariops.Kubernetes.Diagnostics;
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
        await Wait.Until(() => changes.Count == 2, "the late subscriber gets what the cache holds");

        await _api.CreateAsync(Map("c"), cancellationToken: Ct);
        await _api.PatchAsync<V1ConfigMap>("default", "a", KubernetesPatch.FromJson(PatchType.Merge, """{"data":{"k":"w"}}"""), cancellationToken: Ct);
        await _api.DeleteAsync<V1ConfigMap>("default", "b", cancellationToken: Ct);
        await Wait.Until(() => changes.Count == 5, "three changes");
        string[] all = [.. changes];
        Assert.Equal(["Added c >v", "Updated a v>w", "Deleted b >v"], all[2..]);
        Assert.Equal(2, informer.Count);
        await Wait.Until(() => informer.ResourceVersion == _server.ResourceVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), "the version of the last change");
    }

    // kubectl apply writes the whole Secret there: metadata alone would have cached its values.
    [Theory]
    [InlineData(InformerListMode.Streamed)]
    [InlineData(InformerListMode.Paginated)]
    public async Task A_cache_of_metadata_holds_no_value_of_a_secret(InformerListMode mode)
    {
        _server.Seed(new V1Secret
        {
            Metadata = new V1ObjectMeta
            {
                Name = "a",
                Namespace = "default",
                Annotations = new() { ["kubectl.kubernetes.io/last-applied-configuration"] = """{"data":{"password":"aHVudGVyMg=="}}""", ["team"] = "shop" },
            },
            Data = new() { ["password"] = "hunter2"u8.ToArray() },
        });
        await using ResourceInformer<PartialObjectMetadata<V1Secret>> informer = _api.Informer<PartialObjectMetadata<V1Secret>>(new InformerOptions { Namespace = "default", ListMode = mode });
        await informer.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.True(informer.TryGet("default", "a", out PartialObjectMetadata<V1Secret>? secret));
        Assert.Equal(new KeyValuePair<string, string>("team", "shop"), Assert.Single(secret.Metadata!.Annotations!));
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
        await Wait.Until(() => _server.ActiveWatches == 1, "watching");
        _server.SendWatchError(); // 410: list again; the same objects at the same versions are no change
        await Wait.Until(() => _server.ActiveWatches == 1, "watching again");
        await _api.CreateAsync(Map("b"), cancellationToken: Ct);
        await Wait.Until(() => changes == 2, "the next real change");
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
        await Wait.Until(() => _server.ActiveWatches == 1, "watching");
        // The gap: the watch drops, the object goes, and the history is compacted, so the watch cannot resume.
        _server.Compact();
        using (var other = _server.CreateClient())
        {
            _server.BreakWatches();
            await other.DeleteAsync<V1ConfigMap>("default", "a", cancellationToken: Ct);
            _server.Compact();
        }
        await Wait.Until(() => deleted.Count == 1, "the missed deletion");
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
        await Wait.Until(() => seen == 2 && informer.Count == 2, "the good subscriber and the cache go on");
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
        await Wait.Until(() => informer.GetByIndex("tier", "db").Count == 1, "a moved to db");
        Assert.Equal("b", Assert.Single(informer.GetByIndex("tier", "web")).Metadata!.Name);
        await _api.DeleteAsync<V1ConfigMap>("default", "b", cancellationToken: Ct);
        await Wait.Until(() => informer.GetByIndex("tier", "web").Count == 0, "b gone from the index");
        Assert.Throws<KeyNotFoundException>(() => informer.GetByIndex("nope", "x"));
    }

    [Fact]
    public async Task One_watch_per_scope_and_selector_shared_until_the_last_release()
    {
        ResourceInformer<V1ConfigMap> first = _api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "default", LabelSelector = "app=x" });
        ResourceInformer<V1ConfigMap> second = _api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "default", LabelSelector = "app=x" });
        ResourceInformer<V1ConfigMap> other = _api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "default", LabelSelector = "app=y" });
        await Wait.Until(() => _server.ActiveWatches == 2, "two watches");
        await second.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        // Released twice by its holder: the other one's share is not touched.
        await first.DisposeAsync();
        await first.DisposeAsync();
        _server.Seed(Map("c", new() { ["app"] = "x" }));
        await Wait.Until(() => second.Count == 1, "the watch they shared still tells");
        Assert.Equal(2, _server.ActiveWatches);
        Assert.False(first.IsSynced);
        Assert.True(second.IsSynced);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => first.WaitForSyncAsync(Ct));
        Assert.Throws<ObjectDisposedException>(() => first.Subscribe((in ResourceChange<V1ConfigMap> _) => { }));
        await second.DisposeAsync();
        await Wait.Until(() => _server.ActiveWatches == 1, "the shared one stopped with its last holder");
        await other.DisposeAsync();
        await Wait.Until(() => _server.ActiveWatches == 0, "none left");
        await using ResourceInformer<V1ConfigMap> again = _api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "default", LabelSelector = "app=x" });
        await again.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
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
    public async Task The_holders_of_a_watch_have_their_own_subscriptions_and_indexes()
    {
        _server.Seed(Map("a", new() { ["tier"] = "web" }));
        var options = new InformerOptions { Namespace = "default" };
        ResourceInformer<V1ConfigMap> first = _api.Informer<V1ConfigMap>(options);
        await using ResourceInformer<V1ConfigMap> second = _api.Informer<V1ConfigMap>(options);
        await second.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        int seenByFirst = 0;
        int seenBySecond = 0;
        first.Subscribe((in ResourceChange<V1ConfigMap> _) => Interlocked.Increment(ref seenByFirst));
        second.Subscribe((in ResourceChange<V1ConfigMap> _) => Interlocked.Increment(ref seenBySecond));
        // The same name, two indexes.
        first.AddIndex("by", ResourceIndexers.ByLabel<V1ConfigMap>("tier"));
        second.AddIndex("by", ResourceIndexers.ByField<V1ConfigMap>(static map => map.Metadata!.Name));
        Assert.Single(first.GetByIndex("by", "web"));
        Assert.Empty(second.GetByIndex("by", "web"));
        Assert.Single(second.GetByIndex("by", "a"));

        await first.DisposeAsync();
        await _api.CreateAsync(Map("b"), cancellationToken: Ct);
        await Wait.Until(() => seenBySecond == 2, "the second one still hears");
        Assert.Equal(1, seenByFirst);
        Assert.Single(second.GetByIndex("by", "b"));
    }

    [Fact]
    public async Task Informers_shared_and_released_at_once_always_run()
    {
        var options = new InformerOptions { Namespace = "default" };
        _server.Seed(Map("a"));
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            for (int i = 0; i < 50; i++)
            {
                await using ResourceInformer<V1ConfigMap> informer = _api.Informer<V1ConfigMap>(options);
                await informer.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct);
                Assert.True(informer.TryGet("default", "a", out V1ConfigMap? _));
            }
        }, Ct)));
        await Wait.Until(() => _server.ActiveWatches == 0, "none left");
    }

    [Fact]
    public async Task A_resource_read_as_two_types_has_two_informers()
    {
        _server.Seed(new V1Pod { Metadata = new V1ObjectMeta { Name = "p", Namespace = "default" }, Spec = new V1PodSpec { NodeName = "n", Containers = [] } });
        var options = new InformerOptions { Namespace = "default" };
        await using ResourceInformer<V1Pod> pods = _api.Informer<V1Pod>(options);
        await using ResourceInformer<PodPlacement> placements = _api.Informer<PodPlacement>(options);
        await pods.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await placements.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.True(placements.TryGet("default", "p", out PodPlacement? placement));
        Assert.Equal("n", placement.Spec!.NodeName);
    }

    [Theory]
    [InlineData(InformerListMode.Streamed)]
    [InlineData(InformerListMode.Paginated)]
    public async Task A_watch_whose_connection_is_cut_resumes_without_listing_again(InformerListMode mode)
    {
        var asked = new Asked(_server);
        using KubernetesApi api = _server.CreateClient(o => o with { TimeProvider = TimeProvider.System, Handler = asked, ReadRetries = 0 });
        await using ResourceInformer<V1ConfigMap> informer = api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "default", ListMode = mode });
        await informer.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        for (int i = 0; i < 5; i++)
        {
            await Wait.Until(() => _server.ActiveWatches == 1, "watching");
            _server.BreakWatches();
            _server.Seed(Map("m" + i));
            string name = "m" + i;
            await Wait.Until(() => informer.TryGet("default", name, out _), "what changed during the cut");
        }
        Assert.Equal(1, asked.Lists);
    }

    /// <summary>Counts the lists, streamed or not.</summary>
    private sealed class Asked(HttpMessageHandler server) : DelegatingHandler(server)
    {
        private int _lists;

        public int Lists => _lists;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string query = request.RequestUri!.Query;
            if (query.Contains("sendInitialEvents=true", StringComparison.Ordinal) || !query.Contains("watch=1", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _lists);
            }
            return base.SendAsync(request, cancellationToken);
        }
    }

    [Fact]
    public async Task An_optional_resource_that_is_not_served_is_waited_for_until_it_is()
    {
        await using ResourceInformer<Unserved> informer = _api.Informer<Unserved>(new InformerOptions { Optional = true });
        InvalidOperationException absent = await Assert.ThrowsAsync<InvalidOperationException>(() => informer.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.True(Assert.IsType<KubernetesApiException>(absent.InnerException).IsNotFound);
        Assert.True(informer.IsUnavailable);
        Assert.False(informer.IsSynced);

        // The CRD is installed later.
        _server.Register<Unserved>();
        await Wait.Until(() => informer.IsSynced, "served now");
        Assert.False(informer.IsUnavailable);
        await informer.WaitForSyncAsync(Ct);
    }

    // One 403 at a reconnection froze the cache for the life of the process, IsSynced still true.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_refusal_that_passes_leaves_the_cache_as_it_was_then_lets_it_catch_up(bool optional)
    {
        var log = new Lines();
        using KubernetesApi api = _server.CreateClient(o => o with { TimeProvider = TimeProvider.System, ReadRetries = 0, Log = log });
        _server.Seed(Map("a"));
        await using ResourceInformer<V1ConfigMap> informer = api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "default", Optional = optional });
        await informer.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await Wait.Until(() => _server.ActiveWatches == 1 && informer.IsWatching, "watching");

        for (int i = 0; i < 3; i++)
        {
            _server.Inject(FakeFault.Respond(HttpStatusCode.Forbidden, "GET", "configmaps"));
        }
        _server.BreakWatches();
        _server.Seed(Map("b"));
        await Wait.Until(() => informer.IsUnavailable, "refused");
        Assert.True(informer.TryGet("default", "a", out _));
        Assert.False(informer.IsWatching);
        Assert.Contains(log.Entries, l => l.Level == KubernetesLogLevel.Warning && l.Message.Contains("its cache stays as it was", StringComparison.Ordinal));

        await Wait.Until(() => informer.TryGet("default", "b", out _), "caught up");
        Assert.False(informer.IsUnavailable);
        Assert.True(informer.IsWatching);
    }

    private sealed class Lines : IKubernetesLog
    {
        public ConcurrentQueue<(KubernetesLogLevel Level, string Message)> Entries { get; } = new();

        public bool IsEnabled(KubernetesLogLevel level) => true;

        public void Write(KubernetesLogLevel level, string category, string message, Exception? exception) => Entries.Enqueue((level, message));
    }

    /// <summary>What a gauge of the informers says of the gadgets.</summary>
    private static double Gauge(string name)
    {
        double read = double.NaN;
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Name == name)
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        void Record(double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                read = tag.Value is string resource && resource.Contains("gadgets", StringComparison.Ordinal) ? value : read;
            }
        }
        listener.SetMeasurementEventCallback<int>((_, value, tags, _) => Record(value, tags));
        listener.SetMeasurementEventCallback<double>((_, value, tags, _) => Record(value, tags));
        listener.Start();
        listener.RecordObservableInstruments();
        return read;
    }

    [Fact]
    public async Task An_index_that_throws_leaves_the_object_out_of_it_and_the_cache_whole()
    {
        var log = new Lines();
        using KubernetesApi api = _server.CreateClient(o => o with { TimeProvider = TimeProvider.System, Log = log });
        _server.Seed(Map("a", new() { ["tier"] = "web" }));
        await using ResourceInformer<V1ConfigMap> informer = api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "default" });
        await informer.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        informer.AddIndex("tier", (map, keys) => keys.Add(map.Metadata!.Labels!["tier"]));

        _server.Seed(Map("b"));
        _server.Seed(Map("c", new() { ["tier"] = "web" }));

        await Wait.Until(() => informer.Count == 3, "the cache holds the three");
        Assert.Equal(["a", "c"], informer.GetByIndex("tier", "web").Select(m => m.Metadata!.Name!).Order());
        Assert.Contains(log.Entries, l => l.Level == KubernetesLogLevel.Error && l.Message.Contains("index 'tier'", StringComparison.Ordinal));
        Assert.Contains("already has an index", Assert.Throws<InvalidOperationException>(() => informer.AddIndex("tier", (_, _) => { })).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_objects_an_owner_holds_are_found_by_its_uid_and_a_snapshot_is_a_copy()
    {
        V1ConfigMap owned = Map("owned");
        owned.Metadata!.OwnerReferences = [new() { ApiVersion = "v1", Kind = "ConfigMap", Name = "p", Uid = "u-1" }, new() { ApiVersion = "v1", Kind = "ConfigMap", Name = "q", Uid = "u-2" }];
        _server.Seed(owned);
        _server.Seed(Map("free"));
        await using ResourceInformer<V1ConfigMap> informer = _api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "default" });
        informer.AddIndex("owner", ResourceIndexers.ByOwnerUid<V1ConfigMap>());
        await informer.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal("owned", Assert.Single(informer.GetByIndex("owner", "u-2")).Metadata!.Name);
        Assert.Empty(informer.GetByIndex("owner", "u-3"));
        List<V1ConfigMap> snapshot = informer.Snapshot();
        Assert.Equal(2, snapshot.Count);
        snapshot.Clear();
        Assert.Equal(2, informer.Count);
    }

    [Fact]
    public async Task An_unreadable_object_created_again_under_its_name_is_a_deletion_of_the_one_that_was()
    {
        _server.Register<Models.Gadget>();
        await _api.CreateAsync(new Models.Gadget { Metadata = new V1ObjectMeta { Name = "g" }, Spec = new Models.GadgetSpec { Size = 1 } }, cancellationToken: Ct);
        await using ResourceInformer<Models.Gadget> informer = _api.Informer<Models.Gadget>(new InformerOptions { ListMode = InformerListMode.Paginated });
        await informer.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var changes = new ConcurrentQueue<string>();
        using IDisposable subscription = informer.Subscribe((in ResourceChange<Models.Gadget> change) => changes.Enqueue($"{change.Kind} {change.Key.Name}"));
        Assert.Empty(informer.Unreadable);

        // While the watch is cut, another object takes the name, with a size that is not a number.
        _server.Inject(FakeFault.Respond(HttpStatusCode.Gone, "GET", "gadgets"));
        await _api.DeleteAsync<Models.Gadget>(null, "g", cancellationToken: Ct);
        using HttpResponseMessage created = await _api.SendAsync(HttpMethod.Post, "/apis/tests.evariops.io/v1alpha1/gadgets",
            new StringContent("""{"apiVersion":"tests.evariops.io/v1alpha1","kind":"Gadget","metadata":{"name":"g"},"spec":{"size":"large"}}""", Encoding.UTF8, "application/json"), Ct);
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync(Ct));

        await Wait.Until(() => informer.Unreadable.Count == 1, "the new one does not read");
        Assert.False(informer.TryGet(null, "g", out _));
        Assert.Equal(["Added g", "Deleted g"], changes);
        Assert.Equal(1, Gauge("k8s.client.informer.unreadable"));
        Assert.InRange(Gauge("k8s.client.informer.staleness"), 0, 60);
    }

    // One custom resource whose field no longer fits its type kept an operator from ever starting.
    [Theory]
    [InlineData(InformerListMode.Streamed)]
    [InlineData(InformerListMode.Paginated)]
    public async Task An_object_that_does_not_read_does_not_hide_the_others(InformerListMode mode)
    {
        _server.Register<Models.Gadget>();
        var log = new Lines();
        using KubernetesApi api = _server.CreateClient(o => o with { TimeProvider = TimeProvider.System, Log = log });
        foreach (string name in new[] { "bad", "good" })
        {
            await api.CreateAsync(new Models.Gadget { Metadata = new V1ObjectMeta { Name = name }, Spec = new Models.GadgetSpec { Size = 1 } }, cancellationToken: Ct);
        }
        await SetAsync(api, "bad", """{"spec":{"size":"large"}}""");
        await using ResourceInformer<Models.Gadget> informer = api.Informer<Models.Gadget>(new InformerOptions { ListMode = mode });
        await informer.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.True(informer.TryGet(null, "good", out _));
        Assert.False(informer.TryGet(null, "bad", out _));
        UnreadableResource unreadable = Assert.Single(informer.Unreadable);
        Assert.Equal("bad", unreadable.Key.Name);
        Assert.Contains("size", unreadable.Reason, StringComparison.Ordinal);
        Assert.Single(log.Entries, l => l.Level == KubernetesLogLevel.Error);

        // One that reads, then does not: its last readable state stays, and it is no deletion.
        var changes = new ConcurrentQueue<string>();
        using IDisposable subscription = informer.Subscribe((in ResourceChange<Models.Gadget> change) => changes.Enqueue($"{change.Kind} {change.Key.Name}"));
        await SetAsync(api, "good", """{"spec":{"size":"huge"}}""");
        await Wait.Until(() => informer.Unreadable.Count == 2, "good does not read any more");
        Assert.True(informer.TryGet(null, "good", out Models.Gadget? kept));
        Assert.Equal(1, kept.Spec!.Size);

        // Repaired, both read; an unreadable one deleted is deleted.
        await SetAsync(api, "bad", """{"spec":{"size":3}}""");
        await Wait.Until(() => informer.TryGet(null, "bad", out Models.Gadget? bad) && bad.Spec!.Size == 3, "bad reads");
        await api.DeleteAsync<PartialObjectMetadata<Models.Gadget>>(null, "good", cancellationToken: Ct);
        await Wait.Until(() => !informer.TryGet(null, "good", out _), "good is gone");
        Assert.Empty(informer.Unreadable);
        Assert.Equal(["Added good", "Added bad", "Deleted good"], changes);
    }

    /// <summary>A write the API server takes and the type does not: read back as metadata alone.</summary>
    private static async Task SetAsync(KubernetesApi api, string name, string patch)
        => await api.PatchAsync<PartialObjectMetadata<Models.Gadget>>(null, name, KubernetesPatch.FromJson(PatchType.Merge, patch), cancellationToken: Ct);

    [Fact]
    public async Task An_object_created_again_while_nothing_watched_is_a_deletion_then_an_addition()
    {
        await _api.CreateAsync(Map("a", value: "first"), cancellationToken: Ct);
        using KubernetesApi api = _server.CreateClient(o => o with { TimeProvider = TimeProvider.System, ReadRetries = 0 });
        await using ResourceInformer<V1ConfigMap> informer = api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "default" });
        await informer.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await Wait.Until(() => _server.ActiveWatches == 1, "watching");
        var changes = new ConcurrentQueue<string>();
        using IDisposable subscription = informer.Subscribe((in ResourceChange<V1ConfigMap> change)
            => changes.Enqueue($"{change.Kind} {change.Current.Data!["k"]} {change.IsMissedDeletion}"));

        _server.Inject(FakeFault.LoseRequest("GET", "configmaps"));
        _server.BreakWatches();
        using KubernetesApi admin = _server.CreateClient(o => o with { TimeProvider = TimeProvider.System });
        await admin.DeleteAsync<V1ConfigMap>("default", "a", cancellationToken: Ct);
        await admin.CreateAsync(Map("a", value: "second"), cancellationToken: Ct);
        _server.Compact(); // the events of the gap are gone: only a list tells

        await Wait.Until(() => changes.Count == 3, "the gap told");
        Assert.Equal(["Added first False", "Deleted first True", "Added second False"], changes);
    }

    [Fact]
    public async Task A_disposed_client_stops_its_informers()
    {
        KubernetesApi api = _server.CreateClient(o => o with { TimeProvider = TimeProvider.System });
        ResourceInformer<V1ConfigMap> informer = api.Informer<V1ConfigMap>();
        await informer.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await Wait.Until(() => _server.ActiveWatches == 1, "watching");
        api.Dispose();
        await Wait.Until(() => _server.ActiveWatches == 0, "stopped with its client");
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
        // Another object under the same name: its generation starts again at one.
        V1ConfigMap recreated = Map("a", new() { ["x"] = "1" });
        recreated.Metadata!.Generation = 1;
        recreated.Metadata.Uid = "another";
        Assert.True(ResourcePredicates.IsSpecChange(new ResourceChange<V1ConfigMap>(ResourceChangeKind.Updated, key, before, recreated, false)));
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
        // The version comes after the object it is the version of: never ahead of the cache.
        await Wait.Until(() => informer.ResourceVersion == "12", "the stream read to its end");
        Assert.True(informer.TryGet("default", "b", out _));
        Assert.True(informer.TryGet("default", "a", out V1ConfigMap? a));
        Assert.Equal("new", a.Data!["k"]);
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
    public void A_watchdog_that_fires_as_its_watch_ends_cancels_nothing_and_throws_nothing()
    {
        // ITimer.Dispose does not wait for a callback already started: it may find the watch's source disposed.
        var watch = new CancellationTokenSource();
        watch.Dispose();
        InformerCore<V1ConfigMap>.Bark(watch);

        using var live = new CancellationTokenSource();
        InformerCore<V1ConfigMap>.Bark(live);
        Assert.True(live.IsCancellationRequested);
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
        await Wait.Until(() => informer.Count == 1, "the first watch's event");
        Assert.Equal(1, server.Watches);
        clock.Advance(TimeSpan.FromMinutes(3)); // three bookmark intervals without a byte
        await Wait.Until(() => server.Watches == 2, "a second watch");
        Assert.EndsWith("resourceVersion=11&allowWatchBookmarks=true", server.LastWatch[..server.LastWatch.IndexOf("&timeoutSeconds", StringComparison.Ordinal)], StringComparison.Ordinal);
        Assert.Equal(1, server.Lists);
    }

    // Found by the audit's own reproductions: an answer that brings an event and ends was asked again at once, 250,000 times a
    // second, for as long as the server did it.
    [Fact]
    public async Task A_watch_that_ends_as_soon_as_it_starts_is_not_asked_again_at_once_whatever_it_brought()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var server = new ScriptedServer(List("10", "10", "v"), [Line("MODIFIED", "a", "11")]) { EndsAtOnce = true };
        using KubernetesApi api = server.Client(clock);
        await using ResourceInformer<V1ConfigMap> informer = api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "default", ListMode = InformerListMode.Paginated });
        DateTimeOffset start = clock.GetUtcNow();
        await Wait.Until(() =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(50));
            return server.Watches >= 60;
        });
        // A wait is of 100 ms on average, on a clock that only this test moves: 60 of them are never as short as 3 s.
        Assert.InRange(server.Watches, 60, (int)((clock.GetUtcNow() - start) / TimeSpan.FromMilliseconds(50)));
        Assert.Equal("11", informer.ResourceVersion);
        Assert.Equal(1, server.Lists);
    }

    private const string Gone = """{"type":"ERROR","object":{"kind":"Status","apiVersion":"v1","status":"Failure","reason":"Expired","code":410}}""";

    private static string List(string version, string item, string value)
        => "{\"apiVersion\":\"v1\",\"kind\":\"ConfigMapList\",\"metadata\":{\"resourceVersion\":\"" + version
            + "\"},\"items\":[{\"metadata\":{\"name\":\"a\",\"namespace\":\"default\",\"uid\":\"u1\",\"resourceVersion\":\"" + item + "\"},\"data\":{\"k\":\"" + value + "\"}}]}";

    // An etcd restored from a backup: the versions go back, and what the cache holds never was.
    [Theory]
    [InlineData("410")]
    [InlineData("bookmark")]
    [InlineData("ahead")]
    public async Task After_a_restored_etcd_the_list_is_the_state_older_versions_included(string sign)
    {
        string first = sign switch
        {
            "410" => Gone,
            "bookmark" => """{"type":"BOOKMARK","object":{"kind":"ConfigMap","apiVersion":"v1","metadata":{"resourceVersion":"7"}}}""",
            _ => """{"type":"ERROR","object":{"kind":"Status","apiVersion":"v1","status":"Failure","reason":"Timeout","message":"Too large resource version: 10, current: 7","code":504}}""",
        };
        var server = new ScriptedServer(List("10", "10", "never"), [first]) { NextList = List("7", "5", "restored"), NextWatch = [] };
        using KubernetesApi api = server.Client();
        await using ResourceInformer<V1ConfigMap> informer = api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "default", ListMode = InformerListMode.Paginated });
        await Wait.Until(() => informer.TryGet("default", "a", out V1ConfigMap? a) && a.Data!["k"] == "restored", "the restored state");
        await Wait.Until(() => informer.ResourceVersion == "7", "the version of the restored list");
    }

    /// <summary>One list answer; each watch sends the lines, then stays open, silent, until the client leaves.</summary>
    private sealed class ScriptedServer(string list, string[] watch, bool refuseStreamedList = false) : HttpMessageHandler
    {
        /// <summary>The answer of the lists after the first; the same when left out.</summary>
        public string? NextList { get; init; }

        /// <summary>The lines of the watches after the first; the same when left out.</summary>
        public string[]? NextWatch { get; init; }

        /// <summary>Each watch ends after its lines, where it stays open otherwise.</summary>
        public bool EndsAtOnce { get; init; }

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
                return Task.FromResult(Json(HttpStatusCode.OK, Interlocked.Increment(ref _lists) == 1 ? list : NextList ?? list));
            }
            string[] lines = Interlocked.Increment(ref _watches) == 1 ? watch : NextWatch ?? watch;
            LastWatch = query;
            string body = string.Concat(lines.Select(l => l + "\n"));
            return Task.FromResult(EndsAtOnce ? Json(HttpStatusCode.OK, body) : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new OpenStream(body)) });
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
