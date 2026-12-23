# Performance

What the library costs, measured, and the budgets that keep it from growing. The allocation budgets are tests: a change
that allocates more fails the build (`tests/Evariops.Kubernetes.Allocations.Tests`).

## How allocations are measured

Bytes allocated per operation on the current thread (`GC.GetAllocatedBytesForCurrentThread()` around the call), the
least of three rounds after warm-up, in Release, tiered compilation off, in a dedicated process, with a synchronous fake handler under the real
client so that the whole path stays on one thread. "The floor" is what the HTTP stack allocates for one response
(message, headers, content), outside the library; "the object" is the deserialized graph.

A handler that answers at once hides what a request costs when it waits, as every real one does: the boxes of the
methods suspended, the timers armed, the waiters. The requests "answered later" are measured so: the handler suspends,
and the measuring thread itself delivers the answer, which keeps the count exact. A budget of 0 holds to the byte over a
whole round, not on average.

On .NET 11 the packages are compiled with runtime-async (`Directory.Build.targets`): the runtime suspends their methods,
without a state machine's box. Budgets that depend on it are written per framework.

## Budgets

| Operation | Measured | Budget (fails above) | Target |
|---|---|---|---|
| Work queue: add, take, end of a pass, known key | 0 | 0 | 0 |
| Reconcile pass that does nothing, per-entity model, engine only | 0 | 0 | 0 |
| Reconcile pass that does nothing, Observe → Decide → Act, engine only | 0 | 0 | 0 |
| Status write with nothing changed | 0, and no request | 0 | 0 |
| Logging at a disabled level | 0 | 0 | 0 |
| Watch event MODIFIED read (`V1Pod`), beyond the object | 0 | 0 | 0 |
| Watch event MODIFIED dispatched (cache, index, one subscriber) | 0 | 0 | 0 |
| BOOKMARK read | 40 B (its version string) | 40 B | 0 |
| BOOKMARK dispatched | 0 | 0 | 0 |
| Lease renewal, beyond the client's replace | 0 | 0 | 0 |
| Guarded JSON patch written and sent by the client (`test` + `replace`) | 64 B (the builder; `Build()` adds the patch, a copy of its own) | 64 B | 0 |
| Guarded merge patch by difference (`MergePatch.DiffGuarded`) | 200 B | 208 B | 0 |
| Typed GET (`V1Pod`), above the floor and the object | 1,152 / 1,216 B | 1,344 B | 0 |
| PATCH (`V1Lease`), above the floor and the object read back | 1,480 / 1,544 B | 1,664 B | 0 |
| LIST page read (`KubernetesList<V1Pod>`), per input byte, up to 1 MB | 4.23 B | 5 B | the objects |
| Whole LIST of 500 pods with their `managedFields` (4.9 MB), pages bounded in bytes | 1.29 B per input byte (5 pages) | 1.4 B | the objects |

Two figures are .NET 11 and .NET 10, in that order. A request answered later, above the floor (1,240 / 1,264 B) and the
objects:

| Request answered later | .NET 11 | Budget | .NET 10 | Budget |
|---|--:|--:|--:|--:|
| GET (`V1Lease`) | 1,888 B | 1,930 B | 2,272 B | 2,330 B |
| GET of its metadata | 1,872 B | 1,920 B | 2,272 B | 2,330 B |
| POST | 2,032 B | 2,080 B | 2,424 B | 2,480 B |
| PUT | 2,072 B | 2,120 B | 2,472 B | 2,530 B |
| PATCH | 2,072 B | 2,120 B | 2,488 B | 2,550 B |
| APPLY | 2,416 B | 2,470 B | 2,808 B | 2,880 B |
| DELETE | 1,088 B | 1,120 B | 1,312 B | 1,350 B |
| GET then PATCH (an optimistic update) | 3,528 B | 3,630 B | 4,424 B | 4,540 B |
| Lease renewal | 2,208 B | 2,260 B | 2,648 B | 2,710 B |
| Status write, changed | 2,584 B | 2,650 B | 3,008 B | 3,080 B |
| GET, traced and measured | 2,760 B | 2,830 B | 3,144 B | 3,220 B |

And what is not a request, the same on both frameworks but for the worker:

| Operation | Measured | Budget |
|---|--:|--:|
| Worker of a reconciler that waits, wakes for a key, does nothing and waits again | 592 / 504 B | 620 / 530 B |
| Admission review of 1.2 KB: validated | 5,920 B | 6,100 B |
| Admission review of 1.2 KB: mutated without a change, with a label more | 10,064 B, 10,600 B | 10,400 B, 10,950 B |
| Admission review of 50 KB: validated | 192,680 B | 198,000 B |
| Admission review of 50 KB: mutated without a change, with a label more | 334,584 B, 335,120 B | 345,000 B, 346,000 B |
| Watch event ADDED dispatched, a key not seen | ~485 B | 512 B |
| Watch events ADDED then DELETED dispatched, a key seen before | 144 B | 152 B |
| Watch event MODIFIED dispatched, moving in the index | 232 B | 248 B |

The overhead of a request (the `HttpRequestMessage`, its `Uri`, the deadline's timer, the headers, the URL string) is
what keeps a typed GET and a PATCH above their targets. The budgets are frozen where they were measured, with a margin:
2 to 5 % for a request answered later and a review, up to 18 % for the older ones.

## Baselines

| Measure | Value |
|---|---|
| HTTP floor, GET or PATCH | 320 B per response |
| Size of the object: a realistic `V1Pod`, a `V1Lease` | 3,352 B, 608 B |
| Memory a SimdJson parser keeps after a LIST page of 500 pods | ~10.25 B per input byte, held within a 32 MiB budget for the whole process |
| One LIST page of 4.9 MB, as pages sized by count alone made it | 17.3 B per input byte: its parser, past the budget, built again at each list. Pages are now bounded in bytes (`ListOptions.PageBytes`, 1 MiB) |
| First answer of the API server from the start of a Native AOT process (kubeconfig read, TLS, token or certificate) | 10 to 12 ms |
| Native AOT binary, linux-x64: an agent (client, models, coordination, engine, the contract suite) | 11.1 MiB (.NET 10), 11.2 MiB (.NET 11) |
| Native AOT binary, linux-x64: an operator (hosting, ASP.NET Core, webhooks, drain) | 16.1 MiB (.NET 10), 16.2 MiB (.NET 11) |
| Native AOT operator: start until `/readyz` answers 200, against a local API server | ~0.4 s when it installs its CRD, under 0.2 s when the CRD is there |
| Native AOT operator: webhooks answering and first reconcile, once ready | ~100 ms |
| Native AOT operator: stop after SIGTERM | ~10 ms |
| Contract suite in a Native AOT process (61 cases against a real API server) | 10.2 s with a token, 5.4 s with a client certificate |

## Profiles

Nine scenarios run under evprof in Native AOT on .NET 11 (`bench/profiles`), each against a reference that the nightly
run compares, in bytes and in CPU. Eight run against handlers in the process; the ninth is samples/AotOperator against a
real API server (`operator.sh`). Their figures, per operation, the profiler included (it costs about 15 % of CPU), were
recorded before the packages were compiled with runtime-async and are to be recorded again: a request, a status write, a
renewal and a list now cost less.

| Scenario | Time | Bytes | Where the bytes go |
|---|--:|--:|---|
| Watch event of a pod (10,000 pods in rotation, cache, index, subscriber) | 7.3 µs | ~4,000 B | The object: 26 strings (41 %), its dictionaries and lists. The library's own share is nothing. |
| Idle pass, Observe → Decide → Act, requeued at once | 0.37 µs | 0 B | A key at rest holds a few hundred bytes; its trace grows with its transitions, up to 3.5 KB for 32 of them. |
| Status write, unchanged | 1.24 µs | 0 B in the writer | No request. The scenario's own bytes are its copy of the object. |
| Status write, changed | 3.5 µs | ~1,630 B in the write | The merge patch, the request, the object read back. |
| Lease renewal | 2.7 µs | ~3,000 B | The replace (2,645 B: its request and its URL), the lease read back (243 B), the renewal's deadline (77 B). |
| Whole list of 10,000 pods | 60 ms | 3.5 B per input byte | The objects; the pages' parser is reused. |
| Event aggregated in its window | 0.25 µs | 0 B | Nothing is written and the writer does not wake. |
| New Event | 1.9 µs | ~1,400 B | Its entry, its name and its key; the write of those the rate allows. |
| AotOperator reconcile, real API server (500 greetings created, then changed) | ~100 µs | ~14,200 B | A pass that writes (a ConfigMap applied, a status patched): ~18,700 B, half of it HttpClient's request and response, a fifth the objects read back, 0.6 to 0.9 KB each request's URI. A pass that only applies again: ~9,700 B. |
| AotOperator with nothing to do (15 s) | under 1 % of a core | ~0.1 MB | The lease renewals, the watches, Kestrel. No pass. |

What the profiles found and changed:

- **An aggregated Event woke the writer.** Each `Record` signalled it, even for a repeat waiting for its interval, and
  each wake cost ~400 B and a context switch: 1,000,000 repeats took 303 ms, 917 ms of CPU and 250 MiB. The writer
  now wakes only for an Event ready to write, or a deadline before every one it knows: 100 ms, 194 ms, under 1 MiB. A
  test holds it, every thread counted (`EventAllocationTests`).
- **List pages are bounded in bytes** (`ListOptions.PageBytes`, 1 MiB): a 4.9 MB page built a parser past the budget
  at each list, 17.3 B per input byte; bounded pages reuse theirs, 4.63, then 1.29 once `managedFields` were read
  through a pooled buffer.

What they explain:

- **An idle worker that wakes** for a key allocates ~0.5 to 0.6 KB (`WorkQueue.GetAsync` on a `SemaphoreSlim`: its
  waiter, `Task.WaitAsync`'s promise, the boxes of the methods that wait). It is paid once per wake, not per key: a busy
  queue does not wait. An allocation-free wait (a pooled `IValueTaskSource`) would remove it.
- **A watch event's strings** are mostly values the previous event already had. Reading them through a pool of strings
  needs SimdJson (requested: FR-3 in Evariops.Formats' `docs/simdjson/feature-requests.md`).
- **An operator's own write comes back.** A ConfigMap the operator applies is a change of a child it owns (`Owns`), and
  queues its parent once more: that pass applies again and changes nothing. A change of a greeting costs three requests,
  not two, and at the client's default rate (20 requests a second) an operator reconciles about 7 changes a second, not
  10. This is the level-triggered contract (controller-runtime does the same): a pass never assumes its write is what
  the cluster now holds. Leaving out a child's change written by the operator's own field manager would save the
  request, and lose a change someone else made between two events the watch merged (after a relist).
- **A watch storm is GC work**: the cache holds 10,000 pods and every event replaces one, so the replaced objects die old
  (476 ms of pauses in a 1.5 s storm of 200,000 events).

## How to measure

```sh
dotnet test --project tests/Evariops.Kubernetes.Allocations.Tests -c Release     # the budgets
tools/aot/check.sh net11.0                                                       # binary sizes (tools/aot/sizes.txt, +10 % at most), first answer, contract, operator smoke
bench/profiles/check.sh                                                          # the profiles against their references (bench/profiles/README.md)
```

With evprof, profile on .NET 11: a .NET 10 Native AOT binary carries no file or line information. evprof's summary says
how far to trust each figure (exact calls and bytes, sampled CPU) and what the profiler itself cost.
