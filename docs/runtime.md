# Runtime guarantees

What the library promises while it runs, component by component: what a reader debugging a watch, a queue, a lease or a
status write needs to know. It follows the shape of Garnet.Operator's `spec/07-runtime.md`, for the runtime that now lives
here. Each guarantee is held by a test; the contract suite runs the ones that depend on the API server against the fake
and against Kubernetes 1.36, 1.37 and 1.38.

## The client

- **Every request has a deadline** (`KubernetesApiOptions.RequestTimeout`), its body included. A watch or an exec stream
  has it for its beginning only: once answered, it lasts.
- **A 401 fetches the token again** and tries once more: a projected service-account token, or an `exec` plugin's, that
  rotated is not an outage.
- **A 429 is retried after its `Retry-After`** (capped at 30 s), whatever the verb: the API server refused the request
  before processing it.
- **Reads are retried on a network error or a 5xx**, with backoff (`ReadRetries`). **Writes are not**: a write whose
  answer was lost has an unknown outcome, which only its caller can resolve, by reading again (invariant 3).
- **A half-open connection is found in seconds.** Every watch shares the HTTP/2 connection, so it is pinged
  (`KeepAlivePingDelay` 30 s, `KeepAlivePingTimeout` 15 s) and several connections are allowed.
- **A client-side rate limit** protects the API server (`RateLimit`, a token bucket); watches and streams are outside it.
- **Only the cluster's certificate authorities are trusted**, not the machine's store, when the kubeconfig names them.
- **Every write is under a field manager the application named**, or, failing that, under the process's name: never
  the library's (see [boundary](boundary.md)).

## Informers

`KubernetesApi.Informer<T>(options)` keeps a cache of a resource's objects and tells its subscribers what changed. One
watch is shared per type, scope and selectors, per client; each caller has a handle of its own, with its subscriptions
and its indexes. Disposing a handle ends that caller's part only, twice as well as once; the last one stops the watch.

- **List, then watch, then resume.** After a cut, a rotation by the server or a silent connection (three bookmark
  intervals without a byte), the watch resumes from the last version it saw, without listing again. It lists again when
  that version is no longer served (410), or no longer exists (an etcd restored from a backup).
- **A list is the truth.** It is compared with the cache: what went away is reported as deleted, with its last known
  state, and what it holds replaces what was cached, even with a lower version.
- **An object replaced while disconnected is two changes**: the deletion of the old one, then the addition of the new one.
  Another `uid` is another object, whatever its name.
- **Only real changes reach the subscribers.** An event older than the cached object is ignored (an API server that
  replays its state as ADDED after a reconnection included). The deletion of an old incarnation (another `uid`) leaves
  the new one in place.
- **A subscriber that throws is logged and isolated** from the others.
- **An object the model does not read stops nothing.** It is left out of the cache, logged once per version, and listed in
  `Unreadable` and in the probe, which is then degraded; the other objects go on. It is back once it reads.
- **A refusal is not the end.** After a 403 or a 404, the informer asks again, every 30 s at most: a right granted late, a
  CRD installed after the operator, need no restart. `IsUnavailable` says so meanwhile. With `Optional`, the absence is
  expected: it is logged at debug level and the readiness stands.
- **A lasting failure is loud.** Failures are logged at debug level, then as warnings after `WarnAfterFailures` (5) in a
  row.
- **Its state is visible**: `IsWatching`, `LastObservedAt` (an event or a bookmark), `IsUnavailable` and `Unreadable` feed
  `/readyz`. Before its first list, an informer is not ready; after it, one whose watch is refused, silent or incomplete is
  degraded: it still serves its cache, and the probe says what is wrong with it.

## The work queue

- **One pass in flight per key.** A key added while its pass runs is marked dirty and queued again when the pass ends: a
  storm of events on one object becomes one more pass, and two workers never handle one object at once.
- **An urgent lane**, served first.
- **One deadline per key, the earliest wins** (`AddAfter`), on a single timer for the whole queue.
- **Backoff** of 2ⁿ seconds, capped, with jitter, so that keys that failed together do not come back together.
- **Per-key damping**: a token bucket per key (10 passes at once, then one per second). A key over its budget is
  deferred, never dropped.
- **Delays are capped at 24 h**; the pass at the cap computes the real deadline again.
- **`Forget` keeps the dirty flag**: a resource deleted and created again under the same name while its pass ran is not
  lost.
- **Its liveness is probed**: depth, age of the oldest waiting key, age of the oldest pass in flight.

## The per-entity runtime (`IEntityController<T>`)

- **Status-only changes are not queued**: a MODIFIED event with the same generation, labels, annotations, finalizers and
  deletion timestamp is almost always the operator's own status write.
- **A relist queues only what changed**, not every resource: no thundering herd on reconnection.
- **Every pass has a deadline** (`PassTimeout`, 10 min).
- **The finalizer is set before anything else**, pause included, and legacy identifiers are migrated in the same patch.
  Finalizers are changed by a JSON patch guarded by a `test` of `resourceVersion`: another party's finalizers are never
  removed or brought back.
- **Deletion**: `FinalizeAsync` runs while the finalizer holds the resource; the finalizer goes only once it succeeds.
  `DeletedAsync` hears of the deletion once, with the last known state, and is retried until it succeeds.
- **Pause** by an annotation the application names: reconciliation is skipped, deletion is not. The pause is stated in the
  status under a condition type the application names (`PausedCondition`), and the readiness with it when the application
  names that condition too (`ReadyCondition`). The rest of the status stays; the next pass after the pause writes it again.
- **A pass gets the resource as cached**, shared: modify a copy (`DeepCopy()`). A pass that comes soon after a write can
  see the resource as it was before it. With `FreshRead`, each pass reads its own from the API server, for a GET per pass.
- **A failure is a failure**: logged and backed off. A shutdown is not: it ends quietly.
- **A successful pass comes back** after `Resync` (5 min), ±20 %, so that drift on owned resources is repaired without a
  change to the resource.
- **The leadership is checked again** before a pass acts and before it publishes.

## The Observe → Decide → Act reconciler (`Reconciler<TKey, TObs, TAction, TBlocker>`)

- **A pass observes, decides, acts at most once, and publishes.** Only the observation reads; the decision is a function
  of the observation (the analyzers check it, see [analyzers](analyzers.md)).
- **Wakes are coalesced** per key; keys run in parallel (`Workers`, 4).
- **Followers keep their queue warm and run nothing**; the leadership is checked again before the action and before the
  publication.
- **Only transitions are logged.** A stable state is silent; a blockage that is not settled and lasts `StuckAfter` (20)
  identical passes is logged once, as a warning.
- **A pass that throws** comes back after `RetryBase` (1 s), doubled up to `RetryMax` (10 s).
- **Damping**: `DampingBurst` (10) passes at once, then one per `DampingPeriod` (1 s): a runaway decision is held, real
  work is not felt.
- **Each key keeps a trace** of its last `TraceDepth` (32) transitions, passes in a row that rest for the same reason
  counted as one, readable with `GetTrace`; a key idle for `ForgetAfter` (6 h) is forgotten.
- **A pass that does nothing allocates nothing.**

## Status, Events, owned resources

- **A status equal to the stored one is not written**, nor the last one this process wrote while it is still the stored
  one, and neither sends a request: a controller that writes the same status at each pass would wake itself at each write.
  A status another writer changed since is written again.
- **A status is written as a merge patch of what changed** under the `resourceVersion` read, or by server-side apply
  under the application's field manager (a map that lost its last entry is then left out, and goes: the API server refuses
  an apply that empties one on a custom resource). **A 409 is written again only if the stored status is still the one this
  process wrote last**; otherwise the pass reads again.
- **Recording an Event never waits and never throws.** One worker writes them, at a bounded rate. The same object, type,
  reason and action make the same Event: a repeat raises its `series`; a new note replaces it. Its name is
  deterministic, so a restarted process or the next leader continues the series. Under pressure, Events go first,
  Normal before Warning, and every one dropped is counted.
- **Owned resources** (`Owns<TChild>()`): one watch per child type, shared by every parent kind. A child is routed to its
  parent by its controller owner reference, group, kind **and uid** (a child of a deleted and recreated parent does not
  wake the new one). A child that loses its owner reference, or changes hands, wakes the parent it had. A child deleted
  while the watch was down still wakes its parent. A watch of children that is refused or silent degrades the runtime's
  readiness.
- **The cache of owned resources holds all of them**, owned by this operator or not: `Owns<V1ConfigMap>()` alone caches every
  ConfigMap of the cluster, with its data. Give the children a label and select it (`OwnsOptions.Watch`), or watch
  `Owns<PartialObjectMetadata<V1ConfigMap>>()`: the metadata is enough to route a child. For Secrets it is also what keeps
  their values out of the process.
- **Another loop wakes a key** through the runtime, which is in the services: `EntityRuntime<T>.Enqueue(key)`.

## Leadership

- **One lease, one scope.** The runtimes, the reconcilers, the owned-resource watches and the leader-scoped services start
  when the lease is taken and stop together when it is lost.
- **Fail-stop on loss.** A process that loses its lease never campaigns again in-process: readiness falls first, the
  passes, the leader-scoped services and the requests in flight behind `RequireLeader()` are cancelled, then the
  application stops. What acts under the leadership has the election's `ExitDelay` to stop (a second by default,
  `ForcedExitAfter` changes it); past it, the process exits by force. That delay is the one the lease's timing is checked
  with at the start: one that would let two leaders act is refused. It exits with code 3 (1 when a
  part of the operator ended on its own, 0 when it was asked to stop), so the pod shows why. Kubernetes restarts the
  container, which campaigns with a clean slate. The window between the API server's view of the lease and the process's is documented,
  not denied: writes to the API are guarded by their preconditions (`resourceVersion`, `uid`), not by the term.
- **The leader stops leading on its own clock**: `RenewDeadline` after the instant it took before its last successful
  renewal, between two renewals too.
- **A stop hands the lease over.** On SIGTERM, the lease is renewed until what acts under it has stopped, then released:
  the next leader takes it at its next try instead of waiting for it to expire. A stop cut short by the host's shutdown
  timeout releases nothing.
- **The lease does not wait behind the client's rate limit**: a busy pass cannot delay a renewal.
- **An election that fails before any acquisition is not a loss**: a candidate retries through an outage at startup
  instead of crash-looping.
- **A lease left by a previous container of the same pod** is taken back at once. The identity is the pod's incarnation,
  `{name}_{uid}`: a StatefulSet's pod recreated under the same name, while the first may still run after a forced
  deletion, waits for its lease to expire. Without `POD_UID`, each process has an identity of its own.
- **The lease stays readable by client-go and KubernetesClient candidates**: a rolling update from one elector to the
  other keeps one leader.
- **Every leader-scoped service reports a heartbeat**, which `/healthz` checks.
- **Webhooks are served by every replica**, leader or not. An endpoint only the leader may serve uses `RequireLeader()`
  (503 elsewhere).

## Hosting

- `/healthz` is the liveness: the queues' ages and the leader-scoped services' heartbeats.
- `/readyz` is the readiness: the API server reachable, the informers synced, their watches and those of the owned
  resources open and fresh, and the serving certificate opened. An operator whose mounted certificate is missing or
  incoherent starts, says why, and becomes ready as soon as the Secret is right.
- **Drain at `preStop`**: readiness falls, the endpoints have `EndpointPropagation` to leave the Service, then the
  process refuses new work and waits up to `Timeout` for what is in flight.
- **The serving certificate is read again when its Secret changes**: the next TLS handshakes serve it, without a restart.

## Metrics and traces

The meter and the activity source are both named `Evariops.Kubernetes`. An OpenTelemetry exporter to Prometheus writes
the names with underscores and their unit: `k8s_operator_queue_oldest_seconds`.

| Metric | Unit | Tags | What it says |
|---|---|---|---|
| `k8s.client.request.duration` | s | `http.request.method`, `k8s.resource`, `http.response.status_code` | Requests to the API server |
| `k8s.client.request.retries` | retry | `http.request.method`, `k8s.resource` | Requests sent again |
| `k8s.client.rate_limiter.duration` | s | `k8s.resource` | Waits in the client's own rate limiter |
| `k8s.client.watch.events` | event | `k8s.resource`, `k8s.watch.event` | Events received by the watches |
| `k8s.client.informer.relists` | list | `k8s.resource` | Lists made again after a version the API server no longer knows |
| `k8s.client.informer.staleness` | s | `k8s.resource` | Time since the informer last heard from the API server: a watch gone silent |
| `k8s.client.informer.unreadable` | object | `k8s.resource` | Objects left out because they do not read |
| `k8s.operator.queue.depth` | key | `k8s.kind` | Keys waiting |
| `k8s.operator.queue.oldest` | s | `k8s.kind` | Age of the oldest key waiting: the workers are saturated |
| `k8s.operator.queue.in_flight` | key | `k8s.kind` | Passes running |
| `k8s.operator.reconcile.oldest` | s | `k8s.kind` | Age of the oldest pass running: one hangs |
| `k8s.operator.reconcile.since_success` | s | `k8s.kind` | Time since a pass last succeeded, or since the runtime acts when none has. No series from a replica that does not lead, nor for a kind without an object. Alert above a few times `Resync` |
| `k8s.operator.reconcile.duration` | s | `k8s.kind`, `k8s.reconcile.outcome` | Passes of the per-entity runtime |
| `k8s.events.dropped` | event | `k8s.event.type`, `cause` | Events never written |
| `k8s.leader.transitions` | transition | `k8s.namespace`, `k8s.lease`, `k8s.leader.transition` | Leaderships taken, lost and released |
| `k8s.certificate.rotations` | rotation | `k8s.certificate`, `k8s.certificate.outcome` | Mounted certificates taken or refused |

`k8s.kind` is the kind for the per-entity runtime, the name for a `Reconciler`. Two runtimes, or two informers, of one
kind give one series: the sum of the counts, the oldest of the ages. Nothing is measured per object: a series each would
be the application's to choose, from its controller.

## In one table

| Concern | Guarantee | Where |
|---|---|---|
| A request never hangs | a deadline per request; watches pinged | `KubernetesApi` |
| A credential rotates | 401 → token fetched again, once | `KubernetesApi` |
| The API server pushes back | 429 honoured, client-side rate limit | `KubernetesApi` |
| A write's answer is lost | not retried: the caller reads again | `KubernetesApi` |
| The watch disconnects | resume from the last version; 410 → relist | `ResourceInformer<T>` |
| A watch is refused | asked again, every 30 s at most; degraded meanwhile | `ResourceInformer<T>` |
| One object does not read | left out, reported; the others go on | `ResourceInformer<T>` |
| Deletions happen while disconnected | found by difference, with their last state | `ResourceInformer<T>` |
| No concurrent passes on one object | one pass in flight per key | `WorkQueue<TKey>` |
| Errors back off | exponential, jittered, capped, damped | `WorkQueue<TKey>`, `Reconciler` |
| No self-wake on status | identical status not written, no request | `StatusWriter<T>` |
| Another party's finalizers | never removed or brought back | `EntityRuntime<T>` |
| One writer cluster-wide | leader lease, fail-stop on loss | `LeaderElector`, hosting |
| A stuck leader service | heartbeat in `/healthz` | `LeaderGatedService`, hosting |
| A silent watch | freshness in `/readyz` | hosting |
| No library name in the cluster | every name the application's | [boundary](boundary.md) |
