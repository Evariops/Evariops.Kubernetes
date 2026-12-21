# AotOperator: evprof summary

The trace's first page. README.md says what every file and column means; each `id` is a row of places.tsv (`evprof tree --root <id>`, `evprof method <name>`, `evprof callers <name>` dig in). Times are on a thread (work) or suspended (wait); CPU is sampled; bytes by place are exact, types allocated estimated.

## Run

- AotOperator, pid 1726601, Native AOT, .NET 11.0.1, Bluefin x64, 32 processors.
- Window update: from the mark update-from (82.84 s into the run) to update-to (163.42 s), 80.59 s, while the load ran: `dotnet <repo>/bench/profiles/bin/Release/net11.0/Evariops.Kubernetes.Profiles.dll greetings /tmp/tmp.8NQbWkSffq/server/kubeconfig update 500` (exit code 0). Every figure is of the window alone; the whole run: `--whole`.
- The operation: GreetingController.ReconcileAsync (`--per`): the queries divide by its calls.
- CPU: 2.71 s (2.31 s user, 402.9 ms system), 0.03 cores on average.
- CPU sampled: 1,624 samples weighing 2.70 s of CPU (each sample its thread's CPU since its previous one); 197.4 ms in the program's places, 1.38 s in (outside), 798.1 ms the profiler's work, 325.8 ms on threads the ledger never saw (runtime, GC, JIT, code not woven).
- Memory: 300.45 MiB allocated (runtime): 83.60 MiB posted to places (62.31 MiB of it outside framed code), 276.90 MiB the ledger's and its trace's own, 0 B unattributed (threads the ledger never saw: the runtime's, and those that never ran woven code); GC 3/2/2 (gen0/1/2), 111.1 ms paused; peak RSS 291.38 MiB.
- Ledger: clock exact (the processor's counter: lfence, rdtsc), its boundaries 3.0% of the program's time (limit 100.0%), its own threads 705.9 ms of CPU measured (24.0% of the process's), and 798.1 ms sampled on every thread while it worked for the profiler (the writing of the trace, the allocations' listener and wrappers too: the cost to take), 667 places, 1,828 methods, 5 counted, 0 muted.

## Warnings

- 1 methods changed how the ledger counts them between the two marks (framed, counted, observed: its budget): their figures in the window mix both.
- 81 % of the bytes posted were allocated outside every framed method, under (outside): start-up, code that is not woven called from no woven code.
- The profiler took 30 % of the process's CPU (cpu.cpu_ns_profiler: its threads, the trace's writings, and its allocation wrappers on the program's threads); exact allocation sites cost the most: --alloc-sites with a mean in bytes samples them.
- The profiler allocated 92 % of the bytes (ledger_own_bytes): some of the 30 collections are its doing, not the program's.
- 5 methods were only counted to hold the cost limit: their calls are exact; their time is observed (observed > 0) or their caller's, and their bytes are their caller's.

## How far to trust these figures

- **Exact**: calls, bytes by place (the thread's own counter), `work` as time on a thread (blocked time included), waits of async methods.
- **Estimated**: CPU, from samples, about 95 % within: Evariops.Kubernetes.KubernetesApi.SendCoreAsync 22.8 ms ± 70.3% (9 samples); Evariops.Kubernetes.KubernetesApi.SendCoreAsync 21.5 ms ± 57.6% (13 samples); Evariops.Kubernetes.Operators.StatusWriter`1.WriteAsync 12.1 ms ± 133.3% (3 samples). Fewer samples, wider: `~` marks under ten.
- **Not CPU**: `blocked` (work the samples cannot cover: a lock, a sleep, synchronous I/O); a thread the GC stopped counts as blocked too (111.1 ms of pauses in this run; `blocked` says how much of a place's they explain, about and at most, where it is a tenth or more: `places.tsv` `gc_pause_estimate_ns`, `gc_pause_bound_ns`).
- **What the profiler cost**: its own code (boundaries, clock) 4.1% of the CPU sampled, measured; with the code around them, slower once woven (calls no longer inlined, larger methods), likely 8.2% to 24.6% in all (2 to 6 times its own code: what a server lost, measured with and without evprof); its boundaries 3.0% of the program's time by its own estimate, which prices them as weighed alone and is low where much else is in flight; 29.5% of the CPU sampled in its own work; 92.2% of the bytes. Woven async methods' state machines carry 12 to 16 bytes more each (counted in their place's bytes). For the exact loss, measure the program without evprof under the same load.
- **In this window**: 0 places with calls across its start (their work before it counted in it), 1 methods whose counting changed between its marks.

## Per operation: AotOperator.GreetingController.ReconcileAsync, 1,000 calls

| figure                | per operation | what it holds                                               |
|:----------------------|--------------:|:------------------------------------------------------------|
| tree work             |      167.9 µs | the operation's framed code and all it called, on a thread  |
| tree cpu              |      110.2 µs | sampled in the operation's subtree                          |
| tree bytes            |      14.1 KiB | allocated in the operation's subtree, exact                 |
| wait                  |      157.1 ms | the operation's time suspended, its callees' waits included |
| process cpu           |        2.7 ms | all the process's CPU, code not woven too (a server's own)  |
| process bytes         |     307.7 KiB | all the runtime counted                                     |
| collections per 1,000 |             7 | gen0, gen1 and gen2 together                                |

## Allocations of 85,000 bytes or more

| type    | estimated_bytes | estimated_objects |
|:--------|----------------:|------------------:|
| Int64[] |       256.0 KiB |                 2 |

|  id | place                                                | site                                            | type    | objects |     bytes |
|----:|:-----------------------------------------------------|:------------------------------------------------|:--------|--------:|----------:|
| 563 | Evariops.Kubernetes.KubernetesApi.ReadBodyAsync @508 | Evariops.Profiling.Frames.GrowHops (Hops.cs:91) | Int64[] |       1 | 128.0 KiB |
| 471 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync @273 | Evariops.Profiling.Frames.GrowHops (Hops.cs:91) | Int64[] |       1 | 128.0 KiB |

They go to the heap of large objects, collected with generation 2: 2 collections of generation 2 here. Sites from the allocation wrappers, by the size each allocation had.

## Where the time goes: places by own work

`share` is of the work of framed code, not of the run's wall time; `cpu` is estimated from samples: `< x` when none fell there (x the most that can hide under none), `~` under ten samples; `blocked` is the least of the work the samples cannot cover (about 95 %), empty where the sampling cannot tell it from CPU.

|  id | place @call line ← caller                                                                        | calls |    work | share | per call | cpu       | blocked    |     bytes |
|----:|:-------------------------------------------------------------------------------------------------|------:|--------:|------:|---------:|:----------|:-----------|----------:|
| 471 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…73 ← Evariops.Kubernetes.KubernetesApi.SendAsync | 1,000 | 46.7 ms | 20.9% |  46.7 µs | 21.5 ms   | ≥ 11.1 ms  |  2.54 MiB |
| 537 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…73 ← Evariops.Kubernetes.KubernetesApi.SendAsync |   500 | 22.0 ms |  9.8% |  44.0 µs | ~22.8 ms  |            |  1.29 MiB |
| 126 | Evariops.Kubernetes.KubernetesApi.WatchAsync ← Evariops.Kubernetes.ResourceInformer.WatchAsync   |     0 |  7.0 ms |  3.1% |          | ~11.9 ms  |            | 134.8 KiB |
| 516 | Evariops.Kubernetes.Operators.StatusWriter.Writ… ← AotOperator.GreetingController.ReconcileAsync | 1,000 |  6.9 ms |  3.1% |   6.9 µs | ~12.1 ms  |            | 223.7 KiB |
| 439 | Evariops.Kubernetes.ResourceInformer.GetByIndex @47 ← AotOperator.GreetingRoster.ObserveAsync    |    65 |  6.9 ms |  3.1% | 106.1 µs | < 3.0 ms  | ≥ 3.9 ms   | 535.2 KiB |
| 460 | Evariops.Kubernetes.KubernetesApi.ApplyCoreAsyn… ← AotOperator.GreetingController.ReconcileAsync | 1,000 |  6.6 ms |  3.0% |   6.6 µs | ~880.9 µs | ≥ 2.4 ms   | 890.7 KiB |
| 438 | AotOperator.GreetingRoster.ObserveAsync ← Evariops.Kubernetes.Operators.Reconciler.BodyAsync     |    65 |  6.4 ms |  2.9% |  98.3 µs | ~1.8 ms   |            |  1.06 MiB |
| 457 | AotOperator.GreetingController.ReconcileAsync ←…ops.Kubernetes.Operators.EntityRuntime.PassAsync | 1,000 |  6.1 ms |  2.7% |   6.1 µs | ~1.2 ms   | ≥ 2.1 ms   | 984.4 KiB |
| 409 | Evariops.Kubernetes.Operators.EntityRuntime.Wor…iops.Kubernetes.Operators.EntityRuntime.RunAsync |     0 |  5.5 ms |  2.4% |          | ~8.4 ms   |            | 242.2 KiB |
| 327 | Evariops.Kubernetes.KubernetesApi.WatchAsync ← Evariops.Kubernetes.ResourceInformer.WatchAsync   |     0 |  5.1 ms |  2.3% |          | ~1.6 ms   |            |  97.1 KiB |
| 503 | Evariops.Kubernetes.KubernetesApi.ReadBodyAsync…08 ← Evariops.Kubernetes.KubernetesApi.ReadAsync | 1,000 |  4.9 ms |  2.2% |   4.9 µs | ~3.0 ms   |            | 147.7 KiB |
| 505 | Evariops.Kubernetes.Internal.JsonCodec.Deserial…09 ← Evariops.Kubernetes.KubernetesApi.ReadAsync | 1,000 |  4.3 ms |  1.9% |   4.3 µs | ~6.5 ms   |            |   2.0 KiB |
| 454 | Evariops.Kubernetes.Operators.EntityRuntime.Pas…s.Kubernetes.Operators.EntityRuntime.WorkerAsync | 1,000 |  4.2 ms |  1.9% |   4.2 µs | ~4.0 ms   |            | 250.0 KiB |
| 428 | Evariops.Kubernetes.Operators.CacheEdgeSource.S…4 ← Evariops.Kubernetes.ResourceInformer.Deliver | 1,000 |  3.9 ms |  1.8% |   3.9 µs | ~3.6 ms   |            |  28.2 KiB |
| 221 | Evariops.Kubernetes.Operators.WorkQueue.GetAsyn…iops.Kubernetes.Operators.Reconciler.WorkerAsync |    65 |  3.6 ms |  1.6% |  55.0 µs | ~2.1 ms   |            | 468.3 KiB |
| 619 | Evariops.Kubernetes.Operators.WorkQueue.Fire                                                     | 6,120 |  3.2 ms |  1.4% |   526 ns | ~7.0 ms   |            |   1.7 KiB |
| 419 | Evariops.Kubernetes.Models.V1ManagedFieldsEntry…ops.Kubernetes.Models.V1ObjectMeta.SimdJsonRead3 | 2,000 |  3.2 ms |  1.4% |   1.6 µs | < 3.0 ms  | ≥ 188.9 µs |  1.37 MiB |
| 512 | Evariops.Kubernetes.Models.V1ManagedFieldsEntry…ops.Kubernetes.Models.V1ObjectMeta.SimdJsonRead3 | 1,000 |  3.0 ms |  1.4% |   3.0 µs | ~2.1 ms   |            | 726.6 KiB |
| 530 | Evariops.Kubernetes.KubernetesApi.PatchCoreAsyn…ops.Kubernetes.Operators.StatusWriter.WriteAsync |   500 |  2.7 ms |  1.2% |   5.3 µs | < 3.0 ms  |            | 304.7 KiB |
| 576 | Evariops.Kubernetes.KubernetesApi.ReadBodyAsync…08 ← Evariops.Kubernetes.KubernetesApi.ReadAsync |   500 |  2.6 ms |  1.2% |   5.2 µs | ~722.7 µs |            |  82.4 KiB |

## Where the CPU goes: places by sampled CPU

`share` is of all the CPU sampled, the profiler's and the threads the ledger never saw included.

|  id | place @call line ← caller                                                                        |      cpu | share | samples |     work | calls |
|----:|:-------------------------------------------------------------------------------------------------|---------:|------:|--------:|---------:|------:|
|   0 | (outside)                                                                                        |   1.38 s | 51.1% |     618 | 532.06 s |     0 |
| 537 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…73 ← Evariops.Kubernetes.KubernetesApi.SendAsync | ~22.8 ms |  0.8% |       9 |  22.0 ms |   500 |
| 471 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…73 ← Evariops.Kubernetes.KubernetesApi.SendAsync |  21.5 ms |  0.8% |      13 |  46.7 ms | 1,000 |
| 135 | (handed off) ← Evariops.Kubernetes.Hosting.OperatorApplication.RunOperatorAsync                  | ~12.3 ms |  0.5% |       4 |  12.7 ms |     0 |
| 516 | Evariops.Kubernetes.Operators.StatusWriter.Writ… ← AotOperator.GreetingController.ReconcileAsync | ~12.1 ms |  0.4% |       3 |   6.9 ms | 1,000 |
| 126 | Evariops.Kubernetes.KubernetesApi.WatchAsync ← Evariops.Kubernetes.ResourceInformer.WatchAsync   | ~11.9 ms |  0.4% |       5 |   7.0 ms |     0 |
| 475 | (handed off) ← Evariops.Kubernetes.KubernetesApi.SendCoreAsync                                   | ~10.8 ms |  0.4% |       9 |  19.1 ms |     0 |
| 362 | Evariops.Kubernetes.KubernetesApi.PutAsync @362…Kubernetes.Coordination.LeaderElector.RenewAsync |  ~9.3 ms |  0.3% |       1 | 321.4 µs |    38 |
| 445 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…73 ← Evariops.Kubernetes.KubernetesApi.SendAsync |  ~8.8 ms |  0.3% |       2 |   2.5 ms |    65 |
| 409 | Evariops.Kubernetes.Operators.EntityRuntime.Wor…iops.Kubernetes.Operators.EntityRuntime.RunAsync |  ~8.4 ms |  0.3% |       4 |   5.5 ms |     0 |
| 619 | Evariops.Kubernetes.Operators.WorkQueue.Fire                                                     |  ~7.0 ms |  0.3% |       2 |   3.2 ms | 6,120 |
| 541 | (handed off) ← Evariops.Kubernetes.KubernetesApi.SendCoreAsync                                   |  ~6.7 ms |  0.2% |       3 |  10.0 ms |     0 |
| 505 | Evariops.Kubernetes.Internal.JsonCodec.Deserial…09 ← Evariops.Kubernetes.KubernetesApi.ReadAsync |  ~6.5 ms |  0.2% |       2 |   4.3 ms | 1,000 |
| 517 | Evariops.Kubernetes.CustomResource.WriteJson ← …ops.Kubernetes.Operators.StatusWriter.WriteAsync |  ~6.3 ms |  0.2% |       1 |   1.8 ms | 1,500 |
| 507 | Evariops.Kubernetes.Models.V1ObjectMeta.SimdJso…ps.Kubernetes.Models.V1ConfigMap.SimdJsonTryRead |  ~6.0 ms |  0.2% |       2 |   1.8 ms | 1,000 |

## Where memory is allocated: places by bytes

|  id | place @call line ← caller                                                                        |     bytes | share | calls | per call |
|----:|:-------------------------------------------------------------------------------------------------|----------:|------:|------:|---------:|
|   0 | (outside)                                                                                        | 62.31 MiB | 74.5% |     0 |          |
| 471 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…73 ← Evariops.Kubernetes.KubernetesApi.SendAsync |  2.54 MiB |  3.0% | 1,000 |  2.6 KiB |
| 475 | (handed off) ← Evariops.Kubernetes.KubernetesApi.SendCoreAsync                                   |  1.69 MiB |  2.0% |     0 |          |
| 419 | Evariops.Kubernetes.Models.V1ManagedFieldsEntry…ops.Kubernetes.Models.V1ObjectMeta.SimdJsonRead3 |  1.37 MiB |  1.6% | 2,000 |    720 B |
| 537 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…73 ← Evariops.Kubernetes.KubernetesApi.SendAsync |  1.29 MiB |  1.5% |   500 |  2.6 KiB |
| 438 | AotOperator.GreetingRoster.ObserveAsync ← Evariops.Kubernetes.Operators.Reconciler.BodyAsync     |  1.06 MiB |  1.3% |    65 | 16.7 KiB |
| 457 | AotOperator.GreetingController.ReconcileAsync ←…ops.Kubernetes.Operators.EntityRuntime.PassAsync | 984.4 KiB |  1.1% | 1,000 |   1008 B |
| 460 | Evariops.Kubernetes.KubernetesApi.ApplyCoreAsyn… ← AotOperator.GreetingController.ReconcileAsync | 890.7 KiB |  1.0% | 1,000 |    912 B |
| 541 | (handed off) ← Evariops.Kubernetes.KubernetesApi.SendCoreAsync                                   | 873.3 KiB |  1.0% |     0 |          |
| 571 | Evariops.Kubernetes.Models.V1ConfigMap.SimdJson…ps.Kubernetes.Models.V1ConfigMap.SimdJsonTryRead | 828.2 KiB |  1.0% |    65 | 12.7 KiB |
| 512 | Evariops.Kubernetes.Models.V1ManagedFieldsEntry…ops.Kubernetes.Models.V1ObjectMeta.SimdJsonRead3 | 726.6 KiB |  0.8% | 1,000 |    744 B |
| 582 | Evariops.Kubernetes.Models.V1ManagedFieldsEntry…ops.Kubernetes.Models.V1ObjectMeta.SimdJsonRead3 | 703.1 KiB |  0.8% | 1,000 |    720 B |
| 466 | Evariops.Kubernetes.Internal.RequestUri.Of @415…Evariops.Kubernetes.KubernetesApi.ApplyCoreAsync | 560.9 KiB |  0.7% | 1,000 |    574 B |
| 439 | Evariops.Kubernetes.ResourceInformer.GetByIndex @47 ← AotOperator.GreetingRoster.ObserveAsync    | 535.2 KiB |  0.6% |    65 |  8.2 KiB |
| 221 | Evariops.Kubernetes.Operators.WorkQueue.GetAsyn…iops.Kubernetes.Operators.Reconciler.WorkerAsync | 468.3 KiB |  0.5% |    65 |  7.2 KiB |

## Where it waits: places by own wait (suspended at an await)

|  id | place @call line ← caller                                                                        | own wait | per call of the caller |
|----:|:-------------------------------------------------------------------------------------------------|---------:|-----------------------:|
| 431 | Evariops.Kubernetes.Operators.WorkQueue.GetAsyn…ariops.Kubernetes.Operators.WorkQueue`1.GetAsync | 317.34 s |                 4.88 s |
| 615 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync… Evariops.Kubernetes.KubernetesApi.SendCoreAsync | 102.56 s |               102.6 ms |
| 358 | Evariops.Kubernetes.Coordination.LeaderElector.…Kubernetes.Coordination.LeaderElector.SleepAsync |  76.00 s |                 2.00 s |
| 498 | Evariops.Kubernetes.KubernetesApi.WatchAsync (a…) ← Evariops.Kubernetes.KubernetesApi.WatchAsync |  74.87 s |                        |
| 414 | Evariops.Kubernetes.KubernetesApi.WatchAsync (a…) ← Evariops.Kubernetes.KubernetesApi.WatchAsync |  73.29 s |                        |
| 616 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync… Evariops.Kubernetes.KubernetesApi.SendCoreAsync |  52.01 s |               104.0 ms |
| 614 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync… Evariops.Kubernetes.KubernetesApi.SendCoreAsync |   6.10 s |                93.9 ms |
| 620 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync… Evariops.Kubernetes.KubernetesApi.SendCoreAsync |   4.36 s |               114.7 ms |
| 447 | Evariops.Kubernetes.Operators.WorkQueue.GetAsyn…ariops.Kubernetes.Operators.WorkQueue`1.GetAsync |   3.77 s |                 3.8 ms |
| 499 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync… Evariops.Kubernetes.KubernetesApi.SendCoreAsync |   1.51 s |                 1.5 ms |

## Methods, all their places summed, by work with what they call

| method                                                           | calls | own work | tree work | cpu       | tree cpu |     bytes | tree bytes | source                                                           |
|:-----------------------------------------------------------------|------:|---------:|----------:|:----------|---------:|----------:|-----------:|:-----------------------------------------------------------------|
| Evariops.Kubernetes.Hosting.OperatorApplication.RunOperatorAsync |     0 |     0 ns |  273.3 ms | < 3.0 ms  | 197.4 ms |       0 B |  21.29 MiB | src/Evariops.Kubernetes.Hosting/OperatorEndpoints.cs:138         |
| Program.<Main>$                                                  |     0 |     0 ns |  273.3 ms | < 3.0 ms  | 197.4 ms |       0 B |  21.29 MiB | samples/AotOperator/Program.cs:13                                |
| Evariops.Kubernetes.Hosting.OperatorHost.StartAsync              |     0 |     0 ns |  257.3 ms | < 3.0 ms  | 178.1 ms |       0 B |  21.29 MiB | src/Evariops.Kubernetes.Hosting/OperatorHost.cs:242              |
| Evariops.Kubernetes.Hosting.OperatorHost.RunAsync                |     0 |     0 ns |  227.9 ms | < 3.0 ms  | 159.6 ms |       0 B |  18.97 MiB | src/Evariops.Kubernetes.Hosting/OperatorHost.cs:280              |
| Evariops.Kubernetes.Operators.EntityRuntime.RunAsync             |     0 |     0 ns |  199.9 ms | < 3.0 ms  | 128.4 ms |       0 B |  15.35 MiB | src/Evariops.Kubernetes/Operators/EntityRuntime.cs:198           |
| Evariops.Kubernetes.Operators.EntityRuntime.WorkerAsync          |     0 |   5.5 ms |  179.9 ms | ~8.4 ms   | 122.6 ms | 242.2 KiB |  14.24 MiB | src/Evariops.Kubernetes/Operators/EntityRuntime.cs:332           |
| Evariops.Kubernetes.Operators.EntityRuntime.PassAsync            | 1,000 |   4.2 ms |  172.5 ms | ~4.0 ms   | 114.3 ms | 250.0 KiB |  14.01 MiB | src/Evariops.Kubernetes/Operators/EntityRuntime.cs:400           |
| AotOperator.GreetingController.ReconcileAsync                    | 1,000 |   6.1 ms |  167.9 ms | ~1.2 ms   | 110.2 ms | 984.4 KiB |  13.76 MiB | samples/AotOperator/GreetingController.cs:20                     |
| Evariops.Kubernetes.KubernetesApi.SendAsync                      | 1,603 |   1.9 ms |  109.8 ms | < 3.0 ms  |  74.5 ms | 413.3 KiB |   7.36 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.cs:258              |
| Evariops.Kubernetes.KubernetesApi.SendCoreAsync                  | 1,603 |  72.5 ms |  107.9 ms | 53.1 ms   |  74.5 ms |  4.07 MiB |   6.96 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.cs:294              |
| Evariops.Kubernetes.KubernetesApi.ApplyCoreAsync                 | 1,000 |   6.6 ms |  101.1 ms | ~880.9 µs |  54.4 ms | 890.7 KiB |   8.15 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.Verbs.cs:407        |
| Evariops.Kubernetes.Operators.StatusWriter.WriteAsync            | 1,000 |   6.9 ms |   60.2 ms | ~12.1 ms  |  54.6 ms | 223.7 KiB |   4.60 MiB | src/Evariops.Kubernetes/Operators/StatusWriter.cs:114            |
| Evariops.Kubernetes.KubernetesApi.Informer                       |     0 |     0 ns |   49.4 ms | < 3.0 ms  |  24.3 ms |       0 B |   3.42 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.Informers.cs:24     |
| Evariops.Kubernetes.KubernetesApi.PatchCoreAsync                 |   500 |   2.7 ms |   47.7 ms | < 3.0 ms  |  36.2 ms | 304.7 KiB |   4.38 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.Verbs.cs:429        |
| Evariops.Kubernetes.ResourceInformer.RunAsync                    |     0 |     0 ns |   42.8 ms | < 3.0 ms  |  21.1 ms |       0 B |   3.39 MiB | src/Evariops.Kubernetes.Client/Informers/ResourceInformer.cs:220 |
| Evariops.Kubernetes.ResourceInformer.WatchAsync                  |     0 |   2.8 ms |   42.8 ms | ~350.8 µs |  21.1 ms |       0 B |   3.39 MiB | src/Evariops.Kubernetes.Client/Informers/ResourceInformer.cs:338 |
| Evariops.Kubernetes.KubernetesApi.ReadAsync                      | 1,603 |   1.6 ms |   32.9 ms | ~2.6 ms   |  33.3 ms |  22.7 KiB |   4.29 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.cs:508              |
| Evariops.Kubernetes.KubernetesApi.WatchAsync                     |     0 |  12.1 ms |   27.1 ms | ~13.5 ms  |  15.9 ms | 231.9 KiB |   3.33 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.Watch.cs:30         |
| Evariops.Kubernetes.Operators.Reconciler.RunAsync                |     0 |     0 ns |   23.8 ms | < 3.0 ms  | ~16.4 ms |       0 B |   3.30 MiB | src/Evariops.Kubernetes/Operators/Reconciler.cs:223              |
| Evariops.Kubernetes.Operators.Reconciler.WorkerAsync             |     0 | 225.7 µs |   23.8 ms | < 3.0 ms  | ~16.4 ms |       0 B |   3.30 MiB | src/Evariops.Kubernetes/Operators/Reconciler.cs:258              |

## Hot paths: the places that burn the most CPU (ten samples or more), from the root

1. `471` Program.<Main>$ > Evariops.Kubernetes.Hosting.OperatorApplication.RunOperatorAsync @53 > Evariops.Kubernetes.Hosting.OperatorHost.StartAsync > Evariops.Kubernetes.Hosting.OperatorHost.RunAsync @269 > Evariops.Kubernetes.Operators.EntityRuntime`1.RunAsync > Evariops.Kubernetes.Operators.EntityRuntime`1.WorkerAsync > Evariops.Kubernetes.Operators.EntityRuntime`1.PassAsync > AotOperator.GreetingController.ReconcileAsync > Evariops.Kubernetes.KubernetesApi.ApplyCoreAsync @38 > Evariops.Kubernetes.KubernetesApi.SendAsync @415 > Evariops.Kubernetes.KubernetesApi.SendCoreAsync @273: 21.5 ms CPU, 46.7 ms work

## Types allocated (estimated from the runtime's sampling, all threads)

Bytes within about 1/√samples; objects rougher, as a type's objects differ in size (README.md, alloc-types.tsv).

| type                                                                                             | kind  | estimated bytes | estimated objects | samples |
|:-------------------------------------------------------------------------------------------------|:------|----------------:|------------------:|--------:|
| String                                                                                           | small |        6.25 MiB |            74,181 |  74,181 |
| UInt8[]                                                                                          | small |        1.95 MiB |            13,110 |  13,110 |
| Char[]                                                                                           | small |       837.0 KiB |             4,681 |   4,681 |
| System_Net_Http_System_Net_Http_Headers_HeaderEntry[]                                            | small |       783.4 KiB |             7,950 |   7,950 |
| Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1ObjectMeta                               | small |       737.3 KiB |             4,103 |   4,103 |
| AotOperator_AotOperator_Greeting[]                                                               | small |       530.2 KiB |               520 |     520 |
| System_Runtime_CompilerServices_AsyncTaskMethod…s_Kubernetes_KubernetesApi__SendCoreAsync_d__28> | small |       500.9 KiB |             1,603 |   1,603 |
| System_Runtime_CompilerServices_AsyncTaskMethod…riops_Kubernetes_KubernetesApi__SendAsync_d__27> | small |       413.3 KiB |             1,603 |   1,603 |
| Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1ManagedFieldsEntry                       | small |       395.6 KiB |             4,603 |   4,603 |
| System_Action                                                                                    | small |       392.6 KiB |             8,375 |   8,375 |

## Allocation sites: where each type is allocated, by line

| site                                                                                             | type                                                                                             | objects |     bytes |              places |
|:-------------------------------------------------------------------------------------------------|:-------------------------------------------------------------------------------------------------|--------:|----------:|--------------------:|
| System.String.CreateStringFromEncoding (String.cs:552)                                           | String                                                                                           |  63,539 |  4.14 MiB |   0 341 342 345 347 |
| System.Array.Resize (Array.cs:54)                                                                | UInt8[]                                                                                          |   4,603 |  1.23 MiB | 345 391 419 512 569 |
| System.String.JoinCore (String.Manipulation.cs:1089)                                             | String                                                                                           |      65 | 812.5 KiB |                 438 |
| System.Text.StringBuilder.ToString (StringBuilder.cs:324)                                        | String                                                                                           |   4,142 | 644.9 KiB |   0 362 371 441 457 |
| System.Text.StringBuilder..ctor (StringBuilder.cs:165)                                           | Char[]                                                                                           |   3,142 | 641.6 KiB |   0 362 371 441 460 |
| Evariops.Kubernetes.Models.V1ObjectMeta.SimdJso…Kubernetes.Models.V1ObjectMeta.SimdJson.g.cs:24) | Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1ObjectMeta                               |   3,103 | 557.6 KiB | 342 388 416 507 566 |
| System.Net.Http.Headers.HttpHeaders.GetValueRefOrAddDefault (HttpHeaders.cs:1542)                | System_Net_Http_System_Net_Http_Headers_HeaderEntry[]                                            |   6,347 | 545.4 KiB |   0 362 378 449 460 |
| System.Collections.Generic.List.set_Capacity (List.cs:120)                                       | AotOperator_AotOperator_Greeting[]                                                               |     520 | 530.2 KiB |                 439 |
| System.Runtime.CompilerServices.AsyncTaskMethod…StateMachineBox (AsyncTaskMethodBuilderT.cs:259) | System_Runtime_CompilerServices_AsyncTaskMethod…s_Kubernetes_KubernetesApi__SendCoreAsync_d__28> |   1,603 | 500.9 KiB |     376 445 471 537 |
| Evariops.Kubernetes.Models.RawJson.TryReadJson (RawJson.cs:53)                                   | UInt8[]                                                                                          |   4,603 | 442.8 KiB | 345 391 419 512 569 |
(cut at 200 lines)
