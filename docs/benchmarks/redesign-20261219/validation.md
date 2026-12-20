# Earlier validation of build E

See the [0.5.0 candidate checks](candidate/validation.md) for the source
that supersedes E, including the clean Linux build and new regressions.

The selected core is the Release build identified in the
[protocol](methodology.md). The working tree includes uncommitted changes.
No hosted job against this source revision is claimed. Results for earlier
releases remain in the [release ledger](../../release-readiness.md).

## Managed tests

Every count below is for a separate runtime and platform process group.
All listed tests passed with zero skips. Do not add repeated runs of the
same test to estimate distinct coverage.

| Environment | Core | DI | Short stress | Source consumer | Local package consumers | Documentation examples |
| --- | ---: | ---: | ---: | --- | --- | --- |
| macOS arm64 .NET 8.0.34 | 1,053 | 11 | 10 | Pass | Core and DI | 6 |
| macOS arm64 .NET 10.0.16 | 1,053 | 11 | 10 | Pass | Core and DI | 6 |
| macOS arm64 .NET 11.0.1 | 1,053 | 11 | 10 | Pass | Core and DI | 6 |
| Linux arm64 .NET 8.0.34 | 1,053 | 11 | 10 | Pass | Core and DI | 6 |
| Linux arm64 .NET 10.0.16 | 1,053 | 11 | 10 | Pass | Core and DI | 6 |

The macOS runs total 3,222 tests. Each runtime ran six short stability
fixtures for at least 35 seconds each. Together they recorded 46,006,528
operations. The ASP.NET Core, gRPC and Worker host smokes passed on .NET 10.
The [full stability profile](../../v1-endurance-profile.md) has a separate duration requirement.

The Linux runs total 2,148 tests. Existing local containers ran the
portable Release outputs with read-only bind mounts, networking disabled,
no additional capabilities and a non-root user. The two Linux arm64
runtime-only archives were checked against the SHA-512 in Microsoft's
[.NET 8](https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/8.0/releases.json)
and [.NET 10](https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/10.0/releases.json)
release metadata. The processes verified their executing runtime.
Compilation and restore ran on macOS. A clean Linux build, the hosted
Windows and Linux matrix, and Linux .NET 11 execution are **Not run**.

## Regression checks

The tests exercise behaviour at ownership boundaries. During implementation
we kept earlier failing results and used controlled scheduling to verify the fixes.

| Earlier failure or design risk | Check on the selected source |
| --- | --- |
| A reader that had already passed a collision-chain head could miss both sides of a replacement in six gated schedules | `EntryDirectoryTests` pauses reads during replacement and checks growth, collisions and identity |
| A concurrent deadline update could be overwritten by an older callback | `VariablePublicationTests` and refresh tests revalidate the publication and duration without repeating the loader |
| A paused backend could retain a disposed engine, or a detached bulk group could lose a joiner's outcome | `EngineRetentionTests` checks collection and result delivery, including deadline shutdown and non-cooperative work |
| A paused installer, reentrant loader or stale completion could own the wrong reservation | `MissResolutionTests` and terminal race tests cover helper startup, cancellation, stale results and permit lifetimes |
| A partial read offer could keep observing only a prefix | `BulkReadRecordingTests` checks rotation and complete hit accounting |
| A loader could change the request snapshot or expose prepared values | `BulkSnapshotTests` checks input, output, ordering and retention |
| A full observation could outlive a consumer advance | `ReadBufferBatchTests` checks drain, expansion, failure and wraparound |
| Task-valued entries and sequence-valued keys could select the wrong overload | `CacheEntriesTests` verifies the new entry interface and explicit operations |

The counter stress test now has bounded work on both sides of its start
barrier. An earlier unbounded test could keep running while other test
workers were waiting. No test was skipped or warning category disabled.
See the [concurrency contract](../../concurrency.md) and the
[design decision](../../adr/0018-entry-ownership.md).

## Policy and performance

- The seeded policy comparison against the original exercised 96
  configurations per runtime on .NET 8 and 10. Both runs matched the
  original on 3,682,264 operations, including 1,183,519 victims.
- The first four policy results matched on all 72 frozen simulations.
  See [diagnostics](diagnostics.md) for fixed inputs, delayed read
  observations, live locality changes, occupancy and heap measurements.
- Across 48 [paired comparisons](paired.md) the new assembly had a
  lower median wall cost and CPU cost in every A/B round. A/A variation
  is retained in the same tables. The 10% self-regression gate and the
  5% HTTP service gate have different controls.
- The [loading profile](services.md) passed six formal arms per runtime.
  All six fault-injection runs and both 23-mutation checks passed. A
  rejected or timed-out request remains an outcome in the report.

## Packages, API and native publishing

The Release solution built with warnings as errors on SDK 11.0.101.
The core and DI net8.0 compiler-produced reference assemblies matched
both reviewed signature files. The [API checker](../../api-compatibility.md)
also passed all eleven mutation controls. This is an intentional source and
binary break from the preceding interface. Use the [migration guide](../../migration-0.5.md)
to update callers.

The local NuGet feed contains two `0.5.0-dev` validation packages and
their symbol archives. All six package-only consumer runs on macOS passed.
The example program compiled the six C# examples from the root README,
migration guide and DI guide with test fixtures for application types.
The local validation core DLL hash starts with `99f1ae00`. Assembly files
from packaging and the benchmark build have different hashes. Comparing
the complete method bodies by metadata row, declaring type, name and
signature found zero differences across 1,724 core and 12 DI methods.
This checks IL bodies. Remote source retrieval and final release provenance
still require the exact release revision.

The first four native publish attempts failed restore with `NU1903` for
Microsoft.DotNet.ILCompiler 8.0.31 and 10.0.12. The [advisory](https://github.com/advisories/GHSA-p3jp-9v83-76w9)
covers both versions. We updated the [runner](../../../tools/aot-smoke.py)
to pin 8.0.34 and 10.0.16 with version-specific local hosts.
NuGet audit and warnings-as-errors remained enabled.

All eight local macOS arm64 trim and Native AOT jobs passed after that
change. The runner recorded runtime pack and ILLink or ILCompiler versions,
project-reference input hashes at publish time, execution checks, and
unchanged source. Apple's linker reported that it ignored `-ld_classic`
in both net8 native links. Both executables ran. The subsequent clean
Release rebuild reproduced the measured core hash. Other Native AOT
platforms are **Not run**. AOT qualification remains separate from
the managed prerelease.

## Tooling and evidence boundaries

Local CSharpier 1.4.3, the IDE0005 style check, Ruff 0.14.0 on changed
Python tooling, repository format checks and `git diff --check` passed.
The JVM project built offline including its distribution. The comparison
smokes built both API-specific drivers and exercised the nested, async,
stream, count-observation and resident scenarios. Fourteen Python unit
tests passed. See the [replay instructions](methodology.md#reproduction)
for the checks that require only the repository.

No tag, publish, release approval or hosted CI action is part of the local
measurements. `VERSION` is still the owner-controlled publication input.
