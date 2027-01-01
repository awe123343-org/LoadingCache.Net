# Release readiness

**0.9.2 is experimental.** The public API matches 0.9.1. It may change
before 1.0. The minimum runtime remains .NET 8. There is no support SLA.

## Upgrading from 0.9.1

Weighted caches require stronger frequency evidence before a large
candidate displaces several residents. Repeat reads under concurrent
write pressure can also change eviction order. Use the [miss and
loaded-weight comparison](benchmarks/runtime-0.9.2/README.md)
to check the trade-off for your traffic.

For successful unshared loads that complete synchronously on the
system clock, [load duration](semantics.md) now stops
after the loader, weigher and expiry callbacks. Waiting to publish
the result can still delay the caller. Compare caller latencies
separately from `TotalLoadTime`.

This version fixes the three issues listed in the
[0.9.1 release ledger](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.9.1/docs/release-readiness.md#known-limitations).

- If the statistics clock throws before a loader starts, the caller
  still sees the exception. The cache releases the permit without
  reporting a load failure.
- Async publication isolates changes to ambient state made by the
  weigher from the thread that completed the backend task.
- A waiter's custom `SynchronizationContext.Post` runs outside the key
  and completion locks. A blocking context can still delay delivery to
  the other waiters.

## Local checks

See the [validation ledger](benchmarks/runtime-0.9.2/release.md) for
tested assemblies, profiling controls and runtime coverage. On macOS
arm64, all 9,228 core, DI and stress test executions passed across
.NET 8, 10 and 11 with both GC settings. The API baseline, all six
source consumer runs and three sample hosts passed.

Core and DI passed packaging with local validation IDs and all six
package consumer runs. Trimming and Native AOT passed on macOS arm64
for .NET 8 and 10. Apple's linker warned that it ignored
`-ld_classic` on both .NET 8 native builds. Linux and Windows Native
AOT were **Not run** for this candidate.

All [12 loading admission runs](benchmarks/runtime-0.9.2/release.md#loading-admission)
passed. Across 72,000 normal requests, the largest per-run p99 was
47.73 ms against a 250 ms limit.

All [12 half-hour soak cases](benchmarks/runtime-0.9.2/release.md#stability)
passed. The eight-hour .NET 10 Server GC run completed
52,209,485,312 operations over 96 cycles. No retired targets
survived beyond the grace period. Retained memory stayed within the
growth and slope limits. Eight-hour endurance on .NET 8 was **Not run**.

## Service evidence

The [resident HTTP budget](benchmarks/runtime-0.9.2/release.md#resident-http-service)
remains **inconclusive**. All six pairs of identical preloaded
controls exceeded the 5% precision limit for p99. Separately, in
one .NET 8 run the client hit its 256-request limit and rejected
544 warmup and 355 measured arrivals. The report excludes that
pair from the comparison.

The [mixed HTTP workload](benchmarks/runtime-0.9.2/traffic.md#results)
completed all 3.84 million measured requests. This used a loopback
origin and synthetic traffic. Across both runtimes, all 16 paired
comparisons allocated fewer bytes per request. The median p99
changes were within the range seen between identical builds.

## Performance limits

Of [210 timings on .NET 10 Server GC](benchmarks/runtime-0.9.2/README.md#coverage),
92 took over 10% less time than 0.9.1 and six took over 10% more.
The separate [regression suite](benchmarks/runtime-0.9.2/release.md#server-gc-regression)
covers 16 profiles on .NET 8 and 10. Median elapsed and CPU changes
stayed within its 10% budget.

- For ten writers with weight and TTL, [paired controls](benchmarks/runtime-0.9.2/release.md#matched-write-controls)
  showed 13.5% less time per fresh load and 16.6% more per put.
  All three put pairs slowed down. Identical builds differed by up
  to 5.9%. The TTI and TTL puts also slowed down.
- Across 12.6 million [individual weighted TTL loads](benchmarks/runtime-0.9.2/README.md#long-stalls-during-replacement)
  with ten workers, p99.9 fell from 79.00 to 6.21 µs but p99.99
  rose from 2.83 to 3.26 ms. Calls over 1 ms rose from 1,714 to 2,606.
  At [three million arrivals per second](benchmarks/runtime-0.9.2/release.md#all-scheduled-requests),
  total p99.9 fell from 44.56 to 37.95 ms for loads. For puts, two
  copies of 0.9.2 differed enough to reverse the comparison.
- With one shared token and TTL, [registering a waiter](benchmarks/runtime-0.9.2/README.md#contended-waits)
  rose from 11 to 664 µs at p99.9 even as the full batch completed
  sooner. With separate tokens, [eight workers loading eight keys](benchmarks/runtime-0.9.2/release.md#fan-out-latency)
  with eight calls per key saw p99 rise from 182 to 242 µs while
  p99.9 fell from 1,285 to 711 µs.
- A [single writer](benchmarks/runtime-0.9.2/README.md#how-much-of-a-synchronous-load-runs-on-the-caller)
  allocated 76 instead of 184 B per fresh load in the size cache.
  All six fresh load tests took longer than Caffeine under its default
  executor. Five took less time when Caffeine used its direct executor.
  Across the 182 Caffeine comparisons, 44 took over 1.5 times as long.
- [Variable duration edits](benchmarks/runtime-0.9.2/README.md#renewing-live-entries)
  fell from 52.8 to 34.2 ns per key at 65,536 residents. A read that
  changes the deadline took 96.1 ns against 35.4 ns for Caffeine.
  Across [16 reductions through final cleanup](benchmarks/runtime-0.9.2/README.md#shorter-variable-deadlines),
  a burst of explicit puts fell from 2,955 to 1,508 ns per resident.
  A three-put burst rose from 607 to 699 ns.
- [Weighted admission](benchmarks/runtime-0.9.2/README.md#which-keys-survive)
  reduced misses on 33 of 48 traces. On the wide rotating trace at
  1,024, misses rose 6.04% and loaded weight rose 6.32%. See the
  [performance gaps for 0.9.5](benchmarks/runtime-0.9.2/next.md) for
  comparisons across revisions and workloads.

## Before 1.0

The [performance requirements](v1-performance-gates.md) and
[acceptance matrix](acceptance-matrix.md) still apply. Production
traffic and service SLOs vary. Recheck the cost of misses, peak
occupancy and request tails on the target service.

[Correctness](https://github.com/awe123343-org/LoadingCache.Net/actions/workflows/ci.yml)
records hosted checks. [NuGet release](https://github.com/awe123343-org/LoadingCache.Net/actions/workflows/publish-nuget.yml)
records verification of packages built from a merged commit.
