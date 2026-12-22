# Evariops.Kubernetes.Profiles: evprof summary

The trace's first page. README.md says what every file and column means; each `id` is a row of places.tsv (`evprof tree --root <id>`, `evprof method <name>`, `evprof callers <name>` dig in). Times are on a thread (work) or suspended (wait); CPU is sampled; bytes by place are exact, types allocated estimated.

## Run

- Evariops.Kubernetes.Profiles, pid 1379977, Native AOT, .NET 11.0.1, Bluefin x64, 32 processors.
- Trace taken at exit, exit code 0, after 271.9 ms.
- CPU: 368.0 ms (364.8 ms user, 3.2 ms system), 1.35 cores on average.
- CPU sampled: 306 samples weighing 354.6 ms of CPU (each sample its thread's CPU since its previous one); 266.2 ms in the program's places, 34.4 ms in (outside), 45.8 ms the profiler's work, 8.2 ms on threads the ledger never saw (runtime, GC, JIT, code not woven).
- Memory: 4.08 MiB allocated (runtime): 950.9 KiB posted to places (816.5 KiB of it outside framed code), 2.38 MiB the ledger's and its trace's own, 789.4 KiB unattributed (threads the ledger never saw: the runtime's, and those that never ran woven code); GC 0/0/0 (gen0/1/2), 0 ns paused; peak RSS 32.16 MiB.
- Ledger: clock exact (the processor's counter: lfence, rdtsc), its boundaries 67.5% of the program's time (limit 5.0%), its own threads 50.5 ms of CPU measured (13.7% of the process's), and 45.8 ms sampled on every thread while it worked for the profiler (the writing of the trace, the allocations' listener and wrappers too: the cost to take), 91 places, 1,797 methods, 46 counted, 11 muted.

## Warnings

- The profiler took 12 % of the process's CPU (cpu.cpu_ns_profiler: its threads, the trace's writings, and its allocation wrappers on the program's threads); exact allocation sites cost the most: --alloc-sites with a mean in bytes samples them.
- A short run, under a second: the ledger weighs its boundaries for about 20 ms at start-up and makes its first cut of the budget at 300 ms, a large part of a run this short; its own CPU (cpu_ns_profiler) weighs more than it would on a longer run.
- 11 methods were muted by the budget: their calls are not counted, and their time and bytes are their caller's (mode muted in methods.tsv).
- 46 methods were only counted to hold the cost limit: their calls are exact; their time is observed (observed > 0) or their caller's, and their bytes are their caller's.

## How far to trust these figures

- **Exact**: calls, bytes by place (the thread's own counter), `work` as time on a thread (blocked time included), waits of async methods.
- **Estimated**: CPU, from samples, about 95 % within: Evariops.Kubernetes.Operators.EventRecorder.Record 136.6 ms ± 18.1% (123 samples); Evariops.Kubernetes.Operators.EventRecorder+EventKey.GetHashCode 33.9 ms ± 37.8% (29 samples); Evariops.Kubernetes.Profiles.Scenarios.EventsAsync 32.9 ms ± 35.9% (32 samples). Fewer samples, wider: `~` marks under ten.
- **Not CPU**: `blocked` (work the samples cannot cover: a lock, a sleep, synchronous I/O); a thread the GC stopped counts as blocked too.
- **What the profiler cost**: its own code (boundaries, clock) 17.7% of the CPU sampled, measured; with the code around them, slower once woven (calls no longer inlined, larger methods), likely 35.4% to 95.0% in all (2 to 6 times its own code: what a server lost, measured with and without evprof); its boundaries 67.5% of the program's time by its own estimate, which prices them as weighed alone and is low where much else is in flight; 12.5% of the CPU sampled in its own work; 58.3% of the bytes. Woven async methods' state machines carry 12 to 16 bytes more each (counted in their place's bytes). For the exact loss, measure the program without evprof under the same load.

## Where the time goes: places by own work

`share` is of the work of framed code, not of the run's wall time; `cpu` is estimated from samples: `< x` when none fell there (x the most that can hide under none), `~` under ten samples; `blocked` is the least of the work the samples cannot cover (about 95 %), empty where the sampling cannot tell it from CPU.

| id | place @call line ← caller                                                                        |     calls |     work | share | per call | cpu      | blocked |    bytes |
|---:|:-------------------------------------------------------------------------------------------------|----------:|---------:|------:|---------:|:---------|--------:|---------:|
| 12 | Evariops.Kubernetes.Operators.EventRecorder.Rec…ariops.Kubernetes.Profiles.Scenarios.EventsAsync |   761,316 | 130.4 ms | 48.5% |   171 ns | 136.6 ms |         |  2.9 KiB |
|  4 | Evariops.Kubernetes.Profiles.Scenarios.EventsAsync @23 ← Program.<Main>$                         |         1 |  41.0 ms | 15.3% |  41.0 ms | 32.9 ms  |         | 54.6 KiB |
| 18 | Evariops.Kubernetes.Operators.EventRecorder+Eve…ariops.Kubernetes.Operators.EventRecorder.Record |   761,315 |  32.8 ms | 12.2% |    43 ns | 33.9 ms  |         |      0 B |
| 13 | Evariops.Kubernetes.Operators.EventRecorder.Tru…ariops.Kubernetes.Operators.EventRecorder.Record | 1,522,630 |  23.8 ms |  8.9% |    16 ns | 27.9 ms  |         |      0 B |
| 19 | Evariops.Kubernetes.Operators.EventRecorder.Sch…ariops.Kubernetes.Operators.EventRecorder.Record |   761,315 |  13.8 ms |  5.1% |    18 ns | 11.0 ms  |         |      0 B |
| 30 | Evariops.Kubernetes.Operators.EventRecorder+Eve…ariops.Kubernetes.Operators.EventRecorder.Record |   761,314 |  13.4 ms |  5.0% |    18 ns | 9.8 ms   |         |      0 B |
| 14 | Evariops.Kubernetes.Operators.EventRecorder.Tru…ariops.Kubernetes.Operators.EventRecorder.Record |   761,315 |  11.9 ms |  4.4% |    16 ns | 14.0 ms  |         |      0 B |
| 15 | Evariops.Kubernetes.Operators.EventRecorder.Eve…ariops.Kubernetes.Operators.EventRecorder.Record |         1 |   1.2 ms |  0.4% |   1.2 ms | < 3.5 ms |         |  2.4 KiB |
| 26 | Evariops.Kubernetes.KubernetesApi.CreateAsync @…es.Operators.EventRecorder.CreateOrContinueAsync |         1 | 266.9 µs |  0.1% | 266.9 µs | < 3.5 ms |         | 50.2 KiB |
| 58 | Evariops.Kubernetes.Operators.EventRecorder+Eve…ariops.Kubernetes.Profiles.Scenarios.EventsAsync |         0 | 141.9 µs |  0.1% |          | < 3.5 ms |         |      0 B |
| 47 | Evariops.Kubernetes.Operators.EventRecorder.Pat…ps.Kubernetes.Operators.EventRecorder.WriteAsync |         1 |  36.2 µs |  0.0% |  36.2 µs | < 3.5 ms |         |  7.5 KiB |
| 10 | Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRea…ariops.Kubernetes.Profiles.Scenarios.EventsAsync |         1 |  35.8 µs |  0.0% |  35.8 µs | < 3.5 ms |         |  2.9 KiB |
|  8 | Evariops.Kubernetes.Operators.EventRecorder.Wai…iops.Kubernetes.Operators.EventRecorder.RunAsync |         3 |  27.1 µs |  0.0% |   9.0 µs | < 3.5 ms |         |  3.2 KiB |
|  3 | Program.<Main>$                                                                                  |         1 |  25.3 µs |  0.0% |  25.3 µs | < 3.5 ms |         |  4.7 KiB |
| 27 | Evariops.Kubernetes.Models.Eventsv1Event.SimdJs… ← Evariops.Kubernetes.KubernetesApi.CreateAsync |         1 |  14.2 µs |  0.0% |  14.2 µs | < 3.5 ms |         |  2.1 KiB |
|  6 | Evariops.Kubernetes.Operators.EventRecorder.Run…ariops.Kubernetes.Profiles.Scenarios.EventsAsync |         1 |   9.6 µs |  0.0% |   9.6 µs | < 3.5 ms |         |    368 B |
| 24 | Evariops.Kubernetes.Operators.EventRecorder.Cre…ps.Kubernetes.Operators.EventRecorder.WriteAsync |         1 |   5.1 µs |  0.0% |   5.1 µs | < 3.5 ms |         |      0 B |
| 23 | Evariops.Kubernetes.Operators.EventRecorder.Wri…iops.Kubernetes.Operators.EventRecorder.RunAsync |         1 |   3.2 µs |  0.0% |   3.2 µs | < 3.5 ms |         |   1008 B |
| 31 | Evariops.Kubernetes.Models.Eventsv1Event.SimdJs… ← Evariops.Kubernetes.KubernetesApi.CreateAsync |         1 |   2.7 µs |  0.0% |   2.7 µs | < 3.5 ms |         |    832 B |
| 46 | Evariops.Kubernetes.Operators.EventRecorder.Wri…ps.Kubernetes.Operators.EventRecorder.FlushAsync |         1 |   2.4 µs |  0.0% |   2.4 µs | < 3.5 ms |         |     32 B |

## Where the CPU goes: places by sampled CPU

`share` is of all the CPU sampled, the profiler's and the threads the ledger never saw included.

| id | place @call line ← caller                                                                        |      cpu | share | samples |     work |     calls |
|---:|:-------------------------------------------------------------------------------------------------|---------:|------:|--------:|---------:|----------:|
| 12 | Evariops.Kubernetes.Operators.EventRecorder.Rec…ariops.Kubernetes.Profiles.Scenarios.EventsAsync | 136.6 ms | 38.5% |     123 | 130.4 ms |   761,316 |
|  0 | (outside)                                                                                        |  34.4 ms |  9.7% |      22 | 278.4 ms |         0 |
| 18 | Evariops.Kubernetes.Operators.EventRecorder+Eve…ariops.Kubernetes.Operators.EventRecorder.Record |  33.9 ms |  9.6% |      29 |  32.8 ms |   761,315 |
|  4 | Evariops.Kubernetes.Profiles.Scenarios.EventsAsync @23 ← Program.<Main>$                         |  32.9 ms |  9.3% |      32 |  41.0 ms |         1 |
| 13 | Evariops.Kubernetes.Operators.EventRecorder.Tru…ariops.Kubernetes.Operators.EventRecorder.Record |  27.9 ms |  7.9% |      25 |  23.8 ms | 1,522,630 |
| 14 | Evariops.Kubernetes.Operators.EventRecorder.Tru…ariops.Kubernetes.Operators.EventRecorder.Record |  14.0 ms |  3.9% |      14 |  11.9 ms |   761,315 |
| 19 | Evariops.Kubernetes.Operators.EventRecorder.Sch…ariops.Kubernetes.Operators.EventRecorder.Record |  11.0 ms |  3.1% |      11 |  13.8 ms |   761,315 |
| 30 | Evariops.Kubernetes.Operators.EventRecorder+Eve…ariops.Kubernetes.Operators.EventRecorder.Record |   9.8 ms |  2.8% |      10 |  13.4 ms |   761,314 |

## Where memory is allocated: places by bytes

| id | place @call line ← caller                                                                        |     bytes | share |   calls | per call |
|---:|:-------------------------------------------------------------------------------------------------|----------:|------:|--------:|---------:|
|  0 | (outside)                                                                                        | 816.5 KiB | 85.9% |       0 |          |
|  4 | Evariops.Kubernetes.Profiles.Scenarios.EventsAsync @23 ← Program.<Main>$                         |  54.6 KiB |  5.7% |       1 | 54.6 KiB |
| 26 | Evariops.Kubernetes.KubernetesApi.CreateAsync @…es.Operators.EventRecorder.CreateOrContinueAsync |  50.2 KiB |  5.3% |       1 | 50.2 KiB |
| 47 | Evariops.Kubernetes.Operators.EventRecorder.Pat…ps.Kubernetes.Operators.EventRecorder.WriteAsync |   7.5 KiB |  0.8% |       1 |  7.5 KiB |
|  3 | Program.<Main>$                                                                                  |   4.7 KiB |  0.5% |       1 |  4.7 KiB |
|  8 | Evariops.Kubernetes.Operators.EventRecorder.Wai…iops.Kubernetes.Operators.EventRecorder.RunAsync |   3.2 KiB |  0.3% |       3 |  1.1 KiB |
| 10 | Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRea…ariops.Kubernetes.Profiles.Scenarios.EventsAsync |   2.9 KiB |  0.3% |       1 |  2.9 KiB |
| 12 | Evariops.Kubernetes.Operators.EventRecorder.Rec…ariops.Kubernetes.Profiles.Scenarios.EventsAsync |   2.9 KiB |  0.3% | 761,316 |      0 B |
| 15 | Evariops.Kubernetes.Operators.EventRecorder.Eve…ariops.Kubernetes.Operators.EventRecorder.Record |   2.4 KiB |  0.3% |       1 |  2.4 KiB |
| 27 | Evariops.Kubernetes.Models.Eventsv1Event.SimdJs… ← Evariops.Kubernetes.KubernetesApi.CreateAsync |   2.1 KiB |  0.2% |       1 |  2.1 KiB |
| 23 | Evariops.Kubernetes.Operators.EventRecorder.Wri…iops.Kubernetes.Operators.EventRecorder.RunAsync |    1008 B |  0.1% |       1 |   1008 B |
| 31 | Evariops.Kubernetes.Models.Eventsv1Event.SimdJs… ← Evariops.Kubernetes.KubernetesApi.CreateAsync |     832 B |  0.1% |       1 |    832 B |
| 25 | Evariops.Kubernetes.Operators.EventRecorder.Bui…es.Operators.EventRecorder.CreateOrContinueAsync |     456 B |  0.0% |       1 |    456 B |
| 49 | Evariops.Kubernetes.PartialObjectMetadata.TryRe…ernetes.Operators.EventRecorder.PatchSeriesAsync |     416 B |  0.0% |       1 |    416 B |
|  6 | Evariops.Kubernetes.Operators.EventRecorder.Run…ariops.Kubernetes.Profiles.Scenarios.EventsAsync |     368 B |  0.0% |       1 |    368 B |

## Where it waits: places by own wait (suspended at an await)

| id | place @call line ← caller                                                                        | own wait | per call of the caller |
|---:|:-------------------------------------------------------------------------------------------------|---------:|-----------------------:|
| 52 | Evariops.Kubernetes.Operators.EventRecorder.Wai…ops.Kubernetes.Operators.EventRecorder.WaitAsync | 267.0 ms |                89.0 ms |
|  9 | Evariops.Kubernetes.Operators.EventRecorder.Wai…ops.Kubernetes.Operators.EventRecorder.WaitAsync |   1.4 ms |               463.8 µs |
| 29 | Evariops.Kubernetes.Profiles.Scenarios.EventsAs…ariops.Kubernetes.Profiles.Scenarios.EventsAsync |   1.0 ms |                 1.0 ms |
| 50 | Evariops.Kubernetes.Profiles.Scenarios.EventsAs…ariops.Kubernetes.Profiles.Scenarios.EventsAsync |   3.9 µs |                 3.9 µs |

## Methods, all their places summed, by work with what they call

| method                                                            |     calls | own work | tree work | cpu      | tree cpu |    bytes | tree bytes | source                                                                                           |
|:------------------------------------------------------------------|----------:|---------:|----------:|:---------|:---------|---------:|-----------:|:-------------------------------------------------------------------------------------------------|
| Program.<Main>$                                                   |         1 |  25.3 µs |  268.9 ms | < 3.5 ms | 266.2 ms |  4.7 KiB |  134.4 KiB | bench/profiles/Program.cs:13                                                                     |
| Evariops.Kubernetes.Profiles.Scenarios.EventsAsync                |         1 |  41.0 ms |  268.9 ms | 32.9 ms  | 266.2 ms | 54.6 KiB |  129.8 KiB | bench/profiles/Program.cs:190                                                                    |
| Evariops.Kubernetes.Operators.EventRecorder.Record                |   761,316 | 130.4 ms |  227.3 ms | 136.6 ms | 233.2 ms |  2.9 KiB |    5.3 KiB | src/Evariops.Kubernetes/Operators/EventRecorder.cs:175                                           |
| Evariops.Kubernetes.Operators.EventRecorder.Truncate              | 3,000,001 |  35.7 ms |   35.7 ms | 41.9 ms  | 41.9 ms  |      0 B |        0 B | src/Evariops.Kubernetes/Operators/EventRecorder.cs:690                                           |
| Evariops.Kubernetes.Operators.EventRecorder+EventKey.GetHashCode  |   761,316 |  32.8 ms |   32.8 ms | 33.9 ms  | 33.9 ms  |      0 B |        0 B |                                                                                                  |
| Evariops.Kubernetes.Operators.EventRecorder.Schedule              | 1,000,002 |  13.8 ms |   13.8 ms | 11.0 ms  | 11.0 ms  |     88 B |       88 B | src/Evariops.Kubernetes/Operators/EventRecorder.cs:292                                           |
| Evariops.Kubernetes.Operators.EventRecorder+EventKey.Equals       |   999,999 |  13.5 ms |   13.5 ms | 9.8 ms   | 9.8 ms   |      0 B |        0 B |                                                                                                  |
| Evariops.Kubernetes.Operators.EventRecorder.EventName             |         1 |   1.2 ms |    1.2 ms | < 3.5 ms | < 3.5 ms |  2.4 KiB |    2.4 KiB | src/Evariops.Kubernetes/Operators/EventRecorder.cs:646                                           |
| Evariops.Kubernetes.Operators.EventRecorder.WriteAsync            |         2 |   5.6 µs |  335.1 µs | < 3.5 ms | < 3.5 ms |  1.0 KiB |   63.0 KiB | src/Evariops.Kubernetes/Operators/EventRecorder.cs:488                                           |
| Evariops.Kubernetes.Operators.EventRecorder.RunAsync              |         1 |   9.6 µs |  331.2 µs | < 3.5 ms | < 3.5 ms |    368 B |   58.4 KiB | src/Evariops.Kubernetes/Operators/EventRecorder.cs:221                                           |
| Evariops.Kubernetes.Operators.EventRecorder.CreateOrContinueAsync |         1 |   5.1 µs |  290.2 µs | < 3.5 ms | < 3.5 ms |      0 B |   53.8 KiB | src/Evariops.Kubernetes/Operators/EventRecorder.cs:543                                           |
| Evariops.Kubernetes.KubernetesApi.CreateAsync                     |         1 | 266.9 µs |  284.6 µs | < 3.5 ms | < 3.5 ms | 50.2 KiB |   53.3 KiB | src/Evariops.Kubernetes.Client/KubernetesApi.Verbs.cs:225                                        |
| Evariops.Kubernetes.Operators.EventRecorder.FlushAsync            |         2 |   1.2 µs |   43.2 µs | < 3.5 ms | < 3.5 ms |      0 B |    8.2 KiB | src/Evariops.Kubernetes/Operators/EventRecorder.cs:272                                           |
| Evariops.Kubernetes.Operators.EventRecorder.PatchSeriesAsync      |         1 |  36.2 µs |   39.0 µs | < 3.5 ms | < 3.5 ms |  7.5 KiB |    8.1 KiB | src/Evariops.Kubernetes/Operators/EventRecorder.cs:578                                           |
| Evariops.Kubernetes.Models.V1Pod.SimdJsonTryRead                  |         1 |  35.8 µs |   36.5 µs | < 3.5 ms | < 3.5 ms |  2.9 KiB |    3.3 KiB | (generated) Evariops.Formats.SimdJson.SourceGen…variops.Kubernetes.Models.V1Pod.SimdJson.g.cs:18 |
| Evariops.Kubernetes.Operators.EventRecorder.WaitAsync             |         3 |  27.1 µs |   27.1 µs | < 3.5 ms | < 3.5 ms |  3.2 KiB |    3.2 KiB | src/Evariops.Kubernetes/Operators/EventRecorder.cs:441                                           |
| Evariops.Kubernetes.Models.Eventsv1Event.SimdJsonWrite            |         1 |  14.2 µs |   14.5 µs | < 3.5 ms | < 3.5 ms |  2.1 KiB |    2.1 KiB | (generated) Evariops.Formats.SimdJson.SourceGen…ubernetes.Models.Eventsv1Event.SimdJson.g.cs:238 |
| Evariops.Kubernetes.Models.Eventsv1Event.SimdJsonTryRead          |         1 |   2.7 µs |    3.2 µs | < 3.5 ms | < 3.5 ms |    832 B |     1008 B | (generated) Evariops.Formats.SimdJson.SourceGen…Kubernetes.Models.Eventsv1Event.SimdJson.g.cs:18 |
| Evariops.Kubernetes.KubernetesApi.StopInformers                   |         1 |   1.9 µs |    1.9 µs | < 3.5 ms | < 3.5 ms |     56 B |       56 B | src/Evariops.Kubernetes.Client/KubernetesApi.Informers.cs:50                                     |
| Evariops.Kubernetes.PartialObjectMetadata.TryReadJson             |         1 |   1.5 µs |    1.5 µs | < 3.5 ms | < 3.5 ms |    416 B |      416 B | src/Evariops.Kubernetes.Client/Models/PartialObjectMetadata.cs:31                                |

## Hot paths: the places that burn the most CPU (ten samples or more), from the root

1. `12` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.EventsAsync @23 > Evariops.Kubernetes.Operators.EventRecorder.Record @205: 136.6 ms CPU, 130.4 ms work
2. `18` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.EventsAsync @23 > Evariops.Kubernetes.Operators.EventRecorder.Record @205 > Evariops.Kubernetes.Operators.EventRecorder+EventKey.GetHashCode: 33.9 ms CPU, 32.8 ms work
3. `4` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.EventsAsync @23: 32.9 ms CPU, 41.0 ms work
4. `13` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.EventsAsync @23 > Evariops.Kubernetes.Operators.EventRecorder.Record @205 > Evariops.Kubernetes.Operators.EventRecorder.Truncate @182: 27.9 ms CPU, 23.8 ms work
5. `14` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.EventsAsync @23 > Evariops.Kubernetes.Operators.EventRecorder.Record @205 > Evariops.Kubernetes.Operators.EventRecorder.Truncate @184: 14.0 ms CPU, 11.9 ms work
6. `19` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.EventsAsync @23 > Evariops.Kubernetes.Operators.EventRecorder.Record @205 > Evariops.Kubernetes.Operators.EventRecorder.Schedule @203: 11.0 ms CPU, 13.8 ms work
7. `30` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.EventsAsync @23 > Evariops.Kubernetes.Operators.EventRecorder.Record @205 > Evariops.Kubernetes.Operators.EventRecorder+EventKey.Equals: 9.8 ms CPU, 13.4 ms work

## Types allocated (estimated from the runtime's sampling, all threads)

Bytes within about 1/√samples; objects rougher, as a type's objects differ in size (README.md, alloc-types.tsv).

| type                                                          | kind  | estimated bytes | estimated objects | samples |
|:--------------------------------------------------------------|:------|----------------:|------------------:|--------:|
| String                                                        | small |       601.7 KiB |             5,505 |   5,505 |
| Int64[]                                                       | small |        25.6 KiB |                 9 |       9 |
| Evariops_Profiling_Evariops_Profiling_Latency_ProfilerEvent[] | small |        24.0 KiB |                 1 |       1 |
| UInt8[]                                                       | small |        18.4 KiB |               323 |     323 |
| Evariops_Profiling_Evariops_Profiling_Frames_FileSpan[]       | small |        14.1 KiB |                 3 |       3 |
| Int32[]                                                       | small |        12.6 KiB |                30 |      30 |
| (type 0x5605005ff850)                                         | small |         8.0 KiB |                11 |      11 |
| UInt32[]                                                      | small |         7.0 KiB |                 3 |       3 |
| System_Net_Http_System_Net_Http_Headers_KnownHeader           | small |         6.9 KiB |                98 |      98 |
| System_Collections_Generic_HashSet_1_Entry<Char>[]            | small |         6.2 KiB |                11 |      11 |

## Allocation sites: where each type is allocated, by line

| site                                                                                | type                                                          | objects |     bytes |        places |
|:------------------------------------------------------------------------------------|:--------------------------------------------------------------|--------:|----------:|--------------:|
| System.String.CreateStringFromEncoding (String.cs:552)                              | String                                                        |   3,641 | 317.7 KiB | -1 10 11 3 31 |
| System.String.Concat (String.Manipulation.cs:218)                                   | String                                                        |   1,836 | 275.8 KiB |  -1 0 12 27 4 |
| Evariops.Profiling.Frames.GrowHops (Hops.cs:91)                                     | Int64[]                                                       |       3 |  24.1 KiB |           4 8 |
| Evariops.Profiling.Latency..cctor (Latency.cs:307)                                  | Evariops_Profiling_Evariops_Profiling_Latency_ProfilerEvent[] |       1 |  24.0 KiB |             4 |
| Evariops.Profiling.Frames.FileNumber (Frames.cs:6066)                               | Evariops_Profiling_Evariops_Profiling_Frames_FileSpan[]       |       3 |  14.1 KiB |            -1 |
| Internal.Runtime.ThreadStatics.GetInlinedThreadStaticBaseSlow (ThreadStatics.cs:41) | (type 0x5605005ff850)                                         |      11 |   8.0 KiB |            -1 |
| Evariops.Profiling.Frames.FileNumber (Frames.cs:6041)                               | Int32[]                                                       |       3 |   7.1 KiB |            -1 |
| System.String.ReplaceHelper (String.Manipulation.cs:1434)                           | String                                                        |       4 |   6.2 KiB |             4 |
| System.Collections.Generic.HashSet.Resize (HashSet.cs:1301)                         | System_Collections_Generic_HashSet_1_Entry<Char>[]            |       9 |   6.1 KiB |          26 4 |
| System.Net.Http.Headers.KnownHeader..ctor (KnownHeader.cs:25)                       | UInt8[]                                                       |      98 |   4.1 KiB |            26 |

## The budget: 33 methods only counted or muted, their time given to their callers

| method                                                           | mode             |     calls |
|:-----------------------------------------------------------------|:-----------------|----------:|
| Evariops.Kubernetes.Operators.EventRecorder.Truncate             | counted-at-sites | 3,000,001 |
| Evariops.Kubernetes.Operators.EventRecorder.Schedule             | counted-at-sites | 1,000,002 |
| Evariops.Kubernetes.Operators.EventRecorder+EventKey.Equals      | counted          |   999,999 |
| Evariops.Kubernetes.Operators.EventRecorder+EventKey.GetHashCode | muted            |   761,316 |
| Evariops.Kubernetes.Operators.EventRecorder.Record               | muted            |   761,316 |
| Evariops.Kubernetes.Models.ResourceQuantity.Pow10                | counted-at-sites |         4 |
| Evariops.Kubernetes.Internal.RequestUri.AppendSegment            | counted-at-sites |         3 |
| Evariops.Kubernetes.Models.ResourceQuantity.TryParse             | counted          |         3 |
| Evariops.Kubernetes.Models.ResourceQuantity.TryReadSuffix        | counted-at-sites |         3 |
| Evariops.Kubernetes.Models.Rfc3339.TryParse                      | counted          |         3 |

