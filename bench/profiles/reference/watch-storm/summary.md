# Evariops.Kubernetes.Profiles: evprof summary

The trace's first page. README.md says what every file and column means; each `id` is a row of places.tsv (`evprof tree --root <id>`, `evprof method <name>`, `evprof callers <name>` dig in). Times are on a thread (work) or suspended (wait); CPU is sampled; bytes by place are exact, types allocated estimated.

## Run

- Evariops.Kubernetes.Profiles, pid 1378678, Native AOT, .NET 11.0.1, Bluefin x64, 32 processors.
- Trace taken at exit, exit code 0, after 1.46 s.
- CPU: 1.63 s (1.49 s user, 140.2 ms system), 1.12 cores on average.
- CPU sampled: 1,549 samples weighing 1.61 s of CPU (each sample its thread's CPU since its previous one); 1.07 s in the program's places, 0 ns in (outside), 267.3 ms the profiler's work, 276.2 ms on threads the ledger never saw (runtime, GC, JIT, code not woven).
- Memory: 763.16 MiB allocated (runtime): 758.65 MiB posted to places (851.3 KiB of it outside framed code), 3.51 MiB the ledger's and its trace's own, 1013.5 KiB unattributed (threads the ledger never saw: the runtime's, and those that never ran woven code); GC 6/40/20 (gen0/1/2), 471.9 ms paused; peak RSS 157.07 MiB.
- Ledger: clock exact (the processor's counter: lfence, rdtsc), its boundaries 1.8% of the program's time (limit 5.0%), its own threads 59.0 ms of CPU measured (3.6% of the process's), and 267.3 ms sampled on every thread while it worked for the profiler (the writing of the trace, the allocations' listener and wrappers too: the cost to take), 115 places, 1,797 methods, 72 counted, 9 muted.

## Warnings

- The profiler took 16 % of the process's CPU (cpu.cpu_ns_profiler: its threads, the trace's writings, and its allocation wrappers on the program's threads); exact allocation sites cost the most: --alloc-sites with a mean in bytes samples them.
- 9 methods were muted by the budget: their calls are not counted, and their time and bytes are their caller's (mode muted in methods.tsv).
- 72 methods were only counted to hold the cost limit: their calls are exact; their time is observed (observed > 0) or their caller's, and their bytes are their caller's.

## How far to trust these figures

- **Exact**: calls, bytes by place (the thread's own counter), `work` as time on a thread (blocked time included), waits of async methods.
- **Estimated**: CPU, from samples, about 95 % within: Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRead 773.8 ms ± 7.3% (759 samples); Evariops.Kubernetes.ResourceInformer`1.WatchAsync 140.0 ms ± 17.1% (137 samples); Evariops.Kubernetes.KubernetesApi.WatchAsync 117.9 ms ± 18.8% (114 samples). Fewer samples, wider: `~` marks under ten.
- **Not CPU**: `blocked` (work the samples cannot cover: a lock, a sleep, synchronous I/O); a thread the GC stopped counts as blocked too (471.9 ms of pauses in this run; `blocked` says how much of a place's they explain, about and at most, where it is a tenth or more: `places.tsv` `gc_pause_estimate_ns`, `gc_pause_bound_ns`).
- **What the profiler cost**: its own code (boundaries, clock) 2.7% of the CPU sampled, measured; with the code around them, slower once woven (calls no longer inlined, larger methods), likely 5.5% to 16.5% in all (2 to 6 times its own code: what a server lost, measured with and without evprof); its boundaries 1.8% of the program's time by its own estimate, which prices them as weighed alone and is low where much else is in flight; 16.4% of the CPU sampled in its own work; 0.5% of the bytes. Woven async methods' state machines carry 12 to 16 bytes more each (counted in their place's bytes). For the exact loss, measure the program without evprof under the same load.

## Allocations of 85,000 bytes or more

| type                                                                                             | estimated_bytes | estimated_objects |
|:-------------------------------------------------------------------------------------------------|----------------:|------------------:|
| System_Collections_Generic_Dictionary_2_Entry<E…ent_Evariops_Kubernetes_ResourceKey__String[]>[] |       937.2 KiB |                 3 |
| System_Collections_Concurrent_ConcurrentDiction…netes_Client_Evariops_Kubernetes_Models_V1Pod>[] |       420.9 KiB |                 2 |

| id | place                                           | site                                                                                        | type                                                                                             | objects |     bytes |
|---:|:------------------------------------------------|:--------------------------------------------------------------------------------------------|:-------------------------------------------------------------------------------------------------|--------:|----------:|
| 18 | Evariops.Kubernetes.ResourceInformer.WatchAsync | System.Collections.Generic.Dictionary.Resize (Dictionary.cs:1255)                           | System_Collections_Generic_Dictionary_2_Entry<E…ent_Evariops_Kubernetes_ResourceKey__String[]>[] |       3 | 937.2 KiB |
| 18 | Evariops.Kubernetes.ResourceInformer.WatchAsync | System.Collections.Concurrent.ConcurrentDictionary.GrowTable (ConcurrentDictionary.cs:2006) | System_Collections_Concurrent_ConcurrentDiction…netes_Client_Evariops_Kubernetes_Models_V1Pod>[] |       2 | 420.9 KiB |

They go to the heap of large objects, collected with generation 2: 20 collections of generation 2 here. Sites from the allocation wrappers, by the size each allocation had.

## Where the time goes: places by own work

`share` is of the work of framed code, not of the run's wall time; `cpu` is estimated from samples: `< x` when none fell there (x the most that can hide under none), `~` under ten samples; `blocked` is the least of the work the samples cannot cover (about 95 %), empty where the sampling cannot tell it from CPU.

| id | place @call line ← caller                                                                        |   calls |     work | share | per call | cpu      | blocked                                     |      bytes |
|---:|:-------------------------------------------------------------------------------------------------|--------:|---------:|------:|---------:|:---------|:--------------------------------------------|-----------:|
| 21 | Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRead ← Evariops.Kubernetes.KubernetesApi.WatchAsync  | 200,000 | 379.3 ms | 26.2% |   1.9 µs | 773.8 ms |                                             | 637.05 MiB |
| 40 | Evariops.Kubernetes.Models.V1ResourceRequiremen…es.Models.V1ResourceRequirements.SimdJsonTryRead |       0 | 148.2 ms | 10.2% |          | < 3.1 ms | ≥ 145.1 ms (GC pauses ~48.1 ms, ≤ 148.2 ms) |        0 B |
| 19 | Evariops.Kubernetes.KubernetesApi.WatchAsync ← Evariops.Kubernetes.ResourceInformer.WatchAsync   |       1 | 127.8 ms |  8.8% | 127.8 ms | 117.9 ms |                                             |  156.1 KiB |
| 33 | Evariops.Kubernetes.Models.V1OwnerReference.Sim…Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRead |       0 |  96.8 ms |  6.7% |          | < 3.1 ms | ≥ 93.7 ms (GC pauses ~31.4 ms, ≤ 96.8 ms)   |        0 B |
| 41 | Evariops.Kubernetes.Models.V1PodStatus.SimdJson…Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRead |       0 |  86.6 ms |  6.0% |          | < 3.1 ms | ≥ 83.4 ms (GC pauses ~28.1 ms, ≤ 86.6 ms)   |        0 B |
| 34 | Evariops.Kubernetes.Models.V1PodSpec.SimdJsonTr…Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRead |       0 |  86.5 ms |  6.0% |          | < 3.1 ms | ≥ 83.4 ms (GC pauses ~28.0 ms, ≤ 86.5 ms)   |        0 B |
| 50 | Evariops.Kubernetes.Models.V1Container.SimdJson…ariops.Kubernetes.Models.V1PodSpec.SimdJsonRead4 |       0 |  68.5 ms |  4.7% |          | < 3.1 ms | ≥ 65.3 ms (GC pauses ~22.2 ms, ≤ 68.5 ms)   |        0 B |
| 52 | Evariops.Kubernetes.ResourceInformer.Upsert ← Evariops.Kubernetes.ResourceInformer.Apply         |       0 |  63.8 ms |  4.4% |          | < 3.1 ms | ≥ 60.7 ms (GC pauses ~20.7 ms, ≤ 63.8 ms)   |        0 B |
| 61 | Evariops.Kubernetes.Models.V1PodCondition.SimdJ…iops.Kubernetes.Models.V1PodStatus.SimdJsonRead3 |       0 |  57.7 ms |  4.0% |          | < 3.1 ms | ≥ 54.6 ms (GC pauses ~18.7 ms, ≤ 57.7 ms)   |        0 B |
| 67 | Evariops.Kubernetes.Models.ResourceQuantity.Try…etes.Models.V1ResourceRequirements.SimdJsonRead1 |       0 |  49.2 ms |  3.4% |          | < 3.1 ms | ≥ 46.0 ms (GC pauses ~15.9 ms, ≤ 49.2 ms)   |        0 B |
| 55 | Evariops.Kubernetes.Models.V1ContainerPort.Simd…iops.Kubernetes.Models.V1Container.SimdJsonRead3 |       0 |  30.3 ms |  2.1% |          | < 3.1 ms | ≥ 27.1 ms (GC pauses ~9.8 ms, ≤ 30.3 ms)    |        0 B |
| 18 | Evariops.Kubernetes.ResourceInformer.WatchAsync ← Evariops.Kubernetes.ResourceInformer.RunAsync  |       1 |  27.6 ms |  1.9% |  27.6 ms | 140.0 ms |                                             |   4.31 MiB |
|  4 | Evariops.Kubernetes.Profiles.Scenarios.WatchStormAsync @16 ← Program.<Main>$                     |       1 |  23.9 ms |  1.6% |  23.9 ms | 22.8 ms  |                                             | 116.26 MiB |
| 44 | Evariops.Kubernetes.Models.ResourceQuantity.Try…iops.Kubernetes.Models.ResourceQuantity.TryParse |       0 |  23.2 ms |  1.6% |          | < 3.1 ms | ≥ 20.0 ms (GC pauses ~7.5 ms, ≤ 23.2 ms)    |        0 B |
| 56 | Evariops.Kubernetes.Models.V1PodStatus.SimdJson…ps.Kubernetes.Models.V1PodStatus.SimdJsonTryRead |       0 |  20.7 ms |  1.4% |          | < 3.1 ms | ≥ 17.6 ms (GC pauses ~6.7 ms, ≤ 20.7 ms)    |        0 B |
| 70 | Evariops.Kubernetes.Internal.ResourceIndex.Same…variops.Kubernetes.Internal.ResourceIndex.Update |       0 |  18.6 ms |  1.3% |          | < 3.1 ms | ≥ 15.5 ms (GC pauses ~6.0 ms, ≤ 18.6 ms)    |        0 B |
| 64 | Evariops.Kubernetes.Models.V1Container.SimdJson…ps.Kubernetes.Models.V1Container.SimdJsonTryRead |       0 |  18.3 ms |  1.3% |          | < 3.1 ms | ≥ 15.2 ms (GC pauses ~5.9 ms, ≤ 18.3 ms)    |        0 B |
| 72 | Evariops.Kubernetes.Models.V1ResourceRequiremen…ps.Kubernetes.Models.V1Container.SimdJsonTryRead |       0 |  18.2 ms |  1.3% |          | < 3.1 ms | ≥ 15.1 ms (GC pauses ~5.9 ms, ≤ 18.2 ms)    |        0 B |
| 49 | Evariops.Kubernetes.Models.V1PodSpec.SimdJsonRe…iops.Kubernetes.Models.V1PodSpec.SimdJsonTryRead |       0 |  17.7 ms |  1.2% |          | < 3.1 ms | ≥ 14.6 ms (GC pauses ~5.7 ms, ≤ 17.7 ms)    |        0 B |
| 47 | Evariops.Kubernetes.Internal.ResourceIndex.Upda…ariops.Kubernetes.ResourceInformer.UpdateIndexes |       0 |  16.5 ms |  1.1% |          | < 3.1 ms | ≥ 13.4 ms (GC pauses ~5.3 ms, ≤ 16.5 ms)    |        0 B |

## Where the CPU goes: places by sampled CPU

`share` is of all the CPU sampled, the profiler's and the threads the ledger never saw included.

| id | place @call line ← caller                                                                        |      cpu | share | samples |     work |   calls |
|---:|:-------------------------------------------------------------------------------------------------|---------:|------:|--------:|---------:|--------:|
| 21 | Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRead ← Evariops.Kubernetes.KubernetesApi.WatchAsync  | 773.8 ms | 48.1% |     759 | 379.3 ms | 200,000 |
| 18 | Evariops.Kubernetes.ResourceInformer.WatchAsync ← Evariops.Kubernetes.ResourceInformer.RunAsync  | 140.0 ms |  8.7% |     137 |  27.6 ms |       1 |
| 19 | Evariops.Kubernetes.KubernetesApi.WatchAsync ← Evariops.Kubernetes.ResourceInformer.WatchAsync   | 117.9 ms |  7.3% |     114 | 127.8 ms |       1 |
|  4 | Evariops.Kubernetes.Profiles.Scenarios.WatchStormAsync @16 ← Program.<Main>$                     |  22.8 ms |  1.4% |      19 |  23.9 ms |       1 |
| 20 | Evariops.Kubernetes.Profiles.WatchStormHandler+…d ← Evariops.Kubernetes.KubernetesApi.WatchAsync |  ~6.9 ms |  0.4% |       7 |   6.5 ms |   2,486 |
| 11 | (handed off) ← Evariops.Kubernetes.KubernetesApi.Informer                                        |  ~4.0 ms |  0.2% |       4 |   3.9 ms |       0 |
|  3 | Program.<Main>$                                                                                  |  ~1.0 ms |  0.1% |       1 |  40.5 µs |       1 |

## Where memory is allocated: places by bytes

| id | place @call line ← caller                                                                        |      bytes | share |   calls |   per call |
|---:|:-------------------------------------------------------------------------------------------------|-----------:|------:|--------:|-----------:|
| 21 | Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRead ← Evariops.Kubernetes.KubernetesApi.WatchAsync  | 637.05 MiB | 84.0% | 200,000 |    3.3 KiB |
|  4 | Evariops.Kubernetes.Profiles.Scenarios.WatchStormAsync @16 ← Program.<Main>$                     | 116.26 MiB | 15.3% |       1 | 116.26 MiB |
| 18 | Evariops.Kubernetes.ResourceInformer.WatchAsync ← Evariops.Kubernetes.ResourceInformer.RunAsync  |   4.31 MiB |  0.6% |       1 |   4.31 MiB |
|  0 | (outside)                                                                                        |  851.3 KiB |  0.1% |       0 |            |
| 19 | Evariops.Kubernetes.KubernetesApi.WatchAsync ← Evariops.Kubernetes.ResourceInformer.WatchAsync   |  156.1 KiB |  0.0% |       1 |  156.1 KiB |
| 15 | Evariops.Kubernetes.KubernetesApi.ListPageAsync…← Evariops.Kubernetes.KubernetesApi.ListAllAsync |   35.5 KiB |  0.0% |       1 |   35.5 KiB |
|  8 | Evariops.Kubernetes.KubernetesApi.Informer @102…ps.Kubernetes.Profiles.Scenarios.WatchStormAsync |    8.5 KiB |  0.0% |       1 |    8.5 KiB |
|  3 | Program.<Main>$                                                                                  |    4.6 KiB |  0.0% |       1 |    4.6 KiB |
|  9 | Evariops.Kubernetes.ResourceInformer.AddIndex @…ps.Kubernetes.Profiles.Scenarios.WatchStormAsync |      480 B |  0.0% |       1 |      480 B |
| 26 | Evariops.Kubernetes.ResourceInformer.StopAsync …variops.Kubernetes.ResourceInformer.DisposeAsync |      344 B |  0.0% |       1 |      344 B |
| 16 | Evariops.Kubernetes.KubernetesList.TryReadJson … Evariops.Kubernetes.KubernetesApi.ListPageAsync |      240 B |  0.0% |       1 |      240 B |
| 10 | Evariops.Kubernetes.ResourceInformer.Subscribe …ps.Kubernetes.Profiles.Scenarios.WatchStormAsync |      144 B |  0.0% |       1 |      144 B |
| 14 | Evariops.Kubernetes.KubernetesApi.ListAllAsync …← Evariops.Kubernetes.ResourceInformer.ListAsync |      144 B |  0.0% |       1 |      144 B |
| 25 | Evariops.Kubernetes.ResourceInformer.DisposeAsy…ps.Kubernetes.Profiles.Scenarios.WatchStormAsync |      120 B |  0.0% |       1 |      120 B |
| 13 | Evariops.Kubernetes.ResourceInformer.ListAsync ← Evariops.Kubernetes.ResourceInformer.RunAsync   |      112 B |  0.0% |       1 |      112 B |

## Where it waits: places by own wait (suspended at an await)

| id | place @call line ← caller                                                                        | own wait | per call of the caller |
|---:|:-------------------------------------------------------------------------------------------------|---------:|-----------------------:|
| 24 | Evariops.Kubernetes.Profiles.Scenarios.WatchSto…ps.Kubernetes.Profiles.Scenarios.WatchStormAsync |   1.43 s |                 1.43 s |
| 28 | Evariops.Kubernetes.ResourceInformer.StopAsync …Evariops.Kubernetes.ResourceInformer`1.StopAsync |  11.5 µs |                11.5 µs |

## Methods, all their places summed, by work with what they call

| method                                                            |   calls | own work | tree work | cpu      | tree cpu |      bytes | tree bytes | source                                                                                           |
|:------------------------------------------------------------------|--------:|---------:|----------:|:---------|:---------|-----------:|-----------:|:-------------------------------------------------------------------------------------------------|
| Program.<Main>$                                                   |       1 |  40.5 µs |    1.45 s | ~1.0 ms  | 1.07 s   |    4.6 KiB | 757.82 MiB | bench/profiles/Program.cs:13                                                                     |
| Evariops.Kubernetes.Profiles.Scenarios.WatchStormAsync            |       1 |  23.9 ms |    1.45 s | 22.8 ms  | 1.07 s   | 116.26 MiB | 757.82 MiB | bench/profiles/Program.cs:98                                                                     |
| Evariops.Kubernetes.KubernetesApi.Informer                        |       1 |  37.8 µs |    1.43 s | < 3.1 ms | 1.04 s   |    8.5 KiB | 641.56 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.Informers.cs:24                                     |
| Evariops.Kubernetes.ResourceInformer.RunAsync                     |       1 |   5.5 µs |    1.42 s | < 3.1 ms | 1.04 s   |       72 B | 641.55 MiB | src/Evariops.Kubernetes.Client/Informers/ResourceInformer.cs:220                                 |
| Evariops.Kubernetes.ResourceInformer.WatchAsync                   |       1 |  27.6 ms |    1.42 s | 140.0 ms | 1.04 s   |   4.31 MiB | 641.51 MiB | src/Evariops.Kubernetes.Client/Informers/ResourceInformer.cs:338                                 |
| Evariops.Kubernetes.KubernetesApi.WatchAsync                      |       1 | 127.8 ms |    1.29 s | 117.9 ms | 898.6 ms |  156.1 KiB | 637.21 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.Watch.cs:30                                         |
| Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRead                  | 200,000 | 379.3 ms |    1.13 s | 773.8 ms | 773.8 ms | 637.05 MiB | 637.05 MiB | (generated) Evariops.Formats.SimdJson.SourceGen…variops.Kubernetes.Models.V1Pod.SimdJson.g.cs:18 |
| Evariops.Kubernetes.Models.V1Container.SimdJsonTryRead            | 200,000 |  68.5 ms |  283.5 ms | < 3.1 ms | < 3.1 ms |        0 B |        0 B | (generated) Evariops.Formats.SimdJson.SourceGen…s.Kubernetes.Models.V1Container.SimdJson.g.cs:18 |
| Evariops.Kubernetes.Models.V1ResourceRequirements.SimdJsonRead1   | 400,000 | 148.2 ms |  220.9 ms | < 3.1 ms | < 3.1 ms |        0 B |        0 B | (generated) Evariops.Formats.SimdJson.SourceGen….Models.V1ResourceRequirements.SimdJson.g.cs:123 |
| Evariops.Kubernetes.Models.V1ResourceRequirements.SimdJsonTryRead | 200,000 |  18.2 ms |  215.6 ms | < 3.1 ms | < 3.1 ms |        0 B |        0 B | (generated) Evariops.Formats.SimdJson.SourceGen…s.Models.V1ResourceRequirements.SimdJson.g.cs:18 |
| Evariops.Kubernetes.Models.V1PodSpec.SimdJsonTryRead              | 200,000 |  86.5 ms |  172.7 ms | < 3.1 ms | < 3.1 ms |        0 B |        0 B | (generated) Evariops.Formats.SimdJson.SourceGen…ops.Kubernetes.Models.V1PodSpec.SimdJson.g.cs:18 |
| Evariops.Kubernetes.Models.V1PodStatus.SimdJsonTryRead            | 200,000 |  86.6 ms |  165.0 ms | < 3.1 ms | < 3.1 ms |        0 B |        0 B | (generated) Evariops.Formats.SimdJson.SourceGen…s.Kubernetes.Models.V1PodStatus.SimdJson.g.cs:18 |
| Evariops.Kubernetes.Models.V1PodSpec.SimdJsonRead4                | 200,000 |  17.7 ms |  122.7 ms | < 3.1 ms | < 3.1 ms |        0 B |        0 B | (generated) Evariops.Formats.SimdJson.SourceGen…ps.Kubernetes.Models.V1PodSpec.SimdJson.g.cs:946 |
| Evariops.Kubernetes.Models.V1OwnerReference.SimdJsonTryRead       | 200,000 |  96.8 ms |   96.8 ms | < 3.1 ms | < 3.1 ms |        0 B |        0 B | (generated) Evariops.Formats.SimdJson.SourceGen…ernetes.Models.V1OwnerReference.SimdJson.g.cs:18 |
| Evariops.Kubernetes.Models.V1PodStatus.SimdJsonRead3              | 200,000 |  20.7 ms |   93.9 ms | < 3.1 ms | < 3.1 ms |        0 B |        0 B | (generated) Evariops.Formats.SimdJson.SourceGen….Kubernetes.Models.V1PodStatus.SimdJson.g.cs:528 |
| Evariops.Kubernetes.ResourceInformer.Upsert                       | 200,000 |  63.8 ms |   86.1 ms | < 3.1 ms | < 3.1 ms |        0 B |        0 B | src/Evariops.Kubernetes.Client/Informers/ResourceInformer.cs:425                                 |
| Evariops.Kubernetes.Models.ResourceQuantity.TryParse              | 600,000 |  49.2 ms |   76.9 ms | < 3.1 ms | < 3.1 ms |        0 B |        0 B | src/Evariops.Kubernetes.Client/Models/ResourceQuantity.cs:79                                     |
| Evariops.Kubernetes.ResourceInformer.Apply                        | 200,000 |   6.4 ms |   75.8 ms | < 3.1 ms | < 3.1 ms |        0 B |        0 B | src/Evariops.Kubernetes.Client/Informers/ResourceInformer.cs:388                                 |
| Evariops.Kubernetes.Models.V1PodCondition.SimdJsonTryRead         | 200,000 |  57.7 ms |   73.2 ms | < 3.1 ms | < 3.1 ms |        0 B |        0 B | (generated) Evariops.Formats.SimdJson.SourceGen…ubernetes.Models.V1PodCondition.SimdJson.g.cs:18 |
| Evariops.Kubernetes.Models.V1Container.SimdJsonRead3              | 200,000 |  18.3 ms |   48.6 ms | < 3.1 ms | < 3.1 ms |        0 B |        0 B | (generated) Evariops.Formats.SimdJson.SourceGen….Kubernetes.Models.V1Container.SimdJson.g.cs:601 |

## Hot paths: the places that burn the most CPU (ten samples or more), from the root

1. `21` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.WatchStormAsync @16 > Evariops.Kubernetes.KubernetesApi.Informer @102 > (handed off) > Evariops.Kubernetes.ResourceInformer`1.RunAsync > Evariops.Kubernetes.ResourceInformer`1.WatchAsync > Evariops.Kubernetes.KubernetesApi.WatchAsync > Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRead: 773.8 ms CPU, 379.3 ms work
2. `18` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.WatchStormAsync @16 > Evariops.Kubernetes.KubernetesApi.Informer @102 > (handed off) > Evariops.Kubernetes.ResourceInformer`1.RunAsync > Evariops.Kubernetes.ResourceInformer`1.WatchAsync: 140.0 ms CPU, 27.6 ms work
3. `19` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.WatchStormAsync @16 > Evariops.Kubernetes.KubernetesApi.Informer @102 > (handed off) > Evariops.Kubernetes.ResourceInformer`1.RunAsync > Evariops.Kubernetes.ResourceInformer`1.WatchAsync > Evariops.Kubernetes.KubernetesApi.WatchAsync: 117.9 ms CPU, 127.8 ms work
4. `4` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.WatchStormAsync @16: 22.8 ms CPU, 23.9 ms work

## Types allocated (estimated from the runtime's sampling, all threads)

Bytes within about 1/√samples; objects rougher, as a type's objects differ in size (README.md, alloc-types.tsv).

| type                                                                                             | kind  | estimated bytes | estimated objects |   samples |
|:-------------------------------------------------------------------------------------------------|:------|----------------:|------------------:|----------:|
| String                                                                                           | small |      315.20 MiB |         5,295,444 | 5,295,444 |
| Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1PodSpec                                  | small |       64.09 MiB |           200,000 |   200,000 |
| System_Collections_Generic_Dictionary_2_Entry<S…t_Evariops_Kubernetes_Models_ResourceQuantity>[] | small |       54.93 MiB |           400,000 |   400,000 |
| Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1PodStatus                                | small |       41.20 MiB |           200,000 |   200,000 |
| Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1Container                                | small |       38.15 MiB |           200,000 |   200,000 |
| Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1ObjectMeta                               | small |       35.10 MiB |           200,000 |   200,000 |
| System_Collections_Generic_Dictionary_2<String_…ent_Evariops_Kubernetes_Models_ResourceQuantity> | small |       30.52 MiB |           400,000 |   400,000 |
| Int32[]                                                                                          | small |       23.21 MiB |           600,403 |   600,403 |
| Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1PodCondition                             | small |       21.36 MiB |           200,000 |   200,000 |
| System_Collections_Generic_Dictionary_2_Entry<String__String>[]                                  | small |       18.31 MiB |           200,000 |   200,000 |

## Allocation sites: where each type is allocated, by line

| site                                                                                             | type                                                                                             |   objects |      bytes |       places |
|:-------------------------------------------------------------------------------------------------|:-------------------------------------------------------------------------------------------------|----------:|-----------:|-------------:|
| System.String.CreateStringFromEncoding (String.cs:552)                                           | String                                                                                           | 5,203,599 | 207.06 MiB |   -1 16 21 3 |
| System.String.ReplaceHelper (String.Manipulation.cs:1434)                                        | String                                                                                           |    50,000 |  75.98 MiB |            4 |
| Evariops.Kubernetes.Models.V1PodSpec.SimdJsonTr…ps.Kubernetes.Models.V1PodSpec.SimdJson.g.cs:24) | Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1PodSpec                                  |   200,000 |  64.09 MiB |           21 |
| System.Collections.Generic.Dictionary.Initialize (Dictionary.cs:491)                             | System_Collections_Generic_Dictionary_2_Entry<S…t_Evariops_Kubernetes_Models_ResourceQuantity>[] |   400,000 |  54.93 MiB |           21 |
| Evariops.Kubernetes.Models.V1PodStatus.SimdJson….Kubernetes.Models.V1PodStatus.SimdJson.g.cs:24) | Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1PodStatus                                |   200,000 |  41.20 MiB |           21 |
| Evariops.Kubernetes.Models.V1Container.SimdJson….Kubernetes.Models.V1Container.SimdJson.g.cs:24) | Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1Container                                |   200,000 |  38.15 MiB |           21 |
| Evariops.Kubernetes.Models.V1ObjectMeta.SimdJso…Kubernetes.Models.V1ObjectMeta.SimdJson.g.cs:24) | Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1ObjectMeta                               |   200,000 |  35.10 MiB |           21 |
| Evariops.Kubernetes.Models.V1ResourceRequiremen…Models.V1ResourceRequirements.SimdJson.g.cs:125) | System_Collections_Generic_Dictionary_2<String_…ent_Evariops_Kubernetes_Models_ResourceQuantity> |   400,000 |  30.52 MiB |           21 |
| System.Collections.Generic.Dictionary.Initialize (Dictionary.cs:491)                             | Int32[]                                                                                          |   600,007 |  22.89 MiB | -1 18 21 8 9 |
| Evariops.Kubernetes.Models.V1PodCondition.SimdJ…bernetes.Models.V1PodCondition.SimdJson.g.cs:24) | Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1PodCondition                             |   200,000 |  21.36 MiB |           21 |

## The budget: 37 methods only counted or muted, their time given to their callers

| method                                                          | mode             |   calls |
|:----------------------------------------------------------------|:-----------------|--------:|
| Evariops.Kubernetes.Models.ResourceQuantity.Pow10               | counted-at-sites | 800,000 |
| Evariops.Kubernetes.Profiles.WatchStormHandler+Storm.Next       | counted          | 600,002 |
| Evariops.Kubernetes.Models.ResourceQuantity.TryParse            | counted          | 600,000 |
| Evariops.Kubernetes.Models.ResourceQuantity.TryReadSuffix       | counted-at-sites | 600,000 |
| Evariops.Kubernetes.Models.Rfc3339.TryParse                     | counted          | 400,000 |
| Evariops.Kubernetes.Models.V1ResourceRequirements.SimdJsonRead1 | counted-at-sites | 400,000 |
| Evariops.Kubernetes.KubernetesApi.IsBlank                       | counted-at-sites | 200,001 |
| Evariops.Kubernetes.Internal.ResourceIndex.Update               | counted          | 200,000 |
| Evariops.Kubernetes.Internal.WatchEnvelope.TryReadJson          | counted          | 200,000 |
| Evariops.Kubernetes.Internal.WatchEnvelope.TypeOf               | counted          | 200,000 |

