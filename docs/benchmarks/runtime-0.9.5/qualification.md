# Local validation of Strand

For the integrated callback and admission changes see [Cape](ready.md).

This is a local working tree based on `d7e836f` (v0.9.2).
The release version remains unchanged. The development name is
Strand. The [acceptance criteria](../../v1-performance-gates.md)
remain in force. Hosted CI, a PR, release and publication are
outside this comparison.

## Build identity

The [assembly records](candidate-builds.csv) use SHA-256. Ref and
Twin are the same file loaded in different processes. The archive
of the published 0.9.2 core has a different file hash, but matches
them on 2,029 method bodies. The isolated benchmark build Strand
and the Release solution build SolutionQ match on 2,067 bodies.
These checks include the full method blocks with exception regions,
member signatures, type and field definitions, reference tokens,
generic instantiations and local signatures. They compare managed
code before JIT compilation. The solution build supplies the local
test, sample, service and stability binaries.

The snapshot covers 260 files under the runtime, test, sample and
tool directories plus build inputs. All 66 core inputs match the
isolated build. A separate rebuild for service provenance checked
73 inputs including generated assets and reproduced the solution
core byte for byte. Do not substitute earlier variants for Strand
when reading the measurements.

## Managed runtimes

The ten-core M1 Pro runs macOS 27.3 arm64 and SDK 11.0.101.
Restore and Release build of `LoadingCache.slnx` completed with
zero warnings or errors. The [TRX counts](candidate-tests.csv)
cover .NET 8.0.34, 10.0.16 and 11.0.1, each with Server and
Workstation GC. Each combination passed 1,565 core, 11 DI and
13 stress tests. All 9,534 test executions passed, with none
skipped. The source consumer passed in all six configurations.

Use `dotnet restore LoadingCache.slnx` and
`dotnet build LoadingCache.slnx -c Release --no-restore`.
For each of `LoadingCache.Tests`, `LoadingCache.DependencyInjection.Tests`
and `LoadingCache.StressTests`, run `dotnet test --project` with
the corresponding project file, `-c Release --no-build --no-restore`,
a single `-f` framework and `--report-trx`. Set `DOTNET_gcServer`
to `1` and `0` in separate runs. Execute the matching Release
`LoadingCache.ConsumerSmoke.dll` in each environment.

## Loading admission

The [twelve service processes](candidate-loading-admission.csv)
passed on .NET 8 and 10. Each process completed 6,000 normal
requests, made exactly one backend call for fan-in and one for
expiry refresh, reached eight concurrent backend executions in
the burst, rejected all 24 excess requests and recovered all 64
subsequent requests. Normal p99 ranged from 27.79 to 37.65 ms
on .NET 8 and 31.92 to 45.66 ms on .NET 10 against the 250 ms
budget. The [validation script](../../../tools/LoadingCache.ServiceProbe/loading.py)
rejected all 23 deliberately corrupted reports per runtime.
These checks exercise backend admission and recovery. The
[resident HTTP budget](candidate-service.md) uses separate traffic
and controls.

## Compatibility and smoke tests

The API baseline matched. Its self-test detected all eleven public
contract changes and ignored the private control. CSharpier checked
267 files after a line break in an example was fixed. The Release
ASP.NET Core, gRPC and worker sample hosts each completed `--smoke`
on .NET 10.

Both runtimes completed all six five-second Server GC smoke cases,
with 1,657,088 operations on .NET 8 and 3,516,160 on .NET 10.
The two 30-second endurance smoke tests covered 39,305,216 and
51,101,696 operations, respectively. Neither found an old target
still alive at the observation boundary. Extrapolating the short
retention series gave slopes above the hourly budget in both cases.
The smoke protocol checks wiring and invariants. The eight-hour
profile tests the retention budget.

## Frozen profiles

The [self-comparison](../../../tools/LoadingCache.ScenarioProbe/self_compare.py)
ran three paired rounds on .NET 8 and .NET 10 Server GC with statistics
off and on. For each combination it reverses process order between
rounds. Ref is the local build of 0.9.2. Candidate, left and right
all use the same solution build of Strand. Each [process](candidate-self-runs.csv)
reports a median of five measured intervals. The [summary](candidate-self.csv)
computes the median of three paired percentage changes and the
largest absolute control difference. The table shows elapsed / CPU
percentage changes with **statistics on**. Positive means slower.

| Case | .NET 8 | .NET 10 |
| --- | ---: | ---: |
| Resident read | +4.3 / −2.2 | −0.7 / −0.6 |
| Mixed | −0.5 / −0.9 | +1.0 / +1.0 |
| Size churn | +7.2 / +2.0 | +1.9 / +11.1 |
| Completed async miss | 0.0 / −1.5 | +2.2 / +3.2 |

With statistics off the largest increase across both metrics and
runtimes was 1.4%. No elapsed median exceeded the 10% threshold.
**CPU for .NET 10 size churn with statistics is inconclusive.**
The three changes range from −10.62% to +11.46%. The largest A/A
difference was 24.89%. The driver fixes capacity at 1,024 and does
not cover the [weighted put regression at 65,536](candidate.md#check-against-identical-reference-builds).
