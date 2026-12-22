# Evariops.Kubernetes.Profiles: evprof summary

The trace's first page. README.md says what every file and column means; each `id` is a row of places.tsv (`evprof tree --root <id>`, `evprof method <name>`, `evprof callers <name>` dig in). Times are on a thread (work) or suspended (wait); CPU is sampled; bytes by place are exact, types allocated estimated.

## Run

- Evariops.Kubernetes.Profiles, pid 1379759, Native AOT, .NET 11.0.1, Bluefin x64, 32 processors.
- Trace taken at exit, exit code 0, after 1.86 s.
- CPU: 2.05 s (1.87 s user, 179.6 ms system), 1.11 cores on average.
- CPU sampled: 1,947 samples weighing 2.03 s of CPU (each sample its thread's CPU since its previous one); 1.28 s in the program's places, 0 ns in (outside), 376.4 ms the profiler's work, 372.6 ms on threads the ledger never saw (runtime, GC, JIT, code not woven).
- Memory: 1.08 GiB allocated (runtime): 1.07 GiB posted to places (821.5 KiB of it outside framed code), 3.79 MiB the ledger's and its trace's own, 1.03 MiB unattributed (threads the ledger never saw: the runtime's, and those that never ran woven code); GC 4/62/25 (gen0/1/2), 705.6 ms paused; peak RSS 197.70 MiB.
- Ledger: clock exact (the processor's counter: lfence, rdtsc), its boundaries 1.7% of the program's time (limit 5.0%), its own threads 63.9 ms of CPU measured (3.1% of the process's), and 376.4 ms sampled on every thread while it worked for the profiler (the writing of the trace, the allocations' listener and wrappers too: the cost to take), 152 places, 1,797 methods, 43 counted, 9 muted.

## Warnings

- The profiler took 18 % of the process's CPU (cpu.cpu_ns_profiler: its threads, the trace's writings, and its allocation wrappers on the program's threads); exact allocation sites cost the most: --alloc-sites with a mean in bytes samples them.
- 9 methods were muted by the budget: their calls are not counted, and their time and bytes are their caller's (mode muted in methods.tsv).
- 43 methods were only counted to hold the cost limit: their calls are exact; their time is observed (observed > 0) or their caller's, and their bytes are their caller's.

## How far to trust these figures

- **Exact**: calls, bytes by place (the thread's own counter), `work` as time on a thread (blocked time included), waits of async methods.
- **Estimated**: CPU, from samples, about 95 % within: Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRead 895.4 ms ± 6.7% (890 samples); Evariops.Kubernetes.KubernetesApi.ListPageAsync 138.8 ms ± 17.7% (129 samples); Evariops.Kubernetes.Models.V1ObjectMeta.SimdJsonRead0 77.6 ms ± 22.9% (77 samples). Fewer samples, wider: `~` marks under ten.
- **Not CPU**: `blocked` (work the samples cannot cover: a lock, a sleep, synchronous I/O); a thread the GC stopped counts as blocked too (705.6 ms of pauses in this run; `blocked` says how much of a place's they explain, about and at most, where it is a tenth or more: `places.tsv` `gc_pause_estimate_ns`, `gc_pause_bound_ns`).
- **What the profiler cost**: its own code (boundaries, clock) 2.5% of the CPU sampled, measured; with the code around them, slower once woven (calls no longer inlined, larger methods), likely 5.1% to 15.2% in all (2 to 6 times its own code: what a server lost, measured with and without evprof); its boundaries 1.7% of the program's time by its own estimate, which prices them as weighed alone and is low where much else is in flight; 18.3% of the CPU sampled in its own work; 0.3% of the bytes. Woven async methods' state machines carry 12 to 16 bytes more each (counted in their place's bytes). For the exact loss, measure the program without evprof under the same load.

## Allocations of 85,000 bytes or more

| type                                                          | estimated_bytes | estimated_objects |
|:--------------------------------------------------------------|----------------:|------------------:|
| String                                                        |       14.95 MiB |                21 |
| UInt8[]                                                       |        8.96 MiB |                24 |
| Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1Pod[] |        4.40 MiB |                30 |
| UInt32[]                                                      |        4.03 MiB |                 3 |
| UInt64[]                                                      |        1.56 MiB |                 2 |

| id | place                                                | site                                                                                              | type                                                          | objects |     bytes |
|---:|:-----------------------------------------------------|:--------------------------------------------------------------------------------------------------|:--------------------------------------------------------------|--------:|----------:|
| 38 | Evariops.Kubernetes.Profiles.PagingHandler.Send @63  | System.Text.StringBuilder.ToString (StringBuilder.cs:324)                                         | String                                                        |      20 | 14.80 MiB |
| 38 | Evariops.Kubernetes.Profiles.PagingHandler.Send @63  | System.Text.Encoding.GetBytes (Encoding.cs:626)                                                   | UInt8[]                                                       |      20 |  7.40 MiB |
|  8 | Evariops.Kubernetes.KubernetesApi.ListAllAsync @178  | System.Collections.Generic.List.set_Capacity (List.cs:120)                                        | Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1Pod[] |      30 |  4.40 MiB |
| 36 | Evariops.Kubernetes.KubernetesApi.ListPageAsync @117 | System.GC.<AllocateUninitializedArray>g__Alloca…NewUninitializedArray\|54_0 (GC.NativeAot.cs:841) | UInt32[]                                                      |       2 |  3.73 MiB |
| 36 | Evariops.Kubernetes.KubernetesApi.ListPageAsync @117 | System.GC.<AllocateUninitializedArray>g__Alloca…NewUninitializedArray\|54_0 (GC.NativeAot.cs:841) | UInt8[]                                                       |       3 |  1.43 MiB |
| 36 | Evariops.Kubernetes.KubernetesApi.ListPageAsync @117 | System.GC.<AllocateUninitializedArray>g__Alloca…NewUninitializedArray\|54_0 (GC.NativeAot.cs:841) | UInt64[]                                                      |       1 |  1.30 MiB |
|  9 | Evariops.Kubernetes.KubernetesApi.ListPageAsync @111 | System.GC.<AllocateUninitializedArray>g__Alloca…NewUninitializedArray\|54_0 (GC.NativeAot.cs:841) | UInt32[]                                                      |       1 | 305.3 KiB |
|  9 | Evariops.Kubernetes.KubernetesApi.ListPageAsync @111 | System.GC.<AllocateUninitializedArray>g__Alloca…NewUninitializedArray\|54_0 (GC.NativeAot.cs:841) | UInt64[]                                                      |       1 | 266.1 KiB |

They go to the heap of large objects, collected with generation 2: 25 collections of generation 2 here. Sites from the allocation wrappers, by the size each allocation had.

## Where the time goes: places by own work

`share` is of the work of framed code, not of the run's wall time; `cpu` is estimated from samples: `< x` when none fell there (x the most that can hide under none), `~` under ten samples; `blocked` is the least of the work the samples cannot cover (about 95 %), empty where the sampling cannot tell it from CPU.

|  id | place @call line ← caller                                                                        |   calls |     work | share | per call | cpu      | blocked                                     |      bytes |
|----:|:-------------------------------------------------------------------------------------------------|--------:|---------:|------:|---------:|:---------|:--------------------------------------------|-----------:|
|  42 | Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRea…← Evariops.Kubernetes.KubernetesList.TryReadJson | 297,000 | 314.3 ms | 17.0% |   1.1 µs | 895.4 ms |                                             | 759.90 MiB |
| 104 | Evariops.Kubernetes.Models.V1ResourceRequiremen…es.Models.V1ResourceRequirements.SimdJsonTryRead |       0 | 227.1 ms | 12.3% |          | < 3.1 ms | ≥ 223.9 ms (GC pauses ~86.3 ms, ≤ 227.1 ms) |        0 B |
|  43 | Evariops.Kubernetes.Models.V1ObjectMeta.SimdJso…Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRead | 297,000 | 141.9 ms |  7.7% |   478 ns | 77.6 ms  | ≥ 45.5 ms                                   |  97.44 MiB |
| 101 | Evariops.Kubernetes.Models.V1OwnerReference.Sim…Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRead |       0 | 131.4 ms |  7.1% |          | < 3.1 ms | ≥ 128.2 ms (GC pauses ~49.9 ms, ≤ 131.4 ms) |        0 B |
|  92 | Evariops.Kubernetes.Models.V1PodSpec.SimdJsonTr…Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRead |       0 | 127.0 ms |  6.9% |          | < 3.1 ms | ≥ 123.9 ms (GC pauses ~48.3 ms, ≤ 127.0 ms) |        0 B |
|  89 | Evariops.Kubernetes.Internal.JsonCodec.Deserial… Evariops.Kubernetes.KubernetesApi.ListPageAsync |       0 | 119.7 ms |  6.5% |          | < 3.1 ms | ≥ 116.5 ms (GC pauses ~45.5 ms, ≤ 119.7 ms) |        0 B |
|  97 | Evariops.Kubernetes.Models.V1Container.SimdJson…ariops.Kubernetes.Models.V1PodSpec.SimdJsonRead4 |       0 |  87.9 ms |  4.7% |          | < 3.1 ms | ≥ 84.8 ms (GC pauses ~33.4 ms, ≤ 87.9 ms)   |        0 B |
|  95 | Evariops.Kubernetes.Models.V1PodCondition.SimdJ…iops.Kubernetes.Models.V1PodStatus.SimdJsonRead3 |       0 |  78.1 ms |  4.2% |          | < 3.1 ms | ≥ 75.0 ms (GC pauses ~29.7 ms, ≤ 78.1 ms)   |        0 B |
| 110 | Evariops.Kubernetes.Models.ResourceQuantity.Try…etes.Models.V1ResourceRequirements.SimdJsonRead1 |       0 |  75.9 ms |  4.1% |          | < 3.1 ms | ≥ 72.7 ms (GC pauses ~28.8 ms, ≤ 75.9 ms)   |        0 B |
|  93 | Evariops.Kubernetes.Models.V1PodStatus.SimdJson…Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRead |       0 |  65.0 ms |  3.5% |          | < 3.1 ms | ≥ 61.9 ms (GC pauses ~24.7 ms, ≤ 65.0 ms)   |        0 B |
|  14 | Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRea…← Evariops.Kubernetes.KubernetesList.TryReadJson |   3,000 |  44.2 ms |  2.4% |  14.7 µs | 35.8 ms  |                                             |   7.60 MiB |
| 119 | Evariops.Kubernetes.Models.V1Container.SimdJson…ps.Kubernetes.Models.V1Container.SimdJsonTryRead |       0 |  41.3 ms |  2.2% |          | < 3.1 ms | ≥ 38.2 ms (GC pauses ~15.7 ms, ≤ 41.3 ms)   |        0 B |
| 112 | Evariops.Kubernetes.Models.V1ContainerPort.Simd…iops.Kubernetes.Models.V1Container.SimdJsonRead3 |       0 |  36.2 ms |  2.0% |          | < 3.1 ms | ≥ 33.1 ms (GC pauses ~13.8 ms, ≤ 36.2 ms)   |        0 B |
| 107 | Evariops.Kubernetes.Models.ResourceQuantity.Try…iops.Kubernetes.Models.ResourceQuantity.TryParse |       0 |  33.2 ms |  1.8% |          | < 3.1 ms | ≥ 30.1 ms (GC pauses ~12.6 ms, ≤ 33.2 ms)   |        0 B |
|  96 | Evariops.Kubernetes.Models.V1PodSpec.SimdJsonRe…iops.Kubernetes.Models.V1PodSpec.SimdJsonTryRead |       0 |  29.9 ms |  1.6% |          | < 3.1 ms | ≥ 26.8 ms (GC pauses ~11.4 ms, ≤ 29.9 ms)   |        0 B |
|  36 | Evariops.Kubernetes.KubernetesApi.ListPageAsync…← Evariops.Kubernetes.KubernetesApi.ListAllAsync |     600 |  28.0 ms |  1.5% |  46.7 µs | 138.8 ms |                                             |   7.32 MiB |
|  94 | Evariops.Kubernetes.Models.V1PodStatus.SimdJson…ps.Kubernetes.Models.V1PodStatus.SimdJsonTryRead |       0 |  25.3 ms |  1.4% |          | < 3.1 ms | ≥ 22.2 ms (GC pauses ~9.6 ms, ≤ 25.3 ms)    |        0 B |
| 115 | Evariops.Kubernetes.Models.Rfc3339.TryParse ← E…Kubernetes.Models.V1PodCondition.SimdJsonTryRead |       0 |  23.2 ms |  1.2% |          | < 3.1 ms | ≥ 20.0 ms (GC pauses ~8.8 ms, ≤ 23.2 ms)    |        0 B |
| 100 | Evariops.Kubernetes.Models.V1ResourceRequiremen…ps.Kubernetes.Models.V1Container.SimdJsonTryRead |       0 |  21.1 ms |  1.1% |          | < 3.1 ms | ≥ 18.0 ms (GC pauses ~8.0 ms, ≤ 21.1 ms)    |        0 B |
|  52 | Evariops.Kubernetes.Models.V1ResourceRequiremen…es.Models.V1ResourceRequirements.SimdJsonTryRead |  36,783 |  18.2 ms |  1.0% |   496 ns | 9.9 ms   | ≥ 734.2 µs                                  |  11.79 MiB |

## Where the CPU goes: places by sampled CPU

`share` is of all the CPU sampled, the profiler's and the threads the ledger never saw included.

| id | place @call line ← caller                                                                        |      cpu | share | samples |     work |   calls |
|---:|:-------------------------------------------------------------------------------------------------|---------:|------:|--------:|---------:|--------:|
| 42 | Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRea…← Evariops.Kubernetes.KubernetesList.TryReadJson | 895.4 ms | 44.1% |     890 | 314.3 ms | 297,000 |
| 36 | Evariops.Kubernetes.KubernetesApi.ListPageAsync…← Evariops.Kubernetes.KubernetesApi.ListAllAsync | 138.8 ms |  6.8% |     129 |  28.0 ms |     600 |
| 43 | Evariops.Kubernetes.Models.V1ObjectMeta.SimdJso…Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRead |  77.6 ms |  3.8% |      77 | 141.9 ms | 297,000 |
| 14 | Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRea…← Evariops.Kubernetes.KubernetesList.TryReadJson |  35.8 ms |  1.8% |      35 |  44.2 ms |   3,000 |
| 38 | Evariops.Kubernetes.Profiles.PagingHandler.Send… Evariops.Kubernetes.KubernetesApi.ListPageAsync |  14.9 ms |  0.7% |      14 |  17.2 ms |     600 |
|  4 | Evariops.Kubernetes.Profiles.Scenarios.PagedListAsync @22 ← Program.<Main>$                      |  14.8 ms |  0.7% |      13 |  15.7 ms |       1 |
| 49 | Evariops.Kubernetes.Models.V1Container.SimdJson…ps.Kubernetes.Models.V1Container.SimdJsonTryRead |  10.0 ms |  0.5% |      10 |  10.1 ms |  36,783 |
| 52 | Evariops.Kubernetes.Models.V1ResourceRequiremen…es.Models.V1ResourceRequirements.SimdJsonTryRead |   9.9 ms |  0.5% |      10 |  18.2 ms |  36,783 |
| 46 | Evariops.Kubernetes.Models.V1PodSpec.SimdJsonTr…Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRead |  ~9.7 ms |  0.5% |       8 |  11.1 ms |  36,783 |
| 40 | Evariops.Kubernetes.KubernetesList.TryReadJson … Evariops.Kubernetes.KubernetesApi.ListPageAsync |  ~9.6 ms |  0.5% |       9 |   8.3 ms |     600 |
| 48 | Evariops.Kubernetes.Models.V1Container.SimdJson…ariops.Kubernetes.Models.V1PodSpec.SimdJsonRead4 |  ~8.9 ms |  0.4% |       9 |  15.0 ms |  36,783 |
| 47 | Evariops.Kubernetes.Models.V1PodSpec.SimdJsonRe…iops.Kubernetes.Models.V1PodSpec.SimdJsonTryRead |  ~8.9 ms |  0.4% |       8 |   6.8 ms |  36,783 |
| 63 | Evariops.Kubernetes.Models.V1PodCondition.SimdJ…iops.Kubernetes.Models.V1PodStatus.SimdJsonRead3 |  ~8.0 ms |  0.4% |       7 |   7.5 ms |  36,782 |
| 53 | Evariops.Kubernetes.Models.ResourceQuantity.Try…etes.Models.V1ResourceRequirements.SimdJsonRead1 |  ~7.0 ms |  0.3% |       7 |   6.5 ms |  73,566 |
| 55 | Evariops.Kubernetes.Models.ResourceQuantity.Try…iops.Kubernetes.Models.ResourceQuantity.TryParse |  ~6.8 ms |  0.3% |       5 |   3.3 ms |  73,566 |

## Where memory is allocated: places by bytes

| id | place @call line ← caller                                                                        |      bytes | share |   calls |  per call |
|---:|:-------------------------------------------------------------------------------------------------|-----------:|------:|--------:|----------:|
| 42 | Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRea…← Evariops.Kubernetes.KubernetesList.TryReadJson | 759.90 MiB | 69.3% | 297,000 |   2.6 KiB |
| 43 | Evariops.Kubernetes.Models.V1ObjectMeta.SimdJso…Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRead |  97.44 MiB |  8.9% | 297,000 |     344 B |
|  4 | Evariops.Kubernetes.Profiles.Scenarios.PagedListAsync @22 ← Program.<Main>$                      |  69.35 MiB |  6.3% |       1 | 69.35 MiB |
| 38 | Evariops.Kubernetes.Profiles.PagingHandler.Send… Evariops.Kubernetes.KubernetesApi.ListPageAsync |  52.80 MiB |  4.8% |     600 |  90.1 KiB |
| 46 | Evariops.Kubernetes.Models.V1PodSpec.SimdJsonTr…Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRead |  14.59 MiB |  1.3% |  36,783 |     416 B |
| 52 | Evariops.Kubernetes.Models.V1ResourceRequiremen…es.Models.V1ResourceRequirements.SimdJsonTryRead |  11.79 MiB |  1.1% |  36,783 |     336 B |
| 48 | Evariops.Kubernetes.Models.V1Container.SimdJson…ariops.Kubernetes.Models.V1PodSpec.SimdJsonRead4 |  10.94 MiB |  1.0% |  36,783 |     312 B |
| 57 | Evariops.Kubernetes.Models.V1ResourceRequiremen…es.Models.V1ResourceRequirements.SimdJsonTryRead |  10.66 MiB |  1.0% |  36,783 |     304 B |
| 61 | Evariops.Kubernetes.Models.V1PodStatus.SimdJson…Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRead |  10.38 MiB |  0.9% |  36,782 |     296 B |
| 45 | Evariops.Kubernetes.Models.V1OwnerReference.Sim…ops.Kubernetes.Models.V1ObjectMeta.SimdJsonRead4 |   9.54 MiB |  0.9% |  36,783 |     272 B |
|  8 | Evariops.Kubernetes.KubernetesApi.ListAllAsync …ops.Kubernetes.Profiles.Scenarios.PagedListAsync |   8.66 MiB |  0.8% |      30 | 295.5 KiB |
| 14 | Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRea…← Evariops.Kubernetes.KubernetesList.TryReadJson |   7.60 MiB |  0.7% |   3,000 |   2.6 KiB |
| 36 | Evariops.Kubernetes.KubernetesApi.ListPageAsync…← Evariops.Kubernetes.KubernetesApi.ListAllAsync |   7.32 MiB |  0.7% |     600 |  12.5 KiB |
| 63 | Evariops.Kubernetes.Models.V1PodCondition.SimdJ…iops.Kubernetes.Models.V1PodStatus.SimdJsonRead3 |   6.17 MiB |  0.6% |  36,782 |     176 B |
| 50 | Evariops.Kubernetes.Models.V1ContainerPort.Simd…iops.Kubernetes.Models.V1Container.SimdJsonRead3 |   3.09 MiB |  0.3% |  36,783 |      88 B |

## Methods, all their places summed, by work with what they call

| method                                                            |   calls | own work | tree work | cpu       | tree cpu |      bytes |  tree bytes | source                                                                                           |
|:------------------------------------------------------------------|--------:|---------:|----------:|:----------|:---------|-----------:|------------:|:-------------------------------------------------------------------------------------------------|
| Program.<Main>$                                                   |       1 |  36.7 µs |    1.85 s | < 3.1 ms  | 1.28 s   |    4.6 KiB |    1.07 GiB | bench/profiles/Program.cs:13                                                                     |
| Evariops.Kubernetes.Profiles.Scenarios.PagedListAsync             |       1 |  15.7 ms |    1.85 s | 14.8 ms   | 1.28 s   |  69.35 MiB |    1.07 GiB | bench/profiles/Program.cs:170                                                                    |
| Evariops.Kubernetes.KubernetesApi.ListAllAsync                    |      30 |   3.5 ms |    1.84 s | < 3.1 ms  | 1.27 s   |   8.66 MiB |    1.00 GiB | src/Evariops.Kubernetes.Client/KubernetesApi.Verbs.cs:108                                        |
| Evariops.Kubernetes.KubernetesApi.ListPageAsync                   |     630 |  30.2 ms |    1.83 s | 140.8 ms  | 1.27 s   |   8.15 MiB | 1018.44 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.Verbs.cs:62                                         |
| Evariops.Kubernetes.KubernetesList.TryReadJson                    |     630 |   8.4 ms |    1.66 s | ~9.6 ms   | 1.11 s   |   2.46 MiB |  956.90 MiB | src/Evariops.Kubernetes.Client/KubernetesList.cs:29                                              |
| Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRead                  | 300,000 | 358.5 ms |    1.65 s | 931.2 ms  | 1.10 s   | 767.51 MiB |  954.43 MiB | (generated) Evariops.Formats.SimdJson.SourceGen…variops.Kubernetes.Models.V1Pod.SimdJson.g.cs:18 |
| Evariops.Kubernetes.Models.V1Container.SimdJsonTryRead            | 300,000 | 103.0 ms |  490.9 ms | ~8.9 ms   | 53.6 ms  |  11.06 MiB |   40.57 MiB | (generated) Evariops.Formats.SimdJson.SourceGen…s.Kubernetes.Models.V1Container.SimdJson.g.cs:18 |
| Evariops.Kubernetes.Models.V1ResourceRequirements.SimdJsonRead1   | 600,000 | 255.2 ms |  383.0 ms | 12.9 ms   | 30.7 ms  |  22.69 MiB |   22.69 MiB | (generated) Evariops.Formats.SimdJson.SourceGen….Models.V1ResourceRequirements.SimdJson.g.cs:123 |
| Evariops.Kubernetes.Models.V1ResourceRequirements.SimdJsonTryRead | 300,000 |  24.6 ms |  372.6 ms | ~994.8 µs | 31.7 ms  |   1.42 MiB |   24.11 MiB | (generated) Evariops.Formats.SimdJson.SourceGen…s.Models.V1ResourceRequirements.SimdJson.g.cs:18 |
| Evariops.Kubernetes.Models.V1PodSpec.SimdJsonTryRead              | 300,000 | 138.1 ms |  340.0 ms | ~9.7 ms   | 72.2 ms  |  14.75 MiB |   57.59 MiB | (generated) Evariops.Formats.SimdJson.SourceGen…ops.Kubernetes.Models.V1PodSpec.SimdJson.g.cs:18 |
| Evariops.Kubernetes.Models.V1PodSpec.SimdJsonRead4                | 300,000 |  36.7 ms |  264.3 ms | ~8.9 ms   | 62.5 ms  |   2.27 MiB |   42.84 MiB | (generated) Evariops.Formats.SimdJson.SourceGen…ps.Kubernetes.Models.V1PodSpec.SimdJson.g.cs:946 |
| Evariops.Kubernetes.Models.V1PodStatus.SimdJsonTryRead            | 300,000 |  72.6 ms |  189.2 ms | ~3.0 ms   | 12.9 ms  |  10.50 MiB |   19.01 MiB | (generated) Evariops.Formats.SimdJson.SourceGen…s.Kubernetes.Models.V1PodStatus.SimdJson.g.cs:18 |
| Evariops.Kubernetes.Models.V1ObjectMeta.SimdJsonRead0             | 300,000 | 142.7 ms |  142.7 ms | 77.6 ms   | 77.6 ms  |  98.42 MiB |   98.42 MiB | (generated) Evariops.Formats.SimdJson.SourceGen…Kubernetes.Models.V1ObjectMeta.SimdJson.g.cs:373 |
| Evariops.Kubernetes.Models.V1OwnerReference.SimdJsonTryRead       | 300,000 | 142.2 ms |  142.2 ms | ~4.0 ms   | ~4.0 ms  |   9.65 MiB |    9.65 MiB | (generated) Evariops.Formats.SimdJson.SourceGen…ernetes.Models.V1OwnerReference.SimdJson.g.cs:18 |
| Evariops.Kubernetes.Models.V1PodStatus.SimdJsonRead3              | 300,000 |  28.8 ms |  139.8 ms | ~2.0 ms   | ~9.9 ms  |   2.27 MiB |    8.51 MiB | (generated) Evariops.Formats.SimdJson.SourceGen….Kubernetes.Models.V1PodStatus.SimdJson.g.cs:528 |
| Evariops.Kubernetes.Models.ResourceQuantity.TryParse              | 900,000 |  85.6 ms |  133.0 ms | 10.0 ms   | 17.8 ms  |        0 B |         0 B | src/Evariops.Kubernetes.Client/Models/ResourceQuantity.cs:79                                     |
| Evariops.Kubernetes.Internal.JsonCodec.Deserialize                |     630 | 119.7 ms |  120.0 ms | < 3.1 ms  | < 3.1 ms |        0 B |         0 B | src/Evariops.Kubernetes.Client/Internal/JsonCodec.cs:25                                          |
| Evariops.Kubernetes.Models.V1PodCondition.SimdJsonTryRead         | 300,000 |  85.6 ms |  111.0 ms | ~8.0 ms   | ~8.0 ms  |   6.24 MiB |    6.24 MiB | (generated) Evariops.Formats.SimdJson.SourceGen…ubernetes.Models.V1PodCondition.SimdJson.g.cs:18 |
| Evariops.Kubernetes.Models.V1Container.SimdJsonRead3              | 300,000 |  51.4 ms |   91.2 ms | 10.0 ms   | 12.9 ms  |   2.27 MiB |    5.39 MiB | (generated) Evariops.Formats.SimdJson.SourceGen….Kubernetes.Models.V1Container.SimdJson.g.cs:601 |
| Evariops.Kubernetes.Models.ResourceQuantity.TryReadSuffix         | 900,000 |  37.6 ms |   43.8 ms | ~6.8 ms   | ~7.8 ms  |        0 B |         0 B | src/Evariops.Kubernetes.Client/Models/ResourceQuantity.cs:140                                    |

## Hot paths: the places that burn the most CPU (ten samples or more), from the root

1. `42` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.PagedListAsync @22 > Evariops.Kubernetes.KubernetesApi.ListAllAsync @178 > Evariops.Kubernetes.KubernetesApi.ListPageAsync @117 > Evariops.Kubernetes.KubernetesList`1.TryReadJson @70 > Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRead: 895.4 ms CPU, 314.3 ms work
2. `36` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.PagedListAsync @22 > Evariops.Kubernetes.KubernetesApi.ListAllAsync @178 > Evariops.Kubernetes.KubernetesApi.ListPageAsync @117: 138.8 ms CPU, 28.0 ms work
3. `43` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.PagedListAsync @22 > Evariops.Kubernetes.KubernetesApi.ListAllAsync @178 > Evariops.Kubernetes.KubernetesApi.ListPageAsync @117 > Evariops.Kubernetes.KubernetesList`1.TryReadJson @70 > Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRead > Evariops.Kubernetes.Models.V1ObjectMeta.SimdJsonRead0 @66: 77.6 ms CPU, 141.9 ms work
4. `14` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.PagedListAsync @22 > Evariops.Kubernetes.KubernetesApi.ListAllAsync @178 > Evariops.Kubernetes.KubernetesApi.ListPageAsync @111 > Evariops.Kubernetes.KubernetesList`1.TryReadJson @70 > Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRead: 35.8 ms CPU, 44.2 ms work
5. `38` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.PagedListAsync @22 > Evariops.Kubernetes.KubernetesApi.ListAllAsync @178 > Evariops.Kubernetes.KubernetesApi.ListPageAsync @117 > Evariops.Kubernetes.Profiles.PagingHandler.Send @63: 14.9 ms CPU, 17.2 ms work
6. `4` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.PagedListAsync @22: 14.8 ms CPU, 15.7 ms work
7. `49` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.PagedListAsync @22 > Evariops.Kubernetes.KubernetesApi.ListAllAsync @178 > Evariops.Kubernetes.KubernetesApi.ListPageAsync @117 > Evariops.Kubernetes.KubernetesList`1.TryReadJson @70 > Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRead > Evariops.Kubernetes.Models.V1PodSpec.SimdJsonTryRead @44 > Evariops.Kubernetes.Models.V1PodSpec.SimdJsonRead4 @159 > Evariops.Kubernetes.Models.V1Container.SimdJsonTryRead @951 > Evariops.Kubernetes.Models.V1Container.SimdJsonRead3 @80: 10.0 ms CPU, 10.1 ms work
8. `52` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.PagedListAsync @22 > Evariops.Kubernetes.KubernetesApi.ListAllAsync @178 > Evariops.Kubernetes.KubernetesApi.ListPageAsync @117 > Evariops.Kubernetes.KubernetesList`1.TryReadJson @70 > Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRead > Evariops.Kubernetes.Models.V1PodSpec.SimdJsonTryRead @44 > Evariops.Kubernetes.Models.V1PodSpec.SimdJsonRead4 @159 > Evariops.Kubernetes.Models.V1Container.SimdJsonTryRead @951 > Evariops.Kubernetes.Models.V1ResourceRequirements.SimdJsonTryRead @123 > Evariops.Kubernetes.Models.V1ResourceRequirements.SimdJsonRead1 @53: 9.9 ms CPU, 18.2 ms work

## Types allocated (estimated from the runtime's sampling, all threads)

Bytes within about 1/√samples; objects rougher, as a type's objects differ in size (README.md, alloc-types.tsv).

| type                                                                                             | kind  | estimated bytes | estimated objects |   samples |
|:-------------------------------------------------------------------------------------------------|:------|----------------:|------------------:|----------:|
| String                                                                                           | small |      386.69 MiB |         7,883,513 | 7,883,513 |
| Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1PodSpec                                  | small |       96.13 MiB |           300,000 |   300,000 |
| System_Collections_Generic_Dictionary_2_Entry<S…t_Evariops_Kubernetes_Models_ResourceQuantity>[] | small |       82.40 MiB |           600,000 |   600,000 |
| Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1PodStatus                                | small |       61.80 MiB |           300,000 |   300,000 |
| Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1Container                                | small |       57.22 MiB |           300,000 |   300,000 |
| Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1ObjectMeta                               | small |       52.64 MiB |           300,000 |   300,000 |
| System_Collections_Generic_Dictionary_2<String_…ent_Evariops_Kubernetes_Models_ResourceQuantity> | small |       45.78 MiB |           600,000 |   600,000 |
| Int32[]                                                                                          | small |       34.34 MiB |           900,028 |   900,028 |
| Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1PodCondition                             | small |       32.04 MiB |           300,000 |   300,000 |
| System_Collections_Generic_Dictionary_2_Entry<String__String>[]                                  | small |       27.47 MiB |           300,000 |   300,000 |

## Allocation sites: where each type is allocated, by line

| site                                                                                             | type                                                                                             |   objects |      bytes |         places |
|:-------------------------------------------------------------------------------------------------|:-------------------------------------------------------------------------------------------------|----------:|-----------:|---------------:|
| System.String.CreateStringFromEncoding (String.cs:552)                                           | String                                                                                           | 7,816,086 | 324.55 MiB | -1 11 12 13 14 |
| Evariops.Kubernetes.Models.V1PodSpec.SimdJsonTr…ps.Kubernetes.Models.V1PodSpec.SimdJson.g.cs:24) | Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1PodSpec                                  |   300,000 |  96.13 MiB |    14 18 42 46 |
| System.Collections.Generic.Dictionary.Initialize (Dictionary.cs:491)                             | System_Collections_Generic_Dictionary_2_Entry<S…t_Evariops_Kubernetes_Models_ResourceQuantity>[] |   600,000 |  82.40 MiB | 14 24 29 42 52 |
| Evariops.Kubernetes.Models.V1PodStatus.SimdJson….Kubernetes.Models.V1PodStatus.SimdJson.g.cs:24) | Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1PodStatus                                |   300,000 |  61.80 MiB |    14 33 42 61 |
| System.String.ReplaceHelper (String.Manipulation.cs:1434)                                        | String                                                                                           |    40,000 |  60.95 MiB |              4 |
| Evariops.Kubernetes.Models.V1Container.SimdJson….Kubernetes.Models.V1Container.SimdJson.g.cs:24) | Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1Container                                |   300,000 |  57.22 MiB |    14 20 42 48 |
| Evariops.Kubernetes.Models.V1ObjectMeta.SimdJso…Kubernetes.Models.V1ObjectMeta.SimdJson.g.cs:24) | Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1ObjectMeta                               |   300,000 |  52.64 MiB |          14 42 |
| Evariops.Kubernetes.Models.V1ResourceRequiremen…Models.V1ResourceRequirements.SimdJson.g.cs:125) | System_Collections_Generic_Dictionary_2<String_…ent_Evariops_Kubernetes_Models_ResourceQuantity> |   600,000 |  45.78 MiB | 14 24 29 42 52 |
| System.Collections.Generic.Dictionary.Initialize (Dictionary.cs:491)                             | Int32[]                                                                                          |   900,004 |  34.33 MiB | -1 11 14 15 24 |
| Evariops.Kubernetes.Models.V1PodCondition.SimdJ…bernetes.Models.V1PodCondition.SimdJson.g.cs:24) | Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1PodCondition                             |   300,000 |  32.04 MiB |    14 35 42 63 |

## The budget: 27 methods only counted or muted, their time given to their callers

| method                                                          | mode             |     calls |
|:----------------------------------------------------------------|:-----------------|----------:|
| Evariops.Kubernetes.Models.ResourceQuantity.Pow10               | counted-at-sites | 1,200,000 |
| Evariops.Kubernetes.Models.ResourceQuantity.TryParse            | counted          |   900,000 |
| Evariops.Kubernetes.Models.ResourceQuantity.TryReadSuffix       | counted-at-sites |   900,000 |
| Evariops.Kubernetes.Models.Rfc3339.TryParse                     | counted          |   600,000 |
| Evariops.Kubernetes.Models.V1ResourceRequirements.SimdJsonRead1 | counted-at-sites |   600,000 |
| Evariops.Kubernetes.Models.V1Container.SimdJsonRead3            | counted-at-sites |   300,000 |
| Evariops.Kubernetes.Models.V1Container.SimdJsonTryRead          | counted          |   300,000 |
| Evariops.Kubernetes.Models.V1ContainerPort.SimdJsonTryRead      | counted-at-sites |   300,000 |
| Evariops.Kubernetes.Models.V1ObjectMeta.SimdJsonRead4           | counted-at-sites |   300,000 |
(cut at 200 lines)
