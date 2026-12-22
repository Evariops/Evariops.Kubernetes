# Evariops.Kubernetes

Building blocks for Kubernetes operators, agents and data planes on .NET 10 and 11, written for Native AOT: a typed
client with no reflection, the models of the Kubernetes API, custom resources described by attributes, informers, an
operator engine in two models, coordination, hosting, and a fake API server to test against. No dependency outside the
Evariops libraries: JSON goes through [Evariops.Formats.SimdJson](https://github.com/Evariops/Evariops.Formats).

> **Status: preview.** The road to 0.1.0 goes through previews (`0.1.0-preview.N`). Until 0.1.0 the API can change
> between previews.

## Packages

| Package | What it holds |
|---|---|
| `Evariops.Kubernetes.Client` | Connection (in-cluster, kubeconfig, `exec` credential plugins, impersonation), the typed verbs, patches, server-side apply, optimistic updates, exec and eviction, watches and informers, the models, `CustomResource<TSpec, TStatus>` and its generator, errors, rate limiting, logging, traces and metrics. |
| `Evariops.Kubernetes` | The operator engine (per entity, and Observe → Decide → Act), the work queue, status writing, finalizers, conditions, Events, owned resources; leader election, leases, fencing, compare-and-swap; admission; certificates and CSRs; pod helpers and drain; the CRD schema generator and the manifests. |
| `Evariops.Kubernetes.Hosting` | The .NET host and ASP.NET Core: `AddOperator`, health endpoints, webhooks, drain at `preStop`, the serving certificate, the `generate` verb. |
| `Evariops.Kubernetes.Testing` | `FakeApiServer` under the real client, `ManualTimeProvider`, `ReconcileDriver`, `FakeLeadership`, `TargetGuard`, the helpers of a suite against a real cluster, the boundary audit. Independent of the test framework. |

The library imposes nothing on the cluster. It creates no CRD, no namespace, no label and no annotation of its own:
every name written to the cluster is the application's ([boundary](docs/boundary.md)).

## Documentation

| Document | For |
|---|---|
| [Guide](docs/guide.md) | Building a client, custom resources, an operator in either model, and what surrounds it |
| [Runtime guarantees](docs/runtime.md) | What the library promises while it runs: watches, queues, leases, status writes |
| [Testing](docs/testing.md) | The fake API server, driving passes, suites against a real cluster |
| [Analyzers](docs/analyzers.md) | The rules that come with the packages, and how to say a risk is meant |
| [Boundary](docs/boundary.md) | What the library decides and what your application decides |
| [Migrating from KubernetesClient](docs/migration.md) | Calls, types and behaviors, side by side |
| [Performance](docs/performance.md) | Allocation budgets, binary sizes, latencies, measured |
| [Design](docs/design.md) | What the engine carries over from the operators it replaces |

## The client

```csharp
using Evariops.Kubernetes;
using Evariops.Kubernetes.Models;

// KUBECONFIG if it is set, else the pod's own cluster, else ~/.kube/config; never a silent fallback.
using KubernetesApi api = KubernetesApi.FromEnvironment();

V1Pod? pod = await api.GetAsync<V1Pod>("default", "web-0", ct);   // null on 404; every request has a deadline

// Read, change, write under the version read; on a conflict, read again and start over. A change that changes
// nothing is not written.
await api.OptimisticUpdateAsync<V1ConfigMap>("default", "settings", map => map.Data!["mode"] = "fast", cancellationToken: ct);

// Server-side apply, with the application's field manager.
await api.ApplyAsync(deployment, fieldManager: "my-operator", cancellationToken: ct);

// Metadata alone: a Secret's labels without its data.
V1PartialObjectMetadata? meta = await api.GetMetadataAsync<V1Secret>("default", "tls", ct);
```

A custom resource is a partial class and an attribute. The generators write its descriptor and its codec at build
time:

```csharp
[KubernetesResource(Group = "example.com", Version = "v1alpha1", Plural = "gizmos")]
public sealed partial class Gizmo : CustomResource<GizmoSpec, GizmoStatus>;

[SimdJsonSerializable] public sealed partial class GizmoSpec { [JsonPropertyName("size")] public int? Size { get; set; } }
[SimdJsonSerializable] public sealed partial class GizmoStatus { [JsonPropertyName("ready")] public bool? Ready { get; set; } }

await api.OptimisticUpdateStatusAsync<Gizmo>("demo", "g", g => g.Status = new GizmoStatus { Ready = true }, cancellationToken: ct);
```

## Testing

```csharp
using var server = new FakeApiServer();          // the real client, a fake server under it
server.Register<Gizmo>();
using KubernetesApi api = server.CreateClient();
```

The fake keeps the API server's semantics that tests rely on: resource versions and conflicts, generations, the status
and scale subresources, finalizers and deletion, the four kinds of patches, server-side apply with its owners and its
conflicts, selectors, pagination, metadata-only reads, and injected faults (lost requests, hangs, any status). One contract
suite runs against the fake and against real API servers, and a differential test compares them on random writes.

`TargetGuard` keeps a live suite off clusters nobody named: in a pod, the pod's own cluster; elsewhere, a context named
in a variable of the application's choosing, or the suite skips. The active kube context is never the fallback.

## Supported versions

- **.NET**: 10 and 11, Native AOT included. The generators load in every SDK from 10.0.100 on.
- **Kubernetes**: the last three minor versions, **1.36, 1.37 and 1.38**. Every pull request runs the contract suite
  against an API server of each. The next minor joins the nightly run with its first release candidate.

## Development

```sh
dotnet build Evariops.Kubernetes.slnx -c Release
dotnet test --project tests/Evariops.Kubernetes.Client.Tests -c Release
dotnet test --project tests/Evariops.Kubernetes.Contract.Tests -c Release   # fake + real API servers (tools/apiserver)
tools/coverage/check.sh                                                     # the lines the unit tests run, 90 % of the engine at least
tools/aot/check.sh net11.0                                                  # Native AOT: publish, replay the contract, compare the sizes
tools/packaging/check.sh && tools/packaging/consume.sh                      # what a consumer gets, under SDK 10 and 11
tools/evprof/pack-local.sh && dotnet evprof run samples/AotAgent --aot -f net11.0 -- <kubeconfig>   # profile (evprof)
```

evprof, the profiler of the performance work, is a local tool (`.config/dotnet-tools.json`) built from a checkout of
[profile-line](https://github.com/Evariops/profile-line) beside this repository until profile-line publishes it.

`tools/apiserver` downloads `kube-apiserver`, `etcd` and `kube-controller-manager`, pinned by SHA-256, and starts them
without a kubelet. Nothing in this repository reads or writes `~/.kube`: every test cluster has its own kubeconfig.

The repository is public, and `main` is protected by a merge queue: a pull request's checks run in 5 minutes, and the
queue adds the slower ones (arm64, Windows) before anything reaches `main`.

Security: how to report a vulnerability, and how to check where a package comes from, is in [SECURITY.md](SECURITY.md).

## License

MIT. See [LICENSE](LICENSE).
