# Guide

How to build on the library: a client, then custom resources, then an operator in either of its two models, then what
surrounds it. Every snippet comes from code that compiles in this repository: `samples/AotOperator` is a complete
operator, in Native AOT.

## Which package

| You write | Reference |
|---|---|
| A tool, a test or an agent that only talks to the API | `Evariops.Kubernetes.Client` |
| An agent or a data plane with leases, a cache, coordination, pod helpers | `Evariops.Kubernetes` |
| An operator on the .NET host, with health endpoints, webhooks, drain, generated manifests | `Evariops.Kubernetes.Hosting` |
| Its tests | `Evariops.Kubernetes.Testing` |

Each package brings its generators and analyzers. Everything works in Native AOT: there is no reflection anywhere, and
JSON goes through generated code ([Evariops.Formats.SimdJson](https://github.com/Evariops/Evariops.Formats)).

## Connecting

```csharp
using Evariops.Kubernetes;
using Evariops.Kubernetes.Models;

using KubernetesApi api = KubernetesApi.InCluster();                                       // in a pod
using KubernetesApi local = KubernetesApi.Connect(Kubeconfig.LoadFile(path).ToOptions("my-context"));
```

`KubernetesApi.FromEnvironment()` takes `KUBECONFIG` if it is set, else the pod's cluster, else `~/.kube/config`. A program
that should never touch a developer's current context, a test suite above all, names its kubeconfig and context instead
(see [testing](testing.md)).

`KubernetesApiOptions` holds the rest: the request deadline, the read retries, the client-side rate limit, the
keep-alive pings, the field manager of the writes that name none, the `User-Agent`, impersonation, the clock. One client
serves the whole process; `api.Impersonating(new Impersonation(user, [group]))` gives a client that acts as someone else
over the same connections.

**One group at most.** The API server wants a header per group, and `HttpClient` folds them into one. For people whose
directory gives them several, map each to one role of the application and act as that role
(`services.AddKubernetesImpersonation`, `RbacRules.Impersonates`); or ask the API server whether this person, with all
their groups, may do it, then act as the application:

```csharp
V1SubjectAccessReview review = await api.CreateAsync(new V1SubjectAccessReview
{
    Spec = new V1SubjectAccessReviewSpec
    {
        User = user, Groups = groups,
        ResourceAttributes = new V1ResourceAttributes { Group = "apps", Resource = "deployments", Verb = "patch", Namespace = ns, Name = name },
    },
}, cancellationToken: ct);
if (review.Status?.Allowed != true) { return Results.Forbid(); }
```

The second way needs the right to `create` `subjectaccessreviews.authorization.k8s.io`. The API server's audit and the
admission policies then see the application, not the person: keep who did what in the application's own audit.

## Reading and writing

```csharp
V1Pod? pod = await api.GetAsync<V1Pod>("shop", "web-0", ct);                 // null on 404
KubernetesList<V1Pod> page = await api.ListAsync<V1Pod>("shop", new ListOptions { LabelSelector = "app=web" }, cancellationToken: ct);
await foreach (V1Pod each in api.EnumerateAsync<V1Pod>("shop", cancellationToken: ct)) { /* every page, streamed */ }
V1PartialObjectMetadata? meta = await api.GetMetadataAsync<V1Secret>("shop", "tls", ct);   // a Secret's labels, not its data

await api.CreateAsync(configMap, cancellationToken: ct);
await api.ApplyAsync(deployment, fieldManager: "shop-operator", force: true, cancellationToken: ct);   // server-side apply

// Read, change, write under the version read; on a conflict, read again and start over. No change, no write.
await api.OptimisticUpdateAsync<V1ConfigMap>("shop", "settings", map => map.Data!["mode"] = "fast", cancellationToken: ct);

// A JSON patch guarded by a test: it applies only if the value is still the one read.
using var patch = new JsonPatchBuilder();
patch.Test(JsonPointer.Label("tier"), "web").Replace(JsonPointer.Label("tier"), "edge");
await api.PatchAsync<V1Pod>("shop", "web-0", patch.Build(), cancellationToken: ct);

bool deleted = await api.DeleteAsync<V1Pod>("shop", "web-0", cancellationToken: ct);          // false if it was gone
```

A refusal is a `KubernetesApiException` with the API server's `Status`: `IsNotFound`, `IsConflict`, `IsAlreadyExists`,
`IsInvalid`, `IsForbidden`… Pointers are built with `JsonPointer.Of(...)`, which escapes each segment; never by
interpolation (EVKUBE024). Beyond the verbs: `ExecAsync` runs a command in a container, `EvictAsync` evicts a pod,
`SendAsync` reaches a path the client does not model, with its credentials, deadline and rate limit.

## Watching

An informer keeps a cache of a resource's objects and tells its subscribers what changed. It survives disconnections and
finds the deletions it missed (see [runtime](runtime.md)).

```csharp
await using ResourceInformer<V1Pod> pods = api.Informer<V1Pod>(new InformerOptions { Namespace = "shop", LabelSelector = "app=web" });
pods.AddIndex("node", ResourceIndexers.ByField<V1Pod>(p => p.Spec?.NodeName));
using IDisposable subscription = pods.Subscribe((in ResourceChange<V1Pod> change) =>
    Console.WriteLine($"{change.Kind} {change.Key}"));
await pods.WaitForSyncAsync(ct);

if (pods.TryGet("shop", "web-0", out V1Pod? cached)) { /* no request */ }
var onNode = pods.GetByIndex("node", "node-1");
```

The cached objects are shared: treat them as read-only, and modify a copy (`pod.DeepCopy()`). The informer is yours to dispose; the watch behind it is shared
with whoever asked for the same resource, scope and selectors.

## Custom resources

A custom resource is a partial class and an attribute; its spec and status carry their codec:

```csharp
using System.Text.Json.Serialization;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes;
using Evariops.Kubernetes.Manifests;

[assembly: GenerateCustomResourceDefinitions]   // this assembly owns its CRDs: generate them

/// <summary>A greeting, written to a ConfigMap of the same name.</summary>
[KubernetesResource(Group = "samples.evariops.io", Version = "v1", Plural = "greetings")]
[PrinterColumn("Phase", ".status.phase")]
public sealed partial class Greeting : CustomResource<GreetingSpec, GreetingStatus>;

[SimdJsonSerializable]
public sealed partial class GreetingSpec
{
    /// <summary>The message.</summary>
    [JsonPropertyName("message")]
    [Length(Min = 1, Max = 200)]
    public required string Message { get; set; }

    /// <summary>How many times it is repeated: one when left out.</summary>
    [JsonPropertyName("times")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [Range(1, 10)]
    public int? Times { get; set; }
}
```

The generators write, at build time, the resource's descriptor and codec, and its CRD: `Greeting.CustomResourceDefinition()`
and `CustomResourceDefinitions.All()` (namespace `Evariops.Kubernetes.Generated`). The schema comes from the types, their
`<summary>` comments (set `GenerateDocumentationFile`) and the attributes of `Evariops.Kubernetes.Manifests`: `Length`,
`Range`, `AllowedValues`, `Pattern`, `CelRule`, `Immutable`, `ImmutablePresence`, `ListMap`, `PreserveUnknownFields`, `PrinterColumn`,
`ScalePaths`, `ShortNames`, `Categories`, `StorageVersion`, `DeprecatedVersion`, `ExcludeFromStatusHash`. A shape the generator cannot
express is an error, never a guess. An initializer is the member's default in the schema, a `0` or a `false` too; an empty
string is not. A resource without a status derives from `CustomResource<TSpec>`. `[NotOwned]` marks a resource you read but whose CRD is someone else's (Argo CD's
`Application`, say): no CRD is generated for it.

## An operator, per entity

The model of KubeOps and of the runtimes this library replaces: a controller is called for each resource with the
resource, and a finalizer when it is deleted.

```csharp
public sealed class GreetingController(KubernetesApi api) : IEntityController<Greeting>
{
    public const string FieldManager = "greetings-operator";

    private readonly StatusWriter<Greeting> _status = new(api, new StatusWriterOptions { FieldManager = FieldManager });

    public async ValueTask<ReconcileResult> ReconcileAsync(Greeting entity, ReconcileContext context)
    {
        var map = new V1ConfigMap
        {
            Metadata = new V1ObjectMeta
            {
                Name = entity.Metadata!.Name,
                Namespace = entity.Metadata.Namespace,
                OwnerReferences = [OwnerReferences.ControllerReferenceTo(entity)],
            },
            Data = new Dictionary<string, string> { ["greeting"] = entity.Spec!.Message },
        };
        context.EnsureLeader();   // only the leader writes
        await context.Api.ApplyAsync(map, FieldManager, force: true, cancellationToken: context.CancellationToken);

        var written = new Greeting
        {
            Metadata = entity.Metadata,
            Spec = entity.Spec,
            Status = new GreetingStatus { Phase = "Written", ObservedGeneration = entity.Metadata.Generation },
        };
        StatusWriteResult<Greeting> write = await _status.WriteAsync(entity, written, context.CancellationToken);   // nothing sent if nothing changed
        // Another wrote the status meanwhile: a change of the status alone wakes no pass, so this one asks for the next.
        return write.Outcome == StatusWrite.Conflict ? ReconcileResult.Success(TimeSpan.FromSeconds(1)) : ReconcileResult.Done;
    }
}
```

A controller that also implements `IEntityFinalizer<T>` gets its `Identifier` set on each resource before any other work,
and `FinalizeAsync` called on deletion; the finalizer goes once it succeeds. `ReconcileResult.Success(requeueAfter)`
asks for a pass later, `ReconcileResult.Failure(error)` backs off. Conditions are kept with `Conditions.Set(...)`, Events
recorded with `EventRecorder.Normal(...)` and `Warning(...)`: they never wait and never throw.

## The host

```csharp
WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
builder.WebHost.UseOperatorCertificate(certificates, webhooks, health);   // HTTPS for webhooks, reloaded on rotation
builder.Services.AddKubernetes(static _ => KubernetesApiOptions.InCluster());
builder.Services.AddDrain(new DrainOptions { EndpointPropagation = TimeSpan.FromSeconds(5), Timeout = TimeSpan.FromSeconds(20) });
builder.Services.AddOperator(static o => o
        .FieldManager(GreetingController.FieldManager)
        .LeaderElection("greetings-operator")          // the lease, in the pod's namespace
        .InstallCrds(CustomResourceDefinitions.All())  // only if the application wants it
        .Events("samples.evariops.io/greetings-operator")
        .Manifests("ghcr.io/evariops/greetings-operator:0.1.0", "greetings", static m => m with { Replicas = 2 }))
    .AddController<Greeting, GreetingController>()
    .Owns<V1ConfigMap>()                                // a changed or deleted child wakes its parent
    .AddValidatingWebhook(static _ => GreetingController.Validate)
    .AddMutatingWebhook(static _ => GreetingController.Default);

await using WebApplication app = builder.Build();
app.UseDrain();
app.MapOperatorEndpoints(health, webhooks);   // /healthz, /readyz, the webhooks, /prestop
return await app.RunOperatorAsync(args);
```

`Owns<V1ConfigMap>()` caches every ConfigMap of the cluster, with its data. On a cluster that holds many, put a label on the
children and select it, or watch `PartialObjectMetadata<V1ConfigMap>` (see [runtime](runtime.md)).

`RunOperatorAsync` is the program's verbs: no argument runs the operator; `generate <folder>` writes its manifests
(`manifests/`: CRDs, RBAC, Deployment, a disruption budget with several replicas and, when configured, webhooks,
cert-manager certificates, API priority and fairness) and a Helm chart (`chart/`);
`drain` is the `preStop` hook. The RBAC is derived from what the operator registered: its controllers, informers,
owned resources, leases, Events, webhooks, plus what `Rbac(...)` adds. The election's lease is granted by its name, in a
Role of its namespace; what else the operator needs in one namespace alone goes there too, whatever its scope:
`Rbac(static r => r.In(null, static own => own.Leases()))` (`null` is the operator's namespace). `InstallCrds` costs a strong
right: RBAC cannot limit a creation to a name, so the operator may create any CRD. Leave it out when the CRDs are applied
with the manifests. The manifests are proposals: nothing applies them but you (see [boundary](boundary.md)).

The runtimes, the reconcilers and the leader-scoped services run under the leadership; the webhooks are served by every
replica. A loop that runs only while leading is an `ILeaderScopedService`, registered with `AddLeaderScoped<T>(name,
heartbeat)`; it beats through `scope.Beat()`, which `/healthz` checks.

## An operator, Observe → Decide → Act

The model of spdk-csi, for logic that decides from several objects: a pass observes (the only reads), decides (a pure
function of the observation), acts at most once, then publishes what it found. The decision is a `Verdict`: act, or do
nothing for a reason (a blocker) that is settled or not.

```csharp
public enum Blocker { InSync, NoSource }

public readonly record struct Pair(V1ConfigMap? Source, V1ConfigMap? Copy);

/// <summary>Keeps a copy <c>&lt;name&gt;-copy</c> of each ConfigMap labelled <c>copy=true</c>.</summary>
public sealed class Copier(KubernetesApi api, ResourceInformer<V1ConfigMap> maps, ReconcilerOptions options)
    : Reconciler<ResourceKey, Pair, V1ConfigMap, Blocker>("Copier", options)
{
    /// <summary>A source wakes itself; a copy wakes its source.</summary>
    public static void KeysOf(V1ConfigMap map, List<ResourceKey> keys)
    {
        string name = map.Metadata!.Name!;
        if (map.Metadata.Labels?.GetValueOrDefault("copy") == "true")
        {
            keys.Add(new ResourceKey(map.Metadata.Namespace, name));
        }
        else if (name.EndsWith("-copy", StringComparison.Ordinal))
        {
            keys.Add(new ResourceKey(map.Metadata.Namespace, name[..^"-copy".Length]));
        }
    }

    protected override ValueTask<Pair> ObserveAsync(ResourceKey key, CancellationToken cancellationToken)
    {
        maps.TryGet(key.Namespace, key.Name, out V1ConfigMap? source);
        maps.TryGet(key.Namespace, key.Name + "-copy", out V1ConfigMap? copy);
        return new(new Pair(source, copy));
    }

    protected override Verdict<V1ConfigMap, Blocker> Decide(in Pair observation) => Decision(observation);

    // Pure, static, tested alone.
    public static Verdict<V1ConfigMap, Blocker> Decision(Pair observation)
    {
        if (observation.Source is not { } source)
        {
            return Verdict<V1ConfigMap, Blocker>.NoOp(Blocker.NoSource);
        }
        string? wanted = source.Data?.GetValueOrDefault("v");
        return observation.Copy?.Data?.GetValueOrDefault("v") == wanted
            ? Verdict<V1ConfigMap, Blocker>.NoOp(Blocker.InSync)
            : Verdict<V1ConfigMap, Blocker>.Act(new V1ConfigMap
            {
                Metadata = new V1ObjectMeta { Name = source.Metadata!.Name + "-copy", Namespace = source.Metadata.Namespace },
                Data = new Dictionary<string, string> { ["v"] = wanted ?? "" },
            });
    }

    protected override async ValueTask<ActionResult> ActAsync(ResourceKey key, V1ConfigMap action, CancellationToken cancellationToken)
    {
        await api.ApplyAsync(action, "copier", force: true, cancellationToken: cancellationToken);
        return ActionResult.Applied;
    }

    protected override bool IsSettled(Blocker blocker) => blocker switch
    {
        Blocker.InSync => true,
        Blocker.NoSource => true,
        _ => throw new ArgumentOutOfRangeException(nameof(blocker)),
    };
}
```

What wakes a key is an edge source: `CacheEdgeSource` maps an informer's changes to keys, `ResyncEdgeSource` wakes keys
periodically. `ChangeRelay` serves a cache's changes from a task of its own, so that a slow subscriber does not delay the
others.

```csharp
builder.Services.AddOperator(o => o.FieldManager("copier"))
    .AddInformer<V1ConfigMap>()
    .AddReconciler((sp, options) =>
    {
        var maps = sp.GetRequiredService<ResourceInformer<V1ConfigMap>>();
        var copier = new Copier(sp.GetRequiredService<KubernetesApi>(), maps, options);
        copier.AddSource(new CacheEdgeSource<V1ConfigMap, ResourceKey>(maps, Copier.KeysOf));
        return copier;
    });
```

Only the transitions of a key's verdict are logged; a blockage that is not settled and lasts is logged once, as a
warning; each key keeps a trace of its last passes (`GetTrace`). `FutileActionBreaker` stops an action that keeps
failing the same way, and `TraceStamp` carries a trace from the writer of a change to the pass that handles it.

## Coordination

| Type | For |
|---|---|
| `LeaderElector` | Leader election on a Lease, fail-stop, compatible with client-go's and KubernetesClient's electors |
| `LeadershipTerm`, `LeadershipTermGuard` | Fencing: orders carry the leader's term, and a receiver refuses a lower one |
| `LeaseManager`, `ResourceLease` | One Lease per resource, to do one operation on it at a time across processes |
| `LeaseHeartbeat`, `LeaseHeartbeatMonitor` | A node's heartbeat in a Lease of its own, and the watch of others' |
| `CasRegister<TResource, TValue>` | A value kept in an object, written only over the revision read |
| `OperationLock` | A lock in an annotation of one object, with a time to live, between an operator's loops |
| `ExecutionEpoch`, `EpochCounter` | When the processes before this one have stopped, so a new leader takes over their work; a counter that only grows, one value per leadership |

## Pods and certificates

- `PodIdentity` reads the downward API, and `PodIdentity.Incarnation` (`{name}_{uid}`) is the identity of a lease holder;
  `StatefulSetOrdinal`, `ContainerLimits` and `CpuQuota` what a pod is given.
- `MountedSecret` follows a mounted Secret's rotations; `MountedCertificate` serves a rotating certificate.
- `DrainCoordinator` drains a pod at `preStop`: readiness first, then new work refused, then the work in flight awaited.
- `CertificateAuthority`, `SecretBackedAuthority`: an authority kept in a Secret. `CertificateRequester` asks the
  cluster for a certificate through a `CertificateSigningRequest`; `CertificateSigner` checks, approves and signs them.
- `PodLifecycle` and `DaemonSetRevisions`: whether a pod is leaving, and a DaemonSet's rollout.

## Next

- [runtime](runtime.md): what the library guarantees while it runs.
- [testing](testing.md): the fake API server, the driver, and suites against a real cluster.
- [analyzers](analyzers.md): the rules, and how to say a risk is meant.
- [boundary](boundary.md): what the library never writes to your cluster.
- [migration](migration.md): coming from KubernetesClient.
- [performance](performance.md): what it costs, measured.
- [design](design.md): what the engine carries over from the operators it replaces.
