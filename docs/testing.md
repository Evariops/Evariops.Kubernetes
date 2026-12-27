# Testing an application built on the library

`Evariops.Kubernetes.Testing` is independent of the test framework. It gives three levels, from the fastest to the most
real: the fake API server under the real client, a deterministic driver for the operator's passes, and helpers for a
suite against a real cluster.

## The fake API server

```csharp
using var server = new FakeApiServer();          // knows every built-in resource
server.Register<Gizmo>();                        // and yours (or RegisterCustomResourceDefinitions(...))
using KubernetesApi api = server.CreateClient(); // the real client, the fake under it
```

The fake keeps the API server's semantics that tests rely on:

- resource versions and conflicts (409 on a stale version or an existing name), generations bumped by spec changes only;
- the `status` and `scale` subresources, `pods/eviction`, `pods/exec`, the CSR `approval` subresource;
- finalizers, `deletionTimestamp`, and, when `GarbageCollection` is on, the garbage collector (owner references,
  `Orphan`);
- JSON patches (with `test`), merge patches, strategic merge patches of the API's own types (merge keys, `$patch`,
  `$retainKeys`, `$setElementOrder`…), refused with a 415 on a custom resource;
- server-side apply and `managedFields`: who owns which field, conflicts and `force`, the fields an apply stops naming and
  no one else owns removed, lists merged by their keys — those of the API's types, or those the CRD's schema states;
- a write that changes nothing makes no version and no event; a uid that is another object's is refused; a replace without
  a version is, on a custom resource and the types that ask for one; the API's own types drop empty lists and maps;
- label and field selectors, pagination, metadata-only reads, watches with bookmarks;
- CRDs created through the API, or from the manifests folder `generate` writes, served at once.

It records what happened, for assertions:

- `Writes`: each write (verb, group, resource, subresource, namespace, name, field manager), those that changed nothing
  included;
- `Accesses`: every access as RBAC sees it, refused ones included. `RbacRules.Refused(rules, server.Accesses)` lists what
  your role would refuse;
- `AfterRead`, `AfterList`: hooks to change the store between a read and a write, for race tests.

It fails on demand, once per fault, in order:

```csharp
server.Inject(FakeFault.LoseResponse("PATCH", "leases"));   // the write lands, its answer is lost
server.Inject(FakeFault.Respond(HttpStatusCode.TooManyRequests, retryAfter: TimeSpan.FromSeconds(1)));
server.Inject(FakeFault.Hang("GET"));                       // until the request's deadline
```

`KubeApiErrors` builds the API server's error bodies (`NotFound`, `Conflict`, `Invalid` with causes, `Forbidden`, `Gone`…)
for handlers of your own. Pods do not run, but `Exec` plays a command and `BlockEviction` a disruption budget:

```csharp
server.Exec = async (execution, ct) =>
{
    await execution.StandardOutput.WriteAsync("ready\n"u8.ToArray(), ct);
    return 0;
};
ExecResult result = await api.ExecAsync("shop", "web-0", ["cat", "/tmp/ready"], cancellationToken: ct);
```

The fake is checked against real API servers, Kubernetes 1.36, 1.37 and 1.38, in two ways. One contract suite runs
against it and against them. And a differential test sends the same random writes to both, by several field managers —
applies, patches, replaces, on the object and on its status — and compares each answer: the object, its owners, the
message of a refusal, whether a version was made. A pull request runs a few sequences, the nightly run a hundred for each
version.

What it does not simulate:

- the defaults and the validation of a schema, a CRD's as well as an API type's: a test of what your CRD refuses needs an
  API server (`tools/apiserver` starts one, without a cluster);
- a namespace that does not exist, admission webhooks and policies, RBAC (compare `Accesses` with your rules instead);
- the controllers, but for the garbage collector: a Deployment makes no pods.

Register a CRD rather than its type alone when a test relies on server-side apply: the fake then merges lists as the schema
says. With `Register<T>()`, it only knows that `status.conditions` is keyed by `type`.

## Time, leadership, files

- `ManualTimeProvider`: the clock of the client (deadlines, retries), the queue (backoff, requeues), the runtime and the
  fake (timestamps). Timers fire when `Advance` passes their due time, in order; with `AutoAdvance`, the clock jumps by
  itself to each timer as it is armed, for code that waits (a backoff, a requeue).
- `FakeLeadership`: an `ILeadership` the test grants and revokes.
- `FakeServiceAccount`: a projected service-account folder whose token rotates by rename, as the kubelet does it.
- `FakeSecretVolume`: a mounted Secret whose content changes atomically (`..data` symlink swap).

## Driving an operator's passes

`ReconcileDriver<T>` runs an `EntityRuntime<T>`'s passes one at a time, on the test's thread, in the queue's order. The
runtime watches as in production; no worker runs. With a manual clock, deadlines and backoff move only when the test
moves the clock.

```csharp
var time = new ManualTimeProvider();
using var server = new FakeApiServer(time);
var runtime = new EntityRuntime<Gizmo>(server.CreateClient(o => o with { TimeProvider = time }), controller, finalizer: controller,
    leadership: null, new EntityRuntimeOptions { FieldManager = "gizmo-operator" });
await using ReconcileDriver<Gizmo> driver = await ReconcileDriver<Gizmo>.StartAsync(runtime, ct);

server.Seed(new Gizmo { Metadata = new() { Name = "g", Namespace = "demo" }, Spec = new() { Size = 3 } });
await driver.RunUntilIdleAsync(server, cancellationToken: ct);   // every pass, until the queue is empty
Assert.All(driver.Passes, pass => Assert.True(pass.Success));
```

A reconciler (`Reconciler<TKey, TObs, TAction, TBlocker>`) is tested at two levels: its `Decide` alone, as the pure
function it is, and the whole reconciler on the fake, with `GetTrace(key)` to see what each pass decided.

## Against a real cluster

**`TargetGuard` keeps a suite off clusters nobody named.** The target is named in a variable of the application's
choosing: a context of the kubeconfig, or `in-cluster` (`TargetGuard.InClusterContext`) for the cluster of the pod the
suite runs in. Unnamed, the suite skips, in a pod too: a self-hosted runner or a devcontainer names no cluster by being
one. The active kube context is never the fallback: a developer's current context may be production.

```csharp
TargetGuard.Decision target = TargetGuard.Resolve("SHOP_E2E_CONTEXT");
Assert.SkipWhen(target.Verdict == TargetGuard.Verdict.Skip, target.Message);
using var api = new KubernetesApi(target.Options());
string[] kubectl = ["get", "pods", .. target.KubectlArguments()];   // --kubeconfig and --context, explicit
```

A suite that starts its own API server checks that it talks to it and to nothing else: `TargetGuard.EnsureLocal(options,
authority)` wants a loopback address and the authority the server was started with, trusted alone. The address alone
(`EnsureLocal(options)`) lets a tunnel to another cluster through, `ssh -L` or `kubectl port-forward`.

The helpers of `Testing.Cluster` are the waits and actions such suites keep rewriting:

| Helper | Does |
|---|---|
| `WaitForAsync<T>`, `WaitForPodReadyAsync`, `WaitForPodsReadyAsync`, `WaitForClaimBoundAsync`, `WaitForCrdEstablishedAsync`, `WaitForDeletionAsync<T>` | Polls until the condition holds; a timeout says what it last saw. |
| `CordonAsync`, `UncordonAsync`, `DrainAsync` | Cordons, then evicts the node's pods (DaemonSet, mirror and finished pods excepted), retrying what a disruption budget blocks until `NodeDrainOptions.Timeout`. |
| `TaintAsync` | Adds a taint and gives back a guard that removes it, other taints kept. |
| `LeaderPodAsync` | The pod named by a lease's holder. |
| `TestPods.Pod` | A pod for the restricted Pod Security Standard: non-root, no capability, no escalation, read-only root, the runtime's seccomp profile. |
| `ArgoCdSyncGuard.SuspendAsync` | Suspends an Argo CD Application's auto-sync, and puts it back as it was on dispose. |
| `KubernetesApi.ExecAsync`, `EvictAsync` | In the client: a command in a container (WebSocket, `v5.channel.k8s.io`), an eviction. |

### This repository's chaos

`ChaosTests` restarts, kills and freezes an API server of its own under two caches, two candidates to a lease and a writer
that never stops. After each round, the caches must hold what the server lists, one candidate must lead, and at no time may
two have led. A pull request runs one round, the nightly 150; the seed of a run is in its output:

```sh
EVARIOPS_K8S_VERSIONS=v1.38.0 EVARIOPS_CHAOS_ROUNDS=20 EVARIOPS_CHAOS_SEED=1728218667 \
  dotnet test --project tests/Evariops.Kubernetes.Contract.Tests -c Release --filter-class "*ChaosTests"
```

### This repository's end-to-end tests

`samples/AotOperator` runs on a real cluster through `tools/e2e/run.sh`, against the image a pull request labelled
`build-images` publishes (`ghcr.io/evariops/greetings-operator:pr-<number>-<commit>`, amd64 and arm64):

```sh
tools/e2e/run.sh --kubeconfig <file> --context <name> --image ghcr.io/evariops/greetings-operator:pr-<number>-<commit>
```

The kubeconfig and the context are required. The run installs the chart the sample generates (without its API Priority
and Fairness objects, which would take seats from the cluster's other priority levels) in a namespace of its own, then
holds nine steps: the webhooks; both models (a ConfigMap and a status, a namespace's roster); a rolling restart with
every admission answered (the drain at preStop); cert-manager renewing the serving certificate with every admission
answered; a CSR of a signer of the test's own; the leader frozen by `SIGSTOP`, another leading within the lease, the old
one exiting 3 when it wakes. Outside its namespace it makes only named objects (the CRD, the ClusterRole and
ClusterRoleBinding, the two webhook configurations, two CSRs), refuses to start if one exists already, and deletes them
all at the end (`--keep` leaves them for a look). It found three bugs no other level could: webhooks answering 404
behind a Service, an operator exiting 0 when its leadership was lost, and a drain ending on a stale count.

## The boundary

`BoundaryAudit` checks that everything an application wrote carries only names it declared: on the fake's log of writes
or on objects listed from a real cluster. See [boundary](boundary.md).

## The analyzers

The analyzers run in your test projects too. A test that plays another writer on purpose (a whole-object replace, a
whole-status replace) can lower EVKUBE020 and EVKUBE022 in the tests' `.editorconfig`, as the library does for its own
tests. See [analyzers](analyzers.md).
