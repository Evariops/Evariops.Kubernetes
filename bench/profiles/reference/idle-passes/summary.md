# Evariops.Kubernetes.Profiles: evprof summary

The trace's first page. README.md says what every file and column means; each `id` is a row of places.tsv (`evprof tree --root <id>`, `evprof method <name>`, `evprof callers <name>` dig in). Times are on a thread (work) or suspended (wait); CPU is sampled; bytes by place are exact, types allocated estimated.

## Run

- Evariops.Kubernetes.Profiles, pid 1382267, Native AOT, .NET 11.0.1, Bluefin x64, 32 processors.
- Trace taken at exit, exit code 0, after 767.3 ms.
- CPU: 3.13 s (3.06 s user, 63.4 ms system), 4.07 cores on average.
- CPU sampled: 1,434 samples weighing 3.10 s of CPU (each sample its thread's CPU since its previous one); 3.04 s in the program's places, 6.4 ms in (outside), 54.3 ms the profiler's work, 2.0 ms on threads the ledger never saw (runtime, GC, JIT, code not woven).
- Memory: 38.37 MiB allocated (runtime): 35.07 MiB posted to places (829.1 KiB of it outside framed code), 2.52 MiB the ledger's and its trace's own, 793.4 KiB unattributed (threads the ledger never saw: the runtime's, and those that never ran woven code); GC 1/1/0 (gen0/1/2), 6.3 ms paused; peak RSS 63.07 MiB.
- Ledger: clock exact (the processor's counter: lfence, rdtsc), its boundaries 3.2% of the program's time (limit 5.0%), its own threads 56.2 ms of CPU measured (1.8% of the process's), and 54.3 ms sampled on every thread while it worked for the profiler (the writing of the trace, the allocations' listener and wrappers too: the cost to take), 36 places, 1,797 methods, 55 counted, 11 muted.

## Warnings

- A short run, under a second: the ledger weighs its boundaries for about 20 ms at start-up and makes its first cut of the budget at 300 ms, a large part of a run this short; its own CPU (cpu_ns_profiler) weighs more than it would on a longer run.
- 11 methods were muted by the budget: their calls are not counted, and their time and bytes are their caller's (mode muted in methods.tsv).
- 55 methods were only counted to hold the cost limit: their calls are exact; their time is observed (observed > 0) or their caller's, and their bytes are their caller's.

## How far to trust these figures

- **Exact**: calls, bytes by place (the thread's own counter), `work` as time on a thread (blocked time included), waits of async methods.
- **Estimated**: CPU, from samples, about 95 % within: Evariops.Kubernetes.Operators.Reconciler`4.PassAsync 1.94 s ± 6.6% (913 samples); Evariops.Kubernetes.Operators.Reconciler`4.WorkerAsync 1.06 s ± 9.3% (463 samples); Evariops.Kubernetes.Profiles.Scenarios.IdlePassesAsync 32.7 ms ± 51.5% (16 samples). Fewer samples, wider: `~` marks under ten.
- **Not CPU**: `blocked` (work the samples cannot cover: a lock, a sleep, synchronous I/O); a thread the GC stopped counts as blocked too (6.3 ms of pauses in this run; `blocked` says how much of a place's they explain, about and at most, where it is a tenth or more: `places.tsv` `gc_pause_estimate_ns`, `gc_pause_bound_ns`).
- **What the profiler cost**: its own code (boundaries, clock) 2.3% of the CPU sampled, measured; with the code around them, slower once woven (calls no longer inlined, larger methods), likely 4.6% to 13.8% in all (2 to 6 times its own code: what a server lost, measured with and without evprof); its boundaries 3.2% of the program's time by its own estimate, which prices them as weighed alone and is low where much else is in flight; 1.7% of the CPU sampled in its own work; 6.6% of the bytes. Woven async methods' state machines carry 12 to 16 bytes more each (counted in their place's bytes). For the exact loss, measure the program without evprof under the same load.

## Allocations of 85,000 bytes or more

| type                                                                                             | estimated_bytes | estimated_objects |
|:-------------------------------------------------------------------------------------------------|----------------:|------------------:|
| System_Collections_Generic_Dictionary_2_Entry<I…Kubernetes_Operators_WorkQueue_1_Entry<Int32>>[] |       702.9 KiB |                 3 |
| System_Collections_Concurrent_ConcurrentDiction…_Profiles_Evariops_Kubernetes_Profiles_Quiet>>[] |       136.9 KiB |                 1 |

| id | place                                                      | site                                                                                        | type                                                                                             | objects |     bytes |
|---:|:-----------------------------------------------------------|:--------------------------------------------------------------------------------------------|:-------------------------------------------------------------------------------------------------|--------:|----------:|
|  4 | Evariops.Kubernetes.Profiles.Scenarios.IdlePassesAsync @18 | System.Collections.Generic.Dictionary.Resize (Dictionary.cs:1255)                           | System_Collections_Generic_Dictionary_2_Entry<I…Kubernetes_Operators_WorkQueue_1_Entry<Int32>>[] |       3 | 702.9 KiB |
|  4 | Evariops.Kubernetes.Profiles.Scenarios.IdlePassesAsync @18 | System.Collections.Concurrent.ConcurrentDictionary.GrowTable (ConcurrentDictionary.cs:2006) | System_Collections_Concurrent_ConcurrentDiction…_Profiles_Evariops_Kubernetes_Profiles_Quiet>>[] |       1 | 136.9 KiB |

They go to the heap of large objects, collected with generation 2: 0 collections of generation 2 here. Sites from the allocation wrappers, by the size each allocation had.

## Where the time goes: places by own work

`share` is of the work of framed code, not of the run's wall time; `cpu` is estimated from samples: `< x` when none fell there (x the most that can hide under none), `~` under ten samples; `blocked` is the least of the work the samples cannot cover (about 95 %), empty where the sampling cannot tell it from CPU.

| id | place @call line ← caller                                                                        |     calls |     work | share | per call | cpu      | blocked    |     bytes |
|---:|:-------------------------------------------------------------------------------------------------|----------:|---------:|------:|---------:|:---------|:-----------|----------:|
| 11 | Evariops.Kubernetes.Operators.Reconciler.PassAs…iops.Kubernetes.Operators.Reconciler.WorkerAsync | 2,024,245 |   1.97 s | 63.7% |   974 ns | 1.94 s   |            |  62.4 KiB |
| 21 | Evariops.Kubernetes.Operators.WorkQueue.TryTake…iops.Kubernetes.Operators.Reconciler.WorkerAsync |         0 | 699.8 ms | 22.6% |          | < 6.5 ms | ≥ 693.3 ms |       0 B |
| 23 | Evariops.Kubernetes.Operators.WorkQueue.TakeLoc… Evariops.Kubernetes.Operators.WorkQueue.TryTake |         0 | 143.9 ms |  4.7% |          | < 6.5 ms | ≥ 137.4 ms |       0 B |
|  6 | Evariops.Kubernetes.Operators.Reconciler.Worker…variops.Kubernetes.Operators.Reconciler.RunAsync |         4 | 132.4 ms |  4.3% |  33.1 ms | 1.06 s   |            |  32.8 KiB |
| 22 | Evariops.Kubernetes.Operators.Reconciler.Sweep …ariops.Kubernetes.Operators.Reconciler.PassAsync |         0 |  73.1 ms |  2.4% |          | < 6.5 ms | ≥ 66.6 ms  |       0 B |
|  4 | Evariops.Kubernetes.Profiles.Scenarios.IdlePassesAsync @18 ← Program.<Main>$                     |         1 |  38.6 ms |  1.2% |  38.6 ms | 32.7 ms  |            | 34.16 MiB |
| 24 | Evariops.Kubernetes.Operators.Reconciler+KeySta…ariops.Kubernetes.Operators.Reconciler.PassAsync |         0 |  25.5 ms |  0.8% |          | < 6.5 ms | ≥ 19.1 ms  |       0 B |
| 26 | Evariops.Kubernetes.Operators.Reconciler.Speak …ariops.Kubernetes.Operators.Reconciler.PassAsync |         0 |   7.1 ms |  0.2% |          | < 6.5 ms | ≥ 579.6 µs |       0 B |
| 25 | Evariops.Kubernetes.Operators.WorkQueue.Damping…ariops.Kubernetes.Operators.WorkQueue.TakeLocked |         0 |   2.8 ms |  0.1% |          | < 6.5 ms |            |       0 B |
|  3 | Program.<Main>$                                                                                  |         1 |  34.2 µs |  0.0% |  34.2 µs | < 6.5 ms |            |   4.7 KiB |
|  8 | Evariops.Kubernetes.Operators.WorkQueue.GetAsyn…iops.Kubernetes.Operators.Reconciler.WorkerAsync |         3 |  33.6 µs |  0.0% |  11.2 µs | < 6.5 ms |            |       0 B |
|  5 | Evariops.Kubernetes.Operators.Reconciler.RunAsy…ps.Kubernetes.Profiles.Scenarios.IdlePassesAsync |         1 |  25.3 µs |  0.0% |  25.3 µs | < 6.5 ms |            |   8.7 KiB |

## Where the CPU goes: places by sampled CPU

`share` is of all the CPU sampled, the profiler's and the threads the ledger never saw included.

| id | place @call line ← caller                                                                        |     cpu | share | samples |     work |     calls |
|---:|:-------------------------------------------------------------------------------------------------|--------:|------:|--------:|---------:|----------:|
| 11 | Evariops.Kubernetes.Operators.Reconciler.PassAs…iops.Kubernetes.Operators.Reconciler.WorkerAsync |  1.94 s | 62.7% |     913 |   1.97 s | 2,024,245 |
|  6 | Evariops.Kubernetes.Operators.Reconciler.Worker…variops.Kubernetes.Operators.Reconciler.RunAsync |  1.06 s | 34.2% |     463 | 132.4 ms |         4 |
|  4 | Evariops.Kubernetes.Profiles.Scenarios.IdlePassesAsync @18 ← Program.<Main>$                     | 32.7 ms |  1.1% |      16 |  38.6 ms |         1 |
|  0 | (outside)                                                                                        | ~6.4 ms |  0.2% |       5 | 907.6 ms |         0 |

## Where memory is allocated: places by bytes

| id | place @call line ← caller                                                                        |     bytes | share |     calls |  per call |
|---:|:-------------------------------------------------------------------------------------------------|----------:|------:|----------:|----------:|
|  4 | Evariops.Kubernetes.Profiles.Scenarios.IdlePassesAsync @18 ← Program.<Main>$                     | 34.16 MiB | 97.4% |         1 | 34.16 MiB |
|  0 | (outside)                                                                                        | 829.1 KiB |  2.3% |         0 |           |
| 11 | Evariops.Kubernetes.Operators.Reconciler.PassAs…iops.Kubernetes.Operators.Reconciler.WorkerAsync |  62.4 KiB |  0.2% | 2,024,245 |       0 B |
|  6 | Evariops.Kubernetes.Operators.Reconciler.Worker…variops.Kubernetes.Operators.Reconciler.RunAsync |  32.8 KiB |  0.1% |         4 |   8.2 KiB |
|  5 | Evariops.Kubernetes.Operators.Reconciler.RunAsy…ps.Kubernetes.Profiles.Scenarios.IdlePassesAsync |   8.7 KiB |  0.0% |         1 |   8.7 KiB |
|  3 | Program.<Main>$                                                                                  |   4.7 KiB |  0.0% |         1 |   4.7 KiB |

## Where it waits: places by own wait (suspended at an await)

| id | place @call line ← caller                                                                        | own wait | per call of the caller |
|---:|:-------------------------------------------------------------------------------------------------|---------:|-----------------------:|
| 15 | Evariops.Kubernetes.Profiles.Scenarios.IdlePass…ps.Kubernetes.Profiles.Scenarios.IdlePassesAsync | 725.5 ms |               725.5 ms |
|  9 | Evariops.Kubernetes.Operators.WorkQueue.GetAsyn…ariops.Kubernetes.Operators.WorkQueue`1.GetAsync | 416.0 µs |               138.7 µs |
|  7 | Evariops.Kubernetes.Operators.Reconciler.Worker…ps.Kubernetes.Operators.Reconciler`4.WorkerAsync | 321.5 µs |                80.4 µs |
| 17 | Evariops.Kubernetes.Profiles.Scenarios.IdlePass…ps.Kubernetes.Profiles.Scenarios.IdlePassesAsync |   3.9 µs |                 3.9 µs |

## Methods, all their places summed, by work with what they call

| method                                                 |     calls | own work | tree work | cpu      | tree cpu |     bytes | tree bytes | source                                              |
|:-------------------------------------------------------|----------:|---------:|----------:|:---------|:---------|----------:|-----------:|:----------------------------------------------------|
| Program.<Main>$                                        |         1 |  34.2 µs |    3.09 s | < 6.5 ms | 3.04 s   |   4.7 KiB |  34.26 MiB | bench/profiles/Program.cs:13                        |
| Evariops.Kubernetes.Profiles.Scenarios.IdlePassesAsync |         1 |  38.6 ms |    3.09 s | 32.7 ms  | 3.04 s   | 34.16 MiB |  34.26 MiB | bench/profiles/Program.cs:122                       |
| Evariops.Kubernetes.Operators.Reconciler.RunAsync      |         1 |  25.3 µs |    3.06 s | < 6.5 ms | 3.00 s   |   8.7 KiB |  103.9 KiB | src/Evariops.Kubernetes/Operators/Reconciler.cs:223 |
| Evariops.Kubernetes.Operators.Reconciler.WorkerAsync   |         4 | 132.4 ms |    3.06 s | 1.06 s   | 3.00 s   |  32.8 KiB |   95.1 KiB | src/Evariops.Kubernetes/Operators/Reconciler.cs:258 |
| Evariops.Kubernetes.Operators.Reconciler.PassAsync     | 2,024,245 |   1.97 s |    2.08 s | 1.94 s   | 1.94 s   |  62.4 KiB |   62.4 KiB | src/Evariops.Kubernetes/Operators/Reconciler.cs:296 |
| Evariops.Kubernetes.Operators.WorkQueue.TryTake        | 2,024,245 | 699.8 ms |  846.5 ms | < 6.5 ms | < 6.5 ms |       0 B |        0 B | src/Evariops.Kubernetes/Operators/WorkQueue.cs:290  |
| Evariops.Kubernetes.Operators.WorkQueue.TakeLocked     | 2,024,245 | 143.9 ms |  146.7 ms | < 6.5 ms | < 6.5 ms |       0 B |        0 B | src/Evariops.Kubernetes/Operators/WorkQueue.cs:333  |
| Evariops.Kubernetes.Operators.Reconciler.Sweep         | 2,024,245 |  73.1 ms |   73.1 ms | < 6.5 ms | < 6.5 ms |       0 B |        0 B | src/Evariops.Kubernetes/Operators/Reconciler.cs:448 |
| Evariops.Kubernetes.Operators.Reconciler+KeyState.Pend | 2,034,245 |  25.5 ms |   25.5 ms | < 6.5 ms | < 6.5 ms |       0 B |        0 B | src/Evariops.Kubernetes/Operators/Reconciler.cs:543 |
| Evariops.Kubernetes.Operators.Reconciler.Speak         | 2,024,245 |   7.1 ms |    7.1 ms | < 6.5 ms | < 6.5 ms |       0 B |        0 B | src/Evariops.Kubernetes/Operators/Reconciler.cs:403 |
| Evariops.Kubernetes.Operators.WorkQueue.DampingWait    | 2,024,245 |   2.8 ms |    2.8 ms | < 6.5 ms | < 6.5 ms |       0 B |        0 B | src/Evariops.Kubernetes/Operators/WorkQueue.cs:440  |
| Evariops.Kubernetes.Operators.WorkQueue.GetAsync       | 2,024,245 |  33.6 µs |   33.6 µs | < 6.5 ms | < 6.5 ms |       0 B |        0 B | src/Evariops.Kubernetes/Operators/WorkQueue.cs:212  |

## Hot paths: the places that burn the most CPU (ten samples or more), from the root

1. `11` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.IdlePassesAsync @18 > Evariops.Kubernetes.Operators.Reconciler`4.RunAsync @124 > Evariops.Kubernetes.Operators.Reconciler`4.WorkerAsync > Evariops.Kubernetes.Operators.Reconciler`4.PassAsync: 1.94 s CPU, 1.97 s work
2. `6` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.IdlePassesAsync @18 > Evariops.Kubernetes.Operators.Reconciler`4.RunAsync @124 > Evariops.Kubernetes.Operators.Reconciler`4.WorkerAsync: 1.06 s CPU, 132.4 ms work
3. `4` Program.<Main>$ > Evariops.Kubernetes.Profiles.Scenarios.IdlePassesAsync @18: 32.7 ms CPU, 38.6 ms work

## Types allocated (estimated from the runtime's sampling, all threads)

Bytes within about 1/√samples; objects rougher, as a type's objects differ in size (README.md, alloc-types.tsv).

| type                                                                                             | kind  | estimated bytes | estimated objects | samples |
|:-------------------------------------------------------------------------------------------------|:------|----------------:|------------------:|--------:|
| Evariops_Kubernetes_Evariops_Kubernetes_Operato…s_Profiles_Evariops_Kubernetes_Profiles_Quiet>[] | small |       29.53 MiB |            10,000 |  10,000 |
| Evariops_Kubernetes_Evariops_Kubernetes_Operato…tes_Profiles_Evariops_Kubernetes_Profiles_Quiet> | small |        1.45 MiB |            10,000 |  10,000 |
| System_Collections_Concurrent_ConcurrentDiction…es_Profiles_Evariops_Kubernetes_Profiles_Quiet>> | small |       909.7 KiB |            23,288 |  23,288 |
| System_Collections_Generic_Dictionary_2_Entry<I…Kubernetes_Operators_WorkQueue_1_Entry<Int32>>[] | large |       702.9 KiB |                 3 |       3 |
| Evariops_Kubernetes_Evariops_Kubernetes_Operators_WorkQueue_1_Entry<Int32>                       | small |       625.0 KiB |            10,000 |  10,000 |
| String                                                                                           | small |       592.1 KiB |             5,440 |   5,440 |
| System_Threading_Lock                                                                            | small |       394.1 KiB |            10,090 |  10,090 |
| Int32[]                                                                                          | small |       290.8 KiB |                61 |      61 |
| System_Collections_Concurrent_ConcurrentDiction…_Profiles_Evariops_Kubernetes_Profiles_Quiet>>[] | large |       136.9 KiB |                 1 |       1 |
| System_Collections_Concurrent_ConcurrentDiction…_Profiles_Evariops_Kubernetes_Profiles_Quiet>>[] | small |       125.8 KiB |                 8 |       8 |

## Allocation sites: where each type is allocated, by line

| site                                                                                             | type                                                                                             | objects |     bytes | places |
|:-------------------------------------------------------------------------------------------------|:-------------------------------------------------------------------------------------------------|--------:|----------:|-------:|
| Evariops.Kubernetes.Operators.Reconciler+KeySta…Evariops.Kubernetes/Operators/Reconciler.cs:527) | Evariops_Kubernetes_Evariops_Kubernetes_Operato…s_Profiles_Evariops_Kubernetes_Profiles_Quiet>[] |  10,000 | 29.53 MiB |      4 |
| Evariops.Kubernetes.Operators.Reconciler+<>c.<S…Evariops.Kubernetes/Operators/Reconciler.cs:443) | Evariops_Kubernetes_Evariops_Kubernetes_Operato…tes_Profiles_Evariops_Kubernetes_Profiles_Quiet> |  10,000 |  1.45 MiB |      4 |
| System.Collections.Generic.Dictionary.Resize (Dictionary.cs:1255)                                | System_Collections_Generic_Dictionary_2_Entry<I…Kubernetes_Operators_WorkQueue_1_Entry<Int32>>[] |      11 | 788.1 KiB |      4 |
| Evariops.Kubernetes.Operators.WorkQueue.EntryOf…/Evariops.Kubernetes/Operators/WorkQueue.cs:469) | Evariops_Kubernetes_Evariops_Kubernetes_Operators_WorkQueue_1_Entry<Int32>                       |  10,000 | 625.0 KiB |      4 |
| System.Collections.Concurrent.ConcurrentDictionary.GrowTable (ConcurrentDictionary.cs:2027)      | System_Collections_Concurrent_ConcurrentDiction…es_Profiles_Evariops_Kubernetes_Profiles_Quiet>> |  13,288 | 519.1 KiB |      4 |
| Evariops.Kubernetes.Operators.Reconciler+KeySta…Evariops.Kubernetes/Operators/Reconciler.cs:526) | System_Threading_Lock                                                                            |  10,000 | 390.6 KiB |      4 |
| System.Collections.Concurrent.ConcurrentDictionary.TryAddInternal (ConcurrentDictionary.cs:1005) | System_Collections_Concurrent_ConcurrentDiction…es_Profiles_Evariops_Kubernetes_Profiles_Quiet>> |  10,000 | 390.6 KiB |      4 |
| System.String.CreateStringFromEncoding (String.cs:552)                                           | String                                                                                           |   3,602 | 316.1 KiB | -1 3 4 |
| System.String.Concat (String.Manipulation.cs:218)                                                | String                                                                                           |   1,833 | 275.6 KiB | -1 0 6 |
| System.Collections.Concurrent.ConcurrentDictionary.GrowTable (ConcurrentDictionary.cs:2006)      | System_Collections_Concurrent_ConcurrentDiction…_Profiles_Evariops_Kubernetes_Profiles_Quiet>>[] |       8 | 262.3 KiB |      4 |

## The budget: 9 methods only counted or muted, their time given to their callers

| method                                                     | mode          |     calls |
|:-----------------------------------------------------------|:--------------|----------:|
| Evariops.Kubernetes.Operators.Reconciler+KeyState.Pend     | counted       | 2,034,245 |
| Evariops.Kubernetes.Operators.Reconciler.BodyAsync         | async-counted | 2,024,245 |
| Evariops.Kubernetes.Operators.Reconciler.Speak             | counted       | 2,024,245 |
| Evariops.Kubernetes.Operators.Reconciler.Sweep             | counted       | 2,024,245 |
| Evariops.Kubernetes.Operators.WorkQueue.DampingWait        | counted       | 2,024,245 |
| Evariops.Kubernetes.Operators.WorkQueue.GetAsync           | async-counted | 2,024,245 |
| Evariops.Kubernetes.Operators.WorkQueue.TakeLocked         | counted       | 2,024,245 |
| Evariops.Kubernetes.Operators.WorkQueue.TryTake            | counted       | 2,024,245 |
| Evariops.Kubernetes.Operators.WorkQueue.TryTakeAfterPermit | counted       |         3 |

