# Release readiness

**0.9.0 is experimental.** The public API matches 0.8.0 and may change
before 1.0. The release has no support SLA.

## Upgrading from 0.8.0

Recheck hit rates if eviction order matters to your application. Both
size and weight limits can now displace old protected entries when the
working set changes. Sustained shifts benefit most. Short bursts can
lose hits. Exact expiry and the count limit on zero-weight entries
still apply. See the [changelog](../CHANGELOG.md) and
[admission design](adr/0024-weighted-admission-and-renewal.md).

## 0.9.0 coverage

The [local checks](benchmarks/weighted-0.9/release.md) identify the
tested sources and binaries on macOS arm64. See
[Correctness](https://github.com/awe123343-org/LoadingCache.Net/actions/workflows/ci.yml)
for hosted checks and
[NuGet release](https://github.com/awe123343-org/LoadingCache.Net/actions/workflows/publish-nuget.yml)
for package verification on the merged commit.

- Managed tests and package consumers passed on .NET 8, 10 and 11.
  Trimming and Native AOT passed on macOS arm64 on .NET 8 and 10.
  No other Native AOT platform was tested.
- All 12 loading admission runs and all 12 half-hour soak cases passed.
  The [eight-hour .NET 10 run](benchmarks/weighted-0.9/release.md#stability)
  passed with no surviving old targets. Eight-hour endurance on .NET 8
  was not run.
- All 3.6 million measured HTTP requests completed. The
  [5% CPU and p99 budget](benchmarks/weighted-0.9/release.md#resident-http-service)
  remains inconclusive on both runtimes because identical uncached
  controls differed by more than 5%.

## Performance limits

- The [Server GC results](benchmarks/weighted-0.9/README.md) cover
  weighted traffic with and without TTL, hot set changes, fresh loads
  and variable deadlines. Single-writer loads and some expiry workloads
  still trail Caffeine.
- The [policy replays](benchmarks/weighted-0.9/shifts.csv) cover the
  cost of replacing protected entries before a short burst ends.
  Measure your own loader cost and demand distribution.
- Under ten continuous weighted writers, pooled p99.99 rose from 2.81
  to 3.34 ms. The number of calls over 10 ms fell. See the [paired
  results](benchmarks/weighted-0.9/README.md#memory-and-stalls).

The [performance requirements](v1-performance-gates.md) and
[acceptance matrix](acceptance-matrix.md) still apply to 1.0. See the
[0.8.0 release ledger](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.8.0/docs/release-readiness.md)
for the previous version.
