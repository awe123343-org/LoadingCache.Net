# Release readiness

**0.9.1 is an experimental patch.** The public API matches
0.9.0 and may change before 1.0. There is no support SLA.

## Upgrading from 0.9.0

Weighted caches can change eviction order under sustained turnover or
contended reads. Check the [miss rates and storage costs](benchmarks/reuse-0.9.1/README.md)
against your workload. Strong entries that use only fixed expiry
and no automatic refresh saved 32 B each in the macOS arm64 probe.

## 0.9.1 local checks

On macOS arm64, all 1,344 core, 11 DI and 13 stress tests passed under
both Server and Workstation GC on .NET 8, 10 and 11. That gives 8,208
test executions across six configurations. Five regression cases also
failed as expected when run against builds without the corresponding
policy changes.

The Release build, formatter checks, 14 tooling tests, API baseline
comparison and consumer smoke tests passed. Core and DI packages built
with local validation IDs passed all six consumer runs on .NET 8, 10 and 11. See the [benchmark protocol](benchmarks/reuse-0.9.1/README.md#how-to-reproduce)
for the assemblies used in the performance comparison.

Trimming and Native AOT passed for core and DI on .NET 8 and 10
on macOS arm64. Apple's linker warned that it ignored `-ld_classic`
on the two .NET 8 native builds. Other platforms were not tested.

An additional ten-worker stress run mixed weighted reads, puts,
invalidation and concurrent clear. The test changed the maximum and
the fixed duration between blocks using a manual clock. It completed
1,024 blocks at each of two sizes under .NET 10 Server and Workstation
GC and .NET 8 Server GC. All 888 checks of settled counts, weight,
deadlines, request counters and the write backlog passed.

All 12 loading admission runs, all 12 half-hour soaks and eight hours
of .NET 10 endurance passed. The [local checks](benchmarks/reuse-0.9.1/release.md)
identify the tested sources and assemblies. Eight-hour endurance on
.NET 8 was not run. All 3.6 million measured resident HTTP requests
completed. The [5% budget](benchmarks/reuse-0.9.1/release.md#resident-http-service)
remains inconclusive on both runtimes because identical controls
differed by more than 5%.

See [Correctness](https://github.com/awe123343-org/LoadingCache.Net/actions/workflows/ci.yml)
for hosted checks and [NuGet release](https://github.com/awe123343-org/LoadingCache.Net/actions/workflows/publish-nuget.yml)
for verification of the packages built from the merged commit.

## Known limitations

These behaviours were also present in 0.9.0.

- A synchronous miss with statistics enabled can count a failure before
  invoking the loader if a custom `TimeProvider.GetTimestamp()` throws
  while timing starts. The caller sees the exception and the cache
  releases the load permit.
- An async loader can complete on a backend thread that runs the
  publication callback inline. If the weigher writes to an `AsyncLocal`,
  code on that thread can see the change after `SetResult` returns.
  Avoid changing ambient state in the weigher.
- A waiting caller can capture a custom `SynchronizationContext`. Its
  `Post` method may run while the cache holds the key lock to complete
  the shared task. A blocking `Post` can delay other operations that
  need that lock.

## Performance limits

- In the [longer mixed-weight loop](benchmarks/reuse-0.9.1/README.md#sustained-working-sets)
  at n = 32,768, misses rose by 4.4% relative to 0.9.0. With a rotating
  hot set at the same size, misses fell by 35.6%.
- [Variable expiry reads](benchmarks/reuse-0.9.1/README.md#streams-and-expiration)
  regressed by 9% in the paired check. Single-writer fresh loads and
  variable expiry still trail Caffeine.
- With [ten weighted writers](benchmarks/reuse-0.9.1/README.md#storage-and-writer-latency),
  pooled p99.99 fell from 2.79 to 1.77 ms, but more calls exceeded
  10 ms.

The [performance requirements](v1-performance-gates.md) and
[acceptance matrix](acceptance-matrix.md) still apply to 1.0. See the
[0.9.0 release ledger](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.9.0/docs/release-readiness.md)
for the previous release.
