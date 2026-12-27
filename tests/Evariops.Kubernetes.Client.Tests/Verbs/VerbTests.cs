using System.Net;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Client.Tests.Verbs;

public sealed class VerbTests : IDisposable
{
    private readonly FakeApiServer _server = new();
    private readonly KubernetesApi _api;

    public VerbTests() => _api = _server.CreateClient();

    public void Dispose()
    {
        _api.Dispose();
        _server.Dispose();
    }

    private static V1ConfigMap ConfigMap(string name, string ns = "default", Dictionary<string, string>? labels = null)
        => new() { Metadata = new V1ObjectMeta { Name = name, Namespace = ns, Labels = labels }, Data = new() { ["k"] = "v" } };

    [Fact]
    public async Task Create_then_get_returns_the_stored_object()
    {
        V1ConfigMap created = await _api.CreateAsync(ConfigMap("a"), cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(created.Metadata!.Uid);
        Assert.NotNull(created.Metadata.ResourceVersion);

        V1ConfigMap? read = await _api.GetAsync<V1ConfigMap>("default", "a", TestContext.Current.CancellationToken);
        Assert.Equal("v", read!.Data!["k"]);
        Assert.Equal(created.Metadata.Uid, read.Metadata!.Uid);
    }

    [Fact]
    public async Task A_write_that_names_no_field_manager_takes_the_clients_and_the_user_agent_is_the_processs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using KubernetesApi named = _server.CreateClient(o => o with { FieldManager = "my-operator" });
        await named.CreateAsync(ConfigMap("a"), cancellationToken: ct);
        await named.PatchAsync<V1ConfigMap>("default", "a", KubernetesPatch.FromJson(PatchType.Merge, """{"data":{"k":"w"}}"""), cancellationToken: ct);
        await named.CreateAsync(ConfigMap("b"), new WriteOptions { FieldManager = "someone" }, ct);
        await _api.CreateAsync(ConfigMap("c"), cancellationToken: ct);

        Assert.Equal(["my-operator", "my-operator", "someone", null], _server.Writes.Select(w => w.FieldManager));
        // The API server names a write without a field manager after what precedes the first '/': the process, not the library.
        string program = Path.GetFileNameWithoutExtension(Environment.GetCommandLineArgs()[0]);
        Assert.Equal(program + "/Evariops.Kubernetes", new KubernetesApiOptions { Server = new Uri("https://x") }.UserAgent);
    }

    [Fact]
    public async Task The_pagers_size_their_pages_in_bytes_within_the_limit()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string large = new('x', 50_000);
        for (int i = 0; i < 30; i++)
        {
            _server.Seed(new V1ConfigMap { Metadata = new V1ObjectMeta { Name = $"m{i:00}", Namespace = "big" }, Data = new() { ["k"] = large } });
        }
        int Lists() => _server.Accesses.Count(a => a.Verb == "list");

        // The first page by the limit (20 < 100), then as many objects of a little over 50 KB as fit 210 KB: 4 by page.
        var bounded = new ListOptions { Limit = 20, PageBytes = 210_000 };
        int before = Lists();
        Assert.Equal(30, (await _api.ListAllAsync<V1ConfigMap>("big", bounded, ct)).Items.Count);
        Assert.Equal(1 + 3, Lists() - before);
        before = Lists();
        Assert.Equal(30, await _api.EnumerateAsync<V1ConfigMap>("big", bounded, ct).CountAsync(ct));
        Assert.Equal(1 + 3, Lists() - before);

        // By the limit alone.
        before = Lists();
        Assert.Equal(30, (await _api.ListAllAsync<V1ConfigMap>("big", bounded with { PageBytes = 0 }, ct)).Items.Count);
        Assert.Equal(2, Lists() - before);
    }

    [Fact]
    public async Task Get_of_a_missing_object_is_null()
        => Assert.Null(await _api.GetAsync<V1ConfigMap>("default", "missing", TestContext.Current.CancellationToken));

    [Fact]
    public async Task A_second_create_of_the_same_name_is_already_exists_and_create_if_absent_is_null()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await _api.CreateAsync(ConfigMap("a"), cancellationToken: ct);
        var exception = await Assert.ThrowsAsync<KubernetesApiException>(async () => await _api.CreateAsync(ConfigMap("a"), cancellationToken: ct));
        Assert.True(exception.IsAlreadyExists);
        Assert.False(exception.IsConflict);
        Assert.Null(await _api.CreateIfAbsentAsync(ConfigMap("a"), cancellationToken: ct));
    }

    [Fact]
    public async Task Replace_or_create_creates_then_replaces_and_starts_again_after_a_concurrent_change()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        V1ConfigMap created = await _api.ReplaceOrCreateAsync(ConfigMap("a"), cancellationToken: ct);
        Assert.Equal("v", created.Data!["k"]);

        V1ConfigMap next = ConfigMap("a");
        next.Data!["k"] = "w";
        _server.Inject(FakeFault.Respond(HttpStatusCode.Conflict, "PUT", "configmaps"));
        V1ConfigMap replaced = await _api.ReplaceOrCreateAsync(next, cancellationToken: ct);
        Assert.Equal(created.Metadata!.Uid, replaced.Metadata!.Uid);
        Assert.Equal("w", _server.Get<V1ConfigMap>("default", "a")!.Data!["k"]);

        // Four conflicts in a row: the fourth is thrown.
        for (int i = 0; i < 4; i++)
        {
            _server.Inject(FakeFault.Respond(HttpStatusCode.Conflict, "PUT", "configmaps"));
        }
        var exception = await Assert.ThrowsAsync<KubernetesApiException>(async () => await _api.ReplaceOrCreateAsync(ConfigMap("a"), cancellationToken: ct));
        Assert.True(exception.IsConflict);
        _server.ClearFaults();
    }

    [Fact]
    public async Task A_replace_at_a_stale_version_is_a_conflict()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        V1ConfigMap created = await _api.CreateAsync(ConfigMap("a"), cancellationToken: ct);
        created.Data!["k"] = "w";
        V1ConfigMap replaced = await _api.ReplaceAsync(created, cancellationToken: ct);
        Assert.NotEqual(created.Metadata!.ResourceVersion, replaced.Metadata!.ResourceVersion);

        created.Data["k"] = "x";
        var exception = await Assert.ThrowsAsync<KubernetesApiException>(async () => await _api.ReplaceAsync(created, cancellationToken: ct));
        Assert.True(exception.IsConflict);
        Assert.Equal(HttpStatusCode.Conflict, exception.StatusCode);
    }

    [Fact]
    public async Task A_json_patch_whose_test_fails_is_recognised_and_changes_nothing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await _api.CreateAsync(ConfigMap("a"), cancellationToken: ct);
        using var patch = new JsonPatchBuilder()
            .Test("/metadata/resourceVersion", "1")
            .Add(JsonPointer.Annotation("example.com/owner"), "me");
        var exception = await Assert.ThrowsAsync<KubernetesApiException>(async () => await _api.PatchAsync<V1ConfigMap>("default", "a", patch.Build(), cancellationToken: ct));
        Assert.True(exception.IsPatchNotApplicable);
        Assert.False(exception.IsInvalid);
        Assert.Null((await _api.GetAsync<V1ConfigMap>("default", "a", ct))!.Metadata!.Annotations);
    }

    [Fact]
    public async Task A_guarded_json_patch_escapes_the_annotation_key()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        V1ConfigMap created = await _api.CreateAsync(ConfigMap("a"), cancellationToken: ct);
        using var patch = new JsonPatchBuilder()
            .Test("/metadata/resourceVersion", created.Metadata!.ResourceVersion)
            .Add("/metadata/annotations", "placeholder")
            .Remove("/metadata/annotations")
            .Add<RawJson>("/metadata/annotations", RawJson.Parse("{}"))
            .Add(JsonPointer.Annotation("example.com/owner"), "me");
        V1ConfigMap patched = await _api.PatchAsync<V1ConfigMap>("default", "a", patch.Build(), cancellationToken: ct);
        Assert.Equal("me", patched.Metadata!.Annotations!["example.com/owner"]);
    }

    [Fact]
    public async Task A_merge_patch_carrying_a_stale_version_is_a_conflict()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await _api.CreateAsync(ConfigMap("a"), cancellationToken: ct);
        var exception = await Assert.ThrowsAsync<KubernetesApiException>(async () => await _api.PatchAsync<V1ConfigMap>("default", "a",
            KubernetesPatch.FromJson(PatchType.Merge, """{"metadata":{"resourceVersion":"1"},"data":{"k":"x"}}"""), cancellationToken: ct));
        Assert.True(exception.IsConflict);
    }

    [Fact]
    public async Task The_status_subresource_writes_only_the_status_and_the_object_keeps_it()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var deployment = new V1Deployment
        {
            Metadata = new V1ObjectMeta { Name = "d", Namespace = "default" },
            Spec = new V1DeploymentSpec { Replicas = 1, Selector = new V1LabelSelector { MatchLabels = new() { ["app"] = "d" } } },
            Status = new V1DeploymentStatus { Replicas = 9 },
        };
        V1Deployment created = await _api.CreateAsync(deployment, cancellationToken: ct);
        Assert.Null(created.Status);
        Assert.Equal(1, created.Metadata!.Generation);

        V1Deployment withStatus = await _api.PatchStatusAsync<V1Deployment>("default", "d",
            KubernetesPatch.FromJson(PatchType.Merge, """{"status":{"replicas":1},"spec":{"replicas":5}}"""), cancellationToken: ct);
        Assert.Equal(1, withStatus.Status!.Replicas);
        Assert.Equal(1, withStatus.Spec!.Replicas);
        Assert.Equal(1, withStatus.Metadata!.Generation);

        V1Deployment scaled = await _api.PatchAsync<V1Deployment>("default", "d",
            KubernetesPatch.FromJson(PatchType.Merge, """{"spec":{"replicas":3},"status":{"replicas":7}}"""), cancellationToken: ct);
        Assert.Equal(3, scaled.Spec!.Replicas);
        Assert.Equal(1, scaled.Status!.Replicas);
        Assert.Equal(2, scaled.Metadata!.Generation);

        V1Scale scale = await _api.ScaleAsync<V1Deployment>("default", "d", 4, ct);
        Assert.Equal(4, scale.Spec!.Replicas);
        Assert.Equal(4, (await _api.GetScaleAsync<V1Deployment>("default", "d", ct))!.Spec!.Replicas);
    }

    [Fact]
    public async Task Delete_waits_for_finalizers_and_honours_preconditions()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        V1ConfigMap map = ConfigMap("a");
        map.Metadata!.Finalizers = ["example.com/cleanup"];
        V1ConfigMap created = await _api.CreateAsync(map, cancellationToken: ct);

        var exception = await Assert.ThrowsAsync<KubernetesApiException>(async () =>
            await _api.DeleteAsync<V1ConfigMap>("default", "a", new DeleteOptions { Uid = "another-incarnation" }, ct));
        Assert.True(exception.IsConflict);

        Assert.True(await _api.DeleteAsync<V1ConfigMap>("default", "a", new DeleteOptions { Uid = created.Metadata!.Uid }, ct));
        V1ConfigMap? deleting = await _api.GetAsync<V1ConfigMap>("default", "a", ct);
        Assert.NotNull(deleting!.Metadata!.DeletionTimestamp);

        await _api.PatchAsync<V1ConfigMap>("default", "a", KubernetesPatch.FromJson(PatchType.Merge, """{"metadata":{"finalizers":null}}"""), cancellationToken: ct);
        Assert.Null(await _api.GetAsync<V1ConfigMap>("default", "a", ct));
        Assert.False(await _api.DeleteAsync<V1ConfigMap>("default", "a", cancellationToken: ct));
    }

    [Fact]
    public async Task Lists_page_and_select()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        for (int i = 0; i < 7; i++)
        {
            await _api.CreateAsync(ConfigMap("m" + i, labels: new() { ["tier"] = i % 2 == 0 ? "even" : "odd" }), cancellationToken: ct);
        }
        await _api.CreateAsync(ConfigMap("other", "kube-system"), cancellationToken: ct);

        KubernetesList<V1ConfigMap> page = await _api.ListAsync<V1ConfigMap>("default", new ListOptions { Limit = 3 }, cancellationToken: ct);
        Assert.Equal(3, page.Items.Count);
        Assert.NotNull(page.Metadata!.Continue);

        KubernetesList<V1ConfigMap> all = await _api.ListAllAsync<V1ConfigMap>("default", new ListOptions { Limit = 3 }, ct);
        Assert.Equal(7, all.Items.Count);
        Assert.Null(all.Metadata!.Continue);

        KubernetesList<V1ConfigMap> even = await _api.ListAllAsync<V1ConfigMap>("default", new ListOptions { LabelSelector = "tier in (even)" }, ct);
        Assert.Equal(4, even.Items.Count);
        KubernetesList<V1ConfigMap> named = await _api.ListAllAsync<V1ConfigMap>(null, new ListOptions { FieldSelector = "metadata.name=other" }, ct);
        Assert.Equal("kube-system", Assert.Single(named.Items).Metadata!.Namespace);
    }

    [Fact]
    public async Task Apply_creates_then_merges_and_records_the_field_manager()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        V1ConfigMap applied = await _api.ApplyAsync(ConfigMap("a"), "garnet-operator", force: true, cancellationToken: ct);
        Assert.Equal("v", applied.Data!["k"]);
        V1ConfigMap again = await _api.ApplyAsync(new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "a", Namespace = "default" }, Data = new() { ["k2"] = "v2" } },
            "garnet-operator", cancellationToken: ct);
        Assert.Equal("v2", again.Data!["k2"]);
        Assert.All(_server.Writes, write => Assert.Equal("garnet-operator", write.FieldManager));
    }

    [Fact]
    public async Task An_apply_patch_takes_the_client_s_field_manager_when_it_names_none()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KubernetesPatch patch = KubernetesPatch.FromJson(PatchType.Apply, """{"apiVersion":"v1","kind":"ConfigMap","metadata":{"name":"a","namespace":"default"},"data":{"k":"v"}}""");
        await Assert.ThrowsAsync<ArgumentException>(async () => await _api.PatchAsync<V1ConfigMap>("default", "a", patch, cancellationToken: ct));

        using KubernetesApi named = _server.CreateClient(o => o with { FieldManager = "garnet-operator" });
        Assert.Equal("v", (await named.PatchAsync<V1ConfigMap>("default", "a", patch, cancellationToken: ct)).Data!["k"]);
        Assert.Equal("garnet-operator", Assert.Single(_server.Writes).FieldManager);
    }

    [Fact]
    public async Task A_namespaced_resource_needs_a_namespace_and_a_cluster_one_refuses_it()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<ArgumentException>(async () => await _api.GetAsync<V1ConfigMap>(null, "a", ct));
        await Assert.ThrowsAsync<ArgumentException>(async () => await _api.GetAsync<V1Node>("default", "n", ct));
    }
}
