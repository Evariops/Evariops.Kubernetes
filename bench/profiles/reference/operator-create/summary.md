# AotOperator: evprof summary

The trace's first page. README.md says what every file and column means; each `id` is a row of places.tsv (`evprof tree --root <id>`, `evprof method <name>`, `evprof callers <name>` dig in). Times are on a thread (work) or suspended (wait); CPU is sampled; bytes by place are exact, types allocated estimated.

## Run

- AotOperator, pid 1393808, Native AOT, .NET 11.0.1, Bluefin x64, 32 processors.
- Window create: from the mark create-from (2.10 s into the run) to create-to (79.36 s), 77.25 s, while the load ran: `dotnet <repo>/bench/profiles/bin/Release/net11.0/Evariops.Kubernetes.Profiles.dll greetings /tmp/tmp.WWcGyVfRUd/server/kubeconfig create 500` (exit code 0). Every figure is of the window alone; the whole run: `--whole`.
- The operation: GreetingController.ReconcileAsync (`--per`): the queries divide by its calls.
- CPU: 2.08 s (1.71 s user, 373.8 ms system), 0.03 cores on average.
- CPU sampled: 786 samples weighing 1.93 s of CPU (each sample its thread's CPU since its previous one); 143.5 ms in the program's places, 997.2 ms in (outside), 576.2 ms the profiler's work, 215.2 ms on threads the ledger never saw (runtime, GC, JIT, code not woven).
- Memory: 366.95 MiB allocated (runtime): 161.61 MiB posted to places (142.97 MiB of it outside framed code), 346.06 MiB the ledger's and its trace's own, 0 B unattributed (threads the ledger never saw: the runtime's, and those that never ran woven code); GC 7/3/7 (gen0/1/2), 73.5 ms paused; peak RSS 211.91 MiB.
- Ledger: clock exact (the processor's counter: lfence, rdtsc), its boundaries 0.93% of the program's time (limit 5.0%), its own threads 462.0 ms of CPU measured (22.1% of the process's), and 576.2 ms sampled on every thread while it worked for the profiler (the writing of the trace, the allocations' listener and wrappers too: the cost to take), 461 places, 1,823 methods, 79 counted, 0 muted.

## Warnings

- 1 methods changed how the ledger counts them between the two marks (framed, counted, observed: its budget): their figures in the window mix both.
- 1 thread ids were taken again by threads born in the window: their rows in threads.tsv are the new threads', whole.
- 85 % of the bytes posted were allocated outside every framed method, under (outside): start-up, code that is not woven called from no woven code.
- The profiler took 27 % of the process's CPU (cpu.cpu_ns_profiler: its threads, the trace's writings, and its allocation wrappers on the program's threads); exact allocation sites cost the most: --alloc-sites with a mean in bytes samples them.
- The profiler allocated 92 % of the bytes (ledger_own_bytes): some of the 20 collections are its doing, not the program's.
- 79 methods were only counted to hold the cost limit: their calls are exact; their time is observed (observed > 0) or their caller's, and their bytes are their caller's.

## How far to trust these figures

- **Exact**: calls, bytes by place (the thread's own counter), `work` as time on a thread (blocked time included), waits of async methods.
- **Estimated**: CPU, from samples, about 95 % within: Evariops.Kubernetes.KubernetesApi.WatchAsync 26.3 ms ± 133.3% (3 samples); Evariops.Kubernetes.Operators.StatusWriter`1.WriteAsync 20.1 ms ± 173.2% (2 samples); Evariops.Kubernetes.ResourceInformer`1.WatchAsync 17.1 ms ± 282.8% (1 samples). Fewer samples, wider: `~` marks under ten.
- **Not CPU**: `blocked` (work the samples cannot cover: a lock, a sleep, synchronous I/O); a thread the GC stopped counts as blocked too (73.5 ms of pauses in this run; `blocked` says how much of a place's they explain, about and at most, where it is a tenth or more: `places.tsv` `gc_pause_estimate_ns`, `gc_pause_bound_ns`).
- **What the profiler cost**: its own code (boundaries, clock) 3.1% of the CPU sampled, measured; with the code around them, slower once woven (calls no longer inlined, larger methods), likely 6.2% to 18.7% in all (2 to 6 times its own code: what a server lost, measured with and without evprof); its boundaries 0.9% of the program's time by its own estimate, which prices them as weighed alone and is low where much else is in flight; 27.6% of the CPU sampled in its own work; 94.3% of the bytes. Woven async methods' state machines carry 12 to 16 bytes more each (counted in their place's bytes). For the exact loss, measure the program without evprof under the same load.
- **In this window**: 0 places with calls across its start (their work before it counted in it), 1 methods whose counting changed between its marks.

## Per operation: AotOperator.GreetingController.ReconcileAsync, 1,000 calls

| figure                | per operation | what it holds                                               |
|:----------------------|--------------:|:------------------------------------------------------------|
| tree work             |      107.7 µs | the operation's framed code and all it called, on a thread  |
| tree cpu              |       44.1 µs | sampled in the operation's subtree                          |
| tree bytes            |      14.3 KiB | allocated in the operation's subtree, exact                 |
| wait                  |      150.4 ms | the operation's time suspended, its callees' waits included |
| process cpu           |        2.1 ms | all the process's CPU, code not woven too (a server's own)  |
| process bytes         |     375.8 KiB | all the runtime counted                                     |
| collections per 1,000 |            17 | gen0, gen1 and gen2 together                                |

## Where the time goes: places by own work

`share` is of the work of framed code, not of the run's wall time; `cpu` is estimated from samples: `< x` when none fell there (x the most that can hide under none), `~` under ten samples; `blocked` is the least of the work the samples cannot cover (about 95 %), empty where the sampling cannot tell it from CPU.

|  id | place @call line ← caller                                                                        | calls |    work | share | per call | cpu       | blocked    |      bytes |
|----:|:-------------------------------------------------------------------------------------------------|------:|--------:|------:|---------:|:----------|:-----------|-----------:|
| 300 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…Evariops.Kubernetes.KubernetesApi.ApplyCoreAsync | 1,000 | 23.8 ms | 19.7% |  23.8 µs | ~9.6 ms   |            |   2.68 MiB |
| 324 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…Evariops.Kubernetes.KubernetesApi.PatchCoreAsync |   482 | 11.9 ms |  9.9% |  24.7 µs | ~6.1 ms   |            |   1.30 MiB |
| 299 | Evariops.Kubernetes.KubernetesApi.ApplyCoreAsyn… ← AotOperator.GreetingController.ReconcileAsync | 1,000 |  8.2 ms |  6.8% |   8.2 µs | < 3.0 ms  | ≥ 5.2 ms   |   1.67 MiB |
| 321 | Evariops.Kubernetes.Operators.StatusWriter.Writ… ← AotOperator.GreetingController.ReconcileAsync | 1,000 |  7.7 ms |  6.4% |   7.7 µs | ~20.1 ms  |            |  402.3 KiB |
| 232 | Evariops.Kubernetes.KubernetesApi.WatchAsync ← Evariops.Kubernetes.ResourceInformer.WatchAsync   |     0 |  5.5 ms |  4.6% |          | < 3.0 ms  | ≥ 2.5 ms   |  593.1 KiB |
| 295 | Evariops.Kubernetes.Operators.EntityRuntime.Wor…iops.Kubernetes.Operators.EntityRuntime.RunAsync |     2 |  4.9 ms |  4.1% |   2.5 ms | ~15.9 ms  |            |  254.9 KiB |
| 319 | Evariops.Kubernetes.Models.V1ConfigMap.SimdJson…ps.Kubernetes.Models.V1ConfigMap.SimdJsonTryRead |   979 |  4.4 ms |  3.7% |   4.5 µs | < 3.0 ms  | ≥ 1.4 ms   |  275.3 KiB |
| 298 | AotOperator.GreetingController.ReconcileAsync ←…ops.Kubernetes.Operators.EntityRuntime.PassAsync | 1,000 |  3.9 ms |  3.3% |   3.9 µs | < 3.0 ms  | ≥ 918.6 µs | 1023.7 KiB |
| 234 | Evariops.Kubernetes.KubernetesApi.WatchAsync ← Evariops.Kubernetes.ResourceInformer.WatchAsync   |     0 |  3.9 ms |  3.2% |          | ~26.3 ms  |            |   98.3 KiB |
| 312 | Evariops.Kubernetes.KubernetesApi.ReadBodyAsync…Evariops.Kubernetes.KubernetesApi.ApplyCoreAsync | 1,000 |  3.7 ms |  3.1% |   3.7 µs | < 3.0 ms  | ≥ 703.4 µs |  133.6 KiB |
| 297 | Evariops.Kubernetes.Operators.EntityRuntime.Pas…s.Kubernetes.Operators.EntityRuntime.WorkerAsync | 1,000 |  3.4 ms |  2.8% |   3.4 µs | < 3.0 ms  | ≥ 423.4 µs |  298.4 KiB |
| 315 | Evariops.Kubernetes.Models.V1ObjectMeta.SimdJso…ps.Kubernetes.Models.V1ConfigMap.SimdJsonTryRead |   979 |  3.2 ms |  2.6% |   3.3 µs | ~4.8 ms   |            |  803.1 KiB |
| 323 | Evariops.Kubernetes.KubernetesApi.PatchCoreAsyn…ops.Kubernetes.Operators.StatusWriter.WriteAsync |   500 |  3.2 ms |  2.6% |   6.4 µs | < 3.0 ms  | ≥ 184.7 µs |  991.8 KiB |
| 313 | Evariops.Kubernetes.Internal.JsonCodec.Deserial…Evariops.Kubernetes.KubernetesApi.ApplyCoreAsync |   979 |  2.8 ms |  2.3% |   2.9 µs | < 3.0 ms  |            |   15.0 KiB |
| 316 | Evariops.Kubernetes.Models.V1ManagedFieldsEntry…s.Kubernetes.Models.V1ObjectMeta.SimdJsonTryRead |   979 |  2.6 ms |  2.2% |   2.7 µs | < 3.0 ms  |            |  711.3 KiB |
| 336 | Evariops.Kubernetes.Internal.JsonCodec.Deserial…Evariops.Kubernetes.KubernetesApi.PatchCoreAsync |   472 |  2.2 ms |  1.8% |   4.7 µs | ~1.5 ms   |            |  166.6 KiB |
| 291 | Evariops.Kubernetes.ResourceInformer.Upsert ← Evariops.Kubernetes.ResourceInformer.WatchAsync    |   981 |  2.2 ms |  1.8% |   2.3 µs | < 3.0 ms  |            |  523.7 KiB |
| 288 | Evariops.Kubernetes.Models.V1ManagedFieldsEntry…s.Kubernetes.Models.V1ObjectMeta.SimdJsonTryRead | 1,500 |  2.2 ms |  1.8% |   1.5 µs | ~871.9 µs |            |   1.01 MiB |
| 253 | Evariops.Kubernetes.Models.V1ObjectMeta.SimdJso…ps.Kubernetes.Models.V1ConfigMap.SimdJsonTryRead |   500 |  1.8 ms |  1.5% |   3.6 µs | < 3.0 ms  |            |  410.2 KiB |
| 335 | Evariops.Kubernetes.KubernetesApi.ReadBodyAsync…Evariops.Kubernetes.KubernetesApi.PatchCoreAsync |   500 |  1.8 ms |  1.5% |   3.6 µs | < 3.0 ms  |            |   77.8 KiB |

## Where the CPU goes: places by sampled CPU

`share` is of all the CPU sampled, the profiler's and the threads the ledger never saw included.

|  id | place @call line ← caller                                                                        |       cpu | share | samples |     work | calls |
|----:|:-------------------------------------------------------------------------------------------------|----------:|------:|--------:|---------:|------:|
|   0 | (outside)                                                                                        |  997.2 ms | 51.6% |     152 | 413.07 s |     0 |
| 118 | (handed off) ← Evariops.Kubernetes.Hosting.OperatorApplication.RunOperatorAsync                  |  ~35.6 ms |  1.8% |       3 |   7.0 ms |     0 |
| 234 | Evariops.Kubernetes.KubernetesApi.WatchAsync ← Evariops.Kubernetes.ResourceInformer.WatchAsync   |  ~26.3 ms |  1.4% |       3 |   3.9 ms |     0 |
| 321 | Evariops.Kubernetes.Operators.StatusWriter.Writ… ← AotOperator.GreetingController.ReconcileAsync |  ~20.1 ms |  1.0% |       2 |   7.7 ms | 1,000 |
| 228 | Evariops.Kubernetes.ResourceInformer.WatchAsync ← Evariops.Kubernetes.ResourceInformer.RunAsync  |  ~17.1 ms |  0.9% |       1 |   1.1 ms |     0 |
| 295 | Evariops.Kubernetes.Operators.EntityRuntime.Wor…iops.Kubernetes.Operators.EntityRuntime.RunAsync |  ~15.9 ms |  0.8% |       1 |   4.9 ms |     2 |
| 300 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…Evariops.Kubernetes.KubernetesApi.ApplyCoreAsync |   ~9.6 ms |  0.5% |       3 |  23.8 ms | 1,000 |
| 324 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…Evariops.Kubernetes.KubernetesApi.PatchCoreAsync |   ~6.1 ms |  0.3% |       1 |  11.9 ms |   482 |
| 315 | Evariops.Kubernetes.Models.V1ObjectMeta.SimdJso…ps.Kubernetes.Models.V1ConfigMap.SimdJsonTryRead |   ~4.8 ms |  0.3% |       1 |   3.2 ms |   979 |
| 224 | (handed off) ← Evariops.Kubernetes.KubernetesApi.Informer                                        |   ~2.3 ms |  0.1% |       1 |   2.1 ms |     0 |
| 307 | (handed off) ← Evariops.Kubernetes.KubernetesApi.SendCoreAsync                                   |   ~2.0 ms |  0.1% |       1 |  14.3 ms |     0 |
| 336 | Evariops.Kubernetes.Internal.JsonCodec.Deserial…Evariops.Kubernetes.KubernetesApi.PatchCoreAsync |   ~1.5 ms |  0.1% |       1 |   2.2 ms |   472 |
| 288 | Evariops.Kubernetes.Models.V1ManagedFieldsEntry…s.Kubernetes.Models.V1ObjectMeta.SimdJsonTryRead | ~871.9 µs |  0.0% |       1 |   2.2 ms | 1,500 |
| 277 | Evariops.Kubernetes.Internal.JsonCodec.Deserial…343 ← Evariops.Kubernetes.KubernetesApi.PutAsync | ~756.9 µs |  0.0% |       1 | 130.5 µs |    35 |
| 256 | Evariops.Kubernetes.Models.V1ConfigMap.SimdJson…ps.Kubernetes.Models.V1ConfigMap.SimdJsonTryRead | ~481.6 µs |  0.0% |       1 | 688.9 µs |   500 |

## Where memory is allocated: places by bytes

|  id | place @call line ← caller                                                                        |      bytes | share | calls | per call |
|----:|:-------------------------------------------------------------------------------------------------|-----------:|------:|------:|---------:|
|   0 | (outside)                                                                                        | 142.97 MiB | 88.5% |     0 |          |
| 300 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…Evariops.Kubernetes.KubernetesApi.ApplyCoreAsync |   2.68 MiB |  1.7% | 1,000 |  2.7 KiB |
| 307 | (handed off) ← Evariops.Kubernetes.KubernetesApi.SendCoreAsync                                   |   1.76 MiB |  1.1% |     0 |          |
| 299 | Evariops.Kubernetes.KubernetesApi.ApplyCoreAsyn… ← AotOperator.GreetingController.ReconcileAsync |   1.67 MiB |  1.0% | 1,000 |  1.7 KiB |
| 324 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…Evariops.Kubernetes.KubernetesApi.PatchCoreAsync |   1.30 MiB |  0.8% |   482 |  2.8 KiB |
| 288 | Evariops.Kubernetes.Models.V1ManagedFieldsEntry…s.Kubernetes.Models.V1ObjectMeta.SimdJsonTryRead |   1.01 MiB |  0.6% | 1,500 |    709 B |
| 298 | AotOperator.GreetingController.ReconcileAsync ←…ops.Kubernetes.Operators.EntityRuntime.PassAsync | 1023.7 KiB |  0.6% | 1,000 |  1.0 KiB |
| 323 | Evariops.Kubernetes.KubernetesApi.PatchCoreAsyn…ops.Kubernetes.Operators.StatusWriter.WriteAsync |  991.8 KiB |  0.6% |   500 |  2.0 KiB |
| 331 | (handed off) ← Evariops.Kubernetes.KubernetesApi.SendCoreAsync                                   |  869.1 KiB |  0.5% |     0 |          |
| 315 | Evariops.Kubernetes.Models.V1ObjectMeta.SimdJso…ps.Kubernetes.Models.V1ConfigMap.SimdJsonTryRead |  803.1 KiB |  0.5% |   979 |    840 B |
| 316 | Evariops.Kubernetes.Models.V1ManagedFieldsEntry…s.Kubernetes.Models.V1ObjectMeta.SimdJsonTryRead |  711.3 KiB |  0.4% |   979 |    744 B |
| 338 | Evariops.Kubernetes.Models.V1ManagedFieldsEntry…s.Kubernetes.Models.V1ObjectMeta.SimdJsonTryRead |  663.8 KiB |  0.4% |   944 |    720 B |
| 232 | Evariops.Kubernetes.KubernetesApi.WatchAsync ← Evariops.Kubernetes.ResourceInformer.WatchAsync   |  593.1 KiB |  0.4% |     0 |          |
| 291 | Evariops.Kubernetes.ResourceInformer.Upsert ← Evariops.Kubernetes.ResourceInformer.WatchAsync    |  523.7 KiB |  0.3% |   981 |    547 B |
| 287 | Evariops.Kubernetes.Models.V1ObjectMeta.SimdJso…d ← Evariops.Kubernetes.KubernetesApi.WatchAsync |  457.0 KiB |  0.3% | 1,000 |    468 B |

## Where it waits: places by own wait (suspended at an await)

|  id | place @call line ← caller                                                                        | own wait | per call of the caller |
|----:|:-------------------------------------------------------------------------------------------------|---------:|-----------------------:|
| 304 | Evariops.Kubernetes.KubernetesApi.SendAsync (aw…c) ← Evariops.Kubernetes.KubernetesApi.SendAsync | 102.26 s |               102.3 ms |
| 365 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync… Evariops.Kubernetes.KubernetesApi.SendCoreAsync |  98.48 s |                98.5 ms |
| 261 | Evariops.Kubernetes.Coordination.LeaderElector.…Kubernetes.Coordination.LeaderElector.SleepAsync |  72.00 s |                 2.00 s |
| 308 | Evariops.Kubernetes.KubernetesApi.WatchAsync (a…) ← Evariops.Kubernetes.KubernetesApi.WatchAsync |  60.44 s |                        |
| 292 | Evariops.Kubernetes.KubernetesApi.WatchAsync (a…) ← Evariops.Kubernetes.KubernetesApi.WatchAsync |  60.02 s |                        |
| 333 | Evariops.Kubernetes.KubernetesApi.SendAsync (aw…c) ← Evariops.Kubernetes.KubernetesApi.SendAsync |  46.22 s |                95.9 ms |
| 367 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync… Evariops.Kubernetes.KubernetesApi.SendCoreAsync |  45.73 s |                94.9 ms |
| 274 | Evariops.Kubernetes.KubernetesApi.SendAsync (aw…c) ← Evariops.Kubernetes.KubernetesApi.SendAsync |   4.21 s |               116.9 ms |
| 366 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync… Evariops.Kubernetes.KubernetesApi.SendCoreAsync |   4.18 s |               116.1 ms |
| 309 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync… Evariops.Kubernetes.KubernetesApi.SendCoreAsync |   3.76 s |                 3.8 ms |

## Methods, all their places summed, by work with what they call

| method                                                           | calls | own work | tree work | cpu       |  tree cpu |      bytes | tree bytes | source                                                                                           |
|:-----------------------------------------------------------------|------:|---------:|----------:|:----------|----------:|-----------:|-----------:|:-------------------------------------------------------------------------------------------------|
| Evariops.Kubernetes.Hosting.OperatorApplication.RunOperatorAsync |     0 |     0 ns |  153.8 ms | < 3.0 ms  |  143.5 ms |        0 B |  18.64 MiB | src/Evariops.Kubernetes.Hosting/OperatorEndpoints.cs:135                                         |
| Program.<Main>$                                                  |     0 |     0 ns |  153.8 ms | < 3.0 ms  |  143.5 ms |        0 B |  18.64 MiB | samples/AotOperator/Program.cs:12                                                                |
| Evariops.Kubernetes.Hosting.OperatorHost.RunAsync                |     0 |     0 ns |  146.8 ms | < 3.0 ms  |  107.9 ms |        0 B |  18.64 MiB | src/Evariops.Kubernetes.Hosting/OperatorHost.cs:270                                              |
| Evariops.Kubernetes.Hosting.OperatorHost.StartAsync              |     0 |     0 ns |  146.8 ms | < 3.0 ms  |  107.9 ms |        0 B |  18.64 MiB | src/Evariops.Kubernetes.Hosting/OperatorHost.cs:232                                              |
| Evariops.Kubernetes.Operators.EntityRuntime.RunAsync             |     0 |  13.2 µs |  144.0 ms | < 3.0 ms  |  107.1 ms |    1.4 KiB |  18.34 MiB | src/Evariops.Kubernetes/Operators/EntityRuntime.cs:198                                           |
| Evariops.Kubernetes.Operators.EntityRuntime.WorkerAsync          |     2 |   4.9 ms |  116.0 ms | ~15.9 ms  |   60.0 ms |  254.9 KiB |  14.48 MiB | src/Evariops.Kubernetes/Operators/EntityRuntime.cs:332                                           |
| Evariops.Kubernetes.Operators.EntityRuntime.PassAsync            | 1,000 |   3.4 ms |  111.1 ms | < 3.0 ms  |  ~44.1 ms |  298.4 KiB |  14.23 MiB | src/Evariops.Kubernetes/Operators/EntityRuntime.cs:400                                           |
| AotOperator.GreetingController.ReconcileAsync                    | 1,000 |   3.9 ms |  107.7 ms | < 3.0 ms  |  ~44.1 ms | 1023.7 KiB |  13.94 MiB | samples/AotOperator/GreetingController.cs:20                                                     |
| Evariops.Kubernetes.KubernetesApi.ApplyCoreAsync                 | 1,000 |   8.2 ms |   64.6 ms | < 3.0 ms  |  ~16.4 ms |   1.67 MiB |   8.18 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.Verbs.cs:407                                        |
| Evariops.Kubernetes.KubernetesApi.SendCoreAsync                  | 1,536 |  37.1 ms |   59.7 ms | ~15.7 ms  |  ~17.7 ms |   4.14 MiB |   6.85 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.cs:294                                              |
| Evariops.Kubernetes.Operators.StatusWriter.WriteAsync            | 1,000 |   7.7 ms |   39.1 ms | ~20.1 ms  |  ~27.7 ms |  402.3 KiB |   4.76 MiB | src/Evariops.Kubernetes/Operators/StatusWriter.cs:114                                            |
| Evariops.Kubernetes.KubernetesApi.PatchCoreAsync                 |   500 |   3.2 ms |   29.9 ms | < 3.0 ms  |   ~7.6 ms |  991.8 KiB |   4.29 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.Verbs.cs:429                                        |
| Evariops.Kubernetes.KubernetesApi.Informer                       |     0 |     0 ns |   28.0 ms | < 3.0 ms  |  ~47.1 ms |        0 B |   3.85 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.Informers.cs:24                                     |
| Evariops.Kubernetes.ResourceInformer.RunAsync                    |     0 |     0 ns |   23.9 ms | < 3.0 ms  |  ~44.7 ms |        0 B |   3.82 MiB | src/Evariops.Kubernetes.Client/Informers/ResourceInformer.cs:220                                 |
| Evariops.Kubernetes.ResourceInformer.WatchAsync                  |     0 |   2.1 ms |   23.9 ms | ~17.1 ms  |  ~44.7 ms |   48.0 KiB |   3.82 MiB | src/Evariops.Kubernetes.Client/Informers/ResourceInformer.cs:338                                 |
| Evariops.Kubernetes.Internal.JsonCodec.Deserialize               | 1,536 |   5.3 ms |   19.9 ms | ~2.3 ms   |   ~7.1 ms |  198.8 KiB |   3.07 MiB | src/Evariops.Kubernetes.Client/Internal/JsonCodec.cs:25                                          |
| Evariops.Kubernetes.KubernetesApi.WatchAsync                     |     0 |   9.4 ms |   17.5 ms | ~26.3 ms  |  ~27.6 ms |  691.4 KiB |   3.10 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.Watch.cs:30                                         |
| Evariops.Kubernetes.Models.V1ConfigMap.SimdJsonTryRead           | 1,500 |   1.7 ms |   15.9 ms | < 3.0 ms  |   ~5.3 ms |  199.2 KiB |   2.87 MiB | (generated) Evariops.Formats.SimdJson.SourceGen…s.Kubernetes.Models.V1ConfigMap.SimdJson.g.cs:18 |
| Evariops.Kubernetes.Models.V1ObjectMeta.SimdJsonTryRead          | 3,036 |   7.6 ms |   15.7 ms | ~4.8 ms   |   ~5.7 ms |   1.89 MiB |   4.68 MiB | (generated) Evariops.Formats.SimdJson.SourceGen….Kubernetes.Models.V1ObjectMeta.SimdJson.g.cs:18 |
| Evariops.Kubernetes.Models.V1ManagedFieldsEntry.SimdJsonTryRead  | 4,036 |   8.0 ms |    8.0 ms | ~871.9 µs | ~871.9 µs |   2.79 MiB |   2.79 MiB | (generated) Evariops.Formats.SimdJson.SourceGen…tes.Models.V1ManagedFieldsEntry.SimdJson.g.cs:18 |

## Types allocated (estimated from the runtime's sampling, all threads)

Bytes within about 1/√samples; objects rougher, as a type's objects differ in size (README.md, alloc-types.tsv).

| type                                                                                             | kind  | estimated bytes | estimated objects | samples |
|:-------------------------------------------------------------------------------------------------|:------|----------------:|------------------:|--------:|
| String                                                                                           | small |        4.36 MiB |            69,577 |  69,577 |
| UInt8[]                                                                                          | small |        2.00 MiB |            12,016 |  12,016 |
| Char[]                                                                                           | small |       819.6 KiB |             4,615 |   4,615 |
| System_Net_Http_System_Net_Http_Headers_HeaderEntry[]                                            | small |       756.4 KiB |             7,684 |   7,684 |
| Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1ObjectMeta                               | small |       725.2 KiB |             4,036 |   4,036 |
| System_Runtime_CompilerServices_AsyncTaskMethod…s_Kubernetes_KubernetesApi__SendCoreAsync_d__28> | small |       480.0 KiB |             1,536 |   1,536 |
| System_Runtime_CompilerServices_AsyncTaskMethod…riops_Kubernetes_KubernetesApi__SendAsync_d__27> | small |       396.0 KiB |             1,536 |   1,536 |
| Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1ManagedFieldsEntry                       | small |       346.8 KiB |             4,036 |   4,036 |
| System_Action                                                                                    | small |       332.3 KiB |             7,090 |   7,090 |
| System_Runtime_CompilerServices_AsyncHelpers_Ru…yncTask_1<System_Threading_Tasks_VoidTaskResult> | small |       314.9 KiB |             4,478 |   4,478 |

## Allocation sites: where each type is allocated, by line

| site                                                                                             | type                                                                                             | objects |     bytes |              places |
|:-------------------------------------------------------------------------------------------------|:-------------------------------------------------------------------------------------------------|--------:|----------:|--------------------:|
| System.String.CreateStringFromEncoding (String.cs:552)                                           | String                                                                                           |  59,270 |  3.09 MiB |   0 232 234 252 253 |
| System.Array.Resize (Array.cs:54)                                                                | UInt8[]                                                                                          |   4,036 |  1.08 MiB | 254 280 288 316 338 |
| System.Text.StringBuilder..ctor (StringBuilder.cs:165)                                           | Char[]                                                                                           |   3,073 | 624.1 KiB |   0 264 299 321 323 |
| System.Text.StringBuilder.ToString (StringBuilder.cs:324)                                        | String                                                                                           |   4,074 | 617.1 KiB |   0 126 264 298 299 |
| Evariops.Kubernetes.Models.V1ObjectMeta.SimdJso…Kubernetes.Models.V1ObjectMeta.SimdJson.g.cs:24) | Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1ObjectMeta                               |   3,036 | 545.5 KiB | 253 279 287 315 337 |
| System.Net.Http.Headers.HttpHeaders.GetValueRefOrAddDefault (HttpHeaders.cs:1542)                | System_Net_Http_System_Net_Http_Headers_HeaderEntry[]                                            |   6,147 | 528.3 KiB |   0 233 264 266 299 |
| System.Runtime.CompilerServices.AsyncTaskMethod…StateMachineBox (AsyncTaskMethodBuilderT.cs:259) | System_Runtime_CompilerServices_AsyncTaskMethod…s_Kubernetes_KubernetesApi__SendCoreAsync_d__28> |   1,536 | 480.0 KiB |     266 300 324 386 |
| Evariops.Kubernetes.Models.RawJson.TryReadJson (RawJson.cs:53)                                   | UInt8[]                                                                                          |   4,036 | 399.9 KiB | 254 280 288 316 338 |
| System.Runtime.CompilerServices.AsyncTaskMethod…StateMachineBox (AsyncTaskMethodBuilderT.cs:259) | System_Runtime_CompilerServices_AsyncTaskMethod…riops_Kubernetes_KubernetesApi__SendAsync_d__27> |   1,536 | 396.0 KiB |     264 299 321 323 |
| System.String.InternalSubString (String.Manipulation.cs:2558)                                    | String                                                                                           |   2,038 | 382.6 KiB |   0 233 259 266 300 |

## The budget: 77 methods only counted or muted, their time given to their callers

| method                                                | mode             | calls |
|:------------------------------------------------------|:-----------------|------:|
| Evariops.Kubernetes.Models.Rfc3339.TryParse           | counted          | 7,144 |
| Evariops.Kubernetes.Operators.StatusWriter.Contains   | counted          | 5,000 |
| Evariops.Kubernetes.Operators.StatusWriter.Mix        | counted          | 4,000 |
| Evariops.Kubernetes.Internal.RequestUri.AppendSegment | counted-at-sites | 3,072 |
| Evariops.Kubernetes.Models.V1ObjectMeta.SimdJsonRead3 | counted-at-sites | 3,036 |
| Evariops.Kubernetes.Models.V1ObjectMeta.SimdJsonWrite | counted          | 3,036 |
| Evariops.Kubernetes.Operators.StatusWriter.Hash       | counted          | 3,000 |
| Evariops.Kubernetes.Models.Rfc3339.TryFormat          | counted          | 2,144 |
| Evariops.Kubernetes.CustomResource.WriteJson          | counted          | 2,000 |
| Evariops.Kubernetes.Operators.EntityRuntime.Remember  | counted          | 2,000 |

