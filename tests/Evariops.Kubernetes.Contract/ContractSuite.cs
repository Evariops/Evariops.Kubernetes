using System.Net;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Contract;

/// <summary>
/// The contract: what the client and the fake API server promise, checked against the fake and against every
/// supported Kubernetes version. A difference between the two is a bug of the fake, except for the cases marked
/// <see cref="ContractTarget.RealOnly"/> (PLAN §6.1).
/// </summary>
public static partial class ContractSuite
{
    /// <summary>Every case.</summary>
    public static IReadOnlyList<ContractCase> All { get; } =
    [
        new("create then get returns the stored object", ContractTarget.Both, CreateThenGet),
        new("get of a missing object is null", ContractTarget.Both, GetMissing),
        new("a second create is AlreadyExists, create-if-absent is null", ContractTarget.Both, CreateTwice),
        new("generateName gives a name", ContractTarget.Both, GenerateName),
        new("a dry-run create stores nothing", ContractTarget.Both, DryRunCreate),
        new("a replace at a stale version is a Conflict", ContractTarget.Both, StaleReplace),
        new("a JSON patch whose test fails does not apply", ContractTarget.Both, JsonPatchTestFails),
        new("a JSON patch removing a missing path does not apply", ContractTarget.Both, JsonPatchMissingPath),
        new("a JSON patch escapes / in a key", ContractTarget.Both, JsonPatchEscapes),
        new("an invalid annotation key is Invalid", ContractTarget.Both, InvalidAnnotationKey),
        new("a merge patch carrying a stale version is a Conflict", ContractTarget.Both, StaleMergePatch),
        new("a merge patch removes a member with null", ContractTarget.Both, MergePatchNull),
        new("the status subresource writes only the status", ContractTarget.Both, StatusSubresource),
        new("generation counts spec changes only", ContractTarget.Both, Generation),
        new("the scale subresource reads and writes replicas", ContractTarget.Both, Scale),
        new("delete waits for finalizers", ContractTarget.Both, DeleteWithFinalizers),
        new("delete honours its uid and version preconditions", ContractTarget.Both, DeletePreconditions),
        new("delete of a missing object is false", ContractTarget.Both, DeleteMissing),
        new("lists page and stay consistent", ContractTarget.Both, ListPages),
        new("enumeration streams every page", ContractTarget.Both, EnumeratePages),
        new("metadata alone, for an object and for a list", ContractTarget.Both, PartialMetadata),
        new("a guarded merge patch on /status is a Conflict when stale", ContractTarget.Both, StaleGuardedStatusPatch),
        new("an optimistic update writes what changed, and nothing when nothing did", ContractTarget.Both, OptimisticUpdate),
        new("an optimistic update and a mutation keep what the model does not know", ContractTarget.Both, PartialModel),
        new("an optimistic update starts again after a concurrent write", ContractTarget.Both, OptimisticUpdateConflict),
        new("an optimistic status update sends the status only", ContractTarget.Both, OptimisticStatusUpdate),
        new("an optimistic JSON patch starts again when its test fails", ContractTarget.Both, OptimisticJsonPatch),
        new("an optimistic update does not retry a validation error", ContractTarget.Both, OptimisticValidation),
        new("a watch from a list's version sends each change, in order", ContractTarget.Both, WatchChanges),
        new("a watch with a selector sees objects come and go", ContractTarget.Both, WatchSelector),
        new("a streamed list sends every object, then a bookmark", ContractTarget.Both, WatchStreamedList),
        new("an informer syncs, then follows the changes", ContractTarget.Both, InformerFollows),
        new("an informer of metadata alone", ContractTarget.Both, MetadataInformer),
        new("an informer of one node's pods", ContractTarget.Both, NodeInformer),
        new("label selectors, full grammar", ContractTarget.Both, LabelSelectors),
        new("field selector on the name", ContractTarget.Both, FieldSelector),
        new("apply creates, merges, and records its field manager", ContractTarget.Both, Apply),
        new("apply without force conflicts with another manager", ContractTarget.Both, ApplyConflict),
        new("an apply removes what it no longer names and no one else owns", ContractTarget.Both, ApplyPrunes),
        new("an apply merges a list by its keys, a default among them", ContractTarget.Both, ApplyKeyedList),
        new("an apply on /status and one on the resource are apart, under one manager", ContractTarget.Both, ApplyStatusApart),
        new("a strategic merge patch merges a list by its key, and a custom resource refuses it", ContractTarget.Both, StrategicMergePatch),
        new("a built-in type does not keep an empty map, a custom resource does", ContractTarget.Both, EmptiesNotKept),
        new("a replace without a version is refused by a custom resource and a lease", ContractTarget.Both, ReplaceWithoutVersion),
        new("a write that changes nothing makes no version", ContractTarget.Both, WritesWithoutEffect),
        new("a write that names another uid is refused, but on /status by a patch", ContractTarget.Both, AnotherUid),
        new("an apply of an object as read is refused", ContractTarget.Both, ApplyOfWhatWasRead),
        new("an apply that empties a map it names is Invalid on a custom resource", ContractTarget.Both, ApplyEmptied),
        new("a status writer applies a map that lost its last entry, and an empty status", ContractTarget.Both, StatusWriterEmptied),
        new("a cluster-scoped resource lives outside namespaces", ContractTarget.Both, ClusterScoped),
        new("an unknown namespace's object is not found", ContractTarget.RealOnly, UnknownNamespace),
        new("a lease keeps an empty holder, its microseconds and its creation time", ContractTarget.Both, LeaseFields),
        new("an access review answers for a user and all their groups", ContractTarget.RealOnly, AccessReview),
        new("a quantity is written as the API server writes it", ContractTarget.RealOnly, CanonicalQuantities),
        new("a replace that changes nothing keeps the version, so each renewal moves renewTime", ContractTarget.Both, UnchangedReplace),
        new("an elector leads, renews, and hands the lease over on release", ContractTarget.Both, ElectorRelease),
        new("an elector takes a lease whose holder went silent", ContractTarget.Both, ElectorTakeover),
        new("a deposed leader learns it at its next renewal", ContractTarget.Both, ElectorDeposed),
        new("a resource lease is taken, renewed and released under its version", ContractTarget.Both, ResourceLeaseCycle),
        new("a CAS register absorbs a label and refuses a stale revision", ContractTarget.Both, CasRegisterStale),
        new("sixteen CAS writers race for each revision, one wins", ContractTarget.Both, CasRegisterRace),
        new("an operation lock decided on a stale copy is refused", ContractTarget.Both, OperationLockStale),
        new("an execution epoch judges a silent epoch and deletes it past retention", ContractTarget.Both, EpochJudges),
        new("a heartbeat lease is created, then renewed by a patch", ContractTarget.Both, Heartbeat),
        new("an authority kept in a Secret issues, keeps and renews a leaf", ContractTarget.Both, SecretBackedAuthorityCase),
        new("events are written, counted, replaced and continued", ContractTarget.Both, EventsCase),
        new("a status writer skips, writes over an annotation, and reports another writer", ContractTarget.Both, StatusWriterMergeCase),
        new("a status writer applies, and not to an object recreated under its name", ContractTarget.Both, StatusWriterApplyCase),
        new("a resource without a status, its zero defaults and its nulls", ContractTarget.Both, NoStatusCase),
        new("a pause leaves an applied status in place, and the resumed controller has it back", ContractTarget.Both, PauseCase),
        new("replace-or-create creates then replaces; a Secret's key read, a missing one null", ContractTarget.Both, ReplaceOrCreateCase),
        new("a CRD installer applies, waits for Established, opens its gate, and leaves another owner alone", ContractTarget.Both, CrdInstallerCase),
        new("a generated CRD is accepted, defaults and enforces each facet", ContractTarget.Both, GeneratedCrdCase),
        new("the generated RBAC and Deployment are accepted", ContractTarget.RealOnly, GeneratedManifestsCase),
        new("an impersonating client is judged as the user and the group it acts as", ContractTarget.RealOnly, ImpersonationCase),
        new("a CSR is checked, approved and signed by the signer, a stranger's denied, its requestor stamped", ContractTarget.Both, CertificateSigningCase),
        new("an exec upgrades over HTTP/1.1 to the exec handler, whose refusals are statuses", ContractTarget.Both, ExecRefusals),
    ];

    private static V1ConfigMap ConfigMap(ContractContext context, string name, Dictionary<string, string>? labels = null)
        => new() { Metadata = new V1ObjectMeta { Name = name, Namespace = context.Namespace, Labels = labels }, Data = new() { ["k"] = "v" } };

    private static Widget NewWidget(ContractContext context, string name, int size = 1)
        => new() { Metadata = new V1ObjectMeta { Name = name, Namespace = context.Namespace }, Spec = new WidgetSpec { Size = size, Replicas = 1 } };

    private static async Task CreateThenGet(ContractContext c)
    {
        V1ConfigMap created = await c.Api.CreateAsync(ConfigMap(c, "a"), cancellationToken: c.CancellationToken);
        Check.True(!string.IsNullOrEmpty(created.Metadata?.Uid), "a uid");
        Check.True(!string.IsNullOrEmpty(created.Metadata?.ResourceVersion), "a resource version");
        Check.True(created.Metadata?.CreationTimestamp is not null, "a creation timestamp");
        V1ConfigMap? read = await c.Api.GetAsync<V1ConfigMap>(c.Namespace, "a", c.CancellationToken);
        Check.Equal("v", read?.Data?["k"], "data.k");
        Check.Equal(created.Metadata!.Uid, read!.Metadata!.Uid, "uid");
        Check.Equal("v1", read.ApiVersion, "apiVersion");
        Check.Equal("ConfigMap", read.Kind, "kind");
    }

    private static async Task GetMissing(ContractContext c)
        => Check.True(await c.Api.GetAsync<V1ConfigMap>(c.Namespace, "missing", c.CancellationToken) is null, "null");

    private static async Task CreateTwice(ContractContext c)
    {
        await c.Api.CreateAsync(ConfigMap(c, "a"), cancellationToken: c.CancellationToken);
        KubernetesApiException refused = await Check.RefusedAsync(
            () => c.Api.CreateAsync(ConfigMap(c, "a"), cancellationToken: c.CancellationToken).AsTask(),
            e => e.IsAlreadyExists, "409 AlreadyExists");
        Check.True(!refused.IsConflict, "AlreadyExists not to count as a stale write");
        Check.True(await c.Api.CreateIfAbsentAsync(ConfigMap(c, "a"), cancellationToken: c.CancellationToken) is null, "create-if-absent to be null");
    }

    private static async Task GenerateName(ContractContext c)
    {
        var map = new V1ConfigMap { Metadata = new V1ObjectMeta { GenerateName = "gen-", Namespace = c.Namespace } };
        V1ConfigMap created = await c.Api.CreateAsync(map, cancellationToken: c.CancellationToken);
        Check.True(created.Metadata?.Name is { Length: > 4 } name && name.StartsWith("gen-", StringComparison.Ordinal), "a generated name");
    }

    private static async Task DryRunCreate(ContractContext c)
    {
        V1ConfigMap answered = await c.Api.CreateAsync(ConfigMap(c, "dry"), new WriteOptions { DryRun = true }, c.CancellationToken);
        Check.Equal("dry", answered.Metadata?.Name, "the answered name");
        Check.True(await c.Api.GetAsync<V1ConfigMap>(c.Namespace, "dry", c.CancellationToken) is null, "nothing stored");
    }

    private static async Task StaleReplace(ContractContext c)
    {
        V1ConfigMap created = await c.Api.CreateAsync(ConfigMap(c, "a"), cancellationToken: c.CancellationToken);
        created.Data!["k"] = "w";
        V1ConfigMap replaced = await c.Api.ReplaceAsync(created, cancellationToken: c.CancellationToken);
        Check.True(replaced.Metadata!.ResourceVersion != created.Metadata!.ResourceVersion, "a new version");
        created.Data["k"] = "x";
        await Check.RefusedAsync(() => c.Api.ReplaceAsync(created, cancellationToken: c.CancellationToken).AsTask(),
            e => e.IsConflict && e.StatusCode == HttpStatusCode.Conflict, "409 Conflict");
    }

    private static async Task JsonPatchTestFails(ContractContext c)
    {
        await c.Api.CreateAsync(ConfigMap(c, "a"), cancellationToken: c.CancellationToken);
        using var patch = new JsonPatchBuilder().Test("/metadata/resourceVersion", "1").Add("/data/k", "changed");
        await Check.RefusedAsync(() => c.Api.PatchAsync<V1ConfigMap>(c.Namespace, "a", patch.Build(), cancellationToken: c.CancellationToken).AsTask(),
            e => e.IsPatchNotApplicable && !e.IsInvalid, "422, a patch that does not apply");
        Check.Equal("v", (await c.Api.GetAsync<V1ConfigMap>(c.Namespace, "a", c.CancellationToken))!.Data!["k"], "the unchanged data");
    }

    private static async Task JsonPatchMissingPath(ContractContext c)
    {
        await c.Api.CreateAsync(ConfigMap(c, "a"), cancellationToken: c.CancellationToken);
        using var patch = new JsonPatchBuilder().Remove(JsonPointer.Annotation("missing"));
        await Check.RefusedAsync(() => c.Api.PatchAsync<V1ConfigMap>(c.Namespace, "a", patch.Build(), cancellationToken: c.CancellationToken).AsTask(),
            e => e.IsPatchNotApplicable, "422, a patch that does not apply");
    }

    private static async Task JsonPatchEscapes(ContractContext c)
    {
        V1ConfigMap created = await c.Api.CreateAsync(ConfigMap(c, "a"), cancellationToken: c.CancellationToken);
        using var patch = new JsonPatchBuilder()
            .Test("/metadata/resourceVersion", created.Metadata!.ResourceVersion)
            .Add<RawJson>("/metadata/annotations", RawJson.Parse("{}"))
            .Add(JsonPointer.Annotation("example.com/owner"), "x");
        V1ConfigMap patched = await c.Api.PatchAsync<V1ConfigMap>(c.Namespace, "a", patch.Build(), cancellationToken: c.CancellationToken);
        Check.Equal("x", patched.Metadata?.Annotations?["example.com/owner"], "the annotation");
    }

    // Annotation and label keys are qualified names: '~' is refused, which also keeps the fake honest.
    private static async Task InvalidAnnotationKey(ContractContext c)
    {
        V1ConfigMap map = ConfigMap(c, "a");
        map.Metadata!.Annotations = new() { ["example.com/a~b"] = "x" };
        await Check.RefusedAsync(() => c.Api.CreateAsync(map, cancellationToken: c.CancellationToken).AsTask(),
            e => e.IsInvalid, "422 Invalid");
        V1ConfigMap labelled = ConfigMap(c, "b", new() { ["tier"] = "not a valid value" });
        await Check.RefusedAsync(() => c.Api.CreateAsync(labelled, cancellationToken: c.CancellationToken).AsTask(),
            e => e.IsInvalid, "422 Invalid for a label value with spaces");
    }

    private static async Task StaleMergePatch(ContractContext c)
    {
        await c.Api.CreateAsync(ConfigMap(c, "a"), cancellationToken: c.CancellationToken);
        await Check.RefusedAsync(() => c.Api.PatchAsync<V1ConfigMap>(c.Namespace, "a",
                KubernetesPatch.FromJson(PatchType.Merge, """{"metadata":{"resourceVersion":"1"},"data":{"k":"x"}}"""), cancellationToken: c.CancellationToken).AsTask(),
            e => e.IsConflict, "409 Conflict");
    }

    private static async Task MergePatchNull(ContractContext c)
    {
        V1ConfigMap map = ConfigMap(c, "a");
        map.Data!["gone"] = "soon";
        await c.Api.CreateAsync(map, cancellationToken: c.CancellationToken);
        V1ConfigMap patched = await c.Api.PatchAsync<V1ConfigMap>(c.Namespace, "a",
            KubernetesPatch.FromJson(PatchType.Merge, """{"data":{"gone":null,"new":"x"}}"""), cancellationToken: c.CancellationToken);
        Check.True(!patched.Data!.ContainsKey("gone"), "the member removed");
        Check.Equal("x", patched.Data["new"], "the member added");
        Check.Equal("v", patched.Data["k"], "the member kept");
    }

    private static async Task StatusSubresource(ContractContext c)
    {
        Widget widget = NewWidget(c, "w");
        widget.Status = new WidgetStatus { Phase = "Ignored" };
        Widget created = await c.Api.CreateAsync(widget, cancellationToken: c.CancellationToken);
        Check.True(created.Status is null, "the status dropped on create");

        Widget withStatus = await c.Api.PatchStatusAsync<Widget>(c.Namespace, "w",
            KubernetesPatch.FromJson(PatchType.Merge, """{"status":{"phase":"Ready"},"spec":{"size":9}}"""), cancellationToken: c.CancellationToken);
        Check.Equal("Ready", withStatus.Status?.Phase, "the status written");
        Check.Equal(1, withStatus.Spec?.Size, "the spec untouched by /status");

        Widget patched = await c.Api.PatchAsync<Widget>(c.Namespace, "w",
            KubernetesPatch.FromJson(PatchType.Merge, """{"status":{"phase":"Lost"},"spec":{"size":2}}"""), cancellationToken: c.CancellationToken);
        Check.Equal("Ready", patched.Status?.Phase, "the status untouched by the object");
        Check.Equal(2, patched.Spec?.Size, "the spec written");

        withStatus.Status!.Phase = "Replaced";
        withStatus.Metadata!.ResourceVersion = patched.Metadata!.ResourceVersion;
        Widget replaced = await c.Api.ReplaceStatusAsync(withStatus, cancellationToken: c.CancellationToken);
        Check.Equal("Replaced", replaced.Status?.Phase, "the status replaced");
        Check.Equal(2, replaced.Spec?.Size, "the spec kept by a status replace");
    }

    private static async Task Generation(ContractContext c)
    {
        Widget created = await c.Api.CreateAsync(NewWidget(c, "w"), cancellationToken: c.CancellationToken);
        Check.Equal(1L, created.Metadata?.Generation, "generation on create");
        Widget labelled = await c.Api.PatchAsync<Widget>(c.Namespace, "w",
            KubernetesPatch.FromJson(PatchType.Merge, """{"metadata":{"labels":{"a":"b"}}}"""), cancellationToken: c.CancellationToken);
        Check.Equal(1L, labelled.Metadata?.Generation, "generation after a metadata change");
        Widget statused = await c.Api.PatchStatusAsync<Widget>(c.Namespace, "w",
            KubernetesPatch.FromJson(PatchType.Merge, """{"status":{"phase":"Ready"}}"""), cancellationToken: c.CancellationToken);
        Check.Equal(1L, statused.Metadata?.Generation, "generation after a status change");
        Widget resized = await c.Api.PatchAsync<Widget>(c.Namespace, "w",
            KubernetesPatch.FromJson(PatchType.Merge, """{"spec":{"size":5}}"""), cancellationToken: c.CancellationToken);
        Check.Equal(2L, resized.Metadata?.Generation, "generation after a spec change");
        Widget same = await c.Api.PatchAsync<Widget>(c.Namespace, "w",
            KubernetesPatch.FromJson(PatchType.Merge, """{"spec":{"size":5}}"""), cancellationToken: c.CancellationToken);
        Check.Equal(2L, same.Metadata?.Generation, "generation after a patch that changes nothing");
    }

    /// <summary>
    /// The canonical form of a quantity, which decides whether an object read back differs from the one sent. On a bare
    /// quantity: a <c>ResourceList</c> also rounds up to the thousandth.
    /// </summary>
    private static async Task CanonicalQuantities(ContractContext c)
    {
        string[] texts =
        [
            "0", "3.0", "1.5", "1.10", "0.1", "0.5", "100m", "1000m", "1500m", "1000", "1024", "1500", "5k", "1000k", "1.5k", "1E", "1.5E", "100E",
            "1e2", "1e3", "15e2", "12e6", "1e18", "1e21", "1e25", "100e-3", "1e-3",
            "1024Ki", "1000Mi", "1024Mi", "1.5Gi", "0.1Gi", "0.1Mi", "0.5Ki", "1.0001Ki",
            "1.0005", "1234567890.123456789", "9223372036854775807", "10000000000000000000",
            "0.0000000001", "0.00000000000000000000000000000000000000001", "0.3333333333333333333333333333333333",
        ];
        var different = new List<string>();
        foreach (string text in texts)
        {
            string ours = ResourceQuantity.Parse(text).ToString();
            if (await StoredAsync(text) is var theirs && ours != theirs)
            {
                different.Add($"{text}: {theirs}, not {ours}");
            }
        }
        // Texts the API server keeps as they came, or whose zeros it loses before 1.38: what we write of them is stored as is.
        foreach (string text in (string[])["+5", "01", "1E3", "2.5e1", "5E-3", "1000E", "10000E"])
        {
            string ours = ResourceQuantity.Parse(text).ToString();
            if (await StoredAsync(ours) is var theirs && ours != theirs)
            {
                different.Add($"{text}, sent as {ours}: {theirs}");
            }
        }
        Check.Equal("", string.Join("; ", different), "the forms that differ");

        async Task<string> StoredAsync(string text)
        {
            using var body = new StringContent("""{"apiVersion":"storage.k8s.io/v1","kind":"CSIStorageCapacity","metadata":{"name":"q"},"storageClassName":"s","capacity":"$"}"""
                .Replace("$", text, StringComparison.Ordinal), System.Text.Encoding.UTF8, "application/json");
            using HttpResponseMessage response = await c.Api.SendAsync(HttpMethod.Post,
                $"/apis/storage.k8s.io/v1/namespaces/{c.Namespace}/csistoragecapacities?dryRun=All", body, c.CancellationToken);
            string answer = await response.Content.ReadAsStringAsync(c.CancellationToken);
            const string Before = "\"capacity\":\"";
            int start = answer.IndexOf(Before, StringComparison.Ordinal) + Before.Length;
            Check.True(start >= Before.Length, $"a capacity of {text} accepted: {answer}");
            return answer[start..answer.IndexOf('"', start)];
        }
    }

    private static async Task Scale(ContractContext c)
    {
        await c.Api.CreateAsync(NewWidget(c, "w"), cancellationToken: c.CancellationToken);
        V1Scale? scale = await c.Api.GetScaleAsync<Widget>(c.Namespace, "w", c.CancellationToken);
        Check.Equal(1, scale?.Spec?.Replicas, "spec.replicas through /scale");
        V1Scale scaled = await c.Api.ScaleAsync<Widget>(c.Namespace, "w", 3, c.CancellationToken);
        Check.Equal(3, scaled.Spec?.Replicas, "the scale written");
        Check.Equal(3, (await c.Api.GetAsync<Widget>(c.Namespace, "w", c.CancellationToken))?.Spec?.Replicas, "the object's replicas");
    }

    private static async Task DeleteWithFinalizers(ContractContext c)
    {
        V1ConfigMap map = ConfigMap(c, "a");
        map.Metadata!.Finalizers = ["example.com/cleanup"];
        await c.Api.CreateAsync(map, cancellationToken: c.CancellationToken);
        Check.True(await c.Api.DeleteAsync<V1ConfigMap>(c.Namespace, "a", cancellationToken: c.CancellationToken), "the delete accepted");
        V1ConfigMap? deleting = await c.Api.GetAsync<V1ConfigMap>(c.Namespace, "a", c.CancellationToken);
        Check.True(deleting?.Metadata?.DeletionTimestamp is not null, "a deletion timestamp, the object kept");

        await Check.RefusedAsync(() => c.Api.PatchAsync<V1ConfigMap>(c.Namespace, "a",
                KubernetesPatch.FromJson(PatchType.Merge, """{"metadata":{"finalizers":["example.com/cleanup","example.com/late"]}}"""), cancellationToken: c.CancellationToken).AsTask(),
            e => e.StatusCode == HttpStatusCode.UnprocessableEntity, "422 for a finalizer added during deletion");

        await c.Api.PatchAsync<V1ConfigMap>(c.Namespace, "a",
            KubernetesPatch.FromJson(PatchType.Merge, """{"metadata":{"finalizers":null}}"""), cancellationToken: c.CancellationToken);
        Check.True(await c.Api.GetAsync<V1ConfigMap>(c.Namespace, "a", c.CancellationToken) is null, "the object gone with its last finalizer");
    }

    private static async Task DeletePreconditions(ContractContext c)
    {
        V1ConfigMap created = await c.Api.CreateAsync(ConfigMap(c, "a"), cancellationToken: c.CancellationToken);
        await Check.RefusedAsync(() => c.Api.DeleteAsync<V1ConfigMap>(c.Namespace, "a", new DeleteOptions { Uid = "00000000-0000-0000-0000-000000000000" }, c.CancellationToken).AsTask(),
            e => e.IsConflict, "409 for another incarnation");
        await Check.RefusedAsync(() => c.Api.DeleteAsync<V1ConfigMap>(c.Namespace, "a", new DeleteOptions { ResourceVersion = "1" }, c.CancellationToken).AsTask(),
            e => e.IsConflict, "409 for a stale version");
        Check.True(await c.Api.DeleteAsync<V1ConfigMap>(c.Namespace, "a",
            new DeleteOptions { Uid = created.Metadata!.Uid, ResourceVersion = created.Metadata.ResourceVersion }, c.CancellationToken), "the delete accepted");
        Check.True(await c.Api.GetAsync<V1ConfigMap>(c.Namespace, "a", c.CancellationToken) is null, "the object gone");
    }

    private static async Task DeleteMissing(ContractContext c)
        => Check.True(!await c.Api.DeleteAsync<V1ConfigMap>(c.Namespace, "missing", cancellationToken: c.CancellationToken), "false");

    private static async Task ListPages(ContractContext c)
    {
        for (int i = 0; i < 7; i++)
        {
            await c.Api.CreateAsync(ConfigMap(c, "m" + i), cancellationToken: c.CancellationToken);
        }
        KubernetesList<V1ConfigMap> page = await c.Api.ListAsync<V1ConfigMap>(c.Namespace, new ListOptions { Limit = 3 }, cancellationToken: c.CancellationToken);
        Check.Equal(3, page.Items.Count, "the first page");
        Check.True(!string.IsNullOrEmpty(page.Metadata?.Continue), "a continue token");
        Check.True(!string.IsNullOrEmpty(page.Metadata?.ResourceVersion), "a list version");
        KubernetesList<V1ConfigMap> all = await c.Api.ListAllAsync<V1ConfigMap>(c.Namespace, new ListOptions { Limit = 3 }, c.CancellationToken);
        int ours = 0;
        foreach (V1ConfigMap item in all.Items)
        {
            if (item.Metadata!.Name!.StartsWith('m'))
            {
                ours++;
            }
        }
        Check.Equal(7, ours, "every item over the pages");
        Check.True(string.IsNullOrEmpty(all.Metadata?.Continue), "no continue token left");
    }

    private static async Task EnumeratePages(ContractContext c)
    {
        for (int i = 0; i < 5; i++)
        {
            await c.Api.CreateAsync(ConfigMap(c, "e" + i), cancellationToken: c.CancellationToken);
        }
        var names = new List<string>();
        await foreach (V1ConfigMap item in c.Api.EnumerateAsync<V1ConfigMap>(c.Namespace, new ListOptions { Limit = 2 }, c.CancellationToken))
        {
            if (item.Metadata!.Name!.StartsWith('e'))
            {
                names.Add(item.Metadata.Name);
            }
        }
        Check.Equal("e0,e1,e2,e3,e4", string.Join(',', names), "every item, in order, over three pages");
    }

    private static async Task PartialMetadata(ContractContext c)
    {
        var secret = new V1Secret
        {
            Metadata = new V1ObjectMeta { Name = "s", Namespace = c.Namespace, Labels = new() { ["app"] = "x" } },
            StringData = new() { ["password"] = "hidden" },
        };
        await c.Api.CreateAsync(secret, cancellationToken: c.CancellationToken);
        await c.Api.CreateAsync(new V1Secret { Metadata = new V1ObjectMeta { Name = "t", Namespace = c.Namespace } }, cancellationToken: c.CancellationToken);

        V1PartialObjectMetadata? one = await c.Api.GetMetadataAsync<V1Secret>(c.Namespace, "s", c.CancellationToken);
        Check.Equal("PartialObjectMetadata", one?.Kind, "kind");
        Check.Equal("meta.k8s.io/v1", one?.ApiVersion, "apiVersion");
        Check.Equal("x", one?.Metadata?.Labels?["app"], "the labels");
        Check.True(!string.IsNullOrEmpty(one?.Metadata?.Uid), "the uid");
        Check.True(await c.Api.GetMetadataAsync<V1Secret>(c.Namespace, "missing", c.CancellationToken) is null, "null for a missing object");

        V1PartialObjectMetadataList page = await c.Api.ListMetadataAsync<V1Secret>(c.Namespace, new ListOptions { Limit = 1 }, cancellationToken: c.CancellationToken);
        Check.Equal("PartialObjectMetadataList", page.Kind, "list kind");
        Check.Equal(1, page.Items?.Count, "one item a page");
        Check.Equal("PartialObjectMetadata", page.Items?[0].Kind, "item kind");
        Check.True(!string.IsNullOrEmpty(page.Metadata?.Continue), "a continue token");
        V1PartialObjectMetadataList rest = await c.Api.ListMetadataAsync<V1Secret>(c.Namespace, new ListOptions { Limit = 1 }, page.Metadata!.Continue, c.CancellationToken);
        Check.Equal("t", rest.Items?[0].Metadata?.Name, "the second page");

        // A patch too: the object patched whole, its metadata alone sent back.
        PartialObjectMetadata<V1Secret> patched = await c.Api.PatchAsync<PartialObjectMetadata<V1Secret>>(c.Namespace, "s",
            KubernetesPatch.FromJson(PatchType.Merge, """{"metadata":{"labels":{"app":"y"}},"data":{"password":"b3RoZXI="}}"""), cancellationToken: c.CancellationToken);
        Check.Equal("PartialObjectMetadata", patched.Kind, "kind of what a patch answers");
        Check.Equal("y", patched.Metadata?.Labels?["app"], "the label patched");
        V1Secret stored = (await c.Api.GetAsync<V1Secret>(c.Namespace, "s", c.CancellationToken))!;
        Check.Equal("other", System.Text.Encoding.UTF8.GetString(stored.Data!["password"]), "the data patched");
    }

    private static async Task StaleGuardedStatusPatch(ContractContext c)
    {
        Widget created = await c.Api.CreateAsync(NewWidget(c, "w"), cancellationToken: c.CancellationToken);
        Widget wanted = (await c.Api.GetAsync<Widget>(c.Namespace, "w", c.CancellationToken))!;
        wanted.Status = new WidgetStatus { Phase = "Ready" };
        KubernetesPatch patch = MergePatch.DiffGuarded(created, wanted)!.Value;
        await c.Api.PatchAsync<Widget>(c.Namespace, "w", KubernetesPatch.FromJson(PatchType.Merge, """{"metadata":{"labels":{"moved":"on"}}}"""), cancellationToken: c.CancellationToken);
        await Check.RefusedAsync(() => c.Api.PatchStatusAsync<Widget>(c.Namespace, "w", patch, cancellationToken: c.CancellationToken).AsTask(),
            e => e.IsConflict, "409 Conflict on /status");
    }

    private static async Task OptimisticUpdate(ContractContext c)
    {
        V1ConfigMap map = ConfigMap(c, "a");
        map.Data!["gone"] = "soon";
        await c.Api.CreateAsync(map, cancellationToken: c.CancellationToken);
        V1ConfigMap? updated = await c.Api.OptimisticUpdateAsync<V1ConfigMap>(c.Namespace, "a", m =>
        {
            m.Data!.Remove("gone");
            m.Data["k"] = "changed";
            (m.Metadata!.Labels ??= [])["app"] = "x";
        }, cancellationToken: c.CancellationToken);
        Check.Equal("changed", updated?.Data?["k"], "the value changed");
        Check.True(updated?.Data?.ContainsKey("gone") == false, "the member removed");
        Check.Equal("x", updated?.Metadata?.Labels?["app"], "the label added");

        V1ConfigMap? same = await c.Api.OptimisticUpdateAsync<V1ConfigMap>(c.Namespace, "a", m => m.Data!["k"] = "changed", cancellationToken: c.CancellationToken);
        Check.Equal(updated!.Metadata!.ResourceVersion, same?.Metadata?.ResourceVersion, "no write when nothing changed");
        Check.True(await c.Api.OptimisticUpdateAsync<V1ConfigMap>(c.Namespace, "missing", _ => { }, cancellationToken: c.CancellationToken) is null,
            "null for a missing object");
    }

    // What stands in for impersonating several groups (docs/guide.md).
    private static async Task AccessReview(ContractContext c)
    {
        V1SubjectAccessReview Review(params string[] groups) => new()
        {
            Spec = new V1SubjectAccessReviewSpec
            {
                User = "someone",
                Groups = [.. groups],
                ResourceAttributes = new V1ResourceAttributes { Group = "apps", Resource = "deployments", Verb = "patch", Namespace = c.Namespace, Name = "d" },
            },
        };
        Check.True((await c.Api.CreateAsync(Review("developers", "system:masters"), cancellationToken: c.CancellationToken)).Status?.Allowed == true, "allowed by the second group");
        Check.True((await c.Api.CreateAsync(Review("developers", "operators"), cancellationToken: c.CancellationToken)).Status?.Allowed == false, "refused to groups without the right");
    }

    private static async Task PartialModel(ContractContext c)
    {
        static V1IngressRule Rule(string host, string service) => new()
        {
            Host = host,
            Http = new V1HTTPIngressRuleValue
            {
                Paths =
                [
                    new V1HTTPIngressPath
                    {
                        Path = "/", PathType = "Prefix",
                        Backend = new V1IngressBackend { Service = new V1IngressServiceBackend { Name = service, Port = new V1ServiceBackendPort { Number = 80 } } },
                    },
                ],
            },
        };
        static string Rules(V1Ingress? ingress) => string.Join(", ", ingress!.Spec!.Rules!.Select(r => r.Host + " " + r.Http?.Paths?[0].Backend?.Service?.Name));

        await c.Api.CreateAsync(new V1Ingress
        {
            Metadata = new V1ObjectMeta { Name = "i", Namespace = c.Namespace },
            Spec = new V1IngressSpec { Rules = [Rule("a.example.com", "a"), Rule("b.example.com", "b")] },
        }, cancellationToken: c.CancellationToken);

        // The model knows the hosts alone: the services behind them stay.
        await c.Api.OptimisticUpdateAsync<IngressHosts>(c.Namespace, "i", i => i.Spec!.Rules![0].Host = "a2.example.com", cancellationToken: c.CancellationToken);
        Check.Equal("a2.example.com a, b.example.com b", Rules(await c.Api.GetAsync<V1Ingress>(c.Namespace, "i", c.CancellationToken)), "a host changed");
        await c.Api.OptimisticUpdateAsync<IngressHosts>(c.Namespace, "i", i => i.Spec!.Rules!.Reverse(), cancellationToken: c.CancellationToken);
        Check.Equal("b.example.com b, a2.example.com a", Rules(await c.Api.GetAsync<V1Ingress>(c.Namespace, "i", c.CancellationToken)), "the rules reversed");

        // A mutating webhook's answer, applied as the API server does: its patch, sent as is.
        using HttpResponseMessage raw = await c.Api.SendAsync(HttpMethod.Get, $"/apis/networking.k8s.io/v1/namespaces/{c.Namespace}/ingresses/i", cancellationToken: c.CancellationToken);
        string review = """{"apiVersion":"admission.k8s.io/v1","kind":"AdmissionReview","request":{"uid":"u","operation":"UPDATE","object":"""
            + await raw.Content.ReadAsStringAsync(c.CancellationToken) + "}}";
        byte[] answer = await Admission.AdmissionHandler.MutateAsync<IngressHosts>(System.Text.Encoding.UTF8.GetBytes(review), (_, i, _) =>
        {
            (i.Metadata!.Labels ??= [])["mutated/by"] = "contract";
            i.Spec!.Rules![0].Host = "b2.example.com";
            return new(Admission.AdmissionVerdict.Allow());
        }, cancellationToken: c.CancellationToken);
        byte[] patch = Formats.SimdJson.SimdJsonSerializer.Deserialize<Admission.AdmissionReview>(answer)!.Response!.Patch!;
        V1Ingress mutated = await c.Api.PatchAsync<V1Ingress>(c.Namespace, "i", KubernetesPatch.FromJson(PatchType.Json, System.Text.Encoding.UTF8.GetString(patch)),
            cancellationToken: c.CancellationToken);
        Check.Equal("contract", mutated.Metadata?.Labels?["mutated/by"], "a label on an object that had none");
        Check.Equal("b2.example.com b, a2.example.com a", Rules(mutated), "a host mutated");
    }

    private static async Task OptimisticUpdateConflict(ContractContext c)
    {
        await c.Api.CreateAsync(ConfigMap(c, "a"), cancellationToken: c.CancellationToken);
        int calls = 0;
        V1ConfigMap? updated = await c.Api.OptimisticUpdateAsync<V1ConfigMap>(c.Namespace, "a", m =>
        {
            if (++calls == 1)
            {
                // Another writer gets in between the read and the write.
                c.Api.PatchAsync<V1ConfigMap>(c.Namespace, "a", KubernetesPatch.FromJson(PatchType.Merge, """{"data":{"other":"first"}}"""),
                    cancellationToken: c.CancellationToken).AsTask().GetAwaiter().GetResult();
            }
            m.Data!["k"] = "mine";
        }, cancellationToken: c.CancellationToken);
        Check.Equal(2, calls, "a second attempt");
        Check.Equal("mine", updated?.Data?["k"], "our change");
        Check.Equal("first", updated?.Data?["other"], "the other writer's change kept");
    }

    private static async Task OptimisticStatusUpdate(ContractContext c)
    {
        await c.Api.CreateAsync(NewWidget(c, "w", size: 1), cancellationToken: c.CancellationToken);
        Widget? updated = await c.Api.OptimisticUpdateStatusAsync<Widget>(c.Namespace, "w", w =>
        {
            w.Status = new WidgetStatus { Phase = "Ready", Replicas = 1 };
            w.Spec!.Size = 9;
        }, cancellationToken: c.CancellationToken);
        Check.Equal("Ready", updated?.Status?.Phase, "the status written");
        Check.Equal(1, updated?.Spec?.Size, "the spec not sent");
        Widget? again = await c.Api.OptimisticUpdateAsync<Widget>(c.Namespace, "w", w => w.Status!.Phase = "Ignored", cancellationToken: c.CancellationToken);
        Check.Equal(updated!.Metadata!.ResourceVersion, again?.Metadata?.ResourceVersion, "a status change through the object writes nothing");
    }

    private static async Task OptimisticJsonPatch(ContractContext c)
    {
        await c.Api.CreateAsync(ConfigMap(c, "a"), cancellationToken: c.CancellationToken);
        int calls = 0;
        V1ConfigMap? patched = await c.Api.OptimisticPatchAsync<V1ConfigMap>(c.Namespace, "a", (m, patch) =>
        {
            string seen = m.Data!["k"];
            if (++calls == 1)
            {
                c.Api.PatchAsync<V1ConfigMap>(c.Namespace, "a", KubernetesPatch.FromJson(PatchType.Merge, """{"data":{"k":"moved"}}"""),
                    cancellationToken: c.CancellationToken).AsTask().GetAwaiter().GetResult();
            }
            patch.Test("/data/k", seen).Replace("/data/k", seen + "+1");
        }, cancellationToken: c.CancellationToken);
        Check.Equal(2, calls, "a second attempt after the failed test");
        Check.Equal("moved+1", patched?.Data?["k"], "the patch built on the fresh read");
    }

    private static async Task OptimisticValidation(ContractContext c)
    {
        await c.Api.CreateAsync(ConfigMap(c, "a"), cancellationToken: c.CancellationToken);
        int calls = 0;
        await Check.RefusedAsync(() => c.Api.OptimisticUpdateAsync<V1ConfigMap>(c.Namespace, "a", m =>
        {
            calls++;
            (m.Metadata!.Annotations ??= [])["~bad"] = "x";
        }, cancellationToken: c.CancellationToken).AsTask(), e => e.IsInvalid, "422 Invalid");
        Check.Equal(1, calls, "one attempt only");
    }

    private static async Task WatchChanges(ContractContext c)
    {
        string from = (await c.Api.ListAsync<V1ConfigMap>(c.Namespace, cancellationToken: c.CancellationToken)).Metadata!.ResourceVersion!;
        await using var watch = new WatchProbe<V1ConfigMap>(c.Api, c.Namespace, new WatchOptions { ResourceVersion = from }, c.CancellationToken);
        V1ConfigMap created = await c.Api.CreateAsync(ConfigMap(c, "a"), cancellationToken: c.CancellationToken);
        V1ConfigMap patched = await c.Api.PatchAsync<V1ConfigMap>(c.Namespace, "a",
            KubernetesPatch.FromJson(PatchType.Merge, """{"data":{"k":"w"}}"""), cancellationToken: c.CancellationToken);
        await c.Api.DeleteAsync<V1ConfigMap>(c.Namespace, "a", cancellationToken: c.CancellationToken);

        WatchEvent<V1ConfigMap> added = await watch.NextChangeAsync();
        Check.Equal(WatchEventType.Added, added.Type, "first event");
        Check.Equal(created.Metadata!.ResourceVersion, added.ResourceVersion, "the created version");
        WatchEvent<V1ConfigMap> modified = await watch.NextChangeAsync();
        Check.Equal(WatchEventType.Modified, modified.Type, "second event");
        Check.Equal("w", modified.Object?.Data?["k"], "the change in the event");
        Check.Equal(patched.Metadata!.ResourceVersion, modified.ResourceVersion, "the patched version");
        WatchEvent<V1ConfigMap> deleted = await watch.NextChangeAsync();
        Check.Equal(WatchEventType.Deleted, deleted.Type, "third event");
        Check.Equal("a", deleted.Object?.Metadata?.Name, "the deleted object");
        Check.True(long.Parse(deleted.ResourceVersion!, System.Globalization.CultureInfo.InvariantCulture)
            > long.Parse(patched.Metadata.ResourceVersion!, System.Globalization.CultureInfo.InvariantCulture), "a version of its own for the deletion");
    }

    private static async Task WatchSelector(ContractContext c)
    {
        string from = (await c.Api.ListAsync<V1ConfigMap>(c.Namespace, cancellationToken: c.CancellationToken)).Metadata!.ResourceVersion!;
        await using var watch = new WatchProbe<V1ConfigMap>(c.Api, c.Namespace,
            new WatchOptions { ResourceVersion = from, LabelSelector = "app=x" }, c.CancellationToken);
        await c.Api.CreateAsync(ConfigMap(c, "a", new() { ["app"] = "x" }), cancellationToken: c.CancellationToken);
        await c.Api.CreateAsync(ConfigMap(c, "b", new() { ["app"] = "y" }), cancellationToken: c.CancellationToken);
        await c.Api.PatchAsync<V1ConfigMap>(c.Namespace, "a", KubernetesPatch.FromJson(PatchType.Merge, """{"metadata":{"labels":{"app":"y"}}}"""), cancellationToken: c.CancellationToken);
        await c.Api.PatchAsync<V1ConfigMap>(c.Namespace, "b", KubernetesPatch.FromJson(PatchType.Merge, """{"metadata":{"labels":{"app":"x"}}}"""), cancellationToken: c.CancellationToken);

        WatchEvent<V1ConfigMap> first = await watch.NextChangeAsync();
        Check.Equal("Added a", $"{first.Type} {first.Object?.Metadata?.Name}", "a matches");
        WatchEvent<V1ConfigMap> second = await watch.NextChangeAsync();
        Check.Equal("Deleted a", $"{second.Type} {second.Object?.Metadata?.Name}", "a stops matching");
        Check.Equal("x", second.Object?.Metadata?.Labels?["app"], "the deleted event carries the last state that matched");
        WatchEvent<V1ConfigMap> third = await watch.NextChangeAsync();
        Check.Equal("Added b", $"{third.Type} {third.Object?.Metadata?.Name}", "b starts matching");
    }

    private static async Task WatchStreamedList(ContractContext c)
    {
        await c.Api.CreateAsync(ConfigMap(c, "a"), cancellationToken: c.CancellationToken);
        await c.Api.CreateAsync(ConfigMap(c, "b"), cancellationToken: c.CancellationToken);
        await using var watch = new WatchProbe<V1ConfigMap>(c.Api, c.Namespace, new WatchOptions { SendInitialEvents = true }, c.CancellationToken);
        var names = new List<string>();
        while (true)
        {
            WatchEvent<V1ConfigMap> next = await watch.NextAsync();
            if (next.Type == WatchEventType.Bookmark)
            {
                if (next.IsInitialEventsEnd)
                {
                    break;
                }
                continue;
            }
            Check.Equal(WatchEventType.Added, next.Type, "an initial event");
            names.Add(next.Object!.Metadata!.Name!);
        }
        names.Sort(StringComparer.Ordinal);
        Check.Equal("a,b", string.Join(',', names), "every object before the end of the initial events");
        await c.Api.CreateAsync(ConfigMap(c, "c"), cancellationToken: c.CancellationToken);
        WatchEvent<V1ConfigMap> live = await watch.NextChangeAsync();
        Check.Equal("Added c", $"{live.Type} {live.Object?.Metadata?.Name}", "then the changes");
    }

    private static async Task<T> Eventually<T>(Func<T?> probe, string what) where T : class
    {
        for (int i = 0; i < 200; i++)
        {
            if (probe() is { } value)
            {
                return value;
            }
            await Task.Delay(50).ConfigureAwait(false);
        }
        throw new ContractException($"Not within 10 s: {what}.");
    }

    private static async Task InformerFollows(ContractContext c)
    {
        await c.Api.CreateAsync(ConfigMap(c, "a"), cancellationToken: c.CancellationToken);
        await using ResourceInformer<V1ConfigMap> informer = c.Api.Informer<V1ConfigMap>(new InformerOptions { Namespace = c.Namespace });
        await informer.WaitForSyncAsync(c.CancellationToken).WaitAsync(TimeSpan.FromSeconds(20), c.CancellationToken);
        Check.True(informer.TryGet(c.Namespace, "a", out _), "the existing object after the sync");
        await c.Api.PatchAsync<V1ConfigMap>(c.Namespace, "a", KubernetesPatch.FromJson(PatchType.Merge, """{"data":{"k":"w"}}"""), cancellationToken: c.CancellationToken);
        await c.Api.CreateAsync(ConfigMap(c, "b"), cancellationToken: c.CancellationToken);
        await c.Api.DeleteAsync<V1ConfigMap>(c.Namespace, "b", cancellationToken: c.CancellationToken);
        await Eventually(() => informer.TryGet(c.Namespace, "a", out V1ConfigMap? a) && a.Data?["k"] == "w" && !informer.TryGet(c.Namespace, "b", out _) ? a : null,
            "the change of a, b created then deleted");
    }

    private static async Task MetadataInformer(ContractContext c)
    {
        await c.Api.CreateAsync(new V1Secret
        {
            Metadata = new V1ObjectMeta { Name = "s", Namespace = c.Namespace, Labels = new() { ["app"] = "x" } },
            StringData = new() { ["password"] = "hidden" },
        }, cancellationToken: c.CancellationToken);
        await using ResourceInformer<PartialObjectMetadata<V1Secret>> informer = c.Api.Informer<PartialObjectMetadata<V1Secret>>(new InformerOptions { Namespace = c.Namespace });
        await informer.WaitForSyncAsync(c.CancellationToken).WaitAsync(TimeSpan.FromSeconds(20), c.CancellationToken);
        Check.True(informer.TryGet(c.Namespace, "s", out PartialObjectMetadata<V1Secret>? secret), "the secret's metadata");
        Check.Equal("PartialObjectMetadata", secret!.Kind, "metadata alone, as the server sent it");
        Check.Equal("x", secret.Metadata?.Labels?["app"], "the labels");
        await c.Api.PatchAsync<V1Secret>(c.Namespace, "s", KubernetesPatch.FromJson(PatchType.Merge, """{"metadata":{"labels":{"app":"y"}}}"""), cancellationToken: c.CancellationToken);
        PartialObjectMetadata<V1Secret> changed = await Eventually(() => informer.TryGet(c.Namespace, "s", out PartialObjectMetadata<V1Secret>? s) && s.Metadata?.Labels?["app"] == "y" ? s : null,
            "the label change through the watch");
        Check.Equal("PartialObjectMetadata", changed.Kind, "the watch sends metadata alone too");
        PartialObjectMetadata<V1Secret>? one = await c.Api.GetAsync<PartialObjectMetadata<V1Secret>>(c.Namespace, "s", c.CancellationToken);
        Check.Equal("y", one?.Metadata?.Labels?["app"], "a get of metadata alone");
    }

    private static async Task NodeInformer(ContractContext c)
    {
        static V1Pod Pod(ContractContext c, string name, string node) => new()
        {
            Metadata = new V1ObjectMeta { Name = name, Namespace = c.Namespace },
            Spec = new V1PodSpec { NodeName = node, Containers = [new V1Container { Name = "main", Image = "registry.example/app:1" }] },
        };
        // The ServiceAccount admission wants the namespace's default account, which no controller manager makes here.
        await c.Api.CreateIfAbsentAsync(new V1ServiceAccount { Metadata = new V1ObjectMeta { Name = "default", Namespace = c.Namespace } }, cancellationToken: c.CancellationToken);
        await c.Api.CreateAsync(Pod(c, "p1", "node-1"), cancellationToken: c.CancellationToken);
        await c.Api.CreateAsync(Pod(c, "p2", "node-2"), cancellationToken: c.CancellationToken);
        await using ResourceInformer<V1Pod> informer = c.Api.Informer<V1Pod>(new InformerOptions { Namespace = c.Namespace, FieldSelector = "spec.nodeName=node-1" });
        await informer.WaitForSyncAsync(c.CancellationToken).WaitAsync(TimeSpan.FromSeconds(20), c.CancellationToken);
        Check.Equal(1, informer.Count, "the pods of node-1 only");
        Check.True(informer.TryGet(c.Namespace, "p1", out _), "p1");
        await c.Api.CreateAsync(Pod(c, "p3", "node-1"), cancellationToken: c.CancellationToken);
        await Eventually(() => informer.TryGet(c.Namespace, "p3", out V1Pod? p3) ? p3 : null, "a new pod of node-1");
        Check.Equal(2, informer.Count, "still node-1 alone");
    }

    // No kubelet here, so no command runs: what the API server answers before it would call one. The protocol itself is
    // played by the fake (Client.Tests ExecTests).
    private static async Task ExecRefusals(ContractContext c)
    {
        await c.Api.CreateIfAbsentAsync(new V1ServiceAccount { Metadata = new V1ObjectMeta { Name = "default", Namespace = c.Namespace } }, cancellationToken: c.CancellationToken);
        await Check.RefusedAsync(() => c.Api.ExecAsync(c.Namespace, "nobody", ["true"], cancellationToken: c.CancellationToken),
            e => e.StatusCode == HttpStatusCode.NotFound && e.Reason == "NotFound", "404 NotFound for a pod that does not exist");
        await c.Api.CreateAsync(new V1Pod
        {
            Metadata = new V1ObjectMeta { Name = "unbound", Namespace = c.Namespace },
            Spec = new V1PodSpec { Containers = [new V1Container { Name = "main", Image = "registry.example/app:1" }] },
        }, cancellationToken: c.CancellationToken);
        KubernetesApiException unbound = await Check.RefusedAsync(() => c.Api.ExecAsync(c.Namespace, "unbound", ["true"], cancellationToken: c.CancellationToken),
            e => e.StatusCode == HttpStatusCode.BadRequest, "400 for a pod on no node");
        Check.True(unbound.Message.Contains("does not have a host assigned", StringComparison.Ordinal), "the reason given: " + unbound.Message);
    }

    private static async Task LabelSelectors(ContractContext c)
    {
        await c.Api.CreateAsync(ConfigMap(c, "a", new() { ["tier"] = "web", ["env"] = "prod" }), cancellationToken: c.CancellationToken);
        await c.Api.CreateAsync(ConfigMap(c, "b", new() { ["tier"] = "db", ["env"] = "prod" }), cancellationToken: c.CancellationToken);
        await c.Api.CreateAsync(ConfigMap(c, "c", new() { ["tier"] = "web" }), cancellationToken: c.CancellationToken);
        async Task<string> Select(string selector)
        {
            KubernetesList<V1ConfigMap> list = await c.Api.ListAllAsync<V1ConfigMap>(c.Namespace, new ListOptions { LabelSelector = selector }, c.CancellationToken);
            var names = new List<string>();
            foreach (V1ConfigMap item in list.Items)
            {
                names.Add(item.Metadata!.Name!);
            }
            names.Sort(StringComparer.Ordinal);
            return string.Join(",", names);
        }
        Check.Equal("a,c", await Select("tier=web"), "tier=web");
        Check.Equal("a,c", await Select("tier==web"), "tier==web");
        Check.Equal("b", await Select("tier!=web"), "tier!=web");
        Check.Equal("a,b", await Select("tier in (web, db),env"), "tier in (web, db),env");
        Check.Equal("b", await Select("tier notin (web)"), "tier notin (web)");
        Check.Equal("c", await Select("!env"), "!env");
    }

    private static async Task FieldSelector(ContractContext c)
    {
        await c.Api.CreateAsync(ConfigMap(c, "a"), cancellationToken: c.CancellationToken);
        await c.Api.CreateAsync(ConfigMap(c, "b"), cancellationToken: c.CancellationToken);
        KubernetesList<V1ConfigMap> list = await c.Api.ListAllAsync<V1ConfigMap>(c.Namespace, new ListOptions { FieldSelector = "metadata.name=b" }, c.CancellationToken);
        Check.Equal(1, list.Items.Count, "one item");
        Check.Equal("b", list.Items[0].Metadata?.Name, "its name");
    }

    private static async Task Apply(ContractContext c)
    {
        V1ConfigMap applied = await c.Api.ApplyAsync(ConfigMap(c, "a"), "contract", cancellationToken: c.CancellationToken);
        Check.Equal("v", applied.Data?["k"], "the applied data");
        V1ConfigMap again = await c.Api.ApplyAsync(new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "a", Namespace = c.Namespace }, Data = new() { ["k"] = "v", ["k2"] = "v2" } },
            "contract", cancellationToken: c.CancellationToken);
        Check.Equal("v2", again.Data?["k2"], "the merged data");
        bool recorded = false;
        foreach (V1ManagedFieldsEntry entry in again.Metadata?.ManagedFields ?? [])
        {
            recorded |= entry.Manager == "contract" && entry.Operation == "Apply";
        }
        Check.True(recorded, "managedFields to name the field manager");
    }

    private static async Task ApplyConflict(ContractContext c)
    {
        await c.Api.ApplyAsync(ConfigMap(c, "a"), "first", cancellationToken: c.CancellationToken);
        V1ConfigMap other = ConfigMap(c, "a");
        other.Data!["k"] = "mine";
        await Check.RefusedAsync(() => c.Api.ApplyAsync(other, "second", cancellationToken: c.CancellationToken).AsTask(),
            e => e.IsConflict, "409 Conflict between field managers");
        V1ConfigMap forced = await c.Api.ApplyAsync(other, "second", force: true, cancellationToken: c.CancellationToken);
        Check.Equal("mine", forced.Data?["k"], "the field taken over with force");
    }

    private static async Task ClusterScoped(ContractContext c)
    {
        string name = "contract-" + c.Namespace;
        var role = new V1ClusterRole
        {
            Metadata = new V1ObjectMeta { Name = name },
            Rules = [new V1PolicyRule { ApiGroups = [""], Resources = ["configmaps"], Verbs = ["get"] }],
        };
        V1ClusterRole created = await c.Api.CreateAsync(role, cancellationToken: c.CancellationToken);
        Check.True(created.Metadata?.Namespace is null, "no namespace");
        Check.Equal("get", (await c.Api.GetAsync<V1ClusterRole>(null, name, c.CancellationToken))?.Rules?[0].Verbs?[0], "the stored rule");
        Check.True(await c.Api.DeleteAsync<V1ClusterRole>(null, name, cancellationToken: c.CancellationToken), "the delete accepted");
    }

    private static async Task UnknownNamespace(ContractContext c)
        => await Check.RefusedAsync(() => c.Api.CreateAsync(new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "a", Namespace = c.Namespace + "-missing" } },
                cancellationToken: c.CancellationToken).AsTask(),
            e => e.IsNotFound, "404 for a namespace that does not exist");
}
