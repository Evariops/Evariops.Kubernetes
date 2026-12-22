# Migrating from KubernetesClient

This guide is for an application that uses [KubernetesClient](https://github.com/kubernetes-client/csharp) (the `k8s`
package; names checked against 21.0), with or without KubeOps or a runtime of its own, and moves to `Evariops.Kubernetes`.

## How to migrate: by strangling

The library comes in beside the existing code; modules move one at a time, and `KubernetesClient` leaves at the end.

- **The model names are the same** (`V1Pod`, `V1ObjectMeta`, `Corev1Event`…), in another namespace:
  `k8s.Models.V1Pod` and `Evariops.Kubernetes.Models.V1Pod`. Let each file import one of the two namespaces, never both.
- **Where an object crosses from a migrated module to one that is not**, a temporary bridge does a JSON round trip.
  The library does not provide it, since it does not reference KubernetesClient; here is the recipe, to keep in the
  application until the last module moves:

```csharp
using System.Text;
using Evariops.Formats.SimdJson;

internal static class ModelBridge
{
    public static Evariops.Kubernetes.Models.V1Pod ToEvariops(k8s.Models.V1Pod pod)
        => SimdJsonSerializer.Deserialize<Evariops.Kubernetes.Models.V1Pod>(Encoding.UTF8.GetBytes(k8s.KubernetesJson.Serialize(pod)))!;

    public static k8s.Models.V1Pod ToKubernetesClient(Evariops.Kubernetes.Models.V1Pod pod)
        => k8s.KubernetesJson.Deserialize<k8s.Models.V1Pod>(SimdJsonSerializer.SerializeToString(pod));
}
```

  `KubernetesJson` uses reflection: the bridge is not trimmable or AOT-safe, which is one more reason to keep it short-lived.
- **List the behavior changes** each module takes on (a 404 that is now `null`, a write no longer retried…), each with
  a test. The sections below give them.

## Connecting

| KubernetesClient | Evariops.Kubernetes |
|---|---|
| `new Kubernetes(KubernetesClientConfiguration.BuildConfigFromConfigFile(path, context))` | `KubernetesApi.Connect(Kubeconfig.LoadFile(path).ToOptions(context))` |
| `KubernetesClientConfiguration.InClusterConfig()` | `KubernetesApi.InCluster()`, or `KubernetesApiOptions.InCluster()` |
| `KubernetesClientConfiguration.IsInCluster() ? … : …` | `KubernetesApi.FromEnvironment()`: `KUBECONFIG`, else the pod's cluster, else `~/.kube/config` |
| `config.AccessToken`, `TokenProvider` | `KubernetesApiOptions.Token` (a token source); projected tokens and `exec` plugins are read again before they expire, and a 401 fetches the token again |
| `HttpClient` timeouts, retry handlers | Built in: a deadline per request, 429 honoured, reads retried, writes not (see [runtime](runtime.md)) |

In Hosting, `services.AddKubernetes(sp => options)` registers one client for the application.

## Calls

KubernetesClient generates one method per verb and resource; the library has one generic method per verb. The
resource's group, version, plural and scope come from its type.

| KubernetesClient | Evariops.Kubernetes |
|---|---|
| `client.CoreV1.ReadNamespacedPodAsync(name, ns)` (throws on 404) | `api.GetAsync<V1Pod>(ns, name)` (`null` on 404) |
| `ListNamespacedPodAsync(ns, labelSelector: s)` | `api.ListAsync<V1Pod>(ns, new ListOptions { LabelSelector = s })`; every page: `ListAllAsync`, or `EnumerateAsync` to stream |
| `ListPodForAllNamespacesAsync()` | `api.ListAsync<V1Pod>()` (a `null` namespace) |
| `CreateNamespacedPodAsync(pod, ns)` | `api.CreateAsync(pod)` (the namespace from `pod.Metadata`); `CreateIfAbsentAsync` gives `null` when it exists |
| `ReplaceNamespacedPodAsync(pod, name, ns)` | `api.ReplaceAsync(pod)`; better, `OptimisticUpdateAsync<T>(ns, name, mutate)` |
| `PatchNamespacedPodAsync(new V1Patch(body, V1Patch.PatchType.MergePatch), name, ns)` | `api.PatchAsync<V1Pod>(ns, name, patch)` with `MergePatch.Diff(original, modified)` or `KubernetesPatch.FromJson(PatchType.Merge, json)` |
| `V1Patch.PatchType.JsonPatch` with a hand-built document | `JsonPatchBuilder` (`Test`, `Add`, `Replace`, `Remove`) and `JsonPointer.Of(...)` |
| `V1Patch.PatchType.ApplyPatch`, `fieldManager`, `force` | `api.ApplyAsync(resource, fieldManager, force: true)` |
| `ReplaceNamespacedPodStatusAsync`, `PatchNamespacedPodStatusAsync` | `ReplaceStatusAsync`, `PatchStatusAsync`, `ApplyStatusAsync`; for an operator, `StatusWriter<T>` |
| `DeleteNamespacedPodAsync(name, ns, body)` | `api.DeleteAsync<V1Pod>(ns, name, new DeleteOptions { … })` (`false` when it did not exist) |
| `CustomObjects.GetNamespacedCustomObjectAsync(group, version, ns, plural, name)` and a JSON conversion | `api.GetAsync<Gizmo>(ns, name)` on a typed custom resource |
| `ListNamespacedPodWithHttpMessagesAsync(…, watch: true).Watch<…>()` | `api.WatchAsync<V1Pod>(ns, options)`; for a cache that survives disconnections, `api.Informer<V1Pod>(options)` |
| `CreateNamespacedPodEvictionAsync` | `api.EvictAsync(ns, name)`: `Evicted`, `Blocked` (a disruption budget), `Gone` |
| `NamespacedPodExecAsync`, `WebSocketNamespacedPodExecAsync` | `api.ExecAsync(ns, pod, command, container)`, `ExecStreamAsync` for streams |
| `client.HttpClient` for a path not modelled | `api.SendAsync(method, path)`: credentials, deadline and rate limit included |
| `HttpOperationException` and `Response.StatusCode` | `KubernetesApiException`: `StatusCode`, the `Status` body, `IsNotFound`, `IsConflict`, `IsAlreadyExists`… |

Four traps, none of which the compiler sees:

- **The namespace comes first.** `ReadNamespacedPodAsync(name, ns)` becomes `GetAsync<V1Pod>(ns, name)`: arguments left in
  their old order compile, and the 404 is a `null`. Search every call for the pair, or name the arguments
  (`GetAsync<V1Pod>(ns: …, name: …)`) while migrating.
- **What an informer gives is shared.** `TryGet`, the change events and the entity of a pass are the cache's own objects:
  a change made in place is seen by every reader, and hides the difference a later write looks for. Change a copy,
  `DeepCopy()`; `StatusWriter` refuses the cached instance.
- **The client limits its rate**: 20 requests per second and bursts of 30 by default, for the whole process, where
  KubernetesClient has no limit. A console or a batch raises `KubernetesApiOptions.RateLimit`, or turns it off
  (`null`); the requests a webhook makes go through `api.WithRateLimit(null)`, so that they do not wait behind the
  controllers'.
- **Every request has a deadline**: `RequestTimeout`, 30 s for each attempt, body included, where `HttpClient` gives 100 s.
  A cancellation token shortens it and cannot lengthen it: raise the option for a call that legitimately lasts longer.
  Watches and exec sessions are not bounded by it.

## Models

The names are KubernetesClient's. The types differ where serialization has to be exact: a status hash, a comparison that
must find no change, a server-side apply that must not claim a field.

| KubernetesClient | Evariops.Kubernetes | Why |
|---|---|---|
| `DateTime?` for `metav1.Time` | `KubeTime?`, to the second, RFC 3339 | A round trip writes the same bytes: no false difference. Converts to and from `DateTimeOffset` implicitly. |
| `DateTime?` for `metav1.MicroTime` (leases, Events) | `MicroTime?`, to the microsecond | The same, at the API's precision. |
| `IntOrString` | `IntOrString`, a struct holding an `int` or a `string` | No allocation; implicit from `int` and `string`. |
| `ResourceQuantity` | `ResourceQuantity`, a struct | No allocation; `Parse`, `TryParse`, implicit from `string`, ordered comparison. |
| `IList<T>`, `IDictionary<K, V>` | `List<T>?`, `Dictionary<K, V>?` | Absent and empty differ: `[]` claims a field in server-side apply, `null` removes it in a merge patch. |
| `object` for free-form JSON (a schema's `default` or `example`, `managedFields`' `fieldsV1`) | `RawJson` | The value as JSON, members in their order, numbers at the API server's precision; written back without a model. |
| `V1Patch` | `KubernetesPatch` | Built by `MergePatch`, `JsonPatchBuilder` or `FromJson`. |

No default value is written implicitly: a property left `null` is not sent.

## Custom resources

| KubernetesClient / KubeOps | Evariops.Kubernetes |
|---|---|
| `[KubernetesEntity(Group, ApiVersion, Kind, PluralName)]` on `CustomKubernetesEntity<TSpec, TStatus>` | `[KubernetesResource(Group, Version, Plural)]` on a `partial` class deriving from `CustomResource<TSpec, TStatus>` |
| Specs and statuses serialized by reflection | `[SimdJsonSerializable] partial` specs and statuses: the codec is generated (EVKUBE005 says when one is missing) |
| `kubeops generate` or a hand-written CRD | `[assembly: GenerateCustomResourceDefinitions]`: the CRD is generated from the types, their documentation and their validation attributes (`Length`, `Range`, `Pattern`, `CelRule`, `Immutable`, `PrinterColumn`…) |
| A CRD installed by the operator at startup | `InstallCrds(...)`, off unless asked for (see [boundary](boundary.md)): the generated role then patches these CRDs by name, and creates any |

## Operators

The interfaces keep the names of KubeOps and of the runtimes of mssql-operator and Garnet.Operator, so the business logic
barely changes:

| Before | After |
|---|---|
| `IEntityController<T>.ReconcileAsync(entity, ct)` | `IEntityController<T>.ReconcileAsync(entity, context)`: `context.Api`, `context.CancellationToken`, `context.EnsureLeader()` |
| `IEntityFinalizer<T>` | The same, with `Identifier` and `LegacyIdentifiers` (constants: EVKUBE205) |
| `ReconciliationResult<T>` | `ReconcileResult`: `Done`, `Success(requeueAfter, urgent)`, `Failure(error)` |
| `services.AddKubernetesOperator().AddController<…>()` | `services.AddOperator(o => o.FieldManager(…).LeaderElection(…)).AddController<T, TController>()` |
| `k8s.LeaderElection.LeaderElector` with a `LeaseLock` | `o.LeaderElection(lease, ns)`, or `Coordination.LeaderElector`. The lease stays readable by both: a rolling update from one elector to the other keeps one leader. |
| A hand-written `BackgroundService` per leader-only loop | `AddLeaderScoped<TService>(name, heartbeat)` with an `ILeaderScopedService` that beats |
| An assembly scan for controllers | Explicit registrations: nothing is found by reflection, everything works in Native AOT |

The metrics have other names, listed in [runtime](runtime.md#metrics-and-traces): dashboards and alerts follow.

What changes in behavior, to list in each migration (see [runtime](runtime.md) for the whole):

- A process that loses its lease stops; it never campaigns again in-process.
- A status write that changes nothing sends nothing.
- A write whose answer was lost is not retried by the client.
- Every name written to the cluster is the application's: its field manager, its lease, its finalizers, its condition
  types, its Events' controller (see [boundary](boundary.md)).
