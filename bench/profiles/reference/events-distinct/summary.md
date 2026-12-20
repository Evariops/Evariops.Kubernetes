# Evariops.Kubernetes.Profiles: evprof summary

The trace's first page. README.md says what every file and column means; each `id` is a row of places.tsv (`evprof tree --root <id>`, `evprof method <name>`, `evprof callers <name>` dig in). Times are on a thread (work) or suspended (wait); CPU is sampled; bytes by place are exact, types allocated estimated.

## Run

- Evariops.Kubernetes.Profiles, pid 1380192, Native AOT, .NET 11.0.1, Bluefin x64, 32 processors.
- Trace taken at exit, exit code 0, after 182.1 ms.
- CPU: 371.0 ms (331.0 ms user, 40.0 ms system), 2.04 cores on average.
- CPU sampled: 296 samples weighing 358.2 ms of CPU (each sample its thread's CPU since its previous one); 277.3 ms in the program's places, 4.3 ms in (outside), 74.6 ms the profiler's work, 2.0 ms on threads the ledger never saw (runtime, GC, JIT, code not woven).
- Memory: 133.67 MiB allocated (runtime): 130.52 MiB posted to places (819.9 KiB of it outside framed code), 2.41 MiB the ledger's and its trace's own, 759.4 KiB unattributed (threads the ledger never saw: the runtime's, and those that never ran woven code); GC 7/0/2 (gen0/1/2), 12.6 ms paused; peak RSS 60.27 MiB.
- Ledger: clock exact (the processor's counter: lfence, rdtsc), its boundaries 0% of the program's time (limit 5.0%), its own threads 48.6 ms of CPU measured (13.1% of the process's), and 74.6 ms sampled on every thread while it worked for the profiler (the writing of the trace, the allocations' listener and wrappers too: the cost to take), 79 places, 1,797 methods, 0 counted, 0 muted.

## Warnings

- The profiler took 20 % of the process's CPU (cpu.cpu_ns_profiler: its threads, the trace's writings, and its allocation wrappers on the program's threads); exact allocation sites cost the most: --alloc-sites with a mean in bytes samples them.
- A short run, under a second: the ledger weighs its boundaries for about 20 ms at start-up and makes its first cut of the budget at 300 ms, a large part of a run this short; its own CPU (cpu_ns_profiler) weighs more than it would on a longer run.

## How far to trust these figures

- **Exact**: calls, bytes by place (the thread's own counter), `work` as time on a thread (blocked time included), waits of async methods.
- **Estimated**: CPU, from samples, about 95 % within: Evariops.Kubernetes.Operators.EventRecorder.WriteAsync 69.6 ms ± 27.0% (56 samples); Evariops.Kubernetes.Operators.EventRecorder.EventName 57.0 ms ± 28.6% (50 samples); Evariops.Kubernetes.Profiles.Scenarios.EventsAsync 50.3 ms ± 30.1% (45 samples). Fewer samples, wider: `~` marks under ten.
- **Not CPU**: `blocked` (work the samples cannot cover: a lock, a sleep, synchronous I/O); a thread the GC stopped counts as blocked too (12.6 ms of pauses in this run; `blocked` says how much of a place's they explain, about and at most, where it is a tenth or more: `places.tsv` `gc_pause_estimate_ns`, `gc_pause_bound_ns`).
- **What the profiler cost**: its own code (boundaries, clock) 8.3% of the CPU sampled, measured; with the code around them, slower once woven (calls no longer inlined, larger methods), likely 16.7% to 50.0% in all (2 to 6 times its own code: what a server lost, measured with and without evprof); its boundaries 0.0% of the program's time by its own estimate, which prices them as weighed alone and is low where much else is in flight; 20.1% of the CPU sampled in its own work; 1.8% of the bytes. Woven async methods' state machines carry 12 to 16 bytes more each (counted in their place's bytes). For the exact loss, measure the program without evprof under the same load.

## Allocations of 85,000 bytes or more

| type                                                                                             | estimated_bytes | estimated_objects |
|:-------------------------------------------------------------------------------------------------|----------------:|------------------:|
| String[]                                                                                         |        1.64 MiB |                 4 |
| System_Collections_Generic_Dictionary_2_Entry<E…iops_Kubernetes_Operators_EventRecorder_Entry>[] |        1.10 MiB |                 3 |

| id | place                                                  | site                                                                                    | type                                                                                             | objects |     bytes |
|---:|:-------------------------------------------------------|:----------------------------------------------------------------------------------------|:-------------------------------------------------------------------------------------------------|--------:|----------:|
|  4 | Evariops.Kubernetes.Profiles.Scenarios.EventsAsync @24 | System.Collections.Generic.Dictionary.Resize (Dictionary.cs:1255)                       | System_Collections_Generic_Dictionary_2_Entry<E…iops_Kubernetes_Operators_EventRecorder_Entry>[] |       3 |  1.10 MiB |
|  4 | Evariops.Kubernetes.Profiles.Scenarios.EventsAsync @24 | System.Buffers.SharedArrayPool.Rent (SharedArrayPool.cs:96)                             | String[]                                                                                         |       3 | 896.1 KiB |
|  4 | Evariops.Kubernetes.Profiles.Scenarios.EventsAsync @24 | System.Collections.Generic.SegmentedArrayBuilder.ToArray (SegmentedArrayBuilder.cs:244) | String[]                                                                                         |       1 | 781.3 KiB |

They go to the heap of large objects, collected with generation 2: 2 collections of generation 2 here. Sites from the allocation wrappers, by the size each allocation had.

## Where the time goes: places by own work

`share` is of the work of framed code, not of the run's wall time; `cpu` is estimated from samples: `< x` when none fell there (x the most that can hide under none), `~` under ten samples; `blocked` is the least of the work the samples cannot cover (about 95 %), empty where the sampling cannot tell it from CPU.

| id | place @call line ← caller                                                                        |   calls |     work | share | per call | cpu       | blocked                                 |     bytes |
|---:|:-------------------------------------------------------------------------------------------------|--------:|---------:|------:|---------:|:----------|:----------------------------------------|----------:|
| 18 | Evariops.Kubernetes.Operators.EventRecorder.Wri…iops.Kubernetes.Operators.EventRecorder.RunAsync |   5,463 |  94.3 ms | 27.0% |  17.3 µs | 69.6 ms   | ≥ 4.7 ms (GC pauses ~6.5 ms, ≤ 24.7 ms) |   6.6 KiB |
| 13 | Evariops.Kubernetes.Operators.EventRecorder.Eve…ariops.Kubernetes.Profiles.Scenarios.EventsAsync | 100,000 |  83.9 ms | 24.1% |   839 ns | 57.0 ms   | ≥ 9.6 ms                                | 72.47 MiB |
|  4 | Evariops.Kubernetes.Profiles.Scenarios.EventsAsync @24 ← Program.<Main>$                         |       1 |  56.4 ms | 16.2% |  56.4 ms | 50.3 ms   |                                         | 36.66 MiB |
|  5 | Evariops.Kubernetes.Operators.EventRecorder.Run…ariops.Kubernetes.Profiles.Scenarios.EventsAsync |       1 |  50.5 ms | 14.5% |  50.5 ms | 42.0 ms   |                                         |  27.4 KiB |
| 27 | Evariops.Kubernetes.Operators.EventRecorder.Mak…ariops.Kubernetes.Profiles.Scenarios.EventsAsync |   1,871 |  27.5 ms |  7.9% |  14.7 µs | 34.9 ms   |                                         |      24 B |
| 22 | Evariops.Kubernetes.KubernetesApi.CreateAsync @…es.Operators.EventRecorder.CreateOrContinueAsync |   5,463 |  11.5 ms |  3.3% |   2.1 µs | ~7.9 ms   |                                         | 11.18 MiB |
| 14 | Evariops.Kubernetes.Operators.EventRecorder.Enq…ariops.Kubernetes.Profiles.Scenarios.EventsAsync | 100,000 |   8.3 ms |  2.4% |    83 ns | ~5.0 ms   |                                         |   2.8 KiB |
| 25 | Evariops.Kubernetes.Models.Eventsv1Event.SimdJs… ← Evariops.Kubernetes.KubernetesApi.CreateAsync |   5,463 |   3.4 ms |  1.0% |   614 ns | ~2.7 ms   |                                         |  4.33 MiB |
| 47 | Evariops.Kubernetes.Internal.JsonCodec.Deserial… ← Evariops.Kubernetes.KubernetesApi.CreateAsync |       0 |   2.3 ms |  0.6% |          | < 3.6 ms  |                                         |       0 B |
| 23 | Evariops.Kubernetes.Models.Eventsv1Event.SimdJs… ← Evariops.Kubernetes.KubernetesApi.CreateAsync |   5,463 |   2.0 ms |  0.6% |   375 ns | ~1.0 ms   |                                         |   2.1 KiB |
| 20 | Evariops.Kubernetes.Operators.EventRecorder.Bui…es.Operators.EventRecorder.CreateOrContinueAsync |   5,463 |   1.9 ms |  0.5% |   342 ns | ~2.7 ms   |                                         |  2.38 MiB |
| 35 | Evariops.Kubernetes.KubernetesApi.CreateAsync @…es.Operators.EventRecorder.CreateOrContinueAsync |     504 |   1.8 ms |  0.5% |   3.6 µs | ~997.8 µs |                                         |  1.03 MiB |
| 49 | Evariops.Kubernetes.Internal.RequestUri.Of ← Evariops.Kubernetes.KubernetesApi.CreateAsync       |       0 | 991.9 µs |  0.3% |          | < 3.6 ms  |                                         |       0 B |
| 26 | Evariops.Kubernetes.Models.V1ObjectReference.Si….Kubernetes.Models.Eventsv1Event.SimdJsonTryRead |   5,463 | 867.3 µs |  0.2% |   159 ns | ~1.4 ms   |                                         | 939.0 KiB |
| 19 | Evariops.Kubernetes.Operators.EventRecorder.Cre…ps.Kubernetes.Operators.EventRecorder.WriteAsync |   5,463 | 619.6 µs |  0.2% |   113 ns | < 3.6 ms  |                                         |       0 B |
| 24 | Evariops.Kubernetes.Models.V1ObjectReference.Si…ps.Kubernetes.Models.Eventsv1Event.SimdJsonWrite |   5,463 | 543.4 µs |  0.2% |    99 ns | < 3.6 ms  |                                         |       0 B |
|  6 | Evariops.Kubernetes.Operators.EventRecorder.Tak…iops.Kubernetes.Operators.EventRecorder.RunAsync |   5,465 | 403.1 µs |  0.1% |    74 ns | < 3.6 ms  |                                         |       0 B |
| 48 | Evariops.Kubernetes.Models.Rfc3339.TryParse ← E….Kubernetes.Models.Eventsv1Event.SimdJsonTryRead |       0 | 331.6 µs |  0.1% |          | < 3.6 ms  |                                         |       0 B |
| 38 | Evariops.Kubernetes.Models.Eventsv1Event.SimdJs… ← Evariops.Kubernetes.KubernetesApi.CreateAsync |     504 | 326.7 µs |  0.1% |   648 ns | ~996.1 µs |                                         | 409.5 KiB |
| 17 | Evariops.Kubernetes.Operators.EventRecorder.Tak…iops.Kubernetes.Operators.EventRecorder.RunAsync |   5,463 | 248.8 µs |  0.1% |    46 ns | ~907.2 µs |                                         |       0 B |

## Where the CPU goes: places by sampled CPU

`share` is of all the CPU sampled, the profiler's and the threads the ledger never saw included.

| id | place @call line ← caller                                                                        |       cpu | share | samples |     work |   calls |
|---:|:-------------------------------------------------------------------------------------------------|----------:|------:|--------:|---------:|--------:|
| 18 | Evariops.Kubernetes.Operators.EventRecorder.Wri…iops.Kubernetes.Operators.EventRecorder.RunAsync |   69.6 ms | 19.4% |      56 |  94.3 ms |   5,463 |
| 13 | Evariops.Kubernetes.Operators.EventRecorder.Eve…ariops.Kubernetes.Profiles.Scenarios.EventsAsync |   57.0 ms | 15.9% |      50 |  83.9 ms | 100,000 |
|  4 | Evariops.Kubernetes.Profiles.Scenarios.EventsAsync @24 ← Program.<Main>$                         |   50.3 ms | 14.0% |      45 |  56.4 ms |       1 |
|  5 | Evariops.Kubernetes.Operators.EventRecorder.Run…ariops.Kubernetes.Profiles.Scenarios.EventsAsync |   42.0 ms | 11.7% |      28 |  50.5 ms |       1 |
| 27 | Evariops.Kubernetes.Operators.EventRecorder.Mak…ariops.Kubernetes.Profiles.Scenarios.EventsAsync |   34.9 ms |  9.7% |      27 |  27.5 ms |   1,871 |
| 22 | Evariops.Kubernetes.KubernetesApi.CreateAsync @…es.Operators.EventRecorder.CreateOrContinueAsync |   ~7.9 ms |  2.2% |       6 |  11.5 ms |   5,463 |
| 14 | Evariops.Kubernetes.Operators.EventRecorder.Enq…ariops.Kubernetes.Profiles.Scenarios.EventsAsync |   ~5.0 ms |  1.4% |       5 |   8.3 ms | 100,000 |
|  0 | (outside)                                                                                        |   ~4.3 ms |  1.2% |       6 |  11.1 ms |       0 |
| 20 | Evariops.Kubernetes.Operators.EventRecorder.Bui…es.Operators.EventRecorder.CreateOrContinueAsync |   ~2.7 ms |  0.8% |       2 |   1.9 ms |   5,463 |
| 25 | Evariops.Kubernetes.Models.Eventsv1Event.SimdJs… ← Evariops.Kubernetes.KubernetesApi.CreateAsync |   ~2.7 ms |  0.7% |       2 |   3.4 ms |   5,463 |
| 26 | Evariops.Kubernetes.Models.V1ObjectReference.Si….Kubernetes.Models.Eventsv1Event.SimdJsonTryRead |   ~1.4 ms |  0.4% |       1 | 867.3 µs |   5,463 |
| 23 | Evariops.Kubernetes.Models.Eventsv1Event.SimdJs… ← Evariops.Kubernetes.KubernetesApi.CreateAsync |   ~1.0 ms |  0.3% |       1 |   2.0 ms |   5,463 |
| 35 | Evariops.Kubernetes.KubernetesApi.CreateAsync @…es.Operators.EventRecorder.CreateOrContinueAsync | ~997.8 µs |  0.3% |       1 |   1.8 ms |     504 |
| 38 | Evariops.Kubernetes.Models.Eventsv1Event.SimdJs… ← Evariops.Kubernetes.KubernetesApi.CreateAsync | ~996.1 µs |  0.3% |       1 | 326.7 µs |     504 |
| 17 | Evariops.Kubernetes.Operators.EventRecorder.Tak…iops.Kubernetes.Operators.EventRecorder.RunAsync | ~907.2 µs |  0.3% |       1 | 248.8 µs |   5,463 |

## Where memory is allocated: places by bytes

| id | place @call line ← caller                                                                        |     bytes | share |   calls |  per call |
|---:|:-------------------------------------------------------------------------------------------------|----------:|------:|--------:|----------:|
| 13 | Evariops.Kubernetes.Operators.EventRecorder.Eve…ariops.Kubernetes.Profiles.Scenarios.EventsAsync | 72.47 MiB | 55.5% | 100,000 |     760 B |
|  4 | Evariops.Kubernetes.Profiles.Scenarios.EventsAsync @24 ← Program.<Main>$                         | 36.66 MiB | 28.1% |       1 | 36.66 MiB |
| 22 | Evariops.Kubernetes.KubernetesApi.CreateAsync @…es.Operators.EventRecorder.CreateOrContinueAsync | 11.18 MiB |  8.6% |   5,463 |   2.1 KiB |
| 25 | Evariops.Kubernetes.Models.Eventsv1Event.SimdJs… ← Evariops.Kubernetes.KubernetesApi.CreateAsync |  4.33 MiB |  3.3% |   5,463 |     832 B |
| 20 | Evariops.Kubernetes.Operators.EventRecorder.Bui…es.Operators.EventRecorder.CreateOrContinueAsync |  2.38 MiB |  1.8% |   5,463 |     456 B |
| 35 | Evariops.Kubernetes.KubernetesApi.CreateAsync @…es.Operators.EventRecorder.CreateOrContinueAsync |  1.03 MiB |  0.8% |     504 |   2.1 KiB |
| 26 | Evariops.Kubernetes.Models.V1ObjectReference.Si….Kubernetes.Models.Eventsv1Event.SimdJsonTryRead | 939.0 KiB |  0.7% |   5,463 |     176 B |
|  0 | (outside)                                                                                        | 819.9 KiB |  0.6% |       0 |           |
| 38 | Evariops.Kubernetes.Models.Eventsv1Event.SimdJs… ← Evariops.Kubernetes.KubernetesApi.CreateAsync | 409.5 KiB |  0.3% |     504 |     832 B |
| 34 | Evariops.Kubernetes.Operators.EventRecorder.Bui…es.Operators.EventRecorder.CreateOrContinueAsync | 224.4 KiB |  0.2% |     504 |     456 B |
| 39 | Evariops.Kubernetes.Models.V1ObjectReference.Si….Kubernetes.Models.Eventsv1Event.SimdJsonTryRead |  86.6 KiB |  0.1% |     504 |     176 B |
|  5 | Evariops.Kubernetes.Operators.EventRecorder.Run…ariops.Kubernetes.Profiles.Scenarios.EventsAsync |  27.4 KiB |  0.0% |       1 |  27.4 KiB |
| 18 | Evariops.Kubernetes.Operators.EventRecorder.Wri…iops.Kubernetes.Operators.EventRecorder.RunAsync |   6.6 KiB |  0.0% |   5,463 |       1 B |
|  3 | Program.<Main>$                                                                                  |   4.8 KiB |  0.0% |       1 |   4.8 KiB |
|  8 | Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRea…ariops.Kubernetes.Profiles.Scenarios.EventsAsync |   2.9 KiB |  0.0% |       1 |   2.9 KiB |

## Where it waits: places by own wait (suspended at an await)

| id | place @call line ← caller                                                                        | own wait | per call of the caller |
|---:|:-------------------------------------------------------------------------------------------------|---------:|-----------------------:|
| 15 | Evariops.Kubernetes.Operators.EventRecorder.Wai…ops.Kubernetes.Operators.EventRecorder.WaitAsync |   9.1 ms |                 4.5 ms |
| 21 | Evariops.Kubernetes.Profiles.Scenarios.EventsAs…ariops.Kubernetes.Profiles.Scenarios.EventsAsync | 238.3 µs |               238.3 µs |
| 44 | Evariops.Kubernetes.Profiles.Scenarios.EventsAs…ariops.Kubernetes.Profiles.Scenarios.EventsAsync |   4.1 µs |                 4.1 µs |

## Methods, all their places summed, by work with what they call

| method                                                            |   calls | own work | tree work | cpu       | tree cpu  |     bytes | tree bytes | source                                                                                           |
|:------------------------------------------------------------------|--------:|---------:|----------:|:----------|:----------|----------:|-----------:|:-------------------------------------------------------------------------------------------------|
| Program.<Main>$                                                   |       1 |  30.1 µs |  348.9 ms | < 3.6 ms  | 277.3 ms  |   4.8 KiB | 129.72 MiB | bench/profiles/Program.cs:13                                                                     |
| Evariops.Kubernetes.Profiles.Scenarios.EventsAsync                |       1 |  56.4 ms |  348.9 ms | 50.3 ms   | 277.3 ms  | 36.66 MiB | 129.71 MiB | bench/profiles/Program.cs:190                                                                    |
| Evariops.Kubernetes.Operators.EventRecorder.RunAsync              |       1 |  50.5 ms |  170.0 ms | 42.0 ms   | 128.2 ms  |  27.4 KiB |  18.84 MiB | src/Evariops.Kubernetes/Operators/EventRecorder.cs:221                                           |
| Evariops.Kubernetes.Operators.EventRecorder.WriteAsync            |   5,967 |  94.4 ms |  121.4 ms | 69.6 ms   | 87.2 ms   |   6.6 KiB |  20.55 MiB | src/Evariops.Kubernetes/Operators/EventRecorder.cs:488                                           |
| Evariops.Kubernetes.Operators.EventRecorder.EventName             | 100,000 |  83.9 ms |   83.9 ms | 57.0 ms   | 57.0 ms   | 72.47 MiB |  72.47 MiB | src/Evariops.Kubernetes/Operators/EventRecorder.cs:646                                           |
| Evariops.Kubernetes.Operators.EventRecorder.MakeRoom              |   1,871 |  27.5 ms |   27.5 ms | 34.9 ms   | 34.9 ms   |      24 B |       24 B | src/Evariops.Kubernetes/Operators/EventRecorder.cs:390                                           |
| Evariops.Kubernetes.Operators.EventRecorder.CreateOrContinueAsync |   5,967 | 674.5 µs |   27.0 ms | < 3.6 ms  | 17.7 ms   |       0 B |  20.54 MiB | src/Evariops.Kubernetes/Operators/EventRecorder.cs:543                                           |
| Evariops.Kubernetes.KubernetesApi.CreateAsync                     |   5,967 |  13.3 ms |   24.4 ms | ~8.9 ms   | 14.9 ms   | 12.21 MiB |  17.95 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.Verbs.cs:225                                        |
| Evariops.Kubernetes.Operators.EventRecorder.Enqueue               | 100,000 |   8.3 ms |    8.3 ms | ~5.0 ms   | ~5.0 ms   |   2.8 KiB |    2.8 KiB | src/Evariops.Kubernetes/Operators/EventRecorder.cs:320                                           |
| Evariops.Kubernetes.Models.Eventsv1Event.SimdJsonTryRead          |   5,967 |   3.7 ms |    4.9 ms | ~3.7 ms   | ~5.1 ms   |  4.73 MiB |   5.74 MiB | (generated) Evariops.Formats.SimdJson.SourceGen…Kubernetes.Models.Eventsv1Event.SimdJson.g.cs:18 |
| Evariops.Kubernetes.Models.Eventsv1Event.SimdJsonWrite            |   5,967 |   2.2 ms |    2.8 ms | ~1.0 ms   | ~1.0 ms   |   2.1 KiB |    2.1 KiB | (generated) Evariops.Formats.SimdJson.SourceGen…ubernetes.Models.Eventsv1Event.SimdJson.g.cs:238 |
| Evariops.Kubernetes.Operators.EventRecorder.FlushAsync            |       2 |  54.6 µs |    2.7 ms | < 3.6 ms  | ~2.0 ms   |       0 B |   1.74 MiB | src/Evariops.Kubernetes/Operators/EventRecorder.cs:272                                           |
| Evariops.Kubernetes.Internal.JsonCodec.Deserialize                |   5,967 |   2.3 ms |    2.3 ms | < 3.6 ms  | < 3.6 ms  |       0 B |        0 B | src/Evariops.Kubernetes.Client/Internal/JsonCodec.cs:25                                          |
| Evariops.Kubernetes.Operators.EventRecorder.Build                 |   5,967 |   2.0 ms |    2.0 ms | ~2.7 ms   | ~2.7 ms   |  2.59 MiB |   2.59 MiB | src/Evariops.Kubernetes/Operators/EventRecorder.cs:598                                           |
| Evariops.Kubernetes.Internal.RequestUri.Of                        |   5,967 | 991.9 µs |  991.9 µs | < 3.6 ms  | < 3.6 ms  |       0 B |        0 B | src/Evariops.Kubernetes.Client/Internal/RequestUri.cs:10                                         |
| Evariops.Kubernetes.Models.V1ObjectReference.SimdJsonTryRead      |   5,967 | 939.3 µs |  939.3 µs | ~1.4 ms   | ~1.4 ms   |  1.00 MiB |   1.00 MiB | (generated) Evariops.Formats.SimdJson.SourceGen…rnetes.Models.V1ObjectReference.SimdJson.g.cs:18 |
| Evariops.Kubernetes.Models.V1ObjectReference.SimdJsonWrite        |   5,967 | 588.1 µs |  588.1 µs | < 3.6 ms  | < 3.6 ms  |       0 B |        0 B | (generated) Evariops.Formats.SimdJson.SourceGen…netes.Models.V1ObjectReference.SimdJson.g.cs:130 |
| Evariops.Kubernetes.Operators.EventRecorder.Take                  |   5,971 | 438.6 µs |  438.7 µs | < 3.6 ms  | < 3.6 ms  |       0 B |        0 B | src/Evariops.Kubernetes/Operators/EventRecorder.cs:341                                           |
| Evariops.Kubernetes.Models.Rfc3339.TryParse                       |   5,969 | 331.6 µs |  331.6 µs | < 3.6 ms  | < 3.6 ms  |       0 B |        0 B | src/Evariops.Kubernetes.Client/Models/Rfc3339.cs:17                                              |
| Evariops.Kubernetes.Operators.EventRecorder.TakeToken             |   5,463 | 248.8 µs |  248.8 µs | ~907.2 µs | ~907.2 µs |       0 B |        0 B | src/Evariops.Kubernetes/Operators/EventRecorder.cs:471                                           |

## Hot paths: the places that burn the most CPU (ten samples or more), from the root

1. `18` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.EventsAsync @24 > Evariops.Kubernetes.Operators.EventRecorder.RunAsync @199 > Evariops.Kubernetes.Operators.EventRecorder.WriteAsync @252: 69.6 ms CPU, 94.3 ms work
2. `13` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.EventsAsync @24 > Evariops.Kubernetes.Operators.EventRecorder.EventName @205: 57.0 ms CPU, 83.9 ms work
3. `4` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.EventsAsync @24: 50.3 ms CPU, 56.4 ms work
4. `5` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.EventsAsync @24 > Evariops.Kubernetes.Operators.EventRecorder.RunAsync @199: 42.0 ms CPU, 50.5 ms work
5. `27` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.EventsAsync @24 > Evariops.Kubernetes.Operators.EventRecorder.MakeRoom @205: 34.9 ms CPU, 27.5 ms work

## Types allocated (estimated from the runtime's sampling, all threads)

Bytes within about 1/√samples; objects rougher, as a type's objects differ in size (README.md, alloc-types.tsv).

| type                                                                                             | kind  | estimated bytes | estimated objects | samples |
|:-------------------------------------------------------------------------------------------------|:------|----------------:|------------------:|--------:|
| String                                                                                           | small |       50.23 MiB |           700,945 | 700,945 |
| Evariops_Kubernetes_Evariops_Kubernetes_Operators_EventRecorder_Entry                            | small |       21.36 MiB |           100,000 | 100,000 |
| Char[]                                                                                           | small |       13.01 MiB |           211,943 | 211,943 |
| UInt8[]                                                                                          | small |       12.23 MiB |           100,319 | 100,319 |
| System_Text_StringBuilder                                                                        | small |        9.70 MiB |           211,934 | 211,934 |
| System_Collections_System_Collections_Generic_L…ariops_Kubernetes_Operators_EventRecorder_Entry> | small |        4.58 MiB |           100,000 | 100,000 |
| String[]                                                                                         | small |        3.18 MiB |           100,044 | 100,044 |
| Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_Eventsv1Event                              | small |        2.28 MiB |            11,934 |  11,934 |
| Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1ObjectMeta                               | small |        2.09 MiB |            11,935 |  11,935 |
| String[]                                                                                         | large |        1.64 MiB |                 4 |       4 |

## Allocation sites: where each type is allocated, by line

| site                                                                                             | type                                                                                             | objects |     bytes |   places |
|:-------------------------------------------------------------------------------------------------|:-------------------------------------------------------------------------------------------------|--------:|----------:|---------:|
| System.String.JoinCore (String.Manipulation.cs:1089)                                             | String                                                                                           | 100,000 | 22.12 MiB |       13 |
| Evariops.Kubernetes.Operators.EventRecorder.Rec…riops.Kubernetes/Operators/EventRecorder.cs:200) | Evariops_Kubernetes_Evariops_Kubernetes_Operators_EventRecorder_Entry                            | 100,000 | 21.36 MiB |        4 |
| System.Text.StringBuilder..ctor (StringBuilder.cs:165)                                           | Char[]                                                                                           | 211,934 | 13.00 MiB | 13 22 35 |
| System.Text.Encoding.GetBytes (Encoding.cs:626)                                                  | UInt8[]                                                                                          | 100,006 | 12.21 MiB |  13 22 4 |
| System.Text.StringBuilder.ToString (StringBuilder.cs:324)                                        | String                                                                                           | 211,934 | 11.42 MiB | 13 22 35 |
| System.String.Create (String.cs:347)                                                             | String                                                                                           | 100,000 |  5.34 MiB |       13 |
| System.String.Concat (String.Manipulation.cs:218)                                                | String                                                                                           | 101,836 |  4.84 MiB |  -1 23 4 |
| Evariops.Kubernetes.Operators.EventRecorder.Eve…riops.Kubernetes/Operators/EventRecorder.cs:652) | System_Text_StringBuilder                                                                        | 100,000 |  4.58 MiB |       13 |
| Evariops.Kubernetes.Operators.EventRecorder.Eve…riops.Kubernetes/Operators/EventRecorder.cs:653) | System_Text_StringBuilder                                                                        | 100,000 |  4.58 MiB |       13 |
| Evariops.Kubernetes.Operators.EventRecorder.Rec…riops.Kubernetes/Operators/EventRecorder.cs:200) | System_Collections_System_Collections_Generic_L…ariops_Kubernetes_Operators_EventRecorder_Entry> | 100,000 |  4.58 MiB |        4 |

## The budget: 29 methods only counted or muted, their time given to their callers

| method                                                      | mode             |   calls |
|:------------------------------------------------------------|:-----------------|--------:|
| Evariops.Kubernetes.Operators.EventRecorder.Truncate        | counted-at-sites | 300,001 |
| Evariops.Kubernetes.Operators.EventRecorder.Schedule        | counted-at-sites | 105,967 |
| Evariops.Kubernetes.Operators.EventRecorder+EventKey.Equals | counted          |  95,904 |
| Evariops.Kubernetes.Models.Rfc3339.TryParse                 | counted          |   5,969 |
| Evariops.Kubernetes.Internal.JsonCodec.Deserialize          | counted          |   5,967 |
| Evariops.Kubernetes.Internal.RequestUri.AppendSegment       | counted-at-sites |   5,967 |
| Evariops.Kubernetes.Internal.RequestUri.Of                  | counted-at-sites |   5,967 |
| Evariops.Kubernetes.KubernetesApi.AddHeaders                | counted-at-sites |   5,967 |
| Evariops.Kubernetes.KubernetesApi.AuthorizeAsync            | async-counted    |   5,967 |
| Evariops.Kubernetes.KubernetesApi.ReadAsync                 | async-counted    |   5,967 |

