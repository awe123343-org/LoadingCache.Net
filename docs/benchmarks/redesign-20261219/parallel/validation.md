# Local validation of P

The working tree is based on `67ae5c7` and targets 0.5.0. The builds
used SDK 11.0.101, a net8.0 core library and a separate DI package.
[Evidence](validation.json) records the assembly identities, test and
stress summaries, per-run input hashes, package digests and native
smoke outcomes. The [release ledger](../../../release-readiness.md)
tracks qualifications that need a hosted revision.

## Managed builds

| Local arm64 host | Runtime | Core | DI | Stress | Source, package consumers and examples |
| --- | --- | ---: | ---: | ---: | --- |
| macOS | 8.0.34 | 1,112 | 11 | 10 | Passed |
| macOS | 10.0.16 | 1,112 | 11 | 10 | Passed |
| macOS | 11.0.1 | 1,112 | 11 | 10 | Passed |
| Linux | 8.0.34 | 1,112 | 11 | 10 | Passed |
| Linux | 10.0.16 | 1,112 | 11 | 10 | Passed |
| Linux | 11.0.1 | 1,112 | 11 | 10 | Passed |

The Release solution built with warnings as errors. Each platform passed
3,399 tests with no skips. Both ran six 35-second stress fixtures per
runtime. The workload-complete records total 45,844,992 operations on
macOS and 82,784,000 on Linux. These short concurrent runs serve as
smoke tests. [Long qualification](../stability.md) is separate. The
gRPC, ASP.NET Core and Worker sample hosts passed on .NET 10 on both.

- macOS Release core SHA-256
  `dcd77a95fc305f874fe9cb9368303ff148d3ed1044f2e03a5701e4493e86fa25`.
  The measurement drivers and the test deployments used this image.
  Rebuilding the solution after packaging reproduced the Release core.
- Linux Release core SHA-256
  `f51b29a887da780210d3a5eb33f331437fdf022d7bc55854c45e5f6b2a4353b1`.
  An isolated Ubuntu arm64 container rebuilt all 24 projects offline
  from 217 inputs and the local feed. It ran as a non-root user with
  read-only mounts and writable temporary storage. Every test deployment
  and sample host used the Linux build. Each TRX was checked against
  the expected number of passing cases.

## Concurrency and policy

[Deterministic tests](../../../../tests/LoadingCache.Tests/ConcurrentMutationTests.cs)
stall a writer, policy owner, installer, victim or timer at the operation
being tested. They cover independent progress, full buffers before
publication, rollover, conditional replacement, clear, last-permit races,
shutdown and a helper taking over an installation. The unstriped feature
paths keep the full test matrix.

Additional [checks on each of .NET 8 and 10](checks.jsonl.gz) used
fixed inputs and the macOS Release core.

- Two sets of 49,152 concurrent histories, one checked per key and one
  checked against a joint state including `Clear`. A joint check found
  a defect in [an earlier build](../candidate/validation.md#concurrency-and-policy).
  The current implementation publishes an empty directory in one swap.
- 32 churn configurations, each at three capacities, including collisions
  and synchronous and asynchronous operations. Each run checked current
  values, loader and eviction counts and quiescent policy membership.
- 39,321,600 warmed foreground reads across the manual, loading, async,
  async loading and task views. The caller thread allocated zero bytes.
- 96 seeded differential policy configurations and 3,682,264 operations.
  All 1,183,519 selected victims matched. The [simulations and replay](decisions.md#policy-quality)
  distinguish model equivalence from observed hit rates under real load.

These checks cover finite histories. They do not prove every schedule.

## API and packaging

Compiler-produced reference assemblies matched both updated signature
files. The API verifier detected all 11 deliberate contract changes in
its negative controls. Consumers must [migrate and recompile](../../../migration-0.5.md).

Both local packages and both symbol archives are version 0.5.0. Their
IDs end in `.LocalValidation`. Core and DI clients built using package
references only, as did a program running six public examples. All three
programs ran on all three runtimes on both platforms.

The packaged core SHA-256 is
`fdf2c3d087a13bb158e33e950ad89740c2b1aa4b750aeae1d467b7524cbdc2c6`.
Packaging changes assembly metadata. We compared the IL of 1,815 core
and 12 DI methods with the macOS Release builds. All matched. The
consumers used the packaged assemblies. Hosted immutable artifact
validation and remote Source Link retrieval require a real release
revision. The local packages must never be published.

All eight macOS arm64 smoke jobs passed across Core and DI, .NET 8 and
10, trimmed and Native AOT. Both process architecture and dynamic-code
support matched expectations. These results cover only those builds.
See [AOT validation](../../../aot-validation.md).

## Measurement boundaries

The [matched processes](paired.md) cover the original checkout and P.
[Independent writes](../parallel.md) additionally compares P with the
intermediate build I, Caffeine and Guava, including regressions in
single-threaded write costs. The diagnostic CLR and JVM stream drivers
passed valid and deliberately invalid inputs. The historical mixed
measurements preserve the original standalone driver identities.
