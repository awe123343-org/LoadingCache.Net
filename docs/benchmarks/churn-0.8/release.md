# Local checks for 0.8.0

[Release status](../../release-readiness.md) · [Server GC benchmarks](README.md) · [Expiry measurements](fixed-maintenance.md)

The release build uses the [measured engine](https://github.com/awe123343-org/LoadingCache.Net/commit/29441495d27a4310c6ad6a570134bdabb68c25fc)
with package version 0.8.0. The original [Caffeine comparison](server-results.md)
predates the fixed expiration index. The [follow-up](fixed-maintenance.md)
covers the affected cases. The runs below check the versioned build
on a ten-core M1 Pro with macOS arm64 and SDK 11.0.101.

| Input                      | Identity                                                           |
| -------------------------- | ------------------------------------------------------------------ |
| Git tree of `src/`         | `f5fa34e399893b0e33a1754004178307620fdb13`                         |
| Local Release DLL, SHA-256 | `a58ea8496a543273dbe103dca6220f922379d605c9a6105ef12ad81825c90e82` |
| 0.7.0 NuGet DLL, SHA-256   | `128f5a1a753bcde0a82f911eec34ec5c3b540fbfcbbbef09790b7eed30863ddd` |

The [release workflow](../../../.github/workflows/publish-nuget.yml)
builds and checks packages from the merged commit. Its manifest
identifies the published binaries.

## Managed checks

All 1,293 core, 13 stress and 11 DI tests passed on each of .NET
8.0.34, 10.0.16 and 11.0.1. The .NET 10 Workstation GC repeat passed
all 1,306 core and stress tests. No tests were skipped. The solution
built with zero warnings, both reference assemblies matched their
baselines and the API verifier detected all 11 deliberate changes.
Source consumers passed on all three runtimes. The ASP.NET Core,
gRPC and Worker samples passed their .NET 10 smoke tests.

## Loading admission

The [loading probe](../../../tools/LoadingCache.ServiceProbe/loading.py)
ran three times per statistics setting on each runtime. The validator
rejected all 23 faulty inputs on both. The [process records](release/admission.csv)
include high-water marks and hashes of the underlying reports.

| Runtime      | Normal completed / offered | Range of process p99, ms | Limit, ms |
| ------------ | -------------------------: | -----------------------: | --------: |
| .NET 8.0.34  |            36,000 / 36,000 |              27.81–33.74 |       250 |
| .NET 10.0.16 |            36,000 / 36,000 |              28.91–41.28 |       250 |

Each burst reached eight concurrent backend executions, rejected 24
excess requests and completed all 64 recovery requests. Fan-in and
expiry refresh each called the backend once per process.

## Server GC regression profiles

The [192 process records](release/server-self.csv) compare 0.8.0 with the
published 0.7.0 DLL. For each of 16 settings the [runner](../../../tools/LoadingCache.ScenarioProbe/self_compare.py)
alternated the order of the pair over three rounds and also ran the
candidate against itself (A/A). All processes reported Server GC.

The first launch stopped before recording a sample. A driver built
against 0.8.0 could not load assembly version 0.7.0. To reproduce the
comparison, build isolated copies of HitProbe and ScenarioProbe in
Release against the 0.7.0 DLL. Replace the core project reference
with a file reference in those copies. Use the same driver binaries
and runtime configuration on both sides, and set `DOTNET_gcServer=1`.
The driver source and validation rules are unchanged.

No profile exceeded the [10% limit](../../v1-performance-gates.md) in
all three pairs for elapsed time or CPU. The largest median elapsed
increase was 3.5% for completed async misses on .NET 10 with statistics
off. Allocation on this profile rose from 528 to 536 bytes per cycle.
With size churn it fell from about 92 to 86 bytes per put.

**Size churn CPU is inconclusive.** On .NET 10 with statistics off,
CPU per put rose 23.8%, 5.0% and 9.3% in the three pairs. A/A varied by
up to 16.3%. On .NET 8 both statistics settings also had CPU control
differences above 10%. No other CPU profile or elapsed control varied
by that much. These four workloads do not cover the [concurrent read
regressions](fixed-maintenance.md#default-scheduling-and-regressions).

The table gives median within-round changes in elapsed time and CPU.
Positive values mean higher cost. Each cell shows statistics off / on.

| Workload             | .NET 8 elapsed |    .NET 8 CPU | .NET 10 elapsed |   .NET 10 CPU |
| -------------------- | -------------: | ------------: | --------------: | ------------: |
| Resident             |  −3.3% / −1.9% | −4.6% / −3.3% |   −0.7% / −1.7% | −0.9% / −0.8% |
| Mixed                |  −1.3% / +1.1% | −1.4% / +0.4% |   +2.5% / −0.9% | +2.5% / −1.0% |
| Size churn           |  +1.7% / +1.3% | +1.2% / +1.0% |   +3.0% / +2.2% | +9.3% / +1.9% |
| Completed async miss |  +3.2% / +3.3% | +6.3% / +2.8% |   +3.5% / +2.2% | +5.2% / +1.6% |

## Stability

The [stability profile](../../v1-endurance-profile.md) ran with
the [same local core](release/stability.csv) on both runtimes. All
[twelve 30-minute cases](release/soak.csv) passed. Each runtime ran
read-only, mixed and combined-feature cases with statistics off and on.

| Runtime      | Soak operations | Continuous eight-hour endurance   |
| ------------ | --------------: | --------------------------------- |
| .NET 8.0.34  |     696,080,640 | Not run                           |
| .NET 10.0.16 |     964,328,704 | Passed, 44,508,847,104 operations |

The endurance process used all four cache types with explicit load
limits and 256 residents per cache. It recreated them every five
minutes. Across 11,904 observations the peak active loader count was
four. Drained caches had no maintenance backlog, listener failures
or weight mismatches. None of the [96 retention samples](release/endurance.csv)
had a surviving old target.

After four warmups, 92 samples yielded 18 full five-sample windows.
The first median was 1,406,984 bytes. Maximum growth was 133,784 bytes
against a 16 MiB limit. The fitted slope was 12,510 bytes/hour against
1 MiB/hour. A separate pass verified the source, binary and raw file
hashes, reconciled each soak batch with its outcomes and recomputed
the medians and slope.

## Resident HTTP service

**The 5% budget is inconclusive on both runtimes.** The [profile](../../v1-service-profile.md)
requires all three pairs of identical uncached controls (A/A) to agree
within 5% on both CPU/request and p99. The runtime configurations enable
Server GC. Each of the [60 runs](release/service-arms.csv) used a fresh
host and client. All 60 readiness checks and 1,200,000 warmup requests
completed. There were no backend loads, timeouts or response failures.

| Runtime | Measured completed / offered | A/A CPU changes     | A/A p99 changes        | Valid cache pairs |
| ------- | ---------------------------: | ------------------- | ---------------------- | ----------------: |
| .NET 8  |        1,800,000 / 1,800,000 | +7.1%, −2.9%, +2.2% | +13.8%, −30.1%, +31.3% |             12/12 |
| .NET 10 |        1,799,887 / 1,800,000 | +1.5%, +2.0%, −5.3% | −1.7%, −9.7%, −6.0%    |             11/12 |

In the first .NET 10 TTI cache run with statistics off, the
[client](../../../tools/LoadingCache.ServiceProbe/Program.cs) reached
256 pending requests. It rejected 113 scheduled arrivals before sending
them. They covered 56 ms of scheduled time, starting 29.939 s into the
30 s sample. The first rejection was already 56.05 ms late. All 113
rejections occurred within 11 µs. The host received and completed the
other 59,887 requests. The two later runs of the same case completed
all requests. The data identify where the rejections occurred but
cannot isolate the cause of the delay.

The [pair records](release/service-pairs.csv) retain the invalid pair
without assigning it a ratio. Across valid cache pairs, CPU changes
ranged from −12.6% to +3.8% on .NET 8 and −2.2% to +11.0% on .NET 10.
The corresponding p99 changes ranged from −48.5% to +153.7% and
−47.5% to +92.6%. A separate check verified raw hashes, outcome
counts, percentiles, paired deltas and both budget decisions.

## Packages and Native AOT

The [packaging check](../../package-and-aot.md) used local package IDs
and version 0.8.0. The core and DI consumers restored the verified
archives and passed on .NET 8, 10 and 11. The DI consumer resolved the
core package transitively.

Core and DI each passed trimming and Native AOT on .NET 8 and 10
on macOS arm64. The linker warned that it ignored `-ld_classic` for
both .NET 8 native builds. Native AOT on other platforms was not run.
