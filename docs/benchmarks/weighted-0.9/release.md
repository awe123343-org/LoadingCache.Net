# Local checks for 0.9.0

[Release status](../../release-readiness.md) · [Server GC benchmarks](README.md) · [Method](method.md)

These checks used version 0.9.0 on a ten-core M1 Pro with macOS arm64
and SDK 11.0.101. The [release workflow](../../../.github/workflows/publish-nuget.yml)
builds packages from the merged commit and records their hashes separately.

The measurements below used TUnit 1.95.10 for tests and soak cases.
[PR #199](https://github.com/awe123343-org/LoadingCache.Net/pull/199)
updated the test runner to 1.96.0 during the run. The engine and
standalone endurance probe have no TUnit dependency.

| Input                      | Identity                                                           |
| -------------------------- | ------------------------------------------------------------------ |
| Git tree of `src/`         | `944f343d4b499ee213608bd891fa1121f4176815`                         |
| Local Release DLL, SHA-256 | `60b5ee6fe2a7d1b5243b749c8c5564ac2c8b0fa49cabda5218fe6022f436004a` |
| 0.8.0 NuGet DLL, SHA-256   | `7e3e2a44f2340dd075309cc70b86572ae063afa58a58760d2ccb620e1308b47d` |

## Managed checks

Each run passed 1,328 core, 11 DI and 13 stress tests with no skips.
The matrix covered .NET 8.0.34, 10.0.16 and 11.0.1 with Server GC and
repeated .NET 10.0.16 with Workstation GC. The Release build had no
warnings. Both reference assemblies matched their API baselines and
the verifier detected all 11 deliberate contract changes. Source
consumers passed on all three runtimes. The ASP.NET Core, gRPC and
Worker samples passed their .NET 10 smoke tests.

## Loading admission

The [loading probe](../../../tools/LoadingCache.ServiceProbe/loading.py)
ran three times with statistics off and three times with statistics on
per runtime. Both validator self-checks rejected all 23 faulty inputs.
The [process records](release/admission.csv) include pending request
high-water marks and SHA-256 hashes of the raw reports.

| Runtime      | Normal completed / offered | Range of process p99, ms | Limit, ms |
| ------------ | -------------------------: | -----------------------: | --------: |
| .NET 8.0.34  |            36,000 / 36,000 |              25.52–38.63 |       250 |
| .NET 10.0.16 |            36,000 / 36,000 |              30.14–57.35 |       250 |

Each burst reached eight concurrent backend executions, rejected
24 excess requests and completed all 64 recovery requests. Fan-in
and expiry refresh each invoked the backend once per process.

## Server GC regression profiles

No median cost increase exceeded the [10% threshold](../../v1-performance-gates.md).
Elapsed changes ranged from −2.3% to +1.3% and CPU changes from −5.7%
to +5.5%. The largest CPU increase was .NET 10 size churn with
statistics on. Its individual changes ranged from −0.3% to +8.6%.
The largest absolute control change in that setting was 9.9%.

The [runner](../../../tools/LoadingCache.ScenarioProbe/self_compare.py)
compared the published 0.8.0 DLL with the local 0.9.0 DLL. It alternated
order across three rounds per setting, pairing identical 0.9.0 builds
as a control in each round. The table reports median within-round
changes per operation with statistics off / on. Positive values mean
higher cost.

| Workload             | .NET 8 elapsed |    .NET 8 CPU | .NET 10 elapsed |   .NET 10 CPU |
| -------------------- | -------------: | ------------: | --------------: | ------------: |
| Resident             |  +0.5% / +0.4% | +2.6% / +1.0% |   +0.0% / +1.2% | +0.6% / +0.6% |
| Mixed                |  +0.7% / +1.1% | +1.0% / +1.2% |   +1.3% / −2.3% | +1.3% / −2.3% |
| Size churn           |  +0.2% / +1.2% | −2.0% / +0.1% |   −0.8% / +0.2% | −4.5% / +5.5% |
| Completed async miss |  −1.4% / −0.7% | −4.6% / −5.7% |   +0.3% / +1.3% | +2.2% / +3.2% |

The [192 process records](release/server-self.csv) include allocation
and driver hashes. Resident allocation stayed below 0.00001 B/op in
every process. CPU control differences exceeded 10% in three settings
and reached 11.8%. Those settings were size churn with statistics off
on both runtimes and completed async misses with statistics on for
.NET 8. No elapsed control difference exceeded 10%. These profiles
leave [ten-writer weighted stalls](README.md#memory-and-stalls)
unmeasured.

## Stability

All [twelve 30-minute cases](release/soak.csv) passed on the
[same local core](release/stability.csv). Each runtime ran read-only,
mixed and combined-feature workloads with statistics off and on.

| Runtime      | Soak operations | Continuous eight-hour endurance   |
| ------------ | --------------: | --------------------------------- |
| .NET 8.0.34  |     697,912,832 | Not run                           |
| .NET 10.0.16 |     981,829,120 | Passed, 44,527,802,880 operations |

The [endurance profile](../../v1-endurance-profile.md) used all four
cache types with explicit load limits and 256 residents per cache.
The process cleared, disposed and recreated the caches every five
minutes. Across 11,904 observations the peak active loader count was
four. Drained caches had no maintenance backlog, listener failures
or weight mismatches. None of the [96 retention samples](release/endurance.csv)
reported surviving old targets.

After four warmups, 92 samples yielded 18 full five-sample windows.
The first median was 1,416,896 bytes. Maximum growth was 103,664 bytes
against a 16 MiB limit. The fitted slope was 11,175 bytes/hour against
1 MiB/hour. A separate check verified source, binary and raw file hashes,
reconciled soak batches with their outcomes and recomputed the medians
and slope.

## Resident HTTP service

**The 5% budget is inconclusive on both runtimes.** The
[profile](../../v1-service-profile.md) requires three pairs of
identical uncached controls (A/A) to agree within 5% on both CPU per
request and p99. The p99 differences alone exceed that tolerance.

Each of the [60 runs](release/service-arms.csv) used a fresh host with
Server GC and a fresh client. All 60 readiness checks and 1,200,000
warmup requests completed. No measurement had a rejection, timeout,
failed response or backend load.

| Runtime |   Completed / offered | A/A CPU changes     | A/A p99 changes       | Valid cache pairs |
| ------- | --------------------: | ------------------- | --------------------- | ----------------: |
| .NET 8  | 1,800,000 / 1,800,000 | −0.5%, +3.8%, +9.3% | +8.7%, −40.0%, −33.4% |             12/12 |
| .NET 10 | 1,800,000 / 1,800,000 | +3.8%, −4.6%, −4.4% | −9.8%, −21.5%, −1.1%  |             12/12 |

The [cache pairs](release/service-pairs.csv) show CPU changes from
−10.4% to +13.8% on .NET 8 and −17.4% to +19.8% on .NET 10.
The p99 ranges were −46.4% to +293.6% and −43.9% to +38.9%.

The largest increase came from .NET 8 TTL with statistics on. The
three cache p99s ranged from 11.67 to 12.87 ms. Corresponding
controls ranged from 3.27 to 14.30 ms. The paired change went
from +293.6% to +21.8% to −10.1%. Those data cannot isolate the
effect of caching. The process records include the longest run
of requests at or above p99 and the share of those requests in
the three busiest one-second intervals for the tail. A separate
check verified raw hashes, outcomes, p99, CPU per request and both
budget decisions.

## Packages and Native AOT

The [packaging check](../../package-and-aot.md) used local package IDs
at version 0.9.0. Core and DI consumers restored the verified archives
and passed on .NET 8, 10 and 11. The DI consumer resolved core transitively.

Core and DI passed trimming and Native AOT on macOS arm64 on .NET 8
and 10. The linker ignored `-ld_classic` with a warning in both .NET 8
native builds. Other Native AOT platforms were not run.

After Native AOT, restore the solution before rebuilding the service
probe. The native publish left different ILLink and ILCompiler imports
in `obj`. The local hash check rejected the first rebuild before any
measurements. Restoring the solution reproduced the tested DLL and
PDB byte for byte.
