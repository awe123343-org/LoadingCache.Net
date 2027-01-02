# Local validation of Cape

Cape integrates the [single-writer and concurrent paths](architecture.md),
[variable deadline and listener publication](publication.md) and
[weighted admission](admission-signals.md). It is a local 0.9.5 candidate
based on v0.9.2 at `d7e836f`. The version file is unchanged. The earlier
[Strand checks](qualification.md) cover a different assembly.
The [acceptance criteria](../../v1-performance-gates.md) remain in force.
Hosted CI and release are Not run.

## Identity and correctness

The [build comparison](cape-build.csv) matches the managed code in Ref
and Twin to the published 0.9.2 core on 2,029 method bodies. The isolated
prototype JointListenerQ, benchmark build Cape and solution build
SolutionCape match on 2,069. File hashes differ. The method comparison
includes exception regions, signatures, type and field definitions,
reference tokens, generic instantiations and local signatures. It
covers IL before JIT compilation. Benchmark records identify the
actual input assembly. The tests use the Release solution output.

On macOS arm64, SDK 11.0.101, restore, Release build, CSharpier, API
checks and ASP.NET Core, gRPC and Worker sample hosts passed. Each
row below covers one full run under each GC mode. The [18 test
reports](cape-tests.csv) total 9,630 passes with no skipped cases.
The source consumer also passed in all six combinations.

| Runtime | GC | Core per run | DI | Stress |
| --- | --- | ---: | ---: | ---: |
| 8.0.34 | Server, Workstation | 1,581 | 11 | 13 |
| 10.0.16 | Server, Workstation | 1,581 | 11 | 13 |
| 11.0.1 | Server, Workstation | 1,581 | 11 | 13 |

## Loading admission

The [12 service runs](cape-loading.csv) cover three repetitions each
with and without statistics on .NET 8 and 10. In every run, 64 callers
on one key made one backend call. The stale read and 64 refresh
waiters also used one call. During the burst, eight waiters timed out,
24 excess requests and eight premature retries were rejected, then
all 64 recovery requests completed. The backend peak in the burst
was eight. The normal phase uses the separate unbounded configuration.

| Runtime | Normal completions | Worst all-outcome p99, ms | Limit, ms |
| --- | ---: | ---: | ---: |
| .NET 8 | 36,000 / 36,000 | 42.09 | 250 |
| .NET 10 | 36,000 / 36,000 | 33.75 | 250 |

Both validators passed their negative controls. These checks exercise
backend admission and cancellation. The 5% HTTP cost test uses a
separate driver and acceptance rule.
