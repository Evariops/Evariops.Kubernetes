# AotOperator: evprof summary

The trace's first page. README.md says what every file and column means; each `id` is a row of places.tsv (`evprof tree --root <id>`, `evprof method <name>`, `evprof callers <name>` dig in). Times are on a thread (work) or suspended (wait); CPU is sampled; bytes by place are exact, types allocated estimated.

## Run

- AotOperator, pid 1726601, Native AOT, .NET 11.0.1, Bluefin x64, 32 processors.
- Window create: from the mark create-from (2.10 s into the run) to create-to (82.74 s), 80.64 s, while the load ran: `dotnet <repo>/bench/profiles/bin/Release/net11.0/Evariops.Kubernetes.Profiles.dll greetings /tmp/tmp.8NQbWkSffq/server/kubeconfig create 500` (exit code 0). Every figure is of the window alone; the whole run: `--whole`.
- The operation: GreetingController.ReconcileAsync (`--per`): the queries divide by its calls.
- CPU: 2.71 s (2.30 s user, 408.3 ms system), 0.03 cores on average.
- CPU sampled: 1,450 samples weighing 2.64 s of CPU (each sample its thread's CPU since its previous one); 197.1 ms in the program's places, 1.38 s in (outside), 783.0 ms the profiler's work, 275.1 ms on threads the ledger never saw (runtime, GC, JIT, code not woven).
- Memory: 418.85 MiB allocated (runtime): 167.98 MiB posted to places (146.18 MiB of it outside framed code), 394.53 MiB the ledger's and its trace's own, 0 B unattributed (threads the ledger never saw: the runtime's, and those that never ran woven code); GC 7/4/8 (gen0/1/2), 97.5 ms paused; peak RSS 258.18 MiB.
- Ledger: clock exact (the processor's counter: lfence, rdtsc), its boundaries 3.1% of the program's time (limit 100.0%), its own threads 615.2 ms of CPU measured (22.7% of the process's), and 783.0 ms sampled on every thread while it worked for the profiler (the writing of the trace, the allocations' listener and wrappers too: the cost to take), 642 places, 1,828 methods, 4 counted, 0 muted.

## Warnings

- 1 methods changed how the ledger counts them between the two marks (framed, counted, observed: its budget): their figures in the window mix both.
- 83 % of the bytes posted were allocated outside every framed method, under (outside): start-up, code that is not woven called from no woven code.
- The profiler took 29 % of the process's CPU (cpu.cpu_ns_profiler: its threads, the trace's writings, and its allocation wrappers on the program's threads); exact allocation sites cost the most: --alloc-sites with a mean in bytes samples them.
- The profiler allocated 92 % of the bytes (ledger_own_bytes): some of the 22 collections are its doing, not the program's.
- 4 methods were only counted to hold the cost limit: their calls are exact; their time is observed (observed > 0) or their caller's, and their bytes are their caller's.

## How far to trust these figures

- **Exact**: calls, bytes by place (the thread's own counter), `work` as time on a thread (blocked time included), waits of async methods.
- **Estimated**: CPU, from samples, about 95 % within: Evariops.Kubernetes.KubernetesApi.WatchAsync 17.6 ms ± 80.8% (7 samples); Evariops.Kubernetes.Operators.StatusWriter`1.WriteAsync 16.2 ms ± 133.3% (3 samples); Evariops.Kubernetes.KubernetesApi.SendCoreAsync 14.4 ms ± 66.3% (10 samples). Fewer samples, wider: `~` marks under ten.
- **Not CPU**: `blocked` (work the samples cannot cover: a lock, a sleep, synchronous I/O); a thread the GC stopped counts as blocked too (97.5 ms of pauses in this run; `blocked` says how much of a place's they explain, about and at most, where it is a tenth or more: `places.tsv` `gc_pause_estimate_ns`, `gc_pause_bound_ns`).
- **What the profiler cost**: its own code (boundaries, clock) 3.0% of the CPU sampled, measured; with the code around them, slower once woven (calls no longer inlined, larger methods), likely 5.9% to 17.8% in all (2 to 6 times its own code: what a server lost, measured with and without evprof); its boundaries 3.1% of the program's time by its own estimate, which prices them as weighed alone and is low where much else is in flight; 28.9% of the CPU sampled in its own work; 94.2% of the bytes. Woven async methods' state machines carry 12 to 16 bytes more each (counted in their place's bytes). For the exact loss, measure the program without evprof under the same load.
- **In this window**: 0 places with calls across its start (their work before it counted in it), 1 methods whose counting changed between its marks.

## Per operation: AotOperator.GreetingController.ReconcileAsync, 1,000 calls

| figure                | per operation | what it holds                                               |
|:----------------------|--------------:|:------------------------------------------------------------|
| tree work             |      148.4 µs | the operation's framed code and all it called, on a thread  |
| tree cpu              |       87.5 µs | sampled in the operation's subtree                          |
| tree bytes            |      14.2 KiB | allocated in the operation's subtree, exact                 |
| wait                  |      157.4 ms | the operation's time suspended, its callees' waits included |
| process cpu           |        2.7 ms | all the process's CPU, code not woven too (a server's own)  |
| process bytes         |     428.9 KiB | all the runtime counted                                     |
| collections per 1,000 |            19 | gen0, gen1 and gen2 together                                |

## Allocations of 85,000 bytes or more

| type    | estimated_bytes | estimated_objects |
|:--------|----------------:|------------------:|
| Int64[] |        1.00 MiB |                 8 |

|  id | place                                                | site                                            | type    | objects |     bytes |
|----:|:-----------------------------------------------------|:------------------------------------------------|:--------|--------:|----------:|
| 457 | AotOperator.GreetingController.ReconcileAsync        | Evariops.Profiling.Frames.GrowHops (Hops.cs:91) | Int64[] |       3 | 384.1 KiB |
| 537 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync @273 | Evariops.Profiling.Frames.GrowHops (Hops.cs:91) | Int64[] |       2 | 256.0 KiB |
| 436 | Evariops.Kubernetes.Operators.Reconciler.PassAsync   | Evariops.Profiling.Frames.GrowHops (Hops.cs:91) | Int64[] |       2 | 256.0 KiB |
| 492 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync @273 | Evariops.Profiling.Frames.GrowHops (Hops.cs:91) | Int64[] |       1 | 128.0 KiB |

They go to the heap of large objects, collected with generation 2: 8 collections of generation 2 here. Sites from the allocation wrappers, by the size each allocation had.

## Where the time goes: places by own work

`share` is of the work of framed code, not of the run's wall time; `cpu` is estimated from samples: `< x` when none fell there (x the most that can hide under none), `~` under ten samples; `blocked` is the least of the work the samples cannot cover (about 95 %), empty where the sampling cannot tell it from CPU.

|  id | place @call line ← caller                                                                        | calls |    work | share | per call | cpu       | blocked    |      bytes |
|----:|:-------------------------------------------------------------------------------------------------|------:|--------:|------:|---------:|:----------|:-----------|-----------:|
| 471 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…73 ← Evariops.Kubernetes.KubernetesApi.SendAsync | 1,000 | 32.1 ms | 16.2% |  32.1 µs | 14.4 ms   | ≥ 6.6 ms   |   2.52 MiB |
| 537 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…73 ← Evariops.Kubernetes.KubernetesApi.SendAsync |   500 | 18.9 ms |  9.5% |  37.8 µs | ~13.8 ms  |            |   1.27 MiB |
| 516 | Evariops.Kubernetes.Operators.StatusWriter.Writ… ← AotOperator.GreetingController.ReconcileAsync | 1,000 |  6.9 ms |  3.5% |   6.9 µs | ~16.2 ms  |            |  389.6 KiB |
| 460 | Evariops.Kubernetes.KubernetesApi.ApplyCoreAsyn… ← AotOperator.GreetingController.ReconcileAsync | 1,000 |  6.6 ms |  3.3% |   6.6 µs | ~3.1 ms   |            |  890.8 KiB |
| 126 | Evariops.Kubernetes.KubernetesApi.WatchAsync ← Evariops.Kubernetes.ResourceInformer.WatchAsync   |     0 |  6.4 ms |  3.2% |          | ~17.6 ms  |            |  218.5 KiB |
| 439 | Evariops.Kubernetes.ResourceInformer.GetByIndex @47 ← AotOperator.GreetingRoster.ObserveAsync    |    64 |  6.0 ms |  3.0% |  93.1 µs | ~1.7 ms   |            |  495.7 KiB |
| 457 | AotOperator.GreetingController.ReconcileAsync ←…ops.Kubernetes.Operators.EntityRuntime.PassAsync | 1,000 |  5.6 ms |  2.8% |   5.6 µs | < 3.0 ms  | ≥ 2.6 ms   |  968.9 KiB |
| 409 | Evariops.Kubernetes.Operators.EntityRuntime.Wor…iops.Kubernetes.Operators.EntityRuntime.RunAsync |     2 |  5.2 ms |  2.6% |   2.6 ms | ~12.7 ms  |            |  247.4 KiB |
| 327 | Evariops.Kubernetes.KubernetesApi.WatchAsync ← Evariops.Kubernetes.ResourceInformer.WatchAsync   |     0 |  5.2 ms |  2.6% |          | ~5.5 ms   |            |  133.4 KiB |
| 438 | AotOperator.GreetingRoster.ObserveAsync ← Evariops.Kubernetes.Operators.Reconciler.BodyAsync     |    64 |  5.0 ms |  2.5% |  78.9 µs | ~1.2 ms   |            | 1004.7 KiB |
| 503 | Evariops.Kubernetes.KubernetesApi.ReadBodyAsync…08 ← Evariops.Kubernetes.KubernetesApi.ReadAsync | 1,000 |  4.5 ms |  2.3% |   4.5 µs | ~13.6 ms  |            |  129.6 KiB |
| 454 | Evariops.Kubernetes.Operators.EntityRuntime.Pas…s.Kubernetes.Operators.EntityRuntime.WorkerAsync | 1,000 |  4.0 ms |  2.0% |   4.0 µs | ~463.2 µs | ≥ 1.8 ms   |  298.3 KiB |
| 505 | Evariops.Kubernetes.Internal.JsonCodec.Deserial…09 ← Evariops.Kubernetes.KubernetesApi.ReadAsync | 1,000 |  3.5 ms |  1.7% |   3.5 µs | < 3.0 ms  | ≥ 466.7 µs |   25.4 KiB |
| 419 | Evariops.Kubernetes.Models.V1ManagedFieldsEntry…ops.Kubernetes.Models.V1ObjectMeta.SimdJsonRead3 | 1,500 |  3.3 ms |  1.7% |   2.2 µs | ~436.7 µs | ≥ 1.2 ms   |   1.01 MiB |
| 512 | Evariops.Kubernetes.Models.V1ManagedFieldsEntry…ops.Kubernetes.Models.V1ObjectMeta.SimdJsonRead3 | 1,000 |  3.0 ms |  1.5% |   3.0 µs | ~4.2 ms   |            |  726.6 KiB |
| 428 | Evariops.Kubernetes.Operators.CacheEdgeSource.S…4 ← Evariops.Kubernetes.ResourceInformer.Deliver | 1,000 |  2.9 ms |  1.5% |   2.9 µs | ~728.7 µs |            |   17.4 KiB |
| 530 | Evariops.Kubernetes.KubernetesApi.PatchCoreAsyn…ops.Kubernetes.Operators.StatusWriter.WriteAsync |   500 |  2.7 ms |  1.3% |   5.3 µs | ~495.2 µs | ≥ 265.0 µs |  314.7 KiB |
| 619 | Evariops.Kubernetes.Operators.WorkQueue.Fire                                                     | 7,660 |  2.6 ms |  1.3% |   344 ns | ~2.4 ms   |            |    1.7 KiB |
| 576 | Evariops.Kubernetes.KubernetesApi.ReadBodyAsync…08 ← Evariops.Kubernetes.KubernetesApi.ReadAsync |   500 |  2.5 ms |  1.2% |   4.9 µs | < 3.0 ms  |            |   68.5 KiB |
| 582 | Evariops.Kubernetes.Models.V1ManagedFieldsEntry…ops.Kubernetes.Models.V1ObjectMeta.SimdJsonRead3 | 1,000 |  2.3 ms |  1.2% |   2.3 µs | < 3.0 ms  |            |  703.1 KiB |

## Where the CPU goes: places by sampled CPU

`share` is of all the CPU sampled, the profiler's and the threads the ledger never saw included.

|  id | place @call line ← caller                                                                        |      cpu | share | samples |     work | calls |
|----:|:-------------------------------------------------------------------------------------------------|---------:|------:|--------:|---------:|------:|
|   0 | (outside)                                                                                        |   1.38 s | 52.4% |     509 | 556.75 s |     0 |
| 126 | Evariops.Kubernetes.KubernetesApi.WatchAsync ← Evariops.Kubernetes.ResourceInformer.WatchAsync   | ~17.6 ms |  0.7% |       7 |   6.4 ms |     0 |
| 135 | (handed off) ← Evariops.Kubernetes.Hosting.OperatorApplication.RunOperatorAsync                  | ~16.3 ms |  0.6% |       4 |  12.6 ms |     0 |
| 516 | Evariops.Kubernetes.Operators.StatusWriter.Writ… ← AotOperator.GreetingController.ReconcileAsync | ~16.2 ms |  0.6% |       3 |   6.9 ms | 1,000 |
| 471 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…73 ← Evariops.Kubernetes.KubernetesApi.SendAsync |  14.4 ms |  0.5% |      10 |  32.1 ms | 1,000 |
| 537 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…73 ← Evariops.Kubernetes.KubernetesApi.SendAsync | ~13.8 ms |  0.5% |       7 |  18.9 ms |   500 |
| 503 | Evariops.Kubernetes.KubernetesApi.ReadBodyAsync…08 ← Evariops.Kubernetes.KubernetesApi.ReadAsync | ~13.6 ms |  0.5% |       5 |   4.5 ms | 1,000 |
| 409 | Evariops.Kubernetes.Operators.EntityRuntime.Wor…iops.Kubernetes.Operators.EntityRuntime.RunAsync | ~12.7 ms |  0.5% |       2 |   5.2 ms |     2 |
| 475 | (handed off) ← Evariops.Kubernetes.KubernetesApi.SendCoreAsync                                   | ~11.3 ms |  0.4% |       6 |  18.8 ms |     0 |
| 416 | Evariops.Kubernetes.Models.V1ObjectMeta.SimdJso…ad ← Evariops.Kubernetes.CustomResource.ReadJson |  ~7.4 ms |  0.3% |       3 |   1.9 ms | 1,000 |
| 147 | Evariops.Kubernetes.Coordination.LeaderElector.…variops.Kubernetes.Hosting.OperatorHost.RunAsync |  ~7.4 ms |  0.3% |       1 | 148.2 µs |     0 |
| 123 | (handed off) ← Evariops.Kubernetes.KubernetesApi.Informer                                        |  ~7.3 ms |  0.3% |       1 |   3.3 ms |     0 |
| 327 | Evariops.Kubernetes.KubernetesApi.WatchAsync ← Evariops.Kubernetes.ResourceInformer.WatchAsync   |  ~5.5 ms |  0.2% |       3 |   5.2 ms |     0 |
| 404 | Evariops.Kubernetes.ResourceInformer.Apply ← Evariops.Kubernetes.ResourceInformer.WatchAsync     |  ~5.3 ms |  0.2% |       1 | 366.3 µs | 1,002 |
| 324 | (handed off) ← Evariops.Kubernetes.KubernetesApi.Informer                                        |  ~4.8 ms |  0.2% |       1 |   3.0 ms |     0 |

## Where memory is allocated: places by bytes

|  id | place @call line ← caller                                                                        |      bytes | share | calls | per call |
|----:|:-------------------------------------------------------------------------------------------------|-----------:|------:|------:|---------:|
|   0 | (outside)                                                                                        | 146.18 MiB | 87.0% |     0 |          |
| 471 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…73 ← Evariops.Kubernetes.KubernetesApi.SendAsync |   2.52 MiB |  1.5% | 1,000 |  2.6 KiB |
| 475 | (handed off) ← Evariops.Kubernetes.KubernetesApi.SendCoreAsync                                   |   1.71 MiB |  1.0% |     0 |          |
| 537 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…73 ← Evariops.Kubernetes.KubernetesApi.SendAsync |   1.27 MiB |  0.8% |   500 |  2.6 KiB |
| 419 | Evariops.Kubernetes.Models.V1ManagedFieldsEntry…ops.Kubernetes.Models.V1ObjectMeta.SimdJsonRead3 |   1.01 MiB |  0.6% | 1,500 |    709 B |
| 438 | AotOperator.GreetingRoster.ObserveAsync ← Evariops.Kubernetes.Operators.Reconciler.BodyAsync     | 1004.7 KiB |  0.6% |    64 | 15.7 KiB |
| 457 | AotOperator.GreetingController.ReconcileAsync ←…ops.Kubernetes.Operators.EntityRuntime.PassAsync |  968.9 KiB |  0.6% | 1,000 |    992 B |
| 460 | Evariops.Kubernetes.KubernetesApi.ApplyCoreAsyn… ← AotOperator.GreetingController.ReconcileAsync |  890.8 KiB |  0.5% | 1,000 |    912 B |
| 541 | (handed off) ← Evariops.Kubernetes.KubernetesApi.SendCoreAsync                                   |  873.1 KiB |  0.5% |     0 |          |
| 571 | Evariops.Kubernetes.Models.V1ConfigMap.SimdJson…ps.Kubernetes.Models.V1ConfigMap.SimdJsonTryRead |  754.0 KiB |  0.4% |    63 | 12.0 KiB |
| 512 | Evariops.Kubernetes.Models.V1ManagedFieldsEntry…ops.Kubernetes.Models.V1ObjectMeta.SimdJsonRead3 |  726.6 KiB |  0.4% | 1,000 |    744 B |
| 582 | Evariops.Kubernetes.Models.V1ManagedFieldsEntry…ops.Kubernetes.Models.V1ObjectMeta.SimdJsonRead3 |  703.1 KiB |  0.4% | 1,000 |    720 B |
| 466 | Evariops.Kubernetes.Internal.RequestUri.Of @415…Evariops.Kubernetes.KubernetesApi.ApplyCoreAsync |  560.9 KiB |  0.3% | 1,000 |    574 B |
| 439 | Evariops.Kubernetes.ResourceInformer.GetByIndex @47 ← AotOperator.GreetingRoster.ObserveAsync    |  495.7 KiB |  0.3% |    64 |  7.7 KiB |
| 532 | Evariops.Kubernetes.Internal.RequestUri.Of @435…Evariops.Kubernetes.KubernetesApi.PatchCoreAsync |  457.0 KiB |  0.3% |   500 |    936 B |

## Where it waits: places by own wait (suspended at an await)

|  id | place @call line ← caller                                                                        | own wait | per call of the caller |
|----:|:-------------------------------------------------------------------------------------------------|---------:|-----------------------:|
| 431 | Evariops.Kubernetes.Operators.WorkQueue.GetAsyn…ariops.Kubernetes.Operators.WorkQueue`1.GetAsync | 216.88 s |                 3.39 s |
| 615 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync… Evariops.Kubernetes.KubernetesApi.SendCoreAsync | 102.85 s |               102.9 ms |
| 358 | Evariops.Kubernetes.Coordination.LeaderElector.…Kubernetes.Coordination.LeaderElector.SleepAsync |  76.00 s |                 2.00 s |
| 414 | Evariops.Kubernetes.KubernetesApi.WatchAsync (a…) ← Evariops.Kubernetes.KubernetesApi.WatchAsync |  60.88 s |                        |
| 498 | Evariops.Kubernetes.KubernetesApi.WatchAsync (a…) ← Evariops.Kubernetes.KubernetesApi.WatchAsync |  59.76 s |                        |
| 616 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync… Evariops.Kubernetes.KubernetesApi.SendCoreAsync |  51.73 s |               103.5 ms |
| 614 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync… Evariops.Kubernetes.KubernetesApi.SendCoreAsync |   5.66 s |                88.4 ms |
| 620 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync… Evariops.Kubernetes.KubernetesApi.SendCoreAsync |   4.33 s |               114.0 ms |
| 499 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync… Evariops.Kubernetes.KubernetesApi.SendCoreAsync |   2.13 s |                 2.1 ms |
| 406 | Evariops.Kubernetes.Hosting.InformerPart.RunAsy…riops.Kubernetes.Hosting.InformerPart`1.RunAsync |   2.12 s |                        |

## Methods, all their places summed, by work with what they call

| method                                                           | calls | own work | tree work | cpu       | tree cpu |     bytes | tree bytes | source                                                                                           |
|:-----------------------------------------------------------------|------:|---------:|----------:|:----------|---------:|----------:|-----------:|:-------------------------------------------------------------------------------------------------|
| Evariops.Kubernetes.Hosting.OperatorApplication.RunOperatorAsync |     0 |     0 ns |  248.2 ms | < 3.0 ms  | 197.1 ms |       0 B |  21.79 MiB | src/Evariops.Kubernetes.Hosting/OperatorEndpoints.cs:138                                         |
| Program.<Main>$                                                  |     0 |     0 ns |  248.2 ms | < 3.0 ms  | 197.1 ms |       0 B |  21.79 MiB | samples/AotOperator/Program.cs:13                                                                |
| Evariops.Kubernetes.Hosting.OperatorHost.StartAsync              |     0 |     0 ns |  232.9 ms | < 3.0 ms  | 178.5 ms |       0 B |  21.79 MiB | src/Evariops.Kubernetes.Hosting/OperatorHost.cs:242                                              |
| Evariops.Kubernetes.Hosting.OperatorHost.RunAsync                |     0 |     0 ns |  204.2 ms | < 3.0 ms  | 134.0 ms |       0 B |  19.19 MiB | src/Evariops.Kubernetes.Hosting/OperatorHost.cs:280                                              |
| Evariops.Kubernetes.Operators.EntityRuntime.RunAsync             |     0 |  17.6 µs |  179.8 ms | < 3.0 ms  | 118.3 ms |   1.0 KiB |  15.70 MiB | src/Evariops.Kubernetes/Operators/EntityRuntime.cs:198                                           |
| Evariops.Kubernetes.Operators.EntityRuntime.WorkerAsync          |     2 |   5.2 ms |  159.7 ms | ~12.7 ms  | 100.6 ms | 247.4 KiB |  14.41 MiB | src/Evariops.Kubernetes/Operators/EntityRuntime.cs:332                                           |
| Evariops.Kubernetes.Operators.EntityRuntime.PassAsync            | 1,000 |   4.0 ms |  152.8 ms | ~463.2 µs |  87.9 ms | 298.3 KiB |  14.17 MiB | src/Evariops.Kubernetes/Operators/EntityRuntime.cs:400                                           |
| AotOperator.GreetingController.ReconcileAsync                    | 1,000 |   5.6 ms |  148.4 ms | < 3.0 ms  |  87.5 ms | 968.9 KiB |  13.87 MiB | samples/AotOperator/GreetingController.cs:20                                                     |
| Evariops.Kubernetes.KubernetesApi.SendAsync                      | 1,606 |   1.9 ms |   92.3 ms | < 3.0 ms  |  50.2 ms | 414.0 KiB |   7.35 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.cs:258                                              |
| Evariops.Kubernetes.KubernetesApi.SendCoreAsync                  | 1,606 |  54.6 ms |   90.5 ms | 31.3 ms   |  50.2 ms |  4.04 MiB |   6.94 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.cs:294                                              |
| Evariops.Kubernetes.KubernetesApi.ApplyCoreAsync                 | 1,004 |   6.7 ms |   84.5 ms | ~3.1 ms   |  50.1 ms | 895.5 KiB |   8.21 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.Verbs.cs:407                                        |
| Evariops.Kubernetes.Operators.StatusWriter.WriteAsync            | 1,000 |   6.9 ms |   58.1 ms | ~16.2 ms  |  37.4 ms | 389.6 KiB |   4.75 MiB | src/Evariops.Kubernetes/Operators/StatusWriter.cs:114                                            |
| Evariops.Kubernetes.KubernetesApi.Informer                       |     0 |     0 ns |   48.8 ms | < 3.0 ms  |  62.2 ms |       0 B |   3.88 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.Informers.cs:24                                     |
| Evariops.Kubernetes.KubernetesApi.PatchCoreAsync                 |   500 |   2.7 ms |   46.0 ms | ~495.2 µs |  20.1 ms | 314.7 KiB |   4.37 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.Verbs.cs:429                                        |
| Evariops.Kubernetes.ResourceInformer.RunAsync                    |     0 |     0 ns |   42.5 ms | < 3.0 ms  |  50.1 ms |       0 B |   3.85 MiB | src/Evariops.Kubernetes.Client/Informers/ResourceInformer.cs:220                                 |
| Evariops.Kubernetes.ResourceInformer.WatchAsync                  |     0 |   2.4 ms |   42.5 ms | < 3.0 ms  |  50.1 ms |     128 B |   3.85 MiB | src/Evariops.Kubernetes.Client/Informers/ResourceInformer.cs:338                                 |
| Evariops.Kubernetes.KubernetesApi.ReadAsync                      | 1,605 |   1.5 ms |   31.8 ms | < 3.0 ms  |  21.8 ms |   8.3 KiB |   4.41 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.cs:508                                              |
| Evariops.Kubernetes.KubernetesApi.WatchAsync                     |     0 |  11.6 ms |   27.8 ms | 23.1 ms   |  36.3 ms | 352.0 KiB |   3.04 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.Watch.cs:30                                         |
| Evariops.Kubernetes.Models.V1ObjectMeta.SimdJsonTryRead          | 3,109 |   6.1 ms |   22.9 ms | ~8.0 ms   | ~12.6 ms |  1.19 MiB |   4.76 MiB | (generated) Evariops.Formats.SimdJson.SourceGen….Kubernetes.Models.V1ObjectMeta.SimdJson.g.cs:18 |
| Evariops.Kubernetes.Internal.JsonCodec.Deserialize               | 1,605 |   5.8 ms |   22.7 ms | ~735.9 µs |  ~8.2 ms | 333.4 KiB |   4.19 MiB | src/Evariops.Kubernetes.Client/Internal/JsonCodec.cs:25                                          |

## Hot paths: the places that burn the most CPU (ten samples or more), from the root

1. `471` Program.<Main>$ > Evariops.Kubernetes.Hosting.OperatorApplication.RunOperatorAsync @53 > Evariops.Kubernetes.Hosting.OperatorHost.StartAsync > Evariops.Kubernetes.Hosting.OperatorHost.RunAsync @269 > Evariops.Kubernetes.Operators.EntityRuntime`1.RunAsync > Evariops.Kubernetes.Operators.EntityRuntime`1.WorkerAsync > Evariops.Kubernetes.Operators.EntityRuntime`1.PassAsync > AotOperator.GreetingController.ReconcileAsync > Evariops.Kubernetes.KubernetesApi.ApplyCoreAsync @38 > Evariops.Kubernetes.KubernetesApi.SendAsync @415 > Evariops.Kubernetes.KubernetesApi.SendCoreAsync @273: 14.4 ms CPU, 32.1 ms work

## Types allocated (estimated from the runtime's sampling, all threads)

Bytes within about 1/√samples; objects rougher, as a type's objects differ in size (README.md, alloc-types.tsv).

| type                                                                                             | kind  | estimated bytes | estimated objects | samples |
|:-------------------------------------------------------------------------------------------------|:------|----------------:|------------------:|--------:|
| String                                                                                           | small |        5.96 MiB |            71,355 |  71,355 |
| UInt8[]                                                                                          | small |        2.04 MiB |            12,257 |  12,257 |
| Int64[]                                                                                          | large |        1.00 MiB |                 8 |       8 |
| Char[]                                                                                           | small |       844.3 KiB |             4,719 |   4,719 |
| System_Net_Http_System_Net_Http_Headers_HeaderEntry[]                                            | small |       785.3 KiB |             7,969 |   7,969 |
| Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1ObjectMeta                               | small |       739.1 KiB |             4,113 |   4,113 |
| System_Runtime_CompilerServices_AsyncTaskMethod…s_Kubernetes_KubernetesApi__SendCoreAsync_d__28> | small |       501.9 KiB |             1,606 |   1,606 |
| AotOperator_AotOperator_Greeting[]                                                               | small |       490.6 KiB |               491 |     491 |
| System_Runtime_CompilerServices_AsyncTaskMethod…riops_Kubernetes_KubernetesApi__SendAsync_d__27> | small |       414.0 KiB |             1,606 |   1,606 |
| System_Action                                                                                    | small |       365.4 KiB |             7,796 |   7,796 |

## Allocation sites: where each type is allocated, by line

| site                                                                                             | type                                                                                             | objects |     bytes |              places |
|:-------------------------------------------------------------------------------------------------|:-------------------------------------------------------------------------------------------------|--------:|----------:|--------------------:|
| System.String.CreateStringFromEncoding (String.cs:552)                                           | String                                                                                           |  60,666 |  3.91 MiB |    -1 0 341 342 345 |
| Evariops.Profiling.Frames.GrowHops (Hops.cs:91)                                                  | Int64[]                                                                                          |      12 |  1.25 MiB | 156 436 445 457 492 |
| System.Array.Resize (Array.cs:54)                                                                | UInt8[]                                                                                          |   4,109 |  1.10 MiB | 345 391 419 512 552 |
| System.String.JoinCore (String.Manipulation.cs:1089)                                             | String                                                                                           |      64 | 751.3 KiB |                 438 |
| System.Text.StringBuilder..ctor (StringBuilder.cs:165)                                           | Char[]                                                                                           |   3,149 | 643.0 KiB |   0 362 371 441 460 |
| System.Text.StringBuilder.ToString (StringBuilder.cs:324)                                        | String                                                                                           |   4,157 | 632.5 KiB |   0 161 362 371 441 |
| Evariops.Kubernetes.Models.V1ObjectMeta.SimdJso…Kubernetes.Models.V1ObjectMeta.SimdJson.g.cs:24) | Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1ObjectMeta                               |   3,109 | 558.6 KiB | 342 388 416 507 549 |
| System.Net.Http.Headers.HttpHeaders.GetValueRefOrAddDefault (HttpHeaders.cs:1542)                | System_Net_Http_System_Net_Http_Headers_HeaderEntry[]                                            |   6,362 | 546.7 KiB |    -1 0 362 378 449 |
(cut at 200 lines)
