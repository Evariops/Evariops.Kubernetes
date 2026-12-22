# Evariops.Kubernetes.Profiles: evprof summary

The trace's first page. README.md says what every file and column means; each `id` is a row of places.tsv (`evprof tree --root <id>`, `evprof method <name>`, `evprof callers <name>` dig in). Times are on a thread (work) or suspended (wait); CPU is sampled; bytes by place are exact, types allocated estimated.

## Run

- Evariops.Kubernetes.Profiles, pid 1379332, Native AOT, .NET 11.0.1, Bluefin x64, 32 processors.
- Trace taken at exit, exit code 0, after 762.2 ms.
- CPU: 822.7 ms (812.6 ms user, 10.1 ms system), 1.08 cores on average.
- CPU sampled: 799 samples weighing 813.6 ms of CPU (each sample its thread's CPU since its previous one); 622.8 ms in the program's places, 0 ns in (outside), 186.9 ms the profiler's work, 3.9 ms on threads the ledger never saw (runtime, GC, JIT, code not woven).
- Memory: 419.49 MiB allocated (runtime): 415.92 MiB posted to places (784.9 KiB of it outside framed code), 2.80 MiB the ledger's and its trace's own, 798.5 KiB unattributed (threads the ledger never saw: the runtime's, and those that never ran woven code); GC 25/1/0 (gen0/1/2), 5.3 ms paused; peak RSS 41.77 MiB.
- Ledger: clock exact (the processor's counter: lfence, rdtsc), its boundaries 2.8% of the program's time (limit 5.0%), its own threads 54.0 ms of CPU measured (6.6% of the process's), and 186.9 ms sampled on every thread while it worked for the profiler (the writing of the trace, the allocations' listener and wrappers too: the cost to take), 104 places, 1,797 methods, 15 counted, 9 muted.

## Warnings

- The profiler took 23 % of the process's CPU (cpu.cpu_ns_profiler: its threads, the trace's writings, and its allocation wrappers on the program's threads); exact allocation sites cost the most: --alloc-sites with a mean in bytes samples them.
- A short run, under a second: the ledger weighs its boundaries for about 20 ms at start-up and makes its first cut of the budget at 300 ms, a large part of a run this short; its own CPU (cpu_ns_profiler) weighs more than it would on a longer run.
- 9 methods were muted by the budget: their calls are not counted, and their time and bytes are their caller's (mode muted in methods.tsv).
- 15 methods were only counted to hold the cost limit: their calls are exact; their time is observed (observed > 0) or their caller's, and their bytes are their caller's.

## How far to trust these figures

- **Exact**: calls, bytes by place (the thread's own counter), `work` as time on a thread (blocked time included), waits of async methods.
- **Estimated**: CPU, from samples, about 95 % within: Evariops.Kubernetes.Operators.StatusWriter`1.WriteAsync 389.6 ms ± 10.1% (390 samples); Evariops.Kubernetes.Profiles.Scenarios.StatusWritesAsync 89.7 ms ± 21.3% (89 samples); Evariops.Kubernetes.Internal.JsonCodec.Deserialize 36.9 ms ± 33.3% (37 samples). Fewer samples, wider: `~` marks under ten.
- **Not CPU**: `blocked` (work the samples cannot cover: a lock, a sleep, synchronous I/O); a thread the GC stopped counts as blocked too (5.3 ms of pauses in this run; `blocked` says how much of a place's they explain, about and at most, where it is a tenth or more: `places.tsv` `gc_pause_estimate_ns`, `gc_pause_bound_ns`).
- **What the profiler cost**: its own code (boundaries, clock) 5.6% of the CPU sampled, measured; with the code around them, slower once woven (calls no longer inlined, larger methods), likely 11.2% to 33.5% in all (2 to 6 times its own code: what a server lost, measured with and without evprof); its boundaries 2.8% of the program's time by its own estimate, which prices them as weighed alone and is low where much else is in flight; 22.7% of the CPU sampled in its own work; 0.7% of the bytes. Woven async methods' state machines carry 12 to 16 bytes more each (counted in their place's bytes). For the exact loss, measure the program without evprof under the same load.

## Where the time goes: places by own work

`share` is of the work of framed code, not of the run's wall time; `cpu` is estimated from samples: `< x` when none fell there (x the most that can hide under none), `~` under ten samples; `blocked` is the least of the work the samples cannot cover (about 95 %), empty where the sampling cannot tell it from CPU.

| id | place @call line ← caller                                                                        |   calls |     work | share | per call | cpu       | blocked   |      bytes |
|---:|:-------------------------------------------------------------------------------------------------|--------:|---------:|------:|---------:|:----------|:----------|-----------:|
|  6 | Evariops.Kubernetes.Operators.StatusWriter.Writ….Kubernetes.Profiles.Scenarios.StatusWritesAsync | 200,000 | 381.5 ms | 50.3% |   1.9 µs | 389.6 ms  |           | 168.94 MiB |
|  4 | Evariops.Kubernetes.Profiles.Scenarios.StatusWritesAsync @20 ← Program.<Main>$                   |       1 | 138.8 ms | 18.3% | 138.8 ms | 89.7 ms   | ≥ 29.0 ms | 106.85 MiB |
| 66 | Evariops.Kubernetes.Internal.JsonCodec.Deserial…ops.Kubernetes.Operators.StatusWriter.WriteAsync |  71,526 |  48.1 ms |  6.3% |   672 ns | 36.9 ms   |           |  38.20 MiB |
| 74 | Evariops.Kubernetes.MergePatch.Diff ← Evariops.Kubernetes.Operators.StatusWriter.WriteAsync      |       0 |  27.1 ms |  3.6% |          | < 3.1 ms  | ≥ 24.1 ms |        0 B |
| 37 | Evariops.Kubernetes.Internal.JsonCodec.Deserial…09 ← Evariops.Kubernetes.KubernetesApi.ReadAsync |  28,474 |  19.7 ms |  2.6% |   691 ns | 17.0 ms   |           |  15.21 MiB |
|  7 | Evariops.Kubernetes.MergePatch.Diff @152 ← Evariops.Kubernetes.Operators.StatusWriter.WriteAsync |  28,474 |  15.4 ms |  2.0% |   542 ns | 14.9 ms   |           |   8.48 MiB |
| 32 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…73 ← Evariops.Kubernetes.KubernetesApi.SendAsync |  28,474 |  14.7 ms |  1.9% |   515 ns | ~7.0 ms   | ≥ 1.0 ms  |  19.99 MiB |
| 14 | Evariops.Kubernetes.MergePatch.WriteObjectDiff @122 ← Evariops.Kubernetes.MergePatch.Diff        |  28,474 |  10.3 ms |  1.4% |   363 ns | ~9.0 ms   |           |        0 B |
| 65 | Evariops.Kubernetes.Internal.JsonBodyContent.Of…ops.Kubernetes.Operators.StatusWriter.WriteAsync |  71,526 |  10.1 ms |  1.3% |   142 ns | ~2.0 ms   | ≥ 3.7 ms  |  18.55 MiB |
| 25 | Evariops.Kubernetes.KubernetesApi.PatchCoreAsyn…ops.Kubernetes.Operators.StatusWriter.WriteAsync |  28,474 |   9.5 ms |  1.2% |   332 ns | ~3.0 ms   |           |   7.17 MiB |
| 75 | Evariops.Kubernetes.MergePatch.WriteObjectDiff ← Evariops.Kubernetes.MergePatch.Diff             |       0 |   8.9 ms |  1.2% |          | < 3.1 ms  | ≥ 5.8 ms  |        0 B |
| 36 | Evariops.Kubernetes.KubernetesApi.ReadBodyAsync…08 ← Evariops.Kubernetes.KubernetesApi.ReadAsync |  28,474 |   6.7 ms |  0.9% |   235 ns | ~6.0 ms   |           |   5.21 MiB |
| 76 | Evariops.Kubernetes.MergePatch.WriteObjectDiff ← Evariops.Kubernetes.MergePatch.WriteObjectDiff  |       0 |   6.5 ms |  0.9% |          | < 3.1 ms  | ≥ 3.5 ms  |        0 B |
| 21 | Evariops.Kubernetes.MergePatch.WriteObjectDiff …← Evariops.Kubernetes.MergePatch.WriteObjectDiff |  28,474 |   6.3 ms |  0.8% |   222 ns | ~8.0 ms   |           |        0 B |
| 27 | Evariops.Kubernetes.Internal.RequestUri.Of @435…Evariops.Kubernetes.KubernetesApi.PatchCoreAsync |  28,474 |   5.5 ms |  0.7% |   192 ns | ~6.0 ms   |           |  14.56 MiB |
| 77 | Evariops.Kubernetes.MergePatch.EquivalentObject ← Evariops.Kubernetes.MergePatch.Diff            |       0 |   5.3 ms |  0.7% |          | < 3.1 ms  | ≥ 2.3 ms  |        0 B |
|  8 | Evariops.Kubernetes.MergePatch.EquivalentObject @114 ← Evariops.Kubernetes.MergePatch.Diff       |  28,474 |   4.8 ms |  0.6% |   169 ns | ~4.0 ms   |           |        0 B |
| 26 | Evariops.Kubernetes.Internal.JsonBodyContent.Of…Evariops.Kubernetes.KubernetesApi.PatchCoreAsync |  28,474 |   4.4 ms |  0.6% |   156 ns | ~3.0 ms   |           |   7.41 MiB |
| 33 | Evariops.Kubernetes.KubernetesApi.AuthorizeAsyn… Evariops.Kubernetes.KubernetesApi.SendCoreAsync |  28,474 |   3.2 ms |  0.4% |   111 ns | ~987.2 µs |           |   4.56 MiB |
| 35 | Evariops.Kubernetes.KubernetesApi.ReadAsync @44…Evariops.Kubernetes.KubernetesApi.PatchCoreAsync |  28,474 |   2.3 ms |  0.3% |    80 ns | ~5.0 ms   |           |      120 B |

## Where the CPU goes: places by sampled CPU

`share` is of all the CPU sampled, the profiler's and the threads the ledger never saw included.

| id | place @call line ← caller                                                                        |      cpu | share | samples |     work |   calls |
|---:|:-------------------------------------------------------------------------------------------------|---------:|------:|--------:|---------:|--------:|
|  6 | Evariops.Kubernetes.Operators.StatusWriter.Writ….Kubernetes.Profiles.Scenarios.StatusWritesAsync | 389.6 ms | 47.9% |     390 | 381.5 ms | 200,000 |
|  4 | Evariops.Kubernetes.Profiles.Scenarios.StatusWritesAsync @20 ← Program.<Main>$                   |  89.7 ms | 11.0% |      89 | 138.8 ms |       1 |
| 66 | Evariops.Kubernetes.Internal.JsonCodec.Deserial…ops.Kubernetes.Operators.StatusWriter.WriteAsync |  36.9 ms |  4.5% |      37 |  48.1 ms |  71,526 |
| 37 | Evariops.Kubernetes.Internal.JsonCodec.Deserial…09 ← Evariops.Kubernetes.KubernetesApi.ReadAsync |  17.0 ms |  2.1% |      17 |  19.7 ms |  28,474 |
|  7 | Evariops.Kubernetes.MergePatch.Diff @152 ← Evariops.Kubernetes.Operators.StatusWriter.WriteAsync |  14.9 ms |  1.8% |      15 |  15.4 ms |  28,474 |
| 14 | Evariops.Kubernetes.MergePatch.WriteObjectDiff @122 ← Evariops.Kubernetes.MergePatch.Diff        |  ~9.0 ms |  1.1% |       7 |  10.3 ms |  28,474 |
| 21 | Evariops.Kubernetes.MergePatch.WriteObjectDiff …← Evariops.Kubernetes.MergePatch.WriteObjectDiff |  ~8.0 ms |  1.0% |       8 |   6.3 ms |  28,474 |
| 32 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…73 ← Evariops.Kubernetes.KubernetesApi.SendAsync |  ~7.0 ms |  0.9% |       7 |  14.7 ms |  28,474 |
| 27 | Evariops.Kubernetes.Internal.RequestUri.Of @435…Evariops.Kubernetes.KubernetesApi.PatchCoreAsync |  ~6.0 ms |  0.7% |       5 |   5.5 ms |  28,474 |
| 36 | Evariops.Kubernetes.KubernetesApi.ReadBodyAsync…08 ← Evariops.Kubernetes.KubernetesApi.ReadAsync |  ~6.0 ms |  0.7% |       4 |   6.7 ms |  28,474 |
| 35 | Evariops.Kubernetes.KubernetesApi.ReadAsync @44…Evariops.Kubernetes.KubernetesApi.PatchCoreAsync |  ~5.0 ms |  0.6% |       5 |   2.3 ms |  28,474 |
| 31 | Evariops.Kubernetes.KubernetesApi.SendAsync @43…Evariops.Kubernetes.KubernetesApi.PatchCoreAsync |  ~5.0 ms |  0.6% |       5 |   2.1 ms |  28,474 |
|  8 | Evariops.Kubernetes.MergePatch.EquivalentObject @114 ← Evariops.Kubernetes.MergePatch.Diff       |  ~4.0 ms |  0.5% |       4 |   4.8 ms |  28,474 |
| 16 | Evariops.Kubernetes.MergePatch.Skip @277 ← Evariops.Kubernetes.MergePatch.WriteObjectDiff        |  ~3.0 ms |  0.4% |       3 |   2.2 ms | 142,370 |
| 26 | Evariops.Kubernetes.Internal.JsonBodyContent.Of…Evariops.Kubernetes.KubernetesApi.PatchCoreAsync |  ~3.0 ms |  0.4% |       3 |   4.4 ms |  28,474 |

## Where memory is allocated: places by bytes

| id | place @call line ← caller                                                                        |      bytes | share |   calls |   per call |
|---:|:-------------------------------------------------------------------------------------------------|-----------:|------:|--------:|-----------:|
|  6 | Evariops.Kubernetes.Operators.StatusWriter.Writ….Kubernetes.Profiles.Scenarios.StatusWritesAsync | 168.94 MiB | 40.6% | 200,000 |      886 B |
|  4 | Evariops.Kubernetes.Profiles.Scenarios.StatusWritesAsync @20 ← Program.<Main>$                   | 106.85 MiB | 25.7% |       1 | 106.85 MiB |
| 66 | Evariops.Kubernetes.Internal.JsonCodec.Deserial…ops.Kubernetes.Operators.StatusWriter.WriteAsync |  38.20 MiB |  9.2% |  71,526 |      560 B |
| 32 | Evariops.Kubernetes.KubernetesApi.SendCoreAsync…73 ← Evariops.Kubernetes.KubernetesApi.SendAsync |  19.99 MiB |  4.8% |  28,474 |      736 B |
| 65 | Evariops.Kubernetes.Internal.JsonBodyContent.Of…ops.Kubernetes.Operators.StatusWriter.WriteAsync |  18.55 MiB |  4.5% |  71,526 |      272 B |
| 37 | Evariops.Kubernetes.Internal.JsonCodec.Deserial…09 ← Evariops.Kubernetes.KubernetesApi.ReadAsync |  15.21 MiB |  3.7% |  28,474 |      560 B |
| 27 | Evariops.Kubernetes.Internal.RequestUri.Of @435…Evariops.Kubernetes.KubernetesApi.PatchCoreAsync |  14.56 MiB |  3.5% |  28,474 |      536 B |
|  7 | Evariops.Kubernetes.MergePatch.Diff @152 ← Evariops.Kubernetes.Operators.StatusWriter.WriteAsync |   8.48 MiB |  2.0% |  28,474 |      312 B |
| 26 | Evariops.Kubernetes.Internal.JsonBodyContent.Of…Evariops.Kubernetes.KubernetesApi.PatchCoreAsync |   7.41 MiB |  1.8% |  28,474 |      273 B |
| 25 | Evariops.Kubernetes.KubernetesApi.PatchCoreAsyn…ops.Kubernetes.Operators.StatusWriter.WriteAsync |   7.17 MiB |  1.7% |  28,474 |      264 B |
| 36 | Evariops.Kubernetes.KubernetesApi.ReadBodyAsync…08 ← Evariops.Kubernetes.KubernetesApi.ReadAsync |   5.21 MiB |  1.3% |  28,474 |      192 B |
| 33 | Evariops.Kubernetes.KubernetesApi.AuthorizeAsyn… Evariops.Kubernetes.KubernetesApi.SendCoreAsync |   4.56 MiB |  1.1% |  28,474 |      168 B |
|  0 | (outside)                                                                                        |  784.9 KiB |  0.2% |       0 |            |
| 31 | Evariops.Kubernetes.KubernetesApi.SendAsync @43…Evariops.Kubernetes.KubernetesApi.PatchCoreAsync |    5.7 KiB |  0.0% |  28,474 |        0 B |
|  3 | Program.<Main>$                                                                                  |    4.6 KiB |  0.0% |       1 |    4.6 KiB |

## Methods, all their places summed, by work with what they call

| method                                                   |     calls | own work | tree work | cpu       | tree cpu  |      bytes | tree bytes | source                                                        |
|:---------------------------------------------------------|----------:|---------:|----------:|:----------|:----------|-----------:|-----------:|:--------------------------------------------------------------|
| Program.<Main>$                                          |         1 |  34.3 µs |  759.2 ms | < 3.1 ms  | 622.8 ms  |    4.6 KiB | 415.15 MiB | bench/profiles/Program.cs:13                                  |
| Evariops.Kubernetes.Profiles.Scenarios.StatusWritesAsync |         1 | 138.8 ms |  759.2 ms | 89.7 ms   | 622.8 ms  | 106.85 MiB | 415.15 MiB | bench/profiles/Program.cs:138                                 |
| Evariops.Kubernetes.Operators.StatusWriter.WriteAsync    |   200,000 | 381.5 ms |  620.3 ms | 389.6 ms  | 533.1 ms  | 168.94 MiB | 308.29 MiB | src/Evariops.Kubernetes/Operators/StatusWriter.cs:114         |
| Evariops.Kubernetes.MergePatch.Diff                      |   100,000 |  42.6 ms |  103.5 ms | 14.9 ms   | 50.8 ms   |   8.48 MiB |   8.48 MiB | src/Evariops.Kubernetes.Client/Patches/MergePatch.cs:103      |
| Evariops.Kubernetes.KubernetesApi.PatchCoreAsync         |   100,000 |   9.5 ms |   70.8 ms | ~3.0 ms   | 53.8 ms   |   7.17 MiB |  74.12 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.Verbs.cs:429     |
| Evariops.Kubernetes.Internal.JsonCodec.Deserialize       |   100,000 |  67.8 ms |   67.8 ms | 53.8 ms   | 53.8 ms   |  53.41 MiB |  53.41 MiB | src/Evariops.Kubernetes.Client/Internal/JsonCodec.cs:25       |
| Evariops.Kubernetes.MergePatch.WriteObjectDiff           |   200,000 |  32.1 ms |   45.5 ms | 16.9 ms   | 26.9 ms   |        0 B |        0 B | src/Evariops.Kubernetes.Client/Patches/MergePatch.cs:261      |
| Evariops.Kubernetes.KubernetesApi.ReadAsync              |   100,000 |   2.3 ms |   28.7 ms | ~5.0 ms   | 27.9 ms   |      120 B |  20.42 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.cs:508           |
| Evariops.Kubernetes.MergePatch.EquivalentObject          |   300,000 |  17.2 ms |   24.4 ms | ~6.0 ms   | 11.0 ms   |        0 B |        0 B | src/Evariops.Kubernetes.Client/Patches/MergePatch.cs:183      |
| Evariops.Kubernetes.KubernetesApi.SendAsync              |   100,000 |   2.1 ms |   21.1 ms | ~5.0 ms   | 12.9 ms   |    5.7 KiB |  24.56 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.cs:258           |
| Evariops.Kubernetes.KubernetesApi.SendCoreAsync          |   100,000 |  14.7 ms |   19.0 ms | ~7.0 ms   | ~8.0 ms   |  19.99 MiB |  24.55 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.cs:294           |
| Evariops.Kubernetes.MergePatch.EquivalentValue           |   600,000 |   6.8 ms |   14.7 ms | ~4.9 ms   | ~6.9 ms   |        0 B |        0 B | src/Evariops.Kubernetes.Client/Patches/MergePatch.cs:211      |
| Evariops.Kubernetes.Internal.JsonBodyContent.Of          |   100,000 |  14.6 ms |   14.6 ms | ~5.0 ms   | ~5.0 ms   |  25.96 MiB |  25.96 MiB | src/Evariops.Kubernetes.Client/Internal/JsonBodyContent.cs:36 |
| Evariops.Kubernetes.MergePatch.Skip                      | 2,100,000 |   9.5 ms |    9.5 ms | ~8.0 ms   | ~8.0 ms   |        0 B |        0 B | src/Evariops.Kubernetes.Client/Patches/MergePatch.cs:152      |
| Evariops.Kubernetes.KubernetesApi.ReadBodyAsync          |   100,000 |   6.7 ms |    6.7 ms | ~6.0 ms   | ~6.0 ms   |   5.21 MiB |   5.21 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.cs:475           |
| Evariops.Kubernetes.Internal.RequestUri.Of               |   100,000 |   5.5 ms |    6.7 ms | ~6.0 ms   | ~7.0 ms   |  14.56 MiB |  14.56 MiB | src/Evariops.Kubernetes.Client/Internal/RequestUri.cs:10      |
| Evariops.Kubernetes.KubernetesApi.AuthorizeAsync         |   100,000 |   3.2 ms |    3.2 ms | ~987.2 µs | ~987.2 µs |   4.56 MiB |   4.56 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.cs:427           |
| Evariops.Kubernetes.Internal.RequestUri.AppendSegment    |   200,000 |   2.9 ms |    2.9 ms | ~996.4 µs | ~996.4 µs |        0 B |        0 B | src/Evariops.Kubernetes.Client/Internal/RequestUri.cs:52      |
| Evariops.Kubernetes.KubernetesApi.AddHeaders             |   100,000 |   1.2 ms |    1.2 ms | < 3.1 ms  | < 3.1 ms  |        0 B |        0 B | src/Evariops.Kubernetes.Client/KubernetesApi.cs:448           |
| Evariops.Kubernetes.ResourceDescriptor.Label             |   100,000 | 442.7 µs |  442.8 µs | < 3.1 ms  | < 3.1 ms  |       56 B |       56 B | src/Evariops.Kubernetes.Client/ResourceDescriptor.cs:81       |

## Hot paths: the places that burn the most CPU (ten samples or more), from the root

1. `6` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.StatusWritesAsync @20 > Evariops.Kubernetes.Operators.StatusWriter`1.WriteAsync @148: 389.6 ms CPU, 381.5 ms work
2. `4` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.StatusWritesAsync @20: 89.7 ms CPU, 138.8 ms work
3. `66` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.StatusWritesAsync @20 > Evariops.Kubernetes.Operators.StatusWriter`1.WriteAsync @148 > Evariops.Kubernetes.Internal.JsonCodec.Deserialize @158: 36.9 ms CPU, 48.1 ms work
4. `37` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.StatusWritesAsync @20 > Evariops.Kubernetes.Operators.StatusWriter`1.WriteAsync @148 > Evariops.Kubernetes.KubernetesApi.PatchCoreAsync @158 > Evariops.Kubernetes.KubernetesApi.ReadAsync @441 > Evariops.Kubernetes.Internal.JsonCodec.Deserialize @509: 17.0 ms CPU, 19.7 ms work
5. `7` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.StatusWritesAsync @20 > Evariops.Kubernetes.Operators.StatusWriter`1.WriteAsync @148 > Evariops.Kubernetes.MergePatch.Diff @152: 14.9 ms CPU, 15.4 ms work

## Types allocated (estimated from the runtime's sampling, all threads)

Bytes within about 1/√samples; objects rougher, as a type's objects differ in size (README.md, alloc-types.tsv).

| type                                                                                             | kind  | estimated bytes | estimated objects |   samples |
|:-------------------------------------------------------------------------------------------------|:------|----------------:|------------------:|----------:|
| String                                                                                           | small |      102.05 MiB |         2,305,447 | 2,305,447 |
| Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1ObjectMeta                               | small |       52.64 MiB |           300,001 |   300,001 |
| Char[]                                                                                           | small |       38.91 MiB |           200,008 |   200,008 |
| UInt8[]                                                                                          | small |       26.72 MiB |           100,316 |   100,316 |
| System_Net_Http_System_Net_Http_Headers_HeaderEntry[]                                            | small |       25.18 MiB |           300,000 |   300,000 |
| Evariops_Kubernetes_Profiles_Evariops_Kubernetes_Profiles_Gadget                                 | small |       16.02 MiB |           300,001 |   300,001 |
| System_Collections_Concurrent_ConcurrentDiction…s_Profiles_Evariops_Kubernetes_Profiles_Gadget>> | small |       12.21 MiB |           200,000 |   200,000 |
| System_Net_Http_System_Net_Http_Headers_HttpContentHeaders                                       | small |       12.21 MiB |           200,000 |   200,000 |
| System_Net_Http_System_Net_Http_Headers_HttpHeaders_HeaderStoreItemInfo                          | small |       12.21 MiB |           400,000 |   400,000 |
| Evariops_Kubernetes_Profiles_Evariops_Kubernetes_Profiles_GadgetStatus                           | small |       11.44 MiB |           300,001 |   300,001 |

## Allocation sites: where each type is allocated, by line

| site                                                                                             | type                                                                                             |   objects |     bytes |        places |
|:-------------------------------------------------------------------------------------------------|:-------------------------------------------------------------------------------------------------|----------:|----------:|--------------:|
| System.String.CreateStringFromEncoding (String.cs:552)                                           | String                                                                                           | 2,103,603 | 73.55 MiB |  -1 3 37 4 66 |
| Evariops.Kubernetes.Models.V1ObjectMeta.SimdJso…Kubernetes.Models.V1ObjectMeta.SimdJson.g.cs:24) | Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1ObjectMeta                               |   300,001 | 52.64 MiB |       37 4 66 |
| System.Text.StringBuilder..ctor (StringBuilder.cs:165)                                           | Char[]                                                                                           |   200,000 | 38.91 MiB |       25 27 6 |
| System.Text.StringBuilder.ToString (StringBuilder.cs:324)                                        | String                                                                                           |   200,000 | 28.23 MiB |       25 27 6 |
| System.Buffers.ArrayBufferWriter..ctor (ArrayBufferWriter.cs:48)                                 | UInt8[]                                                                                          |   100,000 | 26.70 MiB |           6 7 |
| System.Net.Http.Headers.HttpHeaders.GetValueRefOrAddDefault (HttpHeaders.cs:1542)                | System_Net_Http_System_Net_Http_Headers_HeaderEntry[]                                            |   300,000 | 25.18 MiB | 26 32 33 6 65 |
| System.Activator.CreateInstance (Activator.NativeAot.cs:55)                                      | Evariops_Kubernetes_Profiles_Evariops_Kubernetes_Profiles_Gadget                                 |   300,001 | 16.02 MiB |       37 4 66 |
| System.Net.Http.Headers.HttpHeaders.CreateAndAddHeaderToStore (HttpHeaders.cs:781)               | System_Net_Http_System_Net_Http_Headers_HttpHeaders_HeaderStoreItemInfo                          |   400,000 | 12.21 MiB | 26 32 33 36 6 |
| System.Net.Http.HttpContent.get_Headers (HttpContent.cs:68)                                      | System_Net_Http_System_Net_Http_Headers_HttpContentHeaders                                       |   200,000 | 12.21 MiB |    26 32 6 65 |
| System.Collections.Concurrent.ConcurrentDictionary.TryAddInternal (ConcurrentDictionary.cs:979)  | System_Collections_Concurrent_ConcurrentDiction…s_Profiles_Evariops_Kubernetes_Profiles_Gadget>> |   199,999 | 12.21 MiB |             6 |

## The budget: 15 methods only counted or muted, their time given to their callers

| method                                                | mode             |     calls |
|:------------------------------------------------------|:-----------------|----------:|
| Evariops.Kubernetes.MergePatch.Skip                   | counted          | 2,100,000 |
| Evariops.Kubernetes.MergePatch.EquivalentValue        | counted-at-sites |   600,000 |
| Evariops.Kubernetes.MergePatch.EquivalentObject       | counted-at-sites |   300,000 |
| Evariops.Kubernetes.Internal.RequestUri.AppendSegment | counted-at-sites |   200,000 |
| Evariops.Kubernetes.MergePatch.WriteObjectDiff        | counted          |   200,000 |
| Evariops.Kubernetes.Internal.RequestUri.Of            | counted-at-sites |   100,000 |
| Evariops.Kubernetes.KubernetesApi.AddHeaders          | counted-at-sites |   100,000 |
| Evariops.Kubernetes.KubernetesApi.AuthorizeAsync      | async-counted    |   100,000 |
| Evariops.Kubernetes.KubernetesApi.PatchCoreAsync      | async-counted    |   100,000 |
| Evariops.Kubernetes.KubernetesApi.ReadAsync           | async-counted    |   100,000 |

