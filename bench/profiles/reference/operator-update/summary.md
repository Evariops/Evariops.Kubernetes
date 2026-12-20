# AotOperator: evprof summary

The trace's first page. README.md says what every file and column means; each `id` is a row of places.tsv (`evprof tree --root <id>`, `evprof method <name>`, `evprof callers <name>` dig in). Times are on a thread (work) or suspended (wait); CPU is sampled; bytes by place are exact, types allocated estimated.

## Run

- AotOperator, pid 1393808, Native AOT, .NET 11.0.1, Bluefin x64, 32 processors.
- Window update: from the mark update-from (79.41 s into the run) to update-to (157.10 s), 77.69 s, while the load ran: `dotnet <repo>/bench/profiles/bin/Release/net11.0/Evariops.Kubernetes.Profiles.dll greetings /tmp/tmp.WWcGyVfRUd/server/kubeconfig update 500` (exit code 0). Every figure is of the window alone; the whole run: `--whole`.
- The operation: GreetingController.ReconcileAsync (`--per`): the queries divide by its calls.
- CPU: 2.27 s (1.97 s user, 298.8 ms system), 0.03 cores on average.
- CPU sampled: 923 samples weighing 2.13 s of CPU (each sample its thread's CPU since its previous one); 140.2 ms in the program's places, 1.09 s in (outside), 526.7 ms the profiler's work, 372.8 ms on threads the ledger never saw (runtime, GC, JIT, code not woven).
- Memory: 281.83 MiB allocated (runtime): 77.45 MiB posted to places (59.47 MiB of it outside framed code), 261.71 MiB the ledger's and its trace's own, 0 B unattributed (threads the ledger never saw: the runtime's, and those that never ran woven code); GC 3/2/2 (gen0/1/2), 152.6 ms paused; peak RSS 302.49 MiB.
- Ledger: clock exact (the processor's counter: lfence, rdtsc), its boundaries 1.1% of the program's time (limit 5.0%), its own threads 508.9 ms of CPU measured (21.9% of the process's), and 526.7 ms sampled on every thread while it worked for the profiler (the writing of the trace, the allocations' listener and wrappers too: the cost to take), 466 places, 1,823 methods, 79 counted, 0 muted.

## Warnings

- 2 cells were smaller at the end than at the start and are written 0 (places.tsv framed): a stack named otherwise at the second writing (its addresses named later), or a table cut at its limit at one of the two.
- 1 thread ids were taken again by threads born in the window: their rows in threads.tsv are the new threads', whole.
- 82 % of the bytes posted were allocated outside every framed method, under (outside): start-up, code that is not woven called from no woven code.
- The profiler took 26 % of the process's CPU (cpu.cpu_ns_profiler: its threads, the trace's writings, and its allocation wrappers on the program's threads); exact allocation sites cost the most: --alloc-sites with a mean in bytes samples them.
- The profiler allocated 93 % of the bytes (ledger_own_bytes): some of the 28 collections are its doing, not the program's.
- 79 methods were only counted to hold the cost limit: their calls are exact; their time is observed (observed > 0) or their caller's, and their bytes are their caller's.

## How far to trust these figures

- **Exact**: calls, bytes by place (the thread's own counter), `work` as time on a thread (blocked time included), waits of async methods.
- **Estimated**: CPU, from samples, about 95 % within: Evariops.Kubernetes.Operators.StatusWriter`1.WriteAsync 32.9 ms ± 133.3% (3 samples); Evariops.Kubernetes.ResourceInformer`1.WatchAsync 21.7 ms ± 133.3% (3 samples); Evariops.Kubernetes.Models.V1ManagedFieldsEntry.SimdJsonTryRead 17.6 ms ± 282.8% (1 samples). Fewer samples, wider: `~` marks under ten.
- **Not CPU**: `blocked` (work the samples cannot cover: a lock, a sleep, synchronous I/O); a thread the GC stopped counts as blocked too (152.6 ms of pauses in this run; `blocked` says how much of a place's they explain, about and at most, where it is a tenth or more: `places.tsv` `gc_pause_estimate_ns`, `gc_pause_bound_ns`).
- **What the profiler cost**: its own code (boundaries, clock) 1.0% of the CPU sampled, measured; with the code around them, slower once woven (calls no longer inlined, larger methods), likely 1.9% to 5.8% in all (2 to 6 times its own code: what a server lost, measured with and without evprof); its boundaries 1.1% of the program's time by its own estimate, which prices them as weighed alone and is low where much else is in flight; 23.2% of the CPU sampled in its own work; 92.9% of the bytes. Woven async methods' state machines carry 12 to 16 bytes more each (counted in their place's bytes). For the exact loss, measure the program without evprof under the same load.
- **In this window**: 0 places with calls across its start (their work before it counted in it), 0 methods whose counting changed between its marks.

## Per operation: AotOperator.GreetingController.ReconcileAsync, 1,000 calls

| figure                | per operation | what it holds                                               |
|:----------------------|--------------:|:------------------------------------------------------------|
| tree work             |      105.2 µs | the operation's framed code and all it called, on a thread  |
| tree cpu              |       77.4 µs | sampled in the operation's subtree                          |
| tree bytes            |      14.1 KiB | allocated in the operation's subtree, exact                 |
| wait                  |      150.4 ms | the operation's time suspended, its callees' waits included |
| process cpu           |        2.3 ms | all the process's CPU, code not woven too (a server's own)  |
| process bytes         |     288.6 KiB | all the runtime counted                                     |
| collections per 1,000 |             7 | gen0, gen1 and gen2 together                                |

## Where the time goes: places by own work

`share` is of the work of framed code, not of the run's wall time; `cpu` is estimated from samples: `< x` when none fell there (x the most that can hide under none), `~` under ten samples; `blocked` is the least of the work the samples cannot cover (about 95 %), empty where the sampling cannot tell it from CPU.

|  id | place @call line ← caller                                                                        | calls |    work | share | per call | cpu       | blocked    |     bytes |
|----:|:-------------------------------------------------------------------------------------------------|------:|--------:|------:|---------:|:----------|:-----------|----------:|
| 300 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…Evariops.Kubernetes.KubernetesApi.ApplyCoreAsync | 1,000 | 23.3 ms | 19.3% |  23.3 µs | ~2.4 ms   | ≥ 11.7 ms  |  2.69 MiB |
| 386 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…ops.Kubernetes.Operators.StatusWriter.WriteAsync |   500 | 12.7 ms | 10.6% |  25.4 µs | ~4.7 ms   |            |  1.35 MiB |
| 321 | Evariops.Kubernetes.Operators.StatusWriter.Writ… ← AotOperator.GreetingController.ReconcileAsync | 1,000 | 10.5 ms |  8.7% |  10.5 µs | ~32.9 ms  |            |  1.21 MiB |
| 299 | Evariops.Kubernetes.KubernetesApi.ApplyCoreAsyn… ← AotOperator.GreetingController.ReconcileAsync | 1,000 |  7.9 ms |  6.6% |   7.9 µs | < 3.0 ms  | ≥ 4.9 ms   |  1.67 MiB |
| 232 | Evariops.Kubernetes.KubernetesApi.WatchAsync ← Evariops.Kubernetes.ResourceInformer.WatchAsync   |     0 |  7.4 ms |  6.2% |          | ~15.2 ms  |            | 456.7 KiB |
| 295 | Evariops.Kubernetes.Operators.EntityRuntime.Wor…iops.Kubernetes.Operators.EntityRuntime.RunAsync |     0 |  4.8 ms |  4.0% |          | < 3.0 ms  | ≥ 1.8 ms   | 243.6 KiB |
| 228 | Evariops.Kubernetes.ResourceInformer.WatchAsync ← Evariops.Kubernetes.ResourceInformer.RunAsync  |     0 |  4.1 ms |  3.4% |          | ~21.7 ms  |            |      96 B |
| 298 | AotOperator.GreetingController.ReconcileAsync ←…ops.Kubernetes.Operators.EntityRuntime.PassAsync | 1,000 |  3.9 ms |  3.2% |   3.9 µs | < 3.0 ms  | ≥ 867.2 µs |  1.01 MiB |
| 234 | Evariops.Kubernetes.KubernetesApi.WatchAsync ← Evariops.Kubernetes.ResourceInformer.WatchAsync   |     0 |  3.8 ms |  3.2% |          | ~9.0 ms   |            |  97.1 KiB |
| 288 | Evariops.Kubernetes.Models.V1ManagedFieldsEntry…s.Kubernetes.Models.V1ObjectMeta.SimdJsonTryRead | 2,000 |  3.7 ms |  3.1% |   1.9 µs | < 3.0 ms  | ≥ 714.4 µs |  1.37 MiB |
| 312 | Evariops.Kubernetes.KubernetesApi.ReadBodyAsync…Evariops.Kubernetes.KubernetesApi.ApplyCoreAsync | 1,000 |  3.5 ms |  2.9% |   3.5 µs | < 3.0 ms  | ≥ 501.4 µs | 135.5 KiB |
| 297 | Evariops.Kubernetes.Operators.EntityRuntime.Pas…s.Kubernetes.Operators.EntityRuntime.WorkerAsync | 1,000 |  3.3 ms |  2.7% |   3.3 µs | ~1.7 ms   |            | 250.0 KiB |
| 315 | Evariops.Kubernetes.Models.V1ObjectMeta.SimdJso…ps.Kubernetes.Models.V1ConfigMap.SimdJsonTryRead |   976 |  3.2 ms |  2.6% |   3.2 µs | < 3.0 ms  | ≥ 166.0 µs | 800.6 KiB |
| 313 | Evariops.Kubernetes.Internal.JsonCodec.Deserial…Evariops.Kubernetes.KubernetesApi.ApplyCoreAsync |   976 |  2.8 ms |  2.3% |   2.9 µs | ~10.0 ms  |            |   6.1 KiB |
| 316 | Evariops.Kubernetes.Models.V1ManagedFieldsEntry…s.Kubernetes.Models.V1ObjectMeta.SimdJsonTryRead |   976 |  2.5 ms |  2.1% |   2.6 µs | ~660.1 µs |            | 709.1 KiB |
| 336 | Evariops.Kubernetes.Internal.JsonCodec.Deserial…Evariops.Kubernetes.KubernetesApi.PatchCoreAsync |   486 |  2.1 ms |  1.8% |   4.4 µs | < 3.0 ms  |            | 164.4 KiB |
| 231 | Evariops.Kubernetes.ResourceInformer.WatchAsync ← Evariops.Kubernetes.ResourceInformer.RunAsync  |     0 |  2.0 ms |  1.7% |          | ~5.7 ms   |            |      32 B |
| 253 | Evariops.Kubernetes.Models.V1ObjectMeta.SimdJso…ps.Kubernetes.Models.V1ConfigMap.SimdJsonTryRead |   500 |  1.9 ms |  1.6% |   3.9 µs | < 3.0 ms  |            | 410.2 KiB |
| 287 | Evariops.Kubernetes.Models.V1ObjectMeta.SimdJso…d ← Evariops.Kubernetes.KubernetesApi.WatchAsync | 1,000 |  1.9 ms |  1.6% |   1.9 µs | < 3.0 ms  |            | 460.9 KiB |
| 338 | Evariops.Kubernetes.Models.V1ManagedFieldsEntry…s.Kubernetes.Models.V1ObjectMeta.SimdJsonTryRead |   972 |  1.8 ms |  1.5% |   1.9 µs | ~17.6 ms  |            | 683.4 KiB |

## Where the CPU goes: places by sampled CPU

`share` is of all the CPU sampled, the profiler's and the threads the ledger never saw included.

|  id | place @call line ← caller                                                                        |      cpu | share | samples |     work | calls |
|----:|:-------------------------------------------------------------------------------------------------|---------:|------:|--------:|---------:|------:|
|   0 | (outside)                                                                                        |   1.09 s | 51.2% |     189 | 455.70 s |     0 |
| 321 | Evariops.Kubernetes.Operators.StatusWriter.Writ… ← AotOperator.GreetingController.ReconcileAsync | ~32.9 ms |  1.5% |       3 |  10.5 ms | 1,000 |
| 228 | Evariops.Kubernetes.ResourceInformer.WatchAsync ← Evariops.Kubernetes.ResourceInformer.RunAsync  | ~21.7 ms |  1.0% |       3 |   4.1 ms |     0 |
| 338 | Evariops.Kubernetes.Models.V1ManagedFieldsEntry…s.Kubernetes.Models.V1ObjectMeta.SimdJsonTryRead | ~17.6 ms |  0.8% |       1 |   1.8 ms |   972 |
| 232 | Evariops.Kubernetes.KubernetesApi.WatchAsync ← Evariops.Kubernetes.ResourceInformer.WatchAsync   | ~15.2 ms |  0.7% |       3 |   7.4 ms |     0 |
| 313 | Evariops.Kubernetes.Internal.JsonCodec.Deserial…Evariops.Kubernetes.KubernetesApi.ApplyCoreAsync | ~10.0 ms |  0.5% |       1 |   2.8 ms |   976 |
| 234 | Evariops.Kubernetes.KubernetesApi.WatchAsync ← Evariops.Kubernetes.ResourceInformer.WatchAsync   |  ~9.0 ms |  0.4% |       1 |   3.8 ms |     0 |
| 231 | Evariops.Kubernetes.ResourceInformer.WatchAsync ← Evariops.Kubernetes.ResourceInformer.RunAsync  |  ~5.7 ms |  0.3% |       3 |   2.0 ms |     0 |
| 392 | (handed off) ← Evariops.Kubernetes.KubernetesApi.SendCoreAsync                                   |  ~5.6 ms |  0.3% |       2 |   9.6 ms |     0 |
| 229 | (handed off) ← Evariops.Kubernetes.KubernetesApi.Informer                                        |  ~5.5 ms |  0.3% |       2 |   2.0 ms |     0 |
| 386 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…ops.Kubernetes.Operators.StatusWriter.WriteAsync |  ~4.7 ms |  0.2% |       2 |  12.7 ms |   500 |
| 118 | (handed off) ← Evariops.Kubernetes.Hosting.OperatorApplication.RunOperatorAsync                  |  ~4.0 ms |  0.2% |       2 |   6.8 ms |     0 |
| 323 | Evariops.Kubernetes.KubernetesApi.PatchCoreAsyn…ops.Kubernetes.Operators.StatusWriter.WriteAsync |  ~2.9 ms |  0.1% |       1 |   1.1 ms |   500 |
| 300 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…Evariops.Kubernetes.KubernetesApi.ApplyCoreAsync |  ~2.4 ms |  0.1% |       1 |  23.3 ms | 1,000 |
| 297 | Evariops.Kubernetes.Operators.EntityRuntime.Pas…s.Kubernetes.Operators.EntityRuntime.WorkerAsync |  ~1.7 ms |  0.1% |       1 |   3.3 ms | 1,000 |

## Where memory is allocated: places by bytes

|  id | place @call line ← caller                                                                        |     bytes | share | calls | per call |
|----:|:-------------------------------------------------------------------------------------------------|----------:|------:|------:|---------:|
|   0 | (outside)                                                                                        | 59.47 MiB | 76.8% |     0 |          |
| 300 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…Evariops.Kubernetes.KubernetesApi.ApplyCoreAsync |  2.69 MiB |  3.5% | 1,000 |  2.8 KiB |
| 307 | (handed off) ← Evariops.Kubernetes.KubernetesApi.SendCoreAsync                                   |  1.75 MiB |  2.3% |     0 |          |
| 299 | Evariops.Kubernetes.KubernetesApi.ApplyCoreAsyn… ← AotOperator.GreetingController.ReconcileAsync |  1.67 MiB |  2.2% | 1,000 |  1.7 KiB |
| 288 | Evariops.Kubernetes.Models.V1ManagedFieldsEntry…s.Kubernetes.Models.V1ObjectMeta.SimdJsonTryRead |  1.37 MiB |  1.8% | 2,000 |    720 B |
| 386 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…ops.Kubernetes.Operators.StatusWriter.WriteAsync |  1.35 MiB |  1.7% |   500 |  2.8 KiB |
| 321 | Evariops.Kubernetes.Operators.StatusWriter.Writ… ← AotOperator.GreetingController.ReconcileAsync |  1.21 MiB |  1.6% | 1,000 |  1.2 KiB |
| 298 | AotOperator.GreetingController.ReconcileAsync ←…ops.Kubernetes.Operators.EntityRuntime.PassAsync |  1.01 MiB |  1.3% | 1,000 |  1.0 KiB |
| 392 | (handed off) ← Evariops.Kubernetes.KubernetesApi.SendCoreAsync                                   | 897.2 KiB |  1.1% |     0 |          |
| 315 | Evariops.Kubernetes.Models.V1ObjectMeta.SimdJso…ps.Kubernetes.Models.V1ConfigMap.SimdJsonTryRead | 800.6 KiB |  1.0% |   976 |    840 B |
| 316 | Evariops.Kubernetes.Models.V1ManagedFieldsEntry…s.Kubernetes.Models.V1ObjectMeta.SimdJsonTryRead | 709.1 KiB |  0.9% |   976 |    744 B |
| 338 | Evariops.Kubernetes.Models.V1ManagedFieldsEntry…s.Kubernetes.Models.V1ObjectMeta.SimdJsonTryRead | 683.4 KiB |  0.9% |   972 |    720 B |
| 287 | Evariops.Kubernetes.Models.V1ObjectMeta.SimdJso…d ← Evariops.Kubernetes.KubernetesApi.WatchAsync | 460.9 KiB |  0.6% | 1,000 |    472 B |
| 232 | Evariops.Kubernetes.KubernetesApi.WatchAsync ← Evariops.Kubernetes.ResourceInformer.WatchAsync   | 456.7 KiB |  0.6% |     0 |          |
| 253 | Evariops.Kubernetes.Models.V1ObjectMeta.SimdJso…ps.Kubernetes.Models.V1ConfigMap.SimdJsonTryRead | 410.2 KiB |  0.5% |   500 |    840 B |

## Where it waits: places by own wait (suspended at an await)

|  id | place @call line ← caller                                                                        | own wait | per call of the caller |
|----:|:-------------------------------------------------------------------------------------------------|---------:|-----------------------:|
| 304 | Evariops.Kubernetes.KubernetesApi.SendAsync (aw…c) ← Evariops.Kubernetes.KubernetesApi.SendAsync | 100.81 s |               100.8 ms |
| 365 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync… Evariops.Kubernetes.KubernetesApi.SendCoreAsync |  99.88 s |                99.9 ms |
| 261 | Evariops.Kubernetes.Coordination.LeaderElector.…Kubernetes.Coordination.LeaderElector.SleepAsync |  74.00 s |                 2.00 s |
| 308 | Evariops.Kubernetes.KubernetesApi.WatchAsync (a…) ← Evariops.Kubernetes.KubernetesApi.WatchAsync |  67.87 s |                        |
| 292 | Evariops.Kubernetes.KubernetesApi.WatchAsync (a…) ← Evariops.Kubernetes.KubernetesApi.WatchAsync |  67.30 s |                        |
| 334 | Evariops.Kubernetes.KubernetesApi.PatchCoreAsyn…Evariops.Kubernetes.KubernetesApi.PatchCoreAsync |  49.58 s |                99.2 ms |
| 389 | Evariops.Kubernetes.KubernetesApi.SendAsync (aw…c) ← Evariops.Kubernetes.KubernetesApi.SendAsync |  49.58 s |                99.2 ms |
| 390 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync… Evariops.Kubernetes.KubernetesApi.SendCoreAsync |  49.04 s |                98.1 ms |
| 274 | Evariops.Kubernetes.KubernetesApi.SendAsync (aw…c) ← Evariops.Kubernetes.KubernetesApi.SendAsync |   4.60 s |               124.3 ms |
| 366 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync… Evariops.Kubernetes.KubernetesApi.SendCoreAsync |   4.56 s |               123.3 ms |

## Methods, all their places summed, by work with what they call

| method                                                           | calls | own work | tree work | cpu      |  tree cpu |     bytes | tree bytes | source                                                                                           |
|:-----------------------------------------------------------------|------:|---------:|----------:|:---------|----------:|----------:|-----------:|:-------------------------------------------------------------------------------------------------|
| Evariops.Kubernetes.Hosting.OperatorApplication.RunOperatorAsync |     0 |     0 ns |  156.0 ms | < 3.0 ms |  140.2 ms |       0 B |  17.98 MiB | src/Evariops.Kubernetes.Hosting/OperatorEndpoints.cs:135                                         |
| Program.<Main>$                                                  |     0 |     0 ns |  156.0 ms | < 3.0 ms |  140.2 ms |       0 B |  17.98 MiB | samples/AotOperator/Program.cs:12                                                                |
| Evariops.Kubernetes.Hosting.OperatorHost.RunAsync                |     0 |     0 ns |  149.2 ms | < 3.0 ms |  136.2 ms |       0 B |  17.98 MiB | src/Evariops.Kubernetes.Hosting/OperatorHost.cs:270                                              |
| Evariops.Kubernetes.Hosting.OperatorHost.StartAsync              |     0 |     0 ns |  149.2 ms | < 3.0 ms |  136.2 ms |       0 B |  17.98 MiB | src/Evariops.Kubernetes.Hosting/OperatorHost.cs:232                                              |
| Evariops.Kubernetes.Operators.EntityRuntime.RunAsync             |     0 |     0 ns |  146.4 ms | < 3.0 ms |  136.2 ms |       0 B |  17.66 MiB | src/Evariops.Kubernetes/Operators/EntityRuntime.cs:198                                           |
| Evariops.Kubernetes.Operators.EntityRuntime.WorkerAsync          |     0 |   4.8 ms |  113.2 ms | < 3.0 ms |   79.1 ms | 243.6 KiB |  14.26 MiB | src/Evariops.Kubernetes/Operators/EntityRuntime.cs:332                                           |
| Evariops.Kubernetes.Operators.EntityRuntime.PassAsync            | 1,000 |   3.3 ms |  108.4 ms | ~1.7 ms  |   79.1 ms | 250.0 KiB |  14.03 MiB | src/Evariops.Kubernetes/Operators/EntityRuntime.cs:400                                           |
| AotOperator.GreetingController.ReconcileAsync                    | 1,000 |   3.9 ms |  105.2 ms | < 3.0 ms |   77.4 ms |  1.01 MiB |  13.78 MiB | samples/AotOperator/GreetingController.cs:20                                                     |
| Evariops.Kubernetes.KubernetesApi.SendCoreAsync                  | 1,537 |  36.8 ms |   61.1 ms | ~7.1 ms  |  ~13.3 ms |  4.14 MiB |   6.84 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.cs:294                                              |
| Evariops.Kubernetes.KubernetesApi.ApplyCoreAsync                 | 1,000 |   7.9 ms |   59.8 ms | < 3.0 ms |  ~13.7 ms |  1.67 MiB |   8.18 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.Verbs.cs:407                                        |
| Evariops.Kubernetes.Operators.StatusWriter.WriteAsync            | 1,000 |  10.5 ms |   41.5 ms | ~32.9 ms |  ~63.8 ms |  1.21 MiB |   4.59 MiB | src/Evariops.Kubernetes/Operators/StatusWriter.cs:114                                            |
| Evariops.Kubernetes.KubernetesApi.Informer                       |     0 |     0 ns |   33.2 ms | < 3.0 ms |   57.1 ms |       0 B |   3.40 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.Informers.cs:24                                     |
| Evariops.Kubernetes.ResourceInformer.RunAsync                    |     0 |     0 ns |   28.5 ms | < 3.0 ms |   51.6 ms |       0 B |   3.36 MiB | src/Evariops.Kubernetes.Client/Informers/ResourceInformer.cs:220                                 |
| Evariops.Kubernetes.ResourceInformer.WatchAsync                  |     0 |   6.1 ms |   28.5 ms | ~27.4 ms |   51.6 ms |     128 B |   3.36 MiB | src/Evariops.Kubernetes.Client/Informers/ResourceInformer.cs:338                                 |
| Evariops.Kubernetes.KubernetesApi.WatchAsync                     |     0 |  11.3 ms |   21.3 ms | ~24.3 ms |  ~24.3 ms | 553.8 KiB |   3.33 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.Watch.cs:30                                         |
| Evariops.Kubernetes.Models.V1ObjectMeta.SimdJsonTryRead          | 3,037 |   8.2 ms |   17.8 ms | < 3.0 ms |  ~18.3 ms |  1.89 MiB |   5.05 MiB | (generated) Evariops.Formats.SimdJson.SourceGen….Kubernetes.Models.V1ObjectMeta.SimdJson.g.cs:18 |
| Evariops.Kubernetes.Internal.JsonCodec.Deserialize               | 1,537 |   5.2 ms |   16.4 ms | ~10.0 ms |  ~28.2 ms | 174.9 KiB |   3.07 MiB | src/Evariops.Kubernetes.Client/Internal/JsonCodec.cs:25                                          |
| Evariops.Kubernetes.Models.V1ConfigMap.SimdJsonTryRead           | 1,500 |   1.7 ms |   12.4 ms | < 3.0 ms | ~660.1 µs | 199.2 KiB |   2.90 MiB | (generated) Evariops.Formats.SimdJson.SourceGen…s.Kubernetes.Models.V1ConfigMap.SimdJson.g.cs:18 |
| Evariops.Kubernetes.Models.V1ManagedFieldsEntry.SimdJsonTryRead  | 4,537 |   9.6 ms |    9.6 ms | ~18.3 ms |  ~18.3 ms |  3.15 MiB |   3.15 MiB | (generated) Evariops.Formats.SimdJson.SourceGen…tes.Models.V1ManagedFieldsEntry.SimdJson.g.cs:18 |
| Evariops.Kubernetes.KubernetesApi.PatchCoreAsync                 |   500 |   1.1 ms |    8.0 ms | ~2.9 ms  |  ~20.5 ms |   2.2 KiB |   1.15 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.Verbs.cs:429                                        |

## Types allocated (estimated from the runtime's sampling, all threads)

Bytes within about 1/√samples; objects rougher, as a type's objects differ in size (README.md, alloc-types.tsv).

| type                                                                                             | kind  | estimated bytes | estimated objects | samples |
|:-------------------------------------------------------------------------------------------------|:------|----------------:|------------------:|--------:|
| String                                                                                           | small |        4.56 MiB |            72,590 |  72,590 |
| UInt8[]                                                                                          | small |        1.84 MiB |            12,817 |  12,817 |
| Char[]                                                                                           | small |       819.6 KiB |             4,613 |   4,613 |
| System_Net_Http_System_Net_Http_Headers_HeaderEntry[]                                            | small |       756.5 KiB |             7,685 |   7,685 |
| Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1ObjectMeta                               | small |       725.4 KiB |             4,037 |   4,037 |
| System_Runtime_CompilerServices_AsyncTaskMethod…s_Kubernetes_KubernetesApi__SendCoreAsync_d__28> | small |       480.3 KiB |             1,537 |   1,537 |
| System_Runtime_CompilerServices_AsyncTaskMethod…riops_Kubernetes_KubernetesApi__SendAsync_d__27> | small |       396.3 KiB |             1,537 |   1,537 |
| Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1ManagedFieldsEntry                       | small |       389.9 KiB |             4,537 |   4,537 |
| System_Action                                                                                    | small |       338.4 KiB |             7,219 |   7,219 |
| System_Runtime_CompilerServices_AsyncHelpers_Ru…yncTask_1<System_Threading_Tasks_VoidTaskResult> | small |       312.9 KiB |             4,450 |   4,450 |

## Allocation sites: where each type is allocated, by line

| site                                                                                             | type                                                                                             | objects |     bytes |              places |
|:-------------------------------------------------------------------------------------------------|:-------------------------------------------------------------------------------------------------|--------:|----------:|--------------------:|
| System.String.CreateStringFromEncoding (String.cs:552)                                           | String                                                                                           |  62,282 |  3.28 MiB |   0 232 234 252 253 |
| System.Array.Resize (Array.cs:54)                                                                | UInt8[]                                                                                          |   4,537 |  1.21 MiB | 254 280 288 316 338 |
| System.Text.StringBuilder.ToString (StringBuilder.cs:324)                                        | String                                                                                           |   4,075 | 632.9 KiB |   0 264 298 299 321 |
| System.Text.StringBuilder..ctor (StringBuilder.cs:165)                                           | Char[]                                                                                           |   3,075 | 624.5 KiB |       0 264 299 321 |
| Evariops.Kubernetes.Models.V1ObjectMeta.SimdJso…Kubernetes.Models.V1ObjectMeta.SimdJson.g.cs:24) | Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1ObjectMeta                               |   3,037 | 545.7 KiB | 253 279 287 315 337 |
| System.Net.Http.Headers.HttpHeaders.GetValueRefOrAddDefault (HttpHeaders.cs:1542)                | System_Net_Http_System_Net_Http_Headers_HeaderEntry[]                                            |   6,148 | 528.3 KiB |   0 264 266 299 300 |
| System.Runtime.CompilerServices.AsyncTaskMethod…StateMachineBox (AsyncTaskMethodBuilderT.cs:259) | System_Runtime_CompilerServices_AsyncTaskMethod…s_Kubernetes_KubernetesApi__SendCoreAsync_d__28> |   1,537 | 480.3 KiB |         266 300 386 |
| Evariops.Kubernetes.Models.RawJson.TryReadJson (RawJson.cs:53)                                   | UInt8[]                                                                                          |   4,537 | 439.1 KiB | 254 280 288 316 338 |
| System.Runtime.CompilerServices.AsyncTaskMethod…StateMachineBox (AsyncTaskMethodBuilderT.cs:259) | System_Runtime_CompilerServices_AsyncTaskMethod…riops_Kubernetes_KubernetesApi__SendAsync_d__27> |   1,537 | 396.3 KiB |         264 299 321 |
| Evariops.Kubernetes.Models.V1ManagedFieldsEntry…es.Models.V1ManagedFieldsEntry.SimdJson.g.cs:24) | Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1ManagedFieldsEntry                       |   4,537 | 389.9 KiB | 254 280 288 316 338 |

## The budget: 78 methods only counted or muted, their time given to their callers

| method                                                | mode             | calls |
|:------------------------------------------------------|:-----------------|------:|
| Evariops.Kubernetes.Models.Rfc3339.TryParse           | counted          | 7,648 |
| Evariops.Kubernetes.Operators.StatusWriter.Contains   | counted          | 7,000 |
| Evariops.Kubernetes.Operators.StatusWriter.Mix        | counted          | 6,000 |
| Evariops.Kubernetes.Operators.StatusWriter.Hash       | counted          | 4,500 |
| Evariops.Kubernetes.Internal.RequestUri.AppendSegment | counted-at-sites | 3,074 |
| Evariops.Kubernetes.Models.V1ObjectMeta.SimdJsonRead3 | counted-at-sites | 3,037 |
| Evariops.Kubernetes.Models.V1ObjectMeta.SimdJsonWrite | counted          | 3,037 |
| Evariops.Kubernetes.Models.Rfc3339.TryFormat          | counted          | 2,148 |
| Evariops.Kubernetes.CustomResource.WriteJson          | counted          | 2,000 |
| Evariops.Kubernetes.Operators.EntityRuntime.Remember  | counted          | 2,000 |

