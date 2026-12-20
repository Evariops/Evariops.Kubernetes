# Evariops.Kubernetes.Profiles: evprof summary

The trace's first page. README.md says what every file and column means; each `id` is a row of places.tsv (`evprof tree --root <id>`, `evprof method <name>`, `evprof callers <name>` dig in). Times are on a thread (work) or suspended (wait); CPU is sampled; bytes by place are exact, types allocated estimated.

## Run

- Evariops.Kubernetes.Profiles, pid 1379121, Native AOT, .NET 11.0.1, Bluefin x64, 32 processors.
- Trace taken at exit, exit code 0, after 629.3 ms.
- CPU: 683.8 ms (676.7 ms user, 7.1 ms system), 1.09 cores on average.
- CPU sampled: 660 samples weighing 676.5 ms of CPU (each sample its thread's CPU since its previous one); 520.2 ms in the program's places, 0 ns in (outside), 154.3 ms the profiler's work, 2.0 ms on threads the ledger never saw (runtime, GC, JIT, code not woven).
- Memory: 271.29 MiB allocated (runtime): 267.88 MiB posted to places (814.9 KiB of it outside framed code), 2.64 MiB the ledger's and its trace's own, 795.6 KiB unattributed (threads the ledger never saw: the runtime's, and those that never ran woven code); GC 15/1/0 (gen0/1/2), 3.3 ms paused; peak RSS 41.11 MiB.
- Ledger: clock exact (the processor's counter: lfence, rdtsc), its boundaries 0.29% of the program's time (limit 5.0%), its own threads 49.7 ms of CPU measured (7.3% of the process's), and 154.3 ms sampled on every thread while it worked for the profiler (the writing of the trace, the allocations' listener and wrappers too: the cost to take), 12 places, 1,797 methods, 0 counted, 9 muted.

## Warnings

- The profiler took 23 % of the process's CPU (cpu.cpu_ns_profiler: its threads, the trace's writings, and its allocation wrappers on the program's threads); exact allocation sites cost the most: --alloc-sites with a mean in bytes samples them.
- A short run, under a second: the ledger weighs its boundaries for about 20 ms at start-up and makes its first cut of the budget at 300 ms, a large part of a run this short; its own CPU (cpu_ns_profiler) weighs more than it would on a longer run.
- 9 methods were muted by the budget: their calls are not counted, and their time and bytes are their caller's (mode muted in methods.tsv).

## How far to trust these figures

- **Exact**: calls, bytes by place (the thread's own counter), `work` as time on a thread (blocked time included), waits of async methods.
- **Estimated**: CPU, from samples, about 95 % within: Evariops.Kubernetes.Profiles.Scenarios.StatusWritesAsync 424.5 ms ± 9.8% (416 samples); Evariops.Kubernetes.Operators.StatusWriter`1.WriteAsync 95.7 ms ± 20.6% (95 samples). Fewer samples, wider: `~` marks under ten.
- **Not CPU**: `blocked` (work the samples cannot cover: a lock, a sleep, synchronous I/O); a thread the GC stopped counts as blocked too (3.3 ms of pauses in this run; `blocked` says how much of a place's they explain, about and at most, where it is a tenth or more: `places.tsv` `gc_pause_estimate_ns`, `gc_pause_bound_ns`).
- **What the profiler cost**: its own code (boundaries, clock) 5.2% of the CPU sampled, measured; with the code around them, slower once woven (calls no longer inlined, larger methods), likely 10.3% to 30.9% in all (2 to 6 times its own code: what a server lost, measured with and without evprof); its boundaries 0.3% of the program's time by its own estimate, which prices them as weighed alone and is low where much else is in flight; 22.6% of the CPU sampled in its own work; 1.0% of the bytes. Woven async methods' state machines carry 12 to 16 bytes more each (counted in their place's bytes). For the exact loss, measure the program without evprof under the same load.

## Where the time goes: places by own work

`share` is of the work of framed code, not of the run's wall time; `cpu` is estimated from samples: `< x` when none fell there (x the most that can hide under none), `~` under ten samples; `blocked` is the least of the work the samples cannot cover (about 95 %), empty where the sampling cannot tell it from CPU.

| id | place @call line ← caller                                                                        |   calls |     work | share | per call | cpu      | blocked   |      bytes |
|---:|:-------------------------------------------------------------------------------------------------|--------:|---------:|------:|---------:|:---------|:----------|-----------:|
|  4 | Evariops.Kubernetes.Profiles.Scenarios.StatusWritesAsync @19 ← Program.<Main>$                   |       1 | 541.7 ms | 86.5% | 541.7 ms | 424.5 ms | ≥ 74.5 ms | 267.08 MiB |
|  9 | Evariops.Kubernetes.Operators.StatusWriter.Writ….Kubernetes.Profiles.Scenarios.StatusWritesAsync | 141,990 |  84.4 ms | 13.5% |   595 ns | 95.7 ms  |           |        0 B |
|  3 | Program.<Main>$                                                                                  |       1 |  35.7 µs |  0.0% |  35.7 µs | < 3.1 ms |           |    4.6 KiB |
| 10 | Evariops.Kubernetes.KubernetesApi.StopInformers….Kubernetes.Profiles.Scenarios.StatusWritesAsync |       1 |   3.5 µs |  0.0% |   3.5 µs | < 3.1 ms |           |       56 B |
|  5 | Evariops.Kubernetes.Operators.StatusWriter.Utf8….Kubernetes.Profiles.Scenarios.StatusWritesAsync |       2 |   2.9 µs |  0.0% |   1.4 µs | < 3.1 ms |           |      176 B |

## Where the CPU goes: places by sampled CPU

`share` is of all the CPU sampled, the profiler's and the threads the ledger never saw included.

| id | place @call line ← caller                                                                        |      cpu | share | samples |     work |   calls |
|---:|:-------------------------------------------------------------------------------------------------|---------:|------:|--------:|---------:|--------:|
|  4 | Evariops.Kubernetes.Profiles.Scenarios.StatusWritesAsync @19 ← Program.<Main>$                   | 424.5 ms | 62.7% |     416 | 541.7 ms |       1 |
|  9 | Evariops.Kubernetes.Operators.StatusWriter.Writ….Kubernetes.Profiles.Scenarios.StatusWritesAsync |  95.7 ms | 14.2% |      95 |  84.4 ms | 141,990 |

## Where memory is allocated: places by bytes

| id | place @call line ← caller                                                                        |      bytes | share | calls |   per call |
|---:|:-------------------------------------------------------------------------------------------------|-----------:|------:|------:|-----------:|
|  4 | Evariops.Kubernetes.Profiles.Scenarios.StatusWritesAsync @19 ← Program.<Main>$                   | 267.08 MiB | 99.7% |     1 | 267.08 MiB |
|  0 | (outside)                                                                                        |  814.9 KiB |  0.3% |     0 |            |
|  3 | Program.<Main>$                                                                                  |    4.6 KiB |  0.0% |     1 |    4.6 KiB |
|  5 | Evariops.Kubernetes.Operators.StatusWriter.Utf8….Kubernetes.Profiles.Scenarios.StatusWritesAsync |      176 B |  0.0% |     2 |       88 B |
| 10 | Evariops.Kubernetes.KubernetesApi.StopInformers….Kubernetes.Profiles.Scenarios.StatusWritesAsync |       56 B |  0.0% |     1 |       56 B |

## Methods, all their places summed, by work with what they call

| method                                                   |   calls | own work | tree work | cpu      | tree cpu |      bytes | tree bytes | source                                                       |
|:---------------------------------------------------------|--------:|---------:|----------:|:---------|:---------|-----------:|-----------:|:-------------------------------------------------------------|
| Program.<Main>$                                          |       1 |  35.7 µs |  626.2 ms | < 3.1 ms | 520.2 ms |    4.6 KiB | 267.08 MiB | bench/profiles/Program.cs:13                                 |
| Evariops.Kubernetes.Profiles.Scenarios.StatusWritesAsync |       1 | 541.7 ms |  626.1 ms | 424.5 ms | 520.2 ms | 267.08 MiB | 267.08 MiB | bench/profiles/Program.cs:138                                |
| Evariops.Kubernetes.Operators.StatusWriter.WriteAsync    | 500,000 |  84.4 ms |   84.4 ms | 95.7 ms  | 95.7 ms  |        0 B |        0 B | src/Evariops.Kubernetes/Operators/StatusWriter.cs:114        |
| Evariops.Kubernetes.KubernetesApi.StopInformers          |       1 |   3.5 µs |    3.5 µs | < 3.1 ms | < 3.1 ms |       56 B |       56 B | src/Evariops.Kubernetes.Client/KubernetesApi.Informers.cs:50 |
| Evariops.Kubernetes.Operators.StatusWriter.Utf8          |       2 |   2.9 µs |    2.9 µs | < 3.1 ms | < 3.1 ms |      176 B |      176 B | src/Evariops.Kubernetes/Operators/StatusWriter.cs:394        |

## Hot paths: the places that burn the most CPU (ten samples or more), from the root

1. `4` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.StatusWritesAsync @19: 424.5 ms CPU, 541.7 ms work
2. `9` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.StatusWritesAsync @19 > Evariops.Kubernetes.Operators.StatusWriter`1.WriteAsync @148: 95.7 ms CPU, 84.4 ms work

## Types allocated (estimated from the runtime's sampling, all threads)

Bytes within about 1/√samples; objects rougher, as a type's objects differ in size (README.md, alloc-types.tsv).

| type                                                                   | kind  | estimated bytes | estimated objects |   samples |
|:-----------------------------------------------------------------------|:------|----------------:|------------------:|----------:|
| String                                                                 | small |      122.65 MiB |         3,505,445 | 3,505,445 |
| Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1ObjectMeta     | small |       87.74 MiB |           500,001 |   500,001 |
| Evariops_Kubernetes_Profiles_Evariops_Kubernetes_Profiles_Gadget       | small |       26.70 MiB |           500,001 |   500,001 |
| Evariops_Kubernetes_Profiles_Evariops_Kubernetes_Profiles_GadgetStatus | small |       19.07 MiB |           500,001 |   500,001 |
| Evariops_Kubernetes_Profiles_Evariops_Kubernetes_Profiles_GadgetSpec   | small |       11.44 MiB |           500,001 |   500,001 |
| Evariops_Profiling_Evariops_Profiling_Latency_ProfilerEvent[]          | small |        24.0 KiB |                 1 |         1 |
| Evariops_Profiling_Evariops_Profiling_Frames_FileSpan[]                | small |        14.1 KiB |                 3 |         3 |
| Int32[]                                                                | small |        11.5 KiB |                18 |        18 |
| (type 0x5586f7785850)                                                  | small |         6.5 KiB |                 9 |         9 |
| System_Collections_Generic_HashSet_1_Entry<Char>[]                     | small |         4.3 KiB |                 6 |         6 |

## Allocation sites: where each type is allocated, by line

| site                                                                                             | type                                                                   |   objects |      bytes | places |
|:-------------------------------------------------------------------------------------------------|:-----------------------------------------------------------------------|----------:|-----------:|-------:|
| System.String.CreateStringFromEncoding (String.cs:552)                                           | String                                                                 | 3,503,603 | 122.38 MiB | -1 3 4 |
| Evariops.Kubernetes.Models.V1ObjectMeta.SimdJso…Kubernetes.Models.V1ObjectMeta.SimdJson.g.cs:24) | Evariops_Kubernetes_Client_Evariops_Kubernetes_Models_V1ObjectMeta     |   500,001 |  87.74 MiB |      4 |
| System.Activator.CreateInstance (Activator.NativeAot.cs:55)                                      | Evariops_Kubernetes_Profiles_Evariops_Kubernetes_Profiles_Gadget       |   500,001 |  26.70 MiB |      4 |
| Evariops.Kubernetes.Profiles.GadgetStatus.SimdJ…bernetes.Profiles.GadgetStatus.SimdJson.g.cs:23) | Evariops_Kubernetes_Profiles_Evariops_Kubernetes_Profiles_GadgetStatus |   500,001 |  19.07 MiB |      4 |
| Evariops.Kubernetes.Profiles.GadgetSpec.SimdJso…Kubernetes.Profiles.GadgetSpec.SimdJson.g.cs:23) | Evariops_Kubernetes_Profiles_Evariops_Kubernetes_Profiles_GadgetSpec   |   500,001 |  11.44 MiB |      4 |
| System.String.Concat (String.Manipulation.cs:218)                                                | String                                                                 |     1,831 |  275.4 KiB |   -1 4 |
| Evariops.Profiling.Latency..cctor (Latency.cs:307)                                               | Evariops_Profiling_Evariops_Profiling_Latency_ProfilerEvent[]          |         1 |   24.0 KiB |      4 |
| Evariops.Profiling.Frames.FileNumber (Frames.cs:6066)                                            | Evariops_Profiling_Evariops_Profiling_Frames_FileSpan[]                |         3 |   14.1 KiB |     -1 |
| Evariops.Profiling.Frames.FileNumber (Frames.cs:6041)                                            | Int32[]                                                                |         3 |    7.1 KiB |     -1 |
| Internal.Runtime.ThreadStatics.GetInlinedThreadStaticBaseSlow (ThreadStatics.cs:41)              | (type 0x5586f7785850)                                                  |         9 |    6.5 KiB |     -1 |

