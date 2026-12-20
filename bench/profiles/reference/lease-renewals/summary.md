# Evariops.Kubernetes.Profiles: evprof summary

The trace's first page. README.md says what every file and column means; each `id` is a row of places.tsv (`evprof tree --root <id>`, `evprof method <name>`, `evprof callers <name>` dig in). Times are on a thread (work) or suspended (wait); CPU is sampled; bytes by place are exact, types allocated estimated.

## Run

- Evariops.Kubernetes.Profiles, pid 1379544, Native AOT, .NET 11.0.1, Bluefin x64, 32 processors.
- Trace taken at exit, exit code 0, after 557.9 ms.
- CPU: 618.5 ms (604.4 ms user, 14.1 ms system), 1.11 cores on average.
- CPU sampled: 600 samples weighing 608.1 ms of CPU (each sample its thread's CPU since its previous one); 389.6 ms in the program's places, 0 ns in (outside), 215.6 ms the profiler's work, 3.0 ms on threads the ledger never saw (runtime, GC, JIT, code not woven).
- Memory: 590.30 MiB allocated (runtime): 586.81 MiB posted to places (791.3 KiB of it outside framed code), 2.72 MiB the ledger's and its trace's own, 798.7 KiB unattributed (threads the ledger never saw: the runtime's, and those that never ran woven code); GC 35/1/0 (gen0/1/2), 6.0 ms paused; peak RSS 42.23 MiB.
- Ledger: clock exact (the processor's counter: lfence, rdtsc), its boundaries 2.7% of the program's time (limit 5.0%), its own threads 54.6 ms of CPU measured (8.8% of the process's), and 215.6 ms sampled on every thread while it worked for the profiler (the writing of the trace, the allocations' listener and wrappers too: the cost to take), 67 places, 1,797 methods, 24 counted, 9 muted.

## Warnings

- The profiler took 35 % of the process's CPU (cpu.cpu_ns_profiler: its threads, the trace's writings, and its allocation wrappers on the program's threads); exact allocation sites cost the most: --alloc-sites with a mean in bytes samples them.
- A short run, under a second: the ledger weighs its boundaries for about 20 ms at start-up and makes its first cut of the budget at 300 ms, a large part of a run this short; its own CPU (cpu_ns_profiler) weighs more than it would on a longer run.
- 9 methods were muted by the budget: their calls are not counted, and their time and bytes are their caller's (mode muted in methods.tsv).
- 24 methods were only counted to hold the cost limit: their calls are exact; their time is observed (observed > 0) or their caller's, and their bytes are their caller's.

## How far to trust these figures

- **Exact**: calls, bytes by place (the thread's own counter), `work` as time on a thread (blocked time included), waits of async methods.
- **Estimated**: CPU, from samples, about 95 % within: Evariops.Kubernetes.KubernetesApi.PutAsync 160.4 ms ± 15.9% (160 samples); Evariops.Kubernetes.KubernetesApi.PutAsync 100.6 ms ± 20.4% (97 samples); Evariops.Kubernetes.Profiles.Scenarios.LeaseRenewalsAsync 40.8 ms ± 31.6% (41 samples). Fewer samples, wider: `~` marks under ten.
- **Not CPU**: `blocked` (work the samples cannot cover: a lock, a sleep, synchronous I/O); a thread the GC stopped counts as blocked too (6.0 ms of pauses in this run; `blocked` says how much of a place's they explain, about and at most, where it is a tenth or more: `places.tsv` `gc_pause_estimate_ns`, `gc_pause_bound_ns`).
- **What the profiler cost**: its own code (boundaries, clock) 9.4% of the CPU sampled, measured; with the code around them, slower once woven (calls no longer inlined, larger methods), likely 18.8% to 56.3% in all (2 to 6 times its own code: what a server lost, measured with and without evprof); its boundaries 2.7% of the program's time by its own estimate, which prices them as weighed alone and is low where much else is in flight; 34.9% of the CPU sampled in its own work; 0.5% of the bytes. Woven async methods' state machines carry 12 to 16 bytes more each (counted in their place's bytes). For the exact loss, measure the program without evprof under the same load.

## Where the time goes: places by own work

`share` is of the work of framed code, not of the run's wall time; `cpu` is estimated from samples: `< x` when none fell there (x the most that can hide under none), `~` under ten samples; `blocked` is the least of the work the samples cannot cover (about 95 %), empty where the sampling cannot tell it from CPU.

| id | place @call line ← caller                                                                        |   calls |     work | share | per call | cpu      | blocked   |      bytes |
|---:|:-------------------------------------------------------------------------------------------------|--------:|---------:|------:|---------:|:---------|:----------|-----------:|
| 35 | Evariops.Kubernetes.KubernetesApi.PutAsync @162…Kubernetes.Profiles.Scenarios.LeaseRenewalsAsync | 116,739 | 152.7 ms | 27.5% |   1.3 µs | 160.4 ms |           | 321.52 MiB |
| 17 | Evariops.Kubernetes.KubernetesApi.PutAsync @296…Kubernetes.Coordination.ResourceLease.RenewAsync |  83,261 | 110.7 ms | 19.9% |   1.3 µs | 100.6 ms |           | 182.95 MiB |
|  4 | Evariops.Kubernetes.Profiles.Scenarios.LeaseRenewalsAsync @21 ← Program.<Main>$                  |       1 |  41.1 ms |  7.4% |  41.1 ms | 40.8 ms  |           |  20.50 MiB |
| 39 | Evariops.Kubernetes.Internal.JsonCodec.Deserialize ← Evariops.Kubernetes.KubernetesApi.PutAsync  |       0 |  27.7 ms |  5.0% |          | < 3.0 ms | ≥ 24.7 ms |        0 B |
| 40 | Evariops.Kubernetes.Models.V1Lease.SimdJsonTryR…ariops.Kubernetes.Internal.JsonCodec.Deserialize |       0 |  26.1 ms |  4.7% |          | < 3.0 ms | ≥ 23.1 ms |        0 B |
| 22 | Evariops.Kubernetes.Models.V1Lease.SimdJsonTryR…ariops.Kubernetes.Internal.JsonCodec.Deserialize |  83,260 |  24.2 ms |  4.4% |   291 ns | ~7.0 ms  | ≥ 10.6 ms |  34.94 MiB |
| 21 | Evariops.Kubernetes.Internal.JsonCodec.Deserial…343 ← Evariops.Kubernetes.KubernetesApi.PutAsync |  83,260 |  23.6 ms |  4.3% |   284 ns | 18.9 ms  |           |        0 B |
| 16 | Evariops.Kubernetes.Coordination.ResourceLease.…Kubernetes.Profiles.Scenarios.LeaseRenewalsAsync |  83,261 |  22.5 ms |  4.1% |   270 ns | 16.9 ms  |           |  14.61 MiB |
| 45 | Evariops.Kubernetes.Models.V1Lease.SimdJsonWrite ← Evariops.Kubernetes.KubernetesApi.PutAsync    |       0 |  15.6 ms |  2.8% |          | < 3.0 ms | ≥ 12.5 ms |        0 B |
| 41 | Evariops.Kubernetes.Models.V1LeaseSpec.SimdJson…ariops.Kubernetes.Models.V1Lease.SimdJsonTryRead |       0 |  14.2 ms |  2.6% |          | < 3.0 ms | ≥ 11.2 ms |        0 B |
| 23 | Evariops.Kubernetes.Models.V1LeaseSpec.SimdJson…ariops.Kubernetes.Models.V1Lease.SimdJsonTryRead |  83,260 |  13.5 ms |  2.4% |   162 ns | ~8.0 ms  |           |  11.43 MiB |
| 18 | Evariops.Kubernetes.Models.V1Lease.SimdJsonWrite ← Evariops.Kubernetes.KubernetesApi.PutAsync    |  83,260 |  12.3 ms |  2.2% |   148 ns | 14.0 ms  |           |        0 B |
| 44 | Evariops.Kubernetes.Models.Rfc3339.TryParse ← E…ps.Kubernetes.Models.V1LeaseSpec.SimdJsonTryRead |       0 |  10.6 ms |  1.9% |          | < 3.0 ms | ≥ 7.6 ms  |        0 B |
| 19 | Evariops.Kubernetes.Models.V1LeaseSpec.SimdJson…Evariops.Kubernetes.Models.V1Lease.SimdJsonWrite |  83,260 |  10.0 ms |  1.8% |   120 ns | ~9.9 ms  |           |        0 B |
| 37 | Evariops.Kubernetes.Internal.RequestUri.Of ← Evariops.Kubernetes.KubernetesApi.PutAsync          |       0 |   9.3 ms |  1.7% |          | < 3.0 ms | ≥ 6.2 ms  |        0 B |
| 47 | Evariops.Kubernetes.Models.V1LeaseSpec.SimdJson…Evariops.Kubernetes.Models.V1Lease.SimdJsonWrite |       0 |   8.6 ms |  1.5% |          | < 3.0 ms | ≥ 5.6 ms  |        0 B |
| 46 | Evariops.Kubernetes.Internal.RequestUri.Of ← Evariops.Kubernetes.KubernetesApi.PutAsync          |       0 |   8.5 ms |  1.5% |          | < 3.0 ms | ≥ 5.5 ms  |        0 B |
| 24 | Evariops.Kubernetes.Models.Rfc3339.TryParse ← E…ps.Kubernetes.Models.V1LeaseSpec.SimdJsonTryRead | 166,520 |   7.9 ms |  1.4% |    48 ns | ~7.0 ms  |           |        0 B |
| 20 | Evariops.Kubernetes.Models.Rfc3339.TryFormat ← …iops.Kubernetes.Models.V1LeaseSpec.SimdJsonWrite | 166,520 |   6.2 ms |  1.1% |    37 ns | ~5.0 ms  |           |        0 B |
| 49 | Evariops.Kubernetes.Models.Rfc3339.TryFormat ← …iops.Kubernetes.Models.V1LeaseSpec.SimdJsonWrite |       0 |   4.4 ms |  0.8% |          | < 3.0 ms | ≥ 1.4 ms  |        0 B |

## Where the CPU goes: places by sampled CPU

`share` is of all the CPU sampled, the profiler's and the threads the ledger never saw included.

| id | place @call line ← caller                                                                        |      cpu | share | samples |     work |   calls |
|---:|:-------------------------------------------------------------------------------------------------|---------:|------:|--------:|---------:|--------:|
| 35 | Evariops.Kubernetes.KubernetesApi.PutAsync @162…Kubernetes.Profiles.Scenarios.LeaseRenewalsAsync | 160.4 ms | 26.4% |     160 | 152.7 ms | 116,739 |
| 17 | Evariops.Kubernetes.KubernetesApi.PutAsync @296…Kubernetes.Coordination.ResourceLease.RenewAsync | 100.6 ms | 16.5% |      97 | 110.7 ms |  83,261 |
|  4 | Evariops.Kubernetes.Profiles.Scenarios.LeaseRenewalsAsync @21 ← Program.<Main>$                  |  40.8 ms |  6.7% |      41 |  41.1 ms |       1 |
| 21 | Evariops.Kubernetes.Internal.JsonCodec.Deserial…343 ← Evariops.Kubernetes.KubernetesApi.PutAsync |  18.9 ms |  3.1% |      18 |  23.6 ms |  83,260 |
| 16 | Evariops.Kubernetes.Coordination.ResourceLease.…Kubernetes.Profiles.Scenarios.LeaseRenewalsAsync |  16.9 ms |  2.8% |      16 |  22.5 ms |  83,261 |
| 18 | Evariops.Kubernetes.Models.V1Lease.SimdJsonWrite ← Evariops.Kubernetes.KubernetesApi.PutAsync    |  14.0 ms |  2.3% |      12 |  12.3 ms |  83,260 |
| 19 | Evariops.Kubernetes.Models.V1LeaseSpec.SimdJson…Evariops.Kubernetes.Models.V1Lease.SimdJsonWrite |  ~9.9 ms |  1.6% |       8 |  10.0 ms |  83,260 |
| 23 | Evariops.Kubernetes.Models.V1LeaseSpec.SimdJson…ariops.Kubernetes.Models.V1Lease.SimdJsonTryRead |  ~8.0 ms |  1.3% |       8 |  13.5 ms |  83,260 |
| 22 | Evariops.Kubernetes.Models.V1Lease.SimdJsonTryR…ariops.Kubernetes.Internal.JsonCodec.Deserialize |  ~7.0 ms |  1.1% |       7 |  24.2 ms |  83,260 |
| 24 | Evariops.Kubernetes.Models.Rfc3339.TryParse ← E…ps.Kubernetes.Models.V1LeaseSpec.SimdJsonTryRead |  ~7.0 ms |  1.1% |       7 |   7.9 ms | 166,520 |
| 20 | Evariops.Kubernetes.Models.Rfc3339.TryFormat ← …iops.Kubernetes.Models.V1LeaseSpec.SimdJsonWrite |  ~5.0 ms |  0.8% |       5 |   6.2 ms | 166,520 |
|  5 | Evariops.Kubernetes.Coordination.LeaseManager.T…Kubernetes.Profiles.Scenarios.LeaseRenewalsAsync |  ~1.0 ms |  0.2% |       1 | 144.6 µs |       1 |

## Where memory is allocated: places by bytes

| id | place @call line ← caller                                                                        |      bytes | share |   calls |  per call |
|---:|:-------------------------------------------------------------------------------------------------|-----------:|------:|--------:|----------:|
| 35 | Evariops.Kubernetes.KubernetesApi.PutAsync @162…Kubernetes.Profiles.Scenarios.LeaseRenewalsAsync | 321.52 MiB | 54.8% | 116,739 |   2.8 KiB |
| 17 | Evariops.Kubernetes.KubernetesApi.PutAsync @296…Kubernetes.Coordination.ResourceLease.RenewAsync | 182.95 MiB | 31.2% |  83,261 |   2.3 KiB |
| 22 | Evariops.Kubernetes.Models.V1Lease.SimdJsonTryR…ariops.Kubernetes.Internal.JsonCodec.Deserialize |  34.94 MiB |  6.0% |  83,260 |     440 B |
|  4 | Evariops.Kubernetes.Profiles.Scenarios.LeaseRenewalsAsync @21 ← Program.<Main>$                  |  20.50 MiB |  3.5% |       1 | 20.50 MiB |
| 16 | Evariops.Kubernetes.Coordination.ResourceLease.…Kubernetes.Profiles.Scenarios.LeaseRenewalsAsync |  14.61 MiB |  2.5% |  83,261 |     184 B |
| 23 | Evariops.Kubernetes.Models.V1LeaseSpec.SimdJson…ariops.Kubernetes.Models.V1Lease.SimdJsonTryRead |  11.43 MiB |  1.9% |  83,260 |     144 B |
|  0 | (outside)                                                                                        |  791.3 KiB |  0.1% |       0 |           |
|  7 | Evariops.Kubernetes.KubernetesApi.CreateAsync @…ops.Kubernetes.KubernetesApi.CreateIfAbsentAsync |   67.2 KiB |  0.0% |       1 |  67.2 KiB |
|  5 | Evariops.Kubernetes.Coordination.LeaseManager.T…Kubernetes.Profiles.Scenarios.LeaseRenewalsAsync |    6.4 KiB |  0.0% |       1 |   6.4 KiB |
|  3 | Program.<Main>$                                                                                  |    4.6 KiB |  0.0% |       1 |   4.6 KiB |
| 11 | Evariops.Kubernetes.Internal.JsonCodec.Deserial… ← Evariops.Kubernetes.KubernetesApi.CreateAsync |    2.9 KiB |  0.0% |       1 |   2.9 KiB |
|  8 | Evariops.Kubernetes.Models.V1Lease.SimdJsonWrite ← Evariops.Kubernetes.KubernetesApi.CreateAsync |    1.4 KiB |  0.0% |       1 |   1.4 KiB |
| 12 | Evariops.Kubernetes.Models.V1Lease.SimdJsonTryR…ariops.Kubernetes.Internal.JsonCodec.Deserialize |      440 B |  0.0% |       1 |     440 B |
| 13 | Evariops.Kubernetes.Models.V1LeaseSpec.SimdJson…ariops.Kubernetes.Models.V1Lease.SimdJsonTryRead |      144 B |  0.0% |       1 |     144 B |
| 36 | Evariops.Kubernetes.KubernetesApi.StopInformers…Kubernetes.Profiles.Scenarios.LeaseRenewalsAsync |       56 B |  0.0% |       1 |      56 B |

## Methods, all their places summed, by work with what they call

| method                                                        |   calls | own work | tree work | cpu      | tree cpu |      bytes | tree bytes | source                                                                                           |
|:--------------------------------------------------------------|--------:|---------:|----------:|:---------|:---------|-----------:|-----------:|:-------------------------------------------------------------------------------------------------|
| Program.<Main>$                                               |       1 |  31.9 µs |  554.9 ms | < 3.0 ms | 389.6 ms |    4.6 KiB | 586.03 MiB | bench/profiles/Program.cs:13                                                                     |
| Evariops.Kubernetes.Profiles.Scenarios.LeaseRenewalsAsync     |       1 |  41.1 ms |  554.9 ms | 40.8 ms  | 389.6 ms |  20.50 MiB | 586.03 MiB | bench/profiles/Program.cs:156                                                                    |
| Evariops.Kubernetes.KubernetesApi.PutAsync                    | 200,000 | 263.3 ms |  491.0 ms | 261.0 ms | 330.8 ms | 504.47 MiB | 550.84 MiB | src/Evariops.Kubernetes.Client/KubernetesApi.Verbs.cs:332                                        |
| Evariops.Kubernetes.Coordination.ResourceLease.RenewAsync     | 200,000 |  22.5 ms |  241.8 ms | 16.9 ms  | 187.3 ms |  14.61 MiB | 243.93 MiB | src/Evariops.Kubernetes/Coordination/LeaseManager.cs:280                                         |
| Evariops.Kubernetes.Internal.JsonCodec.Deserialize            | 200,001 |  51.4 ms |  137.4 ms | 18.9 ms  | 40.8 ms  |    2.9 KiB |  46.37 MiB | src/Evariops.Kubernetes.Client/Internal/JsonCodec.cs:25                                          |
| Evariops.Kubernetes.Models.V1Lease.SimdJsonTryRead            | 200,001 |  50.3 ms |   96.7 ms | ~7.0 ms  | 21.9 ms  |  34.94 MiB |  46.37 MiB | (generated) Evariops.Formats.SimdJson.SourceGen…riops.Kubernetes.Models.V1Lease.SimdJson.g.cs:18 |
| Evariops.Kubernetes.Models.V1Lease.SimdJsonWrite              | 200,001 |  27.9 ms |   57.1 ms | 14.0 ms  | 28.9 ms  |    1.4 KiB |    1.4 KiB | (generated) Evariops.Formats.SimdJson.SourceGen…riops.Kubernetes.Models.V1Lease.SimdJson.g.cs:87 |
| Evariops.Kubernetes.Models.V1LeaseSpec.SimdJsonTryRead        | 200,001 |  27.7 ms |   46.3 ms | ~8.0 ms  | 14.9 ms  |  11.43 MiB |  11.43 MiB | (generated) Evariops.Formats.SimdJson.SourceGen…s.Kubernetes.Models.V1LeaseSpec.SimdJson.g.cs:18 |
| Evariops.Kubernetes.Models.V1LeaseSpec.SimdJsonWrite          | 200,001 |  18.6 ms |   29.2 ms | ~9.9 ms  | 14.9 ms  |        0 B |        0 B | (generated) Evariops.Formats.SimdJson.SourceGen….Kubernetes.Models.V1LeaseSpec.SimdJson.g.cs:137 |
| Evariops.Kubernetes.Internal.RequestUri.Of                    | 200,001 |  17.8 ms |   22.6 ms | < 3.0 ms | < 3.0 ms |        0 B |        0 B | src/Evariops.Kubernetes.Client/Internal/RequestUri.cs:10                                         |
| Evariops.Kubernetes.Models.Rfc3339.TryParse                   | 400,002 |  18.6 ms |   18.6 ms | ~7.0 ms  | ~7.0 ms  |        0 B |        0 B | src/Evariops.Kubernetes.Client/Models/Rfc3339.cs:17                                              |
| Evariops.Kubernetes.Models.Rfc3339.TryFormat                  | 400,002 |  10.6 ms |   10.6 ms | ~5.0 ms  | ~5.0 ms  |        0 B |        0 B | src/Evariops.Kubernetes.Client/Models/Rfc3339.cs:88                                              |
| Evariops.Kubernetes.Internal.RequestUri.AppendSegment         | 400,001 |   4.8 ms |    4.8 ms | < 3.0 ms | < 3.0 ms |        0 B |        0 B | src/Evariops.Kubernetes.Client/Internal/RequestUri.cs:52                                         |
| Evariops.Kubernetes.Coordination.LeaseManager.TryAcquireAsync |       1 | 144.6 µs |  284.8 µs | ~1.0 ms  | ~1.0 ms  |    6.4 KiB |   78.5 KiB | src/Evariops.Kubernetes/Coordination/LeaseManager.cs:98                                          |
| Evariops.Kubernetes.KubernetesApi.CreateIfAbsentAsync         |       1 |   1.6 µs |  140.2 µs | < 3.0 ms | < 3.0 ms |        0 B |   72.1 KiB | src/Evariops.Kubernetes.Client/KubernetesApi.Verbs.cs:249                                        |
| Evariops.Kubernetes.KubernetesApi.CreateAsync                 |       1 | 120.7 µs |  138.7 µs | < 3.0 ms | < 3.0 ms |   67.2 KiB |   72.1 KiB | src/Evariops.Kubernetes.Client/KubernetesApi.Verbs.cs:225                                        |
| Evariops.Kubernetes.KubernetesApi.StopInformers               |       1 |   3.4 µs |    3.4 µs | < 3.0 ms | < 3.0 ms |       56 B |       56 B | src/Evariops.Kubernetes.Client/KubernetesApi.Informers.cs:50                                     |
| Evariops.Kubernetes.Coordination.LeadershipTerm.Of            |       1 |    30 ns |     30 ns | < 3.0 ms | < 3.0 ms |        0 B |        0 B | src/Evariops.Kubernetes/Coordination/LeadershipTerm.cs:50                                        |

## Hot paths: the places that burn the most CPU (ten samples or more), from the root

1. `35` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.LeaseRenewalsAsync @21 > Evariops.Kubernetes.KubernetesApi.PutAsync @162: 160.4 ms CPU, 152.7 ms work
2. `17` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.LeaseRenewalsAsync @21 > Evariops.Kubernetes.Coordination.ResourceLease.RenewAsync @162 > Evariops.Kubernetes.KubernetesApi.PutAsync @296: 100.6 ms CPU, 110.7 ms work
3. `4` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.LeaseRenewalsAsync @21: 40.8 ms CPU, 41.1 ms work
4. `21` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.LeaseRenewalsAsync @21 > Evariops.Kubernetes.Coordination.ResourceLease.RenewAsync @162 > Evariops.Kubernetes.KubernetesApi.PutAsync @296 > Evariops.Kubernetes.Internal.JsonCodec.Deserialize @343: 18.9 ms CPU, 23.6 ms work
5. `16` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.LeaseRenewalsAsync @21 > Evariops.Kubernetes.Coordination.ResourceLease.RenewAsync @162: 16.9 ms CPU, 22.5 ms work
6. `18` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.LeaseRenewalsAsync @21 > Evariops.Kubernetes.Coordination.ResourceLease.RenewAsync @162 > Evariops.Kubernetes.KubernetesApi.PutAsync @296 > Evariops.Kubernetes.Models.V1Lease.SimdJsonWrite: 14.0 ms CPU, 12.3 ms work

## Types allocated (estimated from the runtime's sampling, all threads)

Bytes within about 1/√samples; objects rougher, as a type's objects differ in size (README.md, alloc-types.tsv).

| type                                                                    | kind  | estimated bytes | estimated objects |   samples |
|:------------------------------------------------------------------------|:------|----------------:|------------------:|----------:|
| String                                                                  | small |      102.81 MiB |         1,605,447 | 1,605,447 |
| Char[]                                                                  | small |       77.82 MiB |           400,010 |   400,010 |
| System_Net_Http_System_Net_Http_Headers_HeaderEntry[]                   | small |       50.35 MiB |           600,003 |   600,003 |
| System_Threading_TimerQueueTimer                                        | small |       36.62 MiB |           400,002 |   400,002 |
| Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1ObjectMeta      | small |       35.10 MiB |           200,002 |   200,002 |
| System_Net_Http_System_Net_Http_Headers_HttpContentHeaders              | small |       24.41 MiB |           400,002 |   400,002 |
| System_Net_Http_System_Net_Http_Headers_HttpHeaders_HeaderStoreItemInfo | small |       24.41 MiB |           800,004 |   800,004 |
| Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1LeaseSpec       | small |       19.84 MiB |           200,002 |   200,002 |
| System_Threading_CancellationTokenSource                                | small |       18.31 MiB |           400,005 |   400,005 |
| System_Text_StringBuilder                                               | small |       18.31 MiB |           400,002 |   400,002 |

## Allocation sites: where each type is allocated, by line

| site                                                                                             | type                                                                    |   objects |     bytes |         places |
|:-------------------------------------------------------------------------------------------------|:------------------------------------------------------------------------|----------:|----------:|---------------:|
| System.Text.StringBuilder..ctor (StringBuilder.cs:165)                                           | Char[]                                                                  |   400,002 | 77.82 MiB |        17 35 7 |
| System.Text.StringBuilder.ToString (StringBuilder.cs:324)                                        | String                                                                  |   400,002 | 54.93 MiB |        17 35 7 |
| System.Net.Http.Headers.HttpHeaders.GetValueRefOrAddDefault (HttpHeaders.cs:1542)                | System_Net_Http_System_Net_Http_Headers_HeaderEntry[]                   |   600,003 | 50.35 MiB |        17 35 7 |
| System.String.CreateStringFromEncoding (String.cs:552)                                           | String                                                                  | 1,203,602 | 47.61 MiB | -1 12 13 17 22 |
| System.Threading.CancellationTokenSource.InitializeWithTimer (CancellationTokenSource.cs:221)    | System_Threading_TimerQueueTimer                                        |   400,002 | 36.62 MiB |   16 17 35 4 5 |
| Evariops.Kubernetes.Models.V1ObjectMeta.SimdJso…Kubernetes.Models.V1ObjectMeta.SimdJson.g.cs:24) | Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1ObjectMeta      |   200,001 | 35.10 MiB |    12 17 22 35 |
| System.Net.Http.Headers.HttpHeaders.CreateAndAddHeaderToStore (HttpHeaders.cs:781)               | System_Net_Http_System_Net_Http_Headers_HttpHeaders_HeaderStoreItemInfo |   800,004 | 24.41 MiB |        17 35 7 |
| System.Net.Http.HttpContent.get_Headers (HttpContent.cs:68)                                      | System_Net_Http_System_Net_Http_Headers_HttpContentHeaders              |   400,002 | 24.41 MiB |        17 35 7 |
| Evariops.Kubernetes.Models.V1LeaseSpec.SimdJson….Kubernetes.Models.V1LeaseSpec.SimdJson.g.cs:24) | Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1LeaseSpec       |   200,001 | 19.84 MiB |    13 17 23 35 |
| Evariops.Kubernetes.KubernetesApi+Deadline..cto…Evariops.Kubernetes.Client/KubernetesApi.cs:200) | System_Threading_CancellationTokenSource                                |   400,002 | 18.31 MiB |   16 17 35 4 5 |

## The budget: 17 methods only counted or muted, their time given to their callers

| method                                                | mode             |   calls |
|:------------------------------------------------------|:-----------------|--------:|
| Evariops.Kubernetes.Models.Rfc3339.TryFormat          | counted          | 400,002 |
| Evariops.Kubernetes.Models.Rfc3339.TryParse           | counted          | 400,002 |
| Evariops.Kubernetes.Internal.RequestUri.AppendSegment | counted-at-sites | 400,001 |
| Evariops.Kubernetes.Internal.JsonCodec.Deserialize    | counted          | 200,001 |
| Evariops.Kubernetes.Internal.RequestUri.Of            | counted-at-sites | 200,001 |
| Evariops.Kubernetes.KubernetesApi.AddHeaders          | counted-at-sites | 200,001 |
| Evariops.Kubernetes.KubernetesApi.AuthorizeAsync      | async-counted    | 200,001 |
| Evariops.Kubernetes.KubernetesApi.ReadAsync           | async-counted    | 200,001 |
| Evariops.Kubernetes.KubernetesApi.ReadBodyAsync       | async-counted    | 200,001 |
| Evariops.Kubernetes.KubernetesApi.SendAsync           | async-counted    | 200,001 |

