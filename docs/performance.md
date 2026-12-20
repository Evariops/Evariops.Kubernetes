# Performance

What the library costs, measured, and the budgets that keep it from growing. The allocation budgets are tests: a change
that allocates more fails the build (`tests/Evariops.Kubernetes.Allocations.Tests`).

## How allocations are measured

Bytes allocated per operation on the current thread (`GC.GetAllocatedBytesForCurrentThread()` around the call), the
least of three rounds after warm-up, in Release, tiered compilation off, in a dedicated process, with a synchronous fake handler under the real
client so that the whole path stays on one thread. "The floor" is what the HTTP stack allocates for one response
(message, headers, content), outside the library; "the object" is the deserialized graph.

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
| Guarded JSON patch built (`test` + `replace`) | 64 B (the builder) | 64 B | 0 |
| Guarded merge patch by difference (`MergePatch.DiffGuarded`) | 376 B | 448 B | 0 |
| Typed GET (`V1Pod`), above the floor and the object | 1,208 / 1,216 B | 1,344 B | 0 |
| PATCH (`V1Lease`), above the floor and the object read back | 1,536 / 1,544 B | 1,664 B | 0 |
| LIST page read (`KubernetesList<V1Pod>`), per input byte, up to 1 MB | 4.23 B | 5 B | the objects |
| Whole LIST of 500 pods with their `managedFields` (4.9 MB), pages bounded in bytes | 4.63 B per input byte (5 pages) | 5 B | the objects |

The overhead of a request (the `HttpRequestMessage`, its `Uri`, the deadline's timer, the headers, the URL string) is
what keeps a typed GET and a PATCH above their targets. The budgets are frozen where they were measured, with a ~10 %
margin; bringing them down is the work of the profiling phase.

## Baselines

| Measure | Value |
|---|---|
| HTTP floor, GET or PATCH | 320 B per response |
| Size of the object: a realistic `V1Pod`, a `V1Lease` | 3,352 B, 608 B |
| Memory a SimdJson parser keeps after a LIST page of 500 pods | ~10.25 B per input byte, held within a 32 MiB budget for the whole process |
| One LIST page of 4.9 MB, as pages sized by count alone made it | 17.3 B per input byte: its parser, past the budget, built again at each list. Pages are now bounded in bytes (`ListOptions.PageBytes`, 1 MiB) |
| First answer of the API server from the start of a Native AOT process (kubeconfig read, TLS, token or certificate) | 10 to 12 ms |
| Native AOT binary, linux-x64: an agent (client, models, coordination, engine, the contract suite) | 11.2 MiB (.NET 10) |
| Native AOT binary, linux-x64: an operator (hosting, ASP.NET Core, webhooks, drain) | 16.7 MiB (.NET 10), 17.0 MiB (.NET 11) |
| Native AOT operator: start until `/readyz` answers 200 | ~2.7 s against a local API server |
| Native AOT operator: webhooks answering and first reconcile, once ready | ~100 ms |
| Native AOT operator: stop after SIGTERM | ~10 ms |
| Contract suite in a Native AOT process (61 cases against a real API server) | 10.2 s with a token, 5.4 s with a client certificate |

## How to measure

```sh
dotnet test --project tests/Evariops.Kubernetes.Allocations.Tests -c Release     # the budgets
tools/aot/check.sh net11.0                                                       # binary sizes, first answer, contract, operator smoke
tools/evprof/pack-local.sh && dotnet evprof run samples/AotAgent --aot -f net11.0 -- <kubeconfig>   # a profile
```

With evprof, profile on .NET 11: a .NET 10 Native AOT binary carries no file or line information. evprof's summary says
how far to trust each figure (exact calls and bytes, sampled CPU) and what the profiler itself cost.
