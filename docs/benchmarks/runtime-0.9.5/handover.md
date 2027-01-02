# When one writer becomes ten

Use the **same cache** across each transition. Rebuilding between
phases hides the cost of recovering from contention. Ref is v0.9.2.
Strand is the local 0.9.5 candidate. These are .NET 10.0.16 Server GC
measurements on a ten-core M1 Pro. There is no caller-selected
concurrency mode.

## How control changes hands

The constructor selects eligible features once. The writer takes the
stripe to prove absence and install a private reservation. No eviction
work is due for that reservation. Run the loader outside the stripe.
A second caller can publish a shared promise while the loader runs.
Return to the short publication path only after acquiring ownership
again and checking that exact reservation. A join, a replacement or
an invalidation can change the answer. Journal space is required before
a publication that can produce a change.

An uncontended owner can settle one victim immediately. Under pressure,
stripes journal changes and share a bounded pool of slots. When the
owner sees several quiet batches, an empty stripe can return its loan
and reuse entries on cold admissions again. A writer never needs to
elect a global leader to switch mode. The expiry owner still owns the
index, and each mapping still fences stale completions.

The [design trials](architecture.md#configuration-versus-contention)
compare a generic plan, configuration flags, sole ownership for a
whole cache and the retained per-stripe route. The
[concurrency contract](../../concurrency.md) describes the checks on
each publication. The tests in
[ConcurrentMutationTests](../../../tests/LoadingCache.Tests/ConcurrentMutationTests.cs)
hold real owners at the handover and cover joining, invalidation,
rollback, journal pressure and returning the loan.

## Weighted TTL

Build [OwnershipCycles](OwnershipCycles.cs) as a Release .NET 10
console program with implicit usings and a reference to the cache.
Select Server GC. Use `11 10 load 0 rate weight-ttl`, then `put` in
place of `load`. Replace `rate` with `sample` to time each call.
The mixed stream uses `11 10 load 7 rate weight-ttl`. Start with
65,536 residents and a one-hour write deadline. All four phases use
fresh keys. Only the last includes the final drain. Check every
backend count, hits and misses, occupancy, weight and eviction count.

The [process records](handover-writes.csv) report medians of six
rounds after five warmups. Tables use medians of four processes per
cell. The initial and concurrent phases each add 262,144 keys. The
first 8,192 additions back at one writer and the remaining 253,952
are timed separately. Elapsed and process CPU are ns per operation.

| Load | Elapsed, Ref → Strand | CPU, Ref → Strand | Bytes, Ref → Strand |
| --- | ---: | ---: | ---: |
| Initial | 238.1 → 212.2 | 241.1 → 213.8 | 88.9 → 88.9 |
| Concurrent | 128.8 → 130.1 | 378.9 → 394.2 | 232.0 → 230.6 |
| First 8,192 | 235.5 → 227.1 | 264.7 → 252.4 | 232.0 → 91.2 |
| Remainder | 268.3 → 229.5 | 433.7 → 261.4 | 232.0 → 90.7 |

| Put | Elapsed, Ref → Strand | CPU, Ref → Strand | Bytes, Ref → Strand |
| --- | ---: | ---: | ---: |
| Initial | 160.3 → 138.9 | 161.2 → 139.0 | 0.83 → 0.82 |
| Concurrent | 139.2 → 125.7 | 372.1 → 302.4 | 144.0 → 142.0 |
| First 8,192 | 166.5 → 154.5 | 184.0 → 167.8 | 144.0 → 3.74 |
| Remainder | 170.7 → 153.5 | 189.2 → 162.3 | 144.0 → 3.15 |

Seven recent reads per load kept both builds near 29 B/op. Their
four elapsed times were 66.8 / 35.4 / 63.3 / 66.4 ns for Ref and
62.2 / 33.4 / 61.8 / 66.4 for Strand. Reuse depends on the evidence
of cold turnover. These mixed writes do not recover the allocation
of a stream of untouched fresh keys.

### Latency during the transition

The following are typical **round** percentiles in µs. In a
262,144-operation window only three calls occupy the last 0.001%.
At 8,192 calls p99.99 and p99.999 both equal the maximum. Report
p99.9 there and use a longer sustained stream for rarer events.

| Call and phase | p99.9, Ref → Strand | p99.99 | p99.999 |
| --- | ---: | ---: | ---: |
| Load, initial | 0.97 → 0.97 | 1.48 → 2.62 | 10.35 → 24.79 |
| Load, concurrent | 2.21 → 2.27 | 1,770 → 1,528 | 10,587 → 14,511 |
| Load, first 8,192 | 38.16 → 1.72 | | |
| Load, remainder | 37.93 → 1.03 | 48.89 → 2.69 | 85.90 → 13.93 |
| Put, initial | 0.33 → 0.27 | 1.31 → 0.89 | 14.26 → 6.44 |
| Put, concurrent | 2.34 → 2.19 | 2,863 → 2,653 | 10,180 → 8,578 |
| Put, first 8,192 | 36.70 → 1.16 | | |
| Put, remainder | 36.43 → 0.56 | 43.20 → 2.28 | 66.63 → 10.81 |

The return to a single writer is the clearest gain. During the
concurrent burst the slowest loads got worse in this test. Treat
that as a separate risk even if a longer run has a lower pooled
percentile.

## A changing working set

The [trace results](phase-traffic.csv) use a controlled clock with
nonuniform weights. See [the Java and .NET probes](architecture.md#why-the-direct-java-control-is-sensitive-to-zero-weights).
Each process keeps nine rounds of 1,048,576 requests after eight
.NET or twenty Java warmups. Medians of three processes per arm,
elapsed / CPU ns per request. Caffeine 3.3.1 uses the default executor.

| Workers, trace | Ref | Strand | Caffeine |
| --- | ---: | ---: | ---: |
| 1, Zipf | 85.80 / 197.61 | 78.82 / 79.35 | 35.45 / 75.73 |
| 1, phase | 83.63 / 192.77 | 70.50 / 154.43 | 39.62 / 81.60 |
| 10, Zipf | 53.95 / 167.63 | 50.26 / 156.92 | 40.08 / 249.52 |
| 10, phase | 46.30 / 144.70 | 46.74 / 148.24 | 31.79 / 187.51 |

All three engines reported 894,058 and 917,612 median hits at one
worker. At ten the maximum difference between the three medians was
32 hits. The one-worker Zipf result still costs 2.22 times as much
elapsed time as Caffeine, with similar CPU. The phase stream also
costs substantially more CPU at one worker.

## Renewing variable deadlines

The [resident comparison](candidate-renewals.csv) uses the
[unmodified renewal probes](follow-up.md#variable-expiry). Each
engine ran in three processes per operation, keeping nine of
seventeen sweeps. Every sweep visits all 65,536 mappings 16 times.
All 36 processes verified the final count, hits and deadlines.
The first three rows use the system clock. Medians are ns/op.

| Operation | Ref | Strand | Caffeine |
| --- | ---: | ---: | ---: |
| Read and alternate 20 s / 10 s | 96.09 | 71.29 | 36.93 |
| Replace and alternate 20 s / 10 s | 98.85 | 91.79 | 61.74 |
| Replace and renew 10 s | 100.27 | 93.58 | 43.83 |
| Read, advance clock 2 s per sweep | 57.64 | 46.70 | 31.82 |

Renewing on a read removes 24.8 ns of the original 59.2 ns gap.
Replacing the value and renewing for ten seconds removes only
6.7 ns of 56.4 ns. Explicit duration edits bypass this work.
The [callback and publication controls](follow-up.md#where-the-time-goes)
explain the two kinds of obligations. The cache must validate and
publish a deadline even if the policy never replays that observation.
The [Caffeine controls](architecture.md#how-much-feedback-reaches-caffeine)
measure how much feedback survives on the Java side.

The [instrumented .NET runs](candidate-renewal-cost.csv), batch
`LastRenew`, keep nine sweeps per process after eight warmups.
Four processes per cell measured elapsed / CPU ns per operation.
CPU covers the process, including maintenance threads. Each
measurement includes cleanup.

| Operation | Ref | Strand |
| --- | ---: | ---: |
| Read and alternate | 95.03 / 284.64 | 70.67 / 72.03 |
| Replace and alternate | 98.57 / 295.67 | 93.08 / 95.89 |
| Replace and renew | 105.00 / 314.13 | 93.81 / 96.32 |
| Read with controlled clock | 59.95 / 182.08 | 47.17 / 47.81 |

Allocations remained at or below 0.01 B/op. Median full-buffer
drops on read and alternate fell from 393,205 to 477 per 1,048,576
renewals. These counters exclude coalesced or sampled hits, so the
[admission traces](renewal-quality.md) remain necessary.

### Returning from concurrent renewals

The [same-instance renewal runs](handover-renewals.csv) follow
the [four-phase protocol](architecture.md#giving-an-uncontended-reader-policy-ownership).
Each build ran in four system-clock processes per operation and two
controlled-clock processes. Use the latter to check all deadlines,
including the untouched suffix of the partial sweep, expiry at
equality and eventual retirement. Only the final phase includes
cleanup. Table entries use the system clock and give Ref → Strand
in ns/op, median of five measured rounds and then across processes.

| Operation | One caller | Ten callers | First 8,192 back at one | Remaining 516,096 |
| --- | ---: | ---: | ---: | ---: |
| Read | 92.7 → 72.5 | 22.2 → 21.7 | 90.2 → 92.9 | 87.2 → 73.6 |
| Shared read | 98.1 → 72.2 | 22.8 → 21.8 | 93.4 → 84.3 | 94.2 → 73.0 |
| Replace | 105.1 → 92.5 | 23.6 → 27.2 | 100.5 → 107.3 | 97.3 → 93.7 |

Concurrent replacement cost **15% more time** even as steady
single-caller CPU fell from 265.4 to 94.7 ns/op after the burst.
During shared concurrent reads, elapsed time improved slightly but
CPU rose from 152 to 172 ns/op. The reader feedback path has
different costs under contention.

## The second writer and the oversubscribed case

Repeat the weighted TTL load experiment with `9 2 load 0 rate weight-ttl`,
then 64 workers. [Three fresh processes per cell](handover-fanout.csv)
keep five rounds after four warmups. All numbers use the same phase
sizes as the ten-writer test. The per-call timing runs use `sample`
and are independent of the rate measurements.

| Metric | 1 → 2 → 1, Ref → Strand | 1 → 64 → 1, Ref → Strand |
| --- | ---: | ---: |
| Initial ns/load | 247.7 → 214.7 | 241.1 → 210.2 |
| Burst ns/load | 183.9 → 212.7 | 145.9 → 140.4 |
| Burst CPU ns/load | 373.6 → 466.8 | 481.8 → 411.1 |
| Burst p99.9 µs | 80.0 → 81.4 | 2.54 → 6.00 |
| Burst p99.99 µs | 177.9 → 156.4 | 16,233 → 18,610 |
| First 8,192 ns/load | 249.6 → 244.8 | 248.6 → 226.2 |
| First 8,192 B/load | 232.0 → 91.3 | 232.0 → 137.4 |
| Remainder ns/load | 298.1 → 228.5 | 283.6 → 230.7 |
| Remainder B/load | 232.0 → 90.7 | 232.0 → 90.2 |
| Remainder p99.9 µs | 39.63 → 1.08 | 39.25 → 1.13 |

The second writer is a sensitive case. All three uninstrumented
burst measurements on Strand exceeded the highest Ref time
(189–264 vs 155–187 ns). After 64 writers it took more allocations
to resume one-writer reuse, but the last phase still recovered.
The 64-writer case oversubscribes a ten-core machine. Its larger
tail ranks also reflect scheduling.

### Are the two regressions the same cost?

Use [three further interleaved processes](handover-costs.csv) per
arm at two writers with eleven rounds and the separate
[ten-writer weighted put](handover-weight.csv) with seven measured
rounds of 524,288 additions. The controls change one decision on
Strand. Dedicated slots remove borrowing. Buffered keeps the first
journal active. Standard disables direct startup, publication and put.

| Route | Initial load | Two writers | CPU at two | Last phase | Last B/load | Weighted put, ten | CPU at ten |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Ref | 247.8 | 184.9 | 389.0 | 261.5 | 232.0 | 92.5 | 194.5 |
| Twin | 244.6 | 177.6 | 381.7 | 257.4 | 232.0 | 100.1 | 205.6 |
| Strand | 225.2 | 188.7 | 404.6 | 238.0 | 90.5 | 105.4 | 228.3 |
| Dedicated slots | 221.9 | 188.6 | 391.6 | 237.5 | 90.6 | 105.9 | 225.3 |
| Buffered | 231.5 | 179.8 | 356.7 | 253.2 | 232.0 | 101.7 | 230.3 |
| Standard | 235.3 | 172.9 | 358.4 | 252.9 | 90.5 | 99.1 | 208.9 |

Times are ns/op. The two-writer difference shrank on this run and
the identical weighted controls were 8% apart. Removing loans alone
changed little. Keeping buffered writes cost 141.5 extra bytes per
load after the burst. Disabling the direct path helped both concurrent
medians at the cost of both single-writer phases. The tests support
retaining local recovery and measuring both directions after a change.
They do not locate a single bottleneck that explains every regression.
