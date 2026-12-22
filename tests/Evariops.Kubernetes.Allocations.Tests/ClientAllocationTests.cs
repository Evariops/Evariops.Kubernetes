using System.Text;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Internal;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Allocations.Tests;

/// <summary>
/// The client's budgets (annex C), as bytes above the floor (the handler's response) and above the object read back.
/// Each test writes what it measured to its output: the numbers of annex C come from here.
/// </summary>
public sealed class ClientAllocationTests
{
    private static readonly byte[] PodJson = Encoding.UTF8.GetBytes("""
        {"apiVersion":"v1","kind":"Pod","metadata":{"name":"web-0","namespace":"default","uid":"3f6c1d2e-5b7a-4c8d-9e0f-1a2b3c4d5e6f",
        "resourceVersion":"123456","generation":1,"creationTimestamp":"2026-12-19T10:00:00Z","labels":{"app":"web","tier":"front"},
        "ownerReferences":[{"apiVersion":"apps/v1","kind":"StatefulSet","name":"web","uid":"0a1b2c3d-4e5f-6a7b-8c9d-0e1f2a3b4c5d","controller":true}]},
        "spec":{"containers":[{"name":"web","image":"registry.example/web:1.2.3","ports":[{"containerPort":8080,"protocol":"TCP"}],
        "resources":{"requests":{"cpu":"250m","memory":"256Mi"},"limits":{"memory":"512Mi"}}}],"nodeName":"node-1","restartPolicy":"Always"},
        "status":{"phase":"Running","podIP":"10.0.0.12","conditions":[{"type":"Ready","status":"True","lastTransitionTime":"2026-12-19T10:00:05Z"}]}}
        """);

    private static readonly byte[] LeaseJson = Encoding.UTF8.GetBytes("""
        {"apiVersion":"coordination.k8s.io/v1","kind":"Lease","metadata":{"name":"operator-leader","namespace":"ops","resourceVersion":"42"},
        "spec":{"holderIdentity":"operator-0","leaseDurationSeconds":15,"acquireTime":"2026-12-19T10:00:00.000000Z","renewTime":"2026-12-19T10:00:10.000000Z","leaseTransitions":3}}
        """);

    private static KubernetesApi Client(byte[] body) => new(new KubernetesApiOptions
    {
        Server = new Uri("https://api.invalid"),
        Handler = new StaticHandler(body),
        RateLimit = null,
        Token = new Authentication.StaticTokenSource("token"),
    });

    private static long Floor(byte[] body)
    {
        var handler = new StaticHandler(body);
        return Measure.Bytes(() => handler.Answer().Dispose());
    }

    private static long ObjectSize<T>(byte[] body) where T : Formats.SimdJson.ISimdJsonSerializable<T>
        => Measure.Bytes(() => JsonCodec.Deserialize<T>(body));

    /// <summary>A LIST page of pods about <paramref name="bytes"/> long.</summary>
    private static byte[] PodPage(int bytes)
    {
        string pod = Encoding.UTF8.GetString(PodJson);
        var page = new StringBuilder("""{"apiVersion":"v1","kind":"PodList","metadata":{"resourceVersion":"999"},"items":[""");
        for (int i = 0; page.Length < bytes; i++)
        {
            page.Append(i == 0 ? "" : ",").Append(pod.Replace("web-0", $"web-{i}", StringComparison.Ordinal));
        }
        return Encoding.UTF8.GetBytes(page.Append("]}").ToString());
    }

    [Theory]
    [InlineData(100_000)]
    [InlineData(1_000_000)]
    public void A_large_list_page_costs_its_objects_not_a_new_parser(int size)
    {
        byte[] page = PodPage(size);
        // A few reads warm what is kept, then each read is measured.
        long bytes = Measure.Bytes(() => JsonCodec.Deserialize<KubernetesList<V1Pod>>(page), iterations: 20, warmup: 3);
        double perInputByte = (double)bytes / page.Length;
        Measure.Report($"LIST page of {page.Length} B read: {bytes} B, {perInputByte:F2} B per input byte");
        Assert.InRange(perInputByte, 0, Budgets.ListPagePerInputByte);
    }

    [Fact]
    public void A_page_whose_parser_exceeds_the_budget_is_not_kept()
    {
        // A 4 MB page needs a parser of about 41 MB: past the budget, built for each read (LP: pages bounded in bytes).
        byte[] page = PodPage(4_000_000);
        long bytes = Measure.Bytes(() => JsonCodec.Deserialize<KubernetesList<V1Pod>>(page), iterations: 5, warmup: 1);
        Measure.Report($"LIST page of {page.Length} B read: {bytes} B, {(double)bytes / page.Length:F2} B per input byte (over the budget)");
        Assert.InRange(LargeParsers.RetainedBytes, 0, LargeParsers.Budget);
    }

    [Fact]
    public void A_whole_list_is_read_in_pages_bounded_in_bytes_and_costs_its_objects()
    {
        // 500 pods of ~10 KB, most of it managedFields, dense with small keys as they are: one page of 500 would be 5 MB,
        // and its parser past the budget, built again at each list. Pages bounded in bytes keep the parser within the budget,
        // reused from page to page.
        var fields = new StringBuilder();
        for (int k = 0; k < 500; k++)
        {
            fields.Append(k == 0 ? "" : ",").Append("\"f:k").Append(k).Append("\":{\".\":{}}");
        }
        string managed = "\"managedFields\":[{\"manager\":\"kubelet\",\"operation\":\"Update\",\"fieldsType\":\"FieldsV1\",\"fieldsV1\":{" + fields + "}}],";
        string pod = Encoding.UTF8.GetString(PodJson);
        var pods = new byte[500][];
        for (int i = 0; i < pods.Length; i++)
        {
            pods[i] = Encoding.UTF8.GetBytes(pod.Replace("web-0", $"web-{i}", StringComparison.Ordinal)
                .Replace("\"metadata\":{", "\"metadata\":{" + managed, StringComparison.Ordinal));
        }
        var handler = new PagingHandler(pods);
        using var api = new KubernetesApi(new KubernetesApiOptions
        {
            Server = new Uri("https://api.invalid"),
            Handler = handler,
            RateLimit = null,
            Token = new Authentication.StaticTokenSource("token"),
        });
        Assert.Equal(500, Measure.Completed(api.ListAllAsync<V1Pod>(cancellationToken: TestContext.Current.CancellationToken)).Items.Count);
        long bytes = Measure.Bytes(() => Measure.Synchronously(api.ListAllAsync<V1Pod>()), iterations: 5, warmup: 1);
        double perInputByte = (double)bytes / handler.BytesServed(pods);
        Measure.Report($"LIST of 500 pods ({handler.BytesServed(pods)} B in {handler.Pages} pages): {bytes} B, {perInputByte:F2} B per input byte");
        Assert.InRange(perInputByte, 0, Budgets.ListPagePerInputByte);
        Assert.InRange(LargeParsers.RetainedBytes, 0, LargeParsers.Budget);
    }

    [Fact]
    public void A_typed_get_costs_the_floor_the_object_and_its_request()
    {
        using KubernetesApi api = Client(PodJson);
        long floor = Floor(PodJson);
        long pod = ObjectSize<V1Pod>(PodJson);
        long get = Measure.Bytes(() => Measure.Synchronously(api.GetAsync<V1Pod>("default", "web-0")));
        long overhead = get - floor - pod;
        Measure.Report($"GET V1Pod: {get} B = floor {floor} + object {pod} + overhead {overhead}");
        Assert.InRange(overhead, 0, Budgets.TypedGetOverhead);
    }

    [Fact]
    public void A_status_patch_costs_the_floor_the_object_and_its_request()
    {
        using KubernetesApi api = Client(LeaseJson);
        long floor = Floor(LeaseJson);
        long lease = ObjectSize<V1Lease>(LeaseJson);
        KubernetesPatch patch = KubernetesPatch.FromJson(PatchType.Merge, """{"spec":{"renewTime":"2026-12-19T10:00:20.000000Z"}}""");
        long write = Measure.Bytes(() => Measure.Synchronously(api.PatchAsync<V1Lease>("ops", "operator-leader", patch)));
        long overhead = write - floor - lease;
        Measure.Report($"PATCH V1Lease: {write} B = floor {floor} + object {lease} + overhead {overhead}");
        Assert.InRange(overhead, 0, Budgets.PatchOverhead);
    }

    [Fact]
    public void Object_sizes()
    {
        Measure.Report($"V1Pod {ObjectSize<V1Pod>(PodJson)} B, V1Lease {ObjectSize<V1Lease>(LeaseJson)} B, floor {Floor(PodJson)} B");
    }

    [Fact]
    public void A_guarded_json_patch_costs_its_builder_alone()
    {
        long bytes = Measure.Bytes(() =>
        {
            using var builder = new JsonPatchBuilder();
            builder.Test("/metadata/resourceVersion", "42").Replace("/spec/holderIdentity", "operator-1");
            _ = builder.Written(); // Build() adds the copy that outlives the builder
        });
        Measure.Report($"JSON patch with a test: {bytes} B");
        Assert.InRange(bytes, 0, Budgets.JsonPatchBuild);
    }

    [Fact]
    public void A_guarded_merge_patch_costs_its_output()
    {
        var before = JsonCodec.Deserialize<V1Lease>(LeaseJson);
        var after = JsonCodec.Deserialize<V1Lease>(LeaseJson);
        after.Spec!.HolderIdentity = "operator-1";
        long bytes = Measure.Bytes(() => MergePatch.DiffGuarded(before, after));
        Measure.Report($"Guarded merge patch: {bytes} B");
        Assert.InRange(bytes, 0, Budgets.MergePatchDiff);
    }

    [Fact]
    public void A_disabled_log_level_allocates_nothing()
    {
        var log = new KubernetesLog(NullKubernetesLog.Instance, "test");
        string ns = "default";
        int attempt = 3;
        Assert.Equal(0, Measure.Bytes(() => log.Debug($"GET pods {ns}: attempt {attempt}")));
    }
}

/// <summary>
/// The budgets, in bytes above the floor and the object (annex C). Measured on 2026-12-19 (net10.0 / net11.0): typed
/// GET 1208 / 1216, PATCH 1536 / 1544, JSON patch builder 64, guarded merge patch 376; rounded up by a margin for runtime
/// patch releases. Lowering one is progress (LP, with evprof); raising one needs a reason written in the plan.
/// </summary>
internal static class Budgets
{
    public const long TypedGetOverhead = 1344;
    public const long PatchOverhead = 1664;
    public const long JsonPatchBuild = 64;
    public const long MergePatchDiff = 448;
    public const long RenewalOverhead = 0;
    public const long WorkQueueKnownKey = 0;
    public const long IdlePass = 0;
    public const long StatusSkipped = 0;
    public const long ReconcilePassWithoutAction = 0;
    public const double ListPagePerInputByte = 5;
}
