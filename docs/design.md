# The operator engine: what is carried over

The engine of `Evariops.Kubernetes.Operators` (PLAN L4, L5) replaces the runtimes that mssql-operator and Garnet.Operator
share (28 files with the same names, forked from one origin and patched apart since) and spdk-csi's Observe → Decide →
Act host. This document lists, file by file, the behaviors kept from each side. What is carried over is their union. Markers are the projects' own: `PLAN F`
and `PLAN E` in mssql-operator (Garnet carries the same markers for the parts it took from mssql), `O-xx` and
`spec 06 Mx` in Garnet.Operator, `SPEC-xx` in spdk-csi.

The files of the shared set that belong to other phases are listed at the end.

## Comparison

| File | mssql-operator | Garnet.Operator | Diff (lines) | Verdict |
|---|---|---|---|---|
| `WorkQueue.cs` | 269 lines | 137 lines | 194 | mssql is a superset; Garnet keeps two bugs fixed in mssql |
| `EntityRuntime.cs` | 573 | 304 | 329 | mssql is a superset of the same origin |
| `ReconcilerHostedService.cs` | 168 | 154 | 186 | the two diverged; both behaviors kept |
| `ResourceWatcher.cs`, `K8sWatchSession.cs` | 218 | 133 | 103 | replaced by the informer (PLAN L2) |
| `OwnedResourceWatcher.cs` | 551 | 216 | 437 | mssql is a superset; generalized as `Owns<TChild>()` |
| `IEntityController.cs`, `IEntityFinalizer.cs` | 17 / 29 | 17 / 29 | 2 / 4 | the same; names kept |
| `ReconciliationResult.cs` | 28 | 24 | 6 | mssql adds `Urgent` |
| `OperatorLabels.cs`, `OperatorOptions.cs` | 66 / 200 | 27 / 112 | 65 / 180 | the names move to the application (F2) |
| `IReconcileMetrics.cs` | 35 | 11 | 26 | replaced by the library's meter (§4.6) |

## Work queue

From mssql-operator, all of it:

- One pass in flight per key. A key added while its pass runs is marked dirty and queued again when the pass ends.
- An urgent lane, served first. An urgent add of a key already waiting moves it ahead. Without the lane, an
  availability group that had just lost its primary waited behind every other key of its kind.
- `AddAfter`: one pending deadline per key, and the earliest wins (client-go's delaying queue). The runtime calls it
  after every successful pass. With one timer per call, Garnet's version adds a periodic chain per event-driven pass,
  so the pass rate of a key grows with its event history. **Garnet bug, fixed by the port.**
- Delays capped at 24 h: `Task.Delay` throws beyond ~49.7 days, and the pass at the cap computes the real deadline
  again.
- Backoff 2ⁿ seconds, capped (2 min by default).
- `Forget` drops the failure count and the pending deadline, and **keeps the dirty flag**. The sequence that loses work
  is real: a resource is deleted, the worker sees the 404 and forgets the key, and meanwhile the resource is created
  again under the same name. Garnet's `Forget` drops the flag, so the new resource waits for the next relist.
  **Garnet bug, fixed by the port.**
- Probes: depth, age of the oldest waiting key, age of the oldest pass in flight. A queue drained on time whose
  workers are all stuck on one key looked healthy until the in-flight age existed.
- Dispose stops the pending deadlines and wakes the readers.

Added by the plan:

- **Jitter** on the backoff: equal jitter, so that keys that failed together do not come back together.
- **One timer** for every pending deadline (ALLOC-6): a heap of deadlines and one timer armed on the earliest.
  mssql's version arms one timer per pending key.
- **Per-key damping**, from spdk-csi's `ReconcilerHost`: a token bucket per key (10 passes at once, then one per
  second). A key over its budget is deferred, never dropped.
- Keys are typed (`WorkQueue<TKey>`), not `"{ns}/{name}"` strings. A known key costs no allocation for an add, a take
  or the end of a pass (annex C).

## Runtime (per-entity model)

From mssql-operator's `EntityRuntime`, which Garnet's version also descends from:

- A watch of the primary resource feeds the queue, with list, watch and relist on 410. This is now the informer
  (L2), which also finds deletions missed while the watch was down and reports them with their last known state.
- **Status-only changes are not queued.** These are MODIFIED events with the same generation, labels, annotations,
  finalizers and deletion timestamp. They are almost always the operator's own status writes, and queuing them
  turned any status that differs between two passes into a tight loop. Without a generation, nothing is concluded.
- A relist queues only what is new or changed in its intent: one pass per resource on each reconnection was a
  thundering herd.
- An index from uid to key, for routing a child to its parent without scanning the fleet.
- **A deadline per pass** (10 min by default). One SQL call without a timeout once held a worker indefinitely, and
  two such passes starved the health checks of the whole kind during an incident.
- A shutdown exits quietly, with no error log, no failure metric and no backoff (F5.6).
- A controller that returns failure is a failure: it is logged and backed off (F5.5).
- **The finalizer is set before anything else, pause included.** A resource created paused otherwise had no
  finalizer, and its deletion skipped the guard rails. Legacy identifiers are migrated in the same patch.
- **Operational pause** by annotation: reconciliation is skipped, deletion is not. The pause is said in the status
  (a condition the application names, and `Ready=False` if it names that one too) and cleared when the annotation goes. A
  paused resource once reported `Ready=True` while nothing ran; after a lifted pause, the condition stayed for four hours.
  The runtime writes these conditions by a patch guarded by the version it read: a PUT of the whole status raced the
  controller's write of the same pass, and a server-side apply of one condition under the operator's field manager removed
  the rest of the status that manager had applied.
- When the resource is gone, `DeletedAsync` gets the last known state once. The last state is dropped only after the
  hook succeeds, so a failure retries it instead of forgetting it.
- Finalizers are changed by a JSON patch guarded by a `test` of `resourceVersion`. Third parties' finalizers are never
  removed or brought back. A 409 or a failed `test` (422) reads the object again and retries, with a bound.
- A successful pass resyncs with ±20 % jitter, so that drift on owned resources is repaired without a change to the
  primary resource.
- One log scope per pass: kind, key and a pass id.

Added by the plan:

- No reflection: mssql's runtime reads `Status.Conditions` by reflection. The library uses an interface
  (`IHasConditions`) instead.
- The pause annotation, the condition types, the field manager and the finalizer come from the application (F2).
  Nothing defaults to a domain of the library.
- The leadership is checked again before the action and before the publication (spdk-csi), not only when the workers
  start.
- A schema gate per runtime instance (F7): a runtime waits for its CRD only if the application asks it to.

## Reconciler (Observe → Decide → Act)

From spdk-csi's `ReconcilerHost`, the second model of the engine, for logic that decides from several objects:

- A pass observes (the only reads), decides (a pure function of the observation), acts at most once, then publishes.
- The leadership is checked again before the action and before the publication, not only when the workers start.
- Only the transitions of a key's verdict are logged, and a blockage that lasts is logged once, as a warning.
- A pass that throws comes back after its backoff, capped at 10 s, under any resync.
- Keys idle for 6 h are forgotten: their trace, their budget, their failures.
- The span of a pass continues the trace of the change that caused it (`TraceStamp`).

Changed on the way:

- The blockers are the application's type (`TBlocker`), and `IsSettled(TBlocker)` says which ones are a stable state,
  in place of spdk's domain enumeration and its `IsStuckWorthy(string)`.
- `Verdict` is a struct; each key's trace is a ring that grows with what the key goes through, passes at rest for one reason
  being one entry. A pass that does nothing allocates nothing.
- Two verdicts are the same transition when they say the same thing: a different `RequeueAfter` is not a transition.
- Everything runs on the work queue above (damping, backoff, urgent lane) instead of a channel and dictionaries of its
  own.
- A follower's workers wait for the leadership before they take a key, and a key taken just before a loss is given
  back. spdk parked each key on a timer instead.
- `LeaderGatedService`, the loop that runs only while leading, did not exist under that name in spdk-csi, where some
  thirty loops checked the leadership by hand. It is the core of the hosting's leader-scoped services.
- `CacheEdgeSource` wakes the keys of an object's state before and after a change: an object that changes owner wakes
  both. `ChangeRelay` serves a cache's changes from a task of its own (spdk's RT-5), so that a slow subscriber does not
  delay the others; `FutileActionBreaker` stops an action that keeps failing, or keeps having no effect, on the same
  target.

## Hosting under the leadership

Both sides:

- The runtimes, the watch of the owned resources and the services scoped to the leader (Garnet's
  `ILeaderScopedService`) run under one token, the leader's. They start when the lease is taken and stop together
  when it is lost.
- A process that loses the lease never campaigns again in-process: it stops (E1).

From mssql-operator:

- A runtime that ends or fails on its own stops the process. A leader holding the lease while reconciling nothing
  blocks every other replica.
- A new epoch, above every one seen, before anything is reconciled (`OperatorEpoch`, now `EpochCounter`, L3).
- The background operations stop with the leadership.

From Garnet.Operator:

- An election that fails **before** any acquisition (API server unreachable at startup) is not a loss. The process
  campaigns again with backoff instead of crash-looping through an outage (audit F-03). `LeaderElector` behaves this
  way already: a candidate only retries.

The hosted service itself belongs to `Hosting` (L7). The engine exposes `RunAsync(ct)` and the leadership as an
`ILeadership`.

## Owned resources

From mssql-operator's `OwnedResourceWatcher`, generalized as `Owns<TChild>()`:

- One watch per child type, shared by every parent kind, not one per parent runtime.
- A child is routed to its parent by its `controller=true` owner reference. Group, kind **and uid** must match: a
  child of a deleted and recreated parent does not wake the new one.
- Children that carry no owner reference by design (key Secrets, which outlive their resource, and a StatefulSet's
  PVCs) are routed by owner labels (kind, uid) that the application names.
- **Secrets can be watched as metadata alone**, with `Owns<PartialObjectMetadata<V1Secret>>()`: no Secret data in the
  cache, nor the last-applied annotation, which can hold it. The application chooses: some controllers read what they own.
- Status-only churn of a child is ignored. A pod is the exception: its readiness, phase, node, deletion and disruption
  signals count, because a pod's generation (Kubernetes 1.33 and later) hides them.
- A child deleted while the watch was down wakes its parent. The informer's difference after a relist reports it, and
  the parent is remembered per child, because a deletion seen only as an absence carries no owner reference anymore.
  The mapping is dropped with the child.
- A child labelled as managed but without a usable controller reference is a labelling leak: it is logged loudly.
- A child type that is not served (404, for example Cilium absent) leaves its watch waiting for it, and nothing else.

The node signals (cordon, disruption taints) that mssql-operator watches for its drain are domain logic. They stay in
the application, which can build them on an informer of nodes.

## Results and interfaces

- `IEntityController<T>` with `ReconcileAsync` and `DeletedAsync`, `IEntityFinalizer<T>` with `Identifier`,
  `LegacyIdentifiers` and `FinalizeAsync`. The names stay those of both lineages, for the migration.
- `ReconcileResult`: success or failure with a message, `RequeueAfter`, `Urgent` (mssql).

## Elsewhere in the plan

| Shared file | Where it goes |
|---|---|
| `CrdGenerator.cs`, `PrinterColumnAttribute.cs`, `KubernetesEntityShortNamesAttribute.cs`, `ImmutableAttribute.cs`, `XmlDocs.cs` | L6, the schema generator |
| `AdmissionModels.cs`, `ValidationWebhook.cs`, `WebhookDispatcher.cs`, `WebhookEndpointExtensions.cs` | L7, typed admission delegates |
| `OperatorServiceCollectionExtensions.cs` | L7, `AddOperator` |
| `IKubernetesClient.cs`, `KubernetesClientAdapter.cs`, `CustomKubernetesEntity.cs`, `EntityList.cs`, `GroupVersionKind.cs` | L1, the client and its models (done) |
| `ResourceWatcher.cs`, `K8sWatchSession.cs` | L2, the informer (done) |
