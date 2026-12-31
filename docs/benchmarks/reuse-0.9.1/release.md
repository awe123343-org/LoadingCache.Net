# Local checks for 0.9.1

[Release status](../../release-readiness.md) · [Workloads and regressions](README.md)

The release candidate ran on a ten-core M1 Pro, macOS arm64, with
SDK 11.0.101. The [publication workflow](../../../.github/workflows/publish-nuget.yml)
builds the packages again from the merged commit.

| Input                        | Identity                                                           |
| ---------------------------- | ------------------------------------------------------------------ |
| Git tree of `src/`           | `2369bb383b9da6c0b2576970f77d0a70d07a192b`                         |
| Local Release DLL, SHA-256   | `1a8edbcccde3c2cc5c7a3882aa72bfdbd0bb00c5a23fcfc23607df63496217f4` |
| Published 0.9.0 DLL, SHA-256 | `cfb43978fc6a7dda27441703fce5f3f03e6a43986dae7d21b5a078631024e1df` |

## Managed checks

Each .NET 8.0.34, 10.0.16 and 11.0.1 run passed 1,344 core, 11 DI and
13 stress tests with no skips. Running both Server and Workstation GC
gave 8,208 test executions. The committed source build repeated the
Server GC runs, the API check and all three source consumers. It
matched all 1,925 method bodies and signatures checked in the local
[benchmark assembly](README.md#how-to-reproduce). The API verifier
also detected all 11 deliberate contract changes. The .NET 10
ASP.NET Core, gRPC and Worker smoke tests passed.

## Loading admission

The [loading probe](../../../tools/LoadingCache.ServiceProbe/loading.py)
ran [three processes](release/admission.csv) per statistics setting
and runtime. All 72,000 normal requests
completed. Process p99 ranged from 23.12 to 35.67 ms on .NET 8 and
25.44 to 30.95 ms on .NET 10 against a 250 ms limit. Each burst reached
eight active loads, rejected 24 excess requests and completed all 64
recovery requests. Both validator runs rejected 23 faulty inputs each.

## Server GC regression profiles

The [runner](../../../tools/LoadingCache.ScenarioProbe/self_compare.py)
alternated process order across three rounds per setting with an
identical-build control pair in each round. These are median paired
cost changes per operation with statistics off / on. Positive numbers
indicate more time on 0.9.1. The [192 process records](release/server-self.csv)
include allocation and driver hashes.

| Workload             | .NET 8 elapsed |    .NET 8 CPU | .NET 10 elapsed |     .NET 10 CPU |
| -------------------- | -------------: | ------------: | --------------: | --------------: |
| Resident             |  +1.9% / +1.1% | +2.6% / +0.6% |   +4.9% / +3.0% |   +5.4% / +4.2% |
| Mixed                |  −0.4% / −0.6% | −0.5% / −1.5% |   −0.2% / −0.2% |   −0.1% / −0.2% |
| Size churn           |  −1.7% / +0.6% | −6.2% / +6.1% |   +0.9% / +0.5% | −12.1% / −13.1% |
| Completed async miss |  +1.1% / −0.7% | +5.8% / −0.9% |   −0.6% / −0.6% |   +0.8% / −4.3% |

The largest median increase was +4.9% for elapsed time and
+6.1% for CPU, both below the [10% threshold](../../v1-performance-gates.md).
Identical builds differed by up to 5.4% on elapsed time. In
4 settings CPU control differences exceeded 10%, reaching 22.9%.
Treat the apparent CPU savings under .NET 10 size churn as inconclusive.
The [weighted writer tails](README.md#storage-and-writer-latency)
come from a separate continuous test.

## Stability

All [twelve 30-minute cases](release/soak.csv) passed. Both runtimes
ran access-only, mixed and feature workloads with statistics off and on.
The [job ledger](release/stability.csv) records durations, binary identities
and hashes of the supporting evidence.

| Runtime      | Soak operations | Continuous eight-hour endurance   |
| ------------ | --------------: | --------------------------------- |
| .NET 8.0.34  |     628,465,664 | Not run                           |
| .NET 10.0.16 |     957,900,544 | Passed, 42,600,841,728 operations |

The [endurance profile](../../v1-endurance-profile.md) exercises the
four cache types with four concurrent loads and 256 residents allowed
per cache. The [.NET 10 measurements](release/endurance.csv) span
96 cycles of clearing, disposal and recreation every five
minutes. No sample found a live target retired at least two cycles
earlier. After four warmup cycles the fitted slope of five-sample
medians was 10,694 bytes per hour against a 1 MiB/h
limit. The largest window increase from baseline was
101,216 bytes. A separate check verified source
and binary hashes, reconciled operation counts and recalculated the
retention medians and slope. The run measures retention and
correctness on a development machine shared with other work.

## Resident HTTP service

**The 5% CPU and p99 budget remains inconclusive on both runtimes.**
Identical uncached servers differed by more than the budget. All 60
Server GC runs completed readiness, warmup and measurement with no
rejections, timeouts, failed responses or backend loads. The [fixed profile](../../v1-service-profile.md)
uses a preloaded data set at 2,000 requests/s with one lookup per
request. Request time starts at scheduled arrival and ends after
validating the response. Server CPU includes final maintenance and
disposal. See [process records](release/service-arms.csv) and
[paired changes](release/service-pairs.csv).

| Runtime |   Completed / offered | Control CPU changes   | Control p99 changes     |
| ------- | --------------------: | --------------------- | ----------------------- |
| .NET 8  | 1,800,000 / 1,800,000 | +0.8%, −11.0%, +3.4%  | +431.1%, −34.7%, −26.6% |
| .NET 10 | 1,800,000 / 1,800,000 | −37.2%, +28.3%, +9.7% | +7.7%, −33.2%, −10.1%   |

The second server in the first .NET 8 control pair recorded 246
consecutive requests at or above p99. Three one-second intervals
accounted for 72% of that run's tail. The client includes dispatch
delay in end-to-end latency and does not record it separately.
These measurements cannot attribute the spikes to the cache.

## Packages and Native AOT

Consumers of the locally packed core and DI packages passed on .NET 8,
10 and 11. The DI tests resolved core transitively. Both packages passed
trimming and Native AOT on .NET 8 and 10 on macOS arm64. Apple's linker
warned that it ignored `-ld_classic` on both .NET 8 native builds. Other
Native AOT platforms were not tested.
