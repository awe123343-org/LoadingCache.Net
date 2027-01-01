# Performance gaps for 0.9.5

Use the [0.9.2 matrix](README.md#coverage) as the starting point.
These are local .NET 10 Server GC results on a ten-core M1 Pro, compared
with 0.9.1 and Caffeine 3.3.1. Keep Workstation GC as a regression check.
Report elapsed time, CPU, allocation, outstanding maintenance and hit
quality together. The [experiment log](controls.md) records rejected
changes and the workloads that exposed their costs.

## Writes under pressure

Ten writers beat Caffeine on all 24 [write streams](README.md#writes-and-fresh-loads).
Four put streams took more than 10% longer than 0.9.1. Time per put
increased by 12.6% for size, 20.7% for TTL, 25.4% for TTI and 12.8% for
weight plus TTL. In the [paired controls](release.md#matched-write-controls)
weighted TTL puts took 16.6% longer and used 13.2% more CPU while full
journals fell from 178 to 41 per window. Fresh loads on the same cache
took 13.5% less time. Keep that gain.

For the same ten-writer weight and TTL workload, [individual load
timings](README.md#long-stalls-during-replacement) show the cost of
concentrating maintenance on fewer calls. Over 12,582,912 loads, p99.9
fell from 79.00 to 6.21 µs but p99.99 rose from 2.83 to 3.26 ms and the
count above 1 ms rose from 1,714 to 2,606. At three million writes
per second, pooled [latency from scheduled arrival](release.md#latency-under-scheduled-writes)
at p99.9 fell from 44.56 to 37.95 ms for loads. For puts, two copies
of 0.9.2 measured 29.52 and 17.71 ms against 21.81 ms on 0.9.1.
Count requests delayed behind the writer doing eviction. Separate
lock waits, scheduler delays and GC pauses. Later journal snapshots
[did not reproduce the initial gain](controls.md#when-to-take-the-next-journal-batch).

## Single-writer loads and weighted traffic

Single-writer fresh loads took 1.61–1.85 times as long as Caffeine.
With [maintenance on the caller](README.md#how-much-of-a-synchronous-load-runs-on-the-caller),
0.9.2 finished sooner in five of six cases. Synchronous eviction
listeners still cost 252.2 vs 229.4 ns/load. Keep logical recursion
checks, exact load statistics, callback ordering and bounded occupancy
in any comparison that moves work off the caller.

The [Zipf replay with weight and TTL](README.md#changing-working-sets)
cost 88.6 vs 33.8 ns/request with one worker at the same 85.26% hit
rate. This isolates a larger gap than the fresh-load comparison. Track
hit processing separately from admission, expiry and cleanup. In
[paired repeats](release.md#read-regressions), the ten-worker phase
change varied in direction. The single reader cycling over 65,536
resident keys in a size cache was slower in every pair.

## Waiting on shared loads

With ten workers sharing one cancellation token across 64 pending
keys with TTL, [registration p99.9](README.md#contended-waits) rose
from 11 to 664 µs. A [repeat](release.md#repeatability-of-stalls-and-renewals)
also found longer registration tails (15 to 193 µs). Both runs
completed batches sooner. Measure registration and delivery separately
and compare with a token per request. Across ten [fan-out profiles](release.md#fan-out-latency)
with separate or per-worker tokens, timing from the first call
showed higher p99 but lower p99.9 in every case.

## Deadline changes and admission quality

- [Changing a duration](README.md#renewing-live-entries) took 34.2 ns
  vs 41.9 for Caffeine. Reading and changing it took 96.1 vs 35.4 ns.
  Use alternating deadlines, a two-second clock step and callbacks
  that cross a deadline. Preserve the [second clock check](controls.md#timing-a-read-renewal)
  and measure shortening through final cleanup.
- On the [wide rotating trace](README.md#which-keys-survive) at 1,024,
  misses increased 6.04% and loaded weight increased 6.32% relative
  to 0.9.1. The direction varied across [five builds](release/policy-history.csv).
  Repeat the original 28 request seeds with fresh instances of both
  releases, then check independent seeds before changing admission.
  The wide cycle at the same size saved 34.71% of misses.

## Service traffic

After subtracting the time waiting on the origin, [suspended lookups](traffic.md#where-a-request-waits)
with variable expiry took 29.2 vs 33.8 µs at p99 on .NET 10. All four
pairs slowed down. The origin still accounted for about 87% of time
in the slowest 1% of requests. Check this with representative backend
costs and arrival rates.

For the [resident service budget](release.md#resident-http-service),
all six valid pairs of identical controls exceeded the 5% p99 precision
limit. One separate .NET 8 cache run also hit the client's in-flight
limit. Record dispatch delays and outstanding requests alongside
server timing to distinguish arrival bursts from work in the cache.
