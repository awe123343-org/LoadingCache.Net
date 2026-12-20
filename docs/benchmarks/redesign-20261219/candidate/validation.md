# Local qualification of build I

Historical checks. See [P](../parallel/validation.md) for the newer build.

These results cover the working tree based on `67ae5c7`, with SDK
11.0.101, a net8.0 library and a separate DI package. The [measurements](../final.md)
identify the exact macOS Release binary. The [release ledger](../../../release-readiness.md)
tracks separate hosted requirements.

## Managed validation

| Local arm64 host | Runtime | Core | DI | Short stress | Source, Core package, DI package and examples |
| --- | --- | ---: | ---: | ---: | --- |
| macOS | 8.0.34 | 1,092 | 11 | 10 | Passed |
| macOS | 10.0.16 | 1,092 | 11 | 10 | Passed |
| macOS | 11.0.1 | 1,092 | 11 | 10 | Passed |
| Linux | 8.0.34 | 1,092 | 11 | 10 | Passed |
| Linux | 10.0.16 | 1,092 | 11 | 10 | Passed |
| Linux | 11.0.1 | 1,092 | 11 | 10 | Passed |

The Release solution built with warnings as errors on each host. Each
platform ran 3,339 tests, zero failures and zero skips. The macOS short
stress tests covered 45,973,248 operations in total across the three
runtimes. Each runtime ran six 35-second fixtures. Both platforms also passed the gRPC, ASP.NET Core and Worker
host checks on .NET 10. [Soak and endurance](../stability.md) have a
separate protocol.

Linux ran in a local, non-root, network-disabled container with a read-only
root, an isolated writable build directory, a frozen package feed and
verified SDK and runtime archives. The first snapshot omitted a linked
source in the AOT sample. Including the project file's linked inputs
fixed compilation. All nine test processes and three source consumers
then passed. The first sample host stopped because the sandbox lacked
ASP.NET Core 10. TUnit summaries remain in the log. The container exited
before exporting individual TRX files. We verified the summaries and
the source hashes, added the verified ASP.NET Core 10.0.16 runtime and
ran the three hosts and nine package consumer programs separately.
Every host loaded the same Linux core as the tests, SHA-256
`69be6b1bc552b899c87e6e869a7d0b1e6d2b38b9a30506fc16cca6608b5b2ba4`.

## Concurrency and policy

A generator checked the observable order of reads, writes, removals,
task views and clear. Per-key histories alone missed a failure in G.
With expiration enabled, one request could miss an old A and a later
request could still return an old B. Four gated variants caught this
before the fix. The engine now detaches the entire directory before
retiring individual entries. `EntryDirectoryTests` forces this schedule
and checks that old readers cannot promote replacements.

An earlier .NET 8 run exposed a second failure. A completed load could
signal readers before the pending policy write had a maintenance backstop.
`WriteMaintenanceBackstopTests` pauses timer arming and races shutdown.
The successful path must complete the handoff before signalling waiters.
`SyncLoadOwnershipTests` exercises both sides of the installer/helper
race and checks replacement, failure, disposal, cancellation and permits.

[Additional fixed-seed checks](checks.jsonl.gz) passed on both .NET 8
and .NET 10. Each runtime covered the following.

- 49,152 per-key histories and 49,152 joint histories. Four workers
  each execute two operations over three keys. The joint search checks
  one legal order for all keys, including one point for each clear.
  These bounded histories complement the deterministic schedules.
- 32 churn configurations with three capacity stages per configuration
  and 4,915,200 distinct insertions in total. The driver checks values,
  load and eviction counts and quiescent policy membership.
- 39,321,600 warmed foreground hits over manual, loading, async, async
  loading and task views, including fixed deadlines and statistics modes.
  The measured caller thread allocated zero bytes. Other threads and cold
  calls are outside that statement.
- 96 seeded differential policy configurations, 3,682,264 operations and
  1,183,519 matching victims. The [72 frozen simulator cases](simulation.jsonl.gz)
  also matched. These suites do not cover every adaptive trajectory.
  [Controlled working sets and adapter tests](decisions.md) report where
  the new controller differs and where it costs hits.

## Packages and native smoke

Both compiler-produced reference assemblies matched the revised public
signature files. The checker rejected all 11 negative controls. The API
break is deliberate. See the [migration guide](../../../migration-0.5.md).

The two local validation packages and symbol archives are version 0.5.0.
The validation IDs end in `.LocalValidation`. Each runtime and platform
built and ran the package-only Core and DI clients and an executable
containing the six documentation examples. The packaged core has SHA-256
`75b09852b8a2ef5405bef4d5acaa5c5f7a53cc17c81c25fd4bd1f71cf194a122`.
Building the packages changes assembly metadata. The method bodies matched
the tested Release outputs across 1,755 core and 12 DI methods. Package
consumers loaded the packaged DLLs.

All eight macOS arm64 trim and Native AOT jobs passed for Core and DI
on .NET 8 and 10. The Apple linker reported that it ignored `-ld_classic`
in the two net8 native jobs. Both executables ran. The pinned packs and
[earlier restore failure](../validation.md#packages-api-and-native-publishing)
are documented separately.

## Matched performance checks

The [paired comparison](paired.md) covers 192 fresh processes and 960
measured samples, with 2,064 warmups. It compares the original checkout
with the selected binary on both .NET 8 and 10. It includes resident
reads, mixed mutation, capacity churn and completed async misses with
statistics off and on. All 48 A/B rounds reduced both wall cost and CPU
per operation. Wall cost fell by 19.0% to 81.3%. No round crossed the
10% regression threshold.

A/A elapsed differences were between −5.54% and +6.03%. The .NET 10
statistics-enabled churn control had a 27.94% CPU gap in its first round,
then +5.1% and −1.0%. Its three A/B CPU changes were −93.7%, −93.5%
and −93.4%. We retained the noisy control. These results do not resolve
small CPU differences or the separate HTTP service budget.

## Service profiles

[Loading admission](services.md) passed all 12 formal runs. All 72,000
normal measured requests completed. Six diagnostic fault injections
retained every outcome. In each runtime the deliberately stuck backend
raised the profile timeout after the diagnostic data was written.
The validator confirmed bounded cleanup and rejected the three injected
failures even when the fault flag was removed. Both 23-mutation self-checks
also passed.

The separate [resident service comparison](services.md#resident-http-requests)
is **inconclusive**. There were 60 fresh hosts and all 3,600,000 offered
requests completed. For the identical controls, CPU per request differed
by up to 3.93% and p99 by 96.93% on .NET 8. On .NET 10 the corresponding
figures were 11.10% and 42.42%. Some cache-to-control pairs exceeded 5%.
Control precision failed the predefined condition for attributing the
difference to the cache. [Arrival order](services.md#why-the-control-pairs-lack-precision)
shows clusters of slow requests even on the array controls. No hosts
were retried or dropped.

## Remaining evidence

The [stability report](../stability.md) tracks long runs. Local evidence covers these two
arm64 environments. Hosted Windows/Linux CI for this revision, Windows
execution, x64 qualification, final revision Source Link retrieval and
Native AOT on other platforms are **Not run**. Cross-platform Native AOT
qualification is independent of the initial managed package. Release
approval, tagging and NuGet publication remain with the owner.
