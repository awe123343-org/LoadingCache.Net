# Local qualification

Results cover the [notification build](method.md) on macOS arm64,
measured before the release version and comment edits. The hashes below
identify those inputs. Hosted checks on the release commit are tracked
separately in [GitHub Actions](https://github.com/awe123343-org/LoadingCache.Net/actions/workflows/ci.yml).

## Correctness

The solution built in Release with warnings as errors. Checked each
TRX against the matching TUnit JSON and the core DLL beside each test
assembly. All **3,729** test results passed, with zero skipped, flaky,
cancelled or timed out. The [nine reports](listener/tests.csv) record the runtime,
counts, assembly digests and report digests.

| Runtime      |  Core |  DI | Stress | Source consumer |
| ------------ | ----: | --: | -----: | --------------- |
| .NET 8.0.34  | 1,222 |  11 |     10 | Passed          |
| .NET 10.0.16 | 1,222 |  11 |     10 | Passed          |
| .NET 11.0.1  | 1,222 |  11 |     10 | Passed          |

ASP.NET Core, gRPC and Worker smoke passed on .NET 10. The API
checker passed its self-test and both reference assemblies matched
their checked-in baselines. See [ADR 0021](../../adr/0021-admission-and-entry-lifetime.md)
for the new lifetime and publication invariants.

## Loading admission

The [v2 profile](../../v1-loading-admission-profile.md) passed all
12 runs. Each runtime ran three statistics-off and three statistics-on
processes. All 72,000 normal arrivals completed with the default
admission settings. The maximum allowed p99 was 250 ms. Each number
below covers six runs. The [phase records](listener/loading.csv) include raw
digests, latency and outcomes. Backend calls and peak executions are
case totals repeated across phases. Count them once per case.

| Runtime | Normal completed | Normal p99 range | Planned timeouts | Planned rejections | Recovery completed |
| ------- | ---------------: | ---------------: | ---------------: | -----------------: | -----------------: |
| 8.0.34  |           36,000 |   27.03–36.86 ms |               48 |                192 |                384 |
| 10.0.16 |           36,000 |   30.24–34.91 ms |               48 |                192 |                384 |

All 64 concurrent requests for a missing key shared one load in
each run. Expired requests joined the refresh. In the bounded burst,
eight timed-out backends kept their permits until actual completion.
There were no unexpected failures. The independent validator rejected
all 23 mutations on each runtime. The admission and [resident HTTP](service.md)
profiles use different workloads and acceptance criteria.

## Packages, trimming and Native AOT

The [local packer](../../../tools/pack-release.py) used
`--local-validation --version 0.7.0`. The two synthetic package
IDs were `LoadingCache.LocalValidation` and
`LoadingCache.Extensions.DependencyInjection.LocalValidation`.
The [six package-only consumers](listener/local-packages.csv) passed on .NET
8.0.34, 10.0.16 and 11.0.1. Both archives and symbol packages matched
the pack report. Each consumer loaded the packaged DLLs from an
isolated restore. The DI consumer obtained core transitively. No
0.7.0 package was uploaded.

All [eight osx-arm64 jobs](listener/aot.csv) passed the [smoke runner](../../../tools/aot-smoke.py).
Core and DI ran as trimmed and native apps on 8.0.34 and 10.0.16.
Each executable reported the expected runtime, architecture and
dynamic code capability. Apple's linker warned on both .NET 8 native
builds that it ignored `-ld_classic`. The flag comes from the 8.0.34
ILCompiler targets. Both warnings remain visible in the logs.

These jobs rebuilt the same 62 library source files with their own
packaging and publish settings. Their outputs have separate hashes
from the [throughput DLL](method.md). Other AOT platforms are **Not run**.
Restoring and rebuilding the solution after packaging reproduced all
42 previously recorded build inputs and outputs. Both stress suites
and both endurance probes load the same core DLL used for throughput.

## Stability on the notification build

The [formal profile](../../v1-endurance-profile.md) finished on
24 December 2026 UTC. The [manifest and log digests](listener/stability.csv)
cover 1,073 files on .NET 8 and 1,077 on .NET 10. Both runtimes
first passed separate five-second fixture and 30-second endurance
smokes. The numbers below count only the formal runs.

| Runtime      | [30-minute soak](listener/soak.csv) |  Operations | [8-hour endurance](listener/endurance.csv) |
| ------------ | ----------------------------------: | ----------: | -----------------------------------------: |
| .NET 8.0.34  |                          6/6 passed | 678,418,944 |                                    Not run |
| .NET 10.0.16 |                          6/6 passed | 938,158,080 |                                     Passed |

The .NET 10 endurance run completed 45,798,408,704 operations in
28,800.026 seconds with 442,213,488 load rejections under the configured
limits. Peak concurrent executions per cache were four. All 96
generations finished empty with zero weight. No old weak targets
survived. The first four generations warmed up the process. The 92
subsequent retention samples gave 18 complete five-sample windows.

| Retention check                           |      Measured |      Limit |
| ----------------------------------------- | ------------: | ---------: |
| Peak growth over the 1,396,096 B baseline |     131,560 B |     16 MiB |
| Slope of the complete window medians      | 12,711 B/hour | 1 MiB/hour |

Recomputing the slope from logged elapsed times gives the same result
to the nearest byte per hour. An [independent notification check](notifications.md#endurance-after-the-fix)
found zero inconsistent snapshots across 11,904 observations. Every
sample had zero listener failures and zero maintenance faults.

## Comparative checks

- **Self-regression** found no repeated increase above 10%.
  All 16 profiles completed three A/B and three A/A pairs. Two .NET 8
  CPU comparisons are **Inconclusive** with a single increase of
  12.5% on resident reads and 15.2% on size churn. The
  [full table](self.md) retains both ranges and the A/A results.
- **Policy** retained the capacity and accounting checks across
  [130 inputs](guarded.csv). The [strict comparisons](policy.md)
  separate working-set changes from transient extra space.
- **Resident service** remains **Inconclusive**. The [formal run](service.md)
  was on the second local build. Both runtimes failed to resolve the
  5% budget even between identical uncached controls. No qualification
  is claimed for the new build on that basis.

## Earlier guarded build

The first [30-minute runs](soak.csv) completed 665,615,104 operations
on .NET 8 and 923,468,032 on .NET 10. The [first 8-hour run](endurance.csv)
on .NET 10 completed 41,532,371,968 operations. No older targets
survived the retention checks. Peak median-window growth was 118,776 B
and the slope was 13,956 B/hour. The [runner](stability.csv) passed.
An independent notification check then flagged two intermediate
snapshots. See the [reproduction and fix](notifications.md).

The guarded build's [3,720 tests](tests.csv), [admission](loading.csv),
[package](local-packages.csv) and [AOT records](aot.csv) remain separate.
Its highest normal admission p99 was 36.61 ms.
