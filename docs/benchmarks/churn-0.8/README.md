# 0.8 candidate on Server GC

[Results by workload](server-results.md) · [205 main cases](server-matrix.csv) · [24 shared cases](server-shared.md) · [Diagnostics](server-controls.md) · [Candidate checks](qualification.md) · [0.8.0 release checks](release.md)

**[Fixed expiration follow-up](fixed-maintenance.md)** — At 65,536
live entries on .NET 10, changing TTL and running cleanup fell from
6.97 ms to 269 ns. Changing TTI and running cleanup fell from 6.92 ms
to 270 ns. A scheduled, uncontended fresh load now allocates 256 B,
down from 400 B under Server GC. See the follow-up for the setter
alone, prompt scheduling, writer interference, read regressions and
the [affected cases](maintenance-matrix.csv). The original matrix
below measures the earlier build.

The main target is a service running Server GC. On the ten-core M1 Pro,
[86e62d4](https://github.com/awe123343-org/LoadingCache.Net/commit/86e62d43d4bf787ff2fa107f723c2d2a2525e4c6)
cut elapsed time by 25–27% against 0.7.0 for ten writers sharing hot
keys in a size-bounded cache on both .NET runtimes. Single-writer
loading and weighted reads during churn remain expensive.
There is no production traffic mix here to support
an overall speedup.

## What changed for a service

These streams use a full cache of 65,536 entries with statistics on.
The columns give elapsed ns/op through final cleanup. Mixed cases count
a fresh addition and seven lookups as eight operations. Caffeine 3.3.1
uses its default executor and G1 on Zulu OpenJDK 25.0.5.1. Server GC
applies to both versions of the .NET library.

| Workload                | Writers | 0.7 on .NET 10 | 0.8 on .NET 10 | 0.8 on .NET 8 | Caffeine |
| ----------------------- | ------: | -------------: | -------------: | ------------: | -------: |
| Load                    |       1 |         214.39 |         215.48 |        250.30 |   125.02 |
| Put                     |       1 |         130.65 |         132.19 |        163.08 |   109.82 |
| Load + TTL              |       1 |         303.77 |         288.29 |        341.75 |   151.38 |
| Load + TTI              |       1 |         299.75 |         285.19 |        339.29 |   132.19 |
| Load + listener         |       1 |         260.56 |         261.44 |        332.51 |   127.97 |
| Put + weight + 7 recent |       1 |          72.32 |          73.41 |         83.51 |    31.03 |
| Put + weight + 7 recent |       2 |          23.67 |          23.49 |         25.86 |    20.56 |
| Load                    |      10 |         129.38 |         118.22 |        128.94 |   130.65 |
| Put                     |      10 |          87.73 |          89.90 |        107.62 |   114.82 |
| Load + weight           |      10 |         126.73 |         144.56 |        149.19 |   141.79 |
| Put + TTL               |      10 |         132.85 |         141.13 |        157.62 |   124.16 |
| Load + TTL + 7 recent   |      10 |          39.04 |          35.28 |         41.05 |    75.73 |
| Load + 7 shared         |      10 |          38.65 |          28.87 |         30.54 |    26.75 |
| Put + 7 shared          |      10 |          31.05 |          22.90 |         25.05 |    21.87 |

The [protocol](server-method.md) fixes binaries, keys, counters and
validation for every case. Across the 3,123 main [processes](server-processes.csv),
the drivers recorded 40,857 warmups and 33,957 subsequent samples,
including contract checks. Seven ten-writer comparisons reuse 79 previous
processes with the same binaries and settings. The rest ran sequentially
on this host. There are 186 comparable time ratios. The other 19 cases
cover traces, policy behavior, scheduler-sensitive work and contracts.

| Candidate    | Entire range faster | Overlap | Entire range slower | Median at least 1.5× JVM |
| ------------ | ------------------: | ------: | ------------------: | -----------------------: |
| .NET 10.0.16 |                  82 |      21 |                  83 |                       41 |
| .NET 8.0.34  |                  43 |      13 |                 130 |                       57 |

In the 72 main capacity streams, all 11 .NET 10 cases at or above
1.5× Caffeine time had one writer. The same holds for all 12 on
.NET 8. At ten writers, the .NET 10 ranges were faster in 12 cases,
overlapped in eight and were slower in four. The 68 comparable
small-cache feature cycles account for another 25 of the 41 large
.NET 10 gaps.

Ranges span independent process medians. They do not establish statistical
significance. Each case counts once, including the two statistics modes
where available. Use the [Workstation GC comparison](workstation.md)
and [secondary checks](checks.md) for regression coverage. The large
Workstation allocation gains depend on reuse that Server GC disables.
See [ADR 0022](../../adr/0022-directory-and-read-replay.md) for the
concurrency and lifetime rules.

## What changes with the collector

The [same ten-writer TTL put](workstation.md) improved 29.8% with
Workstation GC but cost 6.2% more with Server GC. Entry and timer
reuse reduced allocation from 268.94 to 5.29 B/put on Workstation.
Server GC uses fresh identities, so the change was 269.22 to 256.02
B/put. With Server GC on .NET 10, an ordinary single-writer load
allocated 184 B, down from 198. A put allocated 112 B, down from 126. Elapsed time changed by less than 2% for both. Allocation alone
cannot explain the remaining difference against Caffeine.

## Shared hot keys with other features

The [24 paired cases](server-shared.md) use the same cache size and
writer counts but combine the shared hot set with TTL, TTI, weight
or listener delivery. The original drivers allowed one choice at a
time. The additional 360 processes use separate drivers and exactly
the same library files. They leave the original 205 measurements intact.

The combined 96 capacity streams have 32 configurations per writer
count. On .NET 10, 17 took at least 1.5× Caffeine time with one writer.
None did with two or ten. On .NET 8 the counts are 18, one and zero.
See the [paired TTI check](server-shared.md#two-writers-on-net-8)
for the two-writer outlier on .NET 8.

These counts give each configuration equal weight. They do not predict
a service's traffic distribution.

The combined matrix has 3,483 processes across 229 configurations.
The table below covers the 210 with comparable elapsed times. The 19
exclusions above still apply.

| Runtime | Entire range faster | Overlap | Entire range slower | Median at least 1.5× JVM |
| ------- | ------------------: | ------: | ------------------: | -----------------------: |
| .NET 10 |                  90 |      23 |                  97 |                       47 |
| .NET 8  |                  48 |      14 |                 148 |                       64 |

## Optimization priorities

1. **Coalesce hot reads without delaying admission decisions.** The
   [shared hot set](server-shift.md) exposes a common cost in weighted,
   TTL and TTI caches. Using the existing protected read window in
   a diagnostic build cut one-writer mixed put time by 39–43% on
   .NET 10. When the hot set changed, the same configuration lost
   up to 4.1 percentage points of hit rate with ten writers. Keep
   the current eligibility rules until a replacement preserves
   admission quality. Compare the timing of frequency updates and
   recency changes against both shifting and stable traffic. For
   newly inserted weighted keys, the [recent-key experiment](server-controls.md#weighted-recent-key-reads)
   reduced one-writer mixed put time by 35%. Check varying weights
   and multi-victim eviction before enabling either change.
2. **Reduce work paid by a single writer.** A fresh load with no
   deadlines still takes 1.72× Caffeine time on .NET 10 and 2.00× on
   .NET 8. Adding TTI takes the .NET 10 ratio to 2.16×. With a listener
   and the same delivery count it reaches 2.04×. Investigate the cost
   of publication, policy replay and eviction together. Keep recursive
   load protection and synchronous delivery. Measure elapsed time,
   CPU and excess residency together before moving work to another thread.
   The [continuous TTL control](server-controls.md#one-writer-and-long-lived-data)
   shows how strongly executor choice affects elapsed time.
3. **Address the ten-writer weighted load regression.** Without
   interleaved reads the [ten-writer trace](server-controls.md#where-writers-wait)
   puts 89% of cumulative monitor wait in the full-journal fallback.
   Measure writer stalls and eviction work per batch there. Reverting
   the number of stripes had no consistent benefit without reads and
   cost 14% with recent reads.
4. **Separate variable deadlines from global changes.** A variable-deadline
   update costs 2.26× Caffeine time on .NET 10 in this matrix. The
   [fixed expiration change](fixed-expiration.md) eliminates the
   [global rescan](server-controls.md#updating-a-global-duration).
   Variable expiry still uses the wheel.

Keep the gains on mixed traffic. With ten writers, a fresh load and
seven recent reads took 47% of Caffeine time for both TTL and TTI on
.NET 10. With a plain size bound and seven shared reads, the gap
was 5–8% in Caffeine's favor.
Check .NET 8 separately, especially [nested child lookups](server-controls.md#warm-and-cold-nested-bulk)
and weak references. A ten-writer result alone misses both costs.

## Regression review

- **Two writers on .NET 8.** TTI puts with seven shared reads took
  41.0% longer in the matrix. The slow mode did not recur in
  [six additional pairs](server-shared.md#two-writers-on-net-8).
  Keep the two slow processes visible pending a reproducible cause.
- **Ten writers.** Fresh weighted loads took 14.1% longer on .NET 10,
  confirmed in a separate series. TTL puts and puts with seven recent
  reads cost 6.2% and 6.1% more, respectively. On .NET 8 the changes
  were −3.1%, +1.6% and −7.0% in the same order.
- **Ten readers.** At 65,536 entries .NET 10 cycles with statistics on
  rose by 36.2% for plain hits and 25.5% for TTL. With statistics off,
  TTI and combined TTL/TTI rose by 21%. On .NET 8 the latter two rose
  by 13% and 12% with statistics on. See the [layout check](server-controls.md#ten-co-located-readers)
  for sensitivity to allocation order. Across 16 offsets, the plain
  .NET 10 medians were 3.03 and 3.04 ns/op.
- **Monitoring.** Reading `EstimatedCount` continuously costs 21.09 ns
  on .NET 10, up from 14.48 at 65,536 entries. There are now 64 key
  stripes to inspect, up from 16. Sampling once per 256 reads cost
  1.1% less per operation. Keep frequent polling out of the request
  path. The count-only increase was 35% on .NET 8, or 11% at 1,024.
- **Other cases.** The `promote` trace took 10.5% longer on both
  runtimes. On .NET 10 it hit 70.86% against Caffeine's 76.00%.
  The `switch` trace favored the candidate at 50.61% versus 42.38%.
  Short warm-child batches slowed by 19% and 12% on .NET 10 and 8.
  Longer batches narrow both to 1.4%. On .NET 8, runtime refresh with
  statistics off rose by 13.3% in a scheduler-sensitive test.

The [fixed regression profiles](qualification.md#server-gc-regression-profiles)
showed no repeated increase over 10% on the same configuration in all
three rounds. Those four profiles omit several workloads with
regressions in the larger matrix. The [8-hour run](qualification.md#stability)
passed. The [5% HTTP budget](qualification.md#http-service) remains
inconclusive on both runtimes because even the matched controls diverged.
This is local performance evidence for review. Hosted CI and publication
are outside this comparison.
