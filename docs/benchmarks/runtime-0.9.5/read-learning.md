# Remembering newly hot keys before a capacity cut

A cache can finish an expiration pass with room to spare. When the
working set then changes, the first access to each probationary entry
is valuable. The entry cannot earn a promotion until that access
reaches the policy. A full observation ring can miss most of this
evidence before an application lowers the limit.

## Reproducing the loss

Run [ExpirationPressure](ExpirationPressure.cs) with arguments
`8192 64 <seed> unit shrink ttl`, .NET 10 Server GC. The initial
weight limit is 16,384 and each mapping weighs two. Expire 2,048
older keys and retain 4,096. With the clock stopped, visit a shuffled
half of the survivors four times. Cut the limit to 4,096 weight units.
Check the surviving hot identities without recording reads. Count
the misses among the next 8,192 requests, all for those hot keys.

The [first experiment](room-protected.csv) sampled protected membership
under the policy lock immediately before committing the new limit,
after the normal read drain. Each arm uses three processes of 64
seeds, starting at 12,051,311. The [uninstrumented repeat](room-warm.csv)
uses six processes of 64 new seeds, starting at 73,268,273. Processes
receive matching request sequences. Timing of background drains and
the cache's sketch seed can still vary. Counts are arithmetic means.

| Route | Protected before cut | Misses, instrumented | Hot survivors, repeat | Misses, repeat |
| --- | ---: | ---: | ---: | ---: |
| Ref, 0.9.2 | 1,488 | 6.29% | 1,798 | 3.73% |
| Twin, same 0.9.2 binary | — | — | 1,749 | 4.47% |
| Cape | 1,397 | 7.01% | 1,730 | 5.52% |
| LearnFill | 1,405 | 7.89% | 1,736 | 4.86% |
| LearnFirst | 1,937 | 0.92% | 1,983 | 0.96% |
| LearnNew | 1,992 | 0.26% | 2,033 | 0.29% |
| LearnAll | 2,001 | 0.08% | 2,037 | 0.24% |

Cape measured available space at the end of a write batch. Its
expiration-only pass missed the change from 75% to 50% occupancy in
all 192 trials. LearnFill corrects that measurement. This alone did
little for promotions. LearnFirst lets a single reader attempt direct
feedback for first observations regardless of available capacity.
LearnNew combines the corrected measurement with direct feedback for
first observations and selected samples while both limits have room.
LearnAll also combines repeat counts on that route.

## What else changes?

The [144 holdout cells](room-pressure.csv) cover twelve traces,
three expiration modes and four weight profiles. Each cell has two
processes of eight seeds starting at 3,292,147. The table averages
cell miss percentages with equal weight. The middle and right columns
separate capacity cuts from the other eleven traces.

| Clock | Shrink, 0.9.2 / Cape / LearnNew | Other traces, 0.9.2 / Cape / LearnNew |
| --- | ---: | ---: |
| TTL | 7.93 / 7.80 / 0.92 | 28.89 / 28.88 / 28.67 |
| TTI | 6.92 / 7.73 / 0.86 | 28.87 / 28.90 / 28.67 |
| Variable | 2.45 / 0.88 / 0.85 | 28.77 / 28.68 / 28.67 |

Weighted TTL [block replay](room-traces.csv), median of three process
medians. Keep nine measured rounds after eight warmups. Units are
elapsed / process CPU ns per request.

| Trace | 0.9.2 | Cape | LearnNew | Caffeine |
| --- | ---: | ---: | ---: | ---: |
| One, Zipf | 93.1 / 213 | 74.1 / 75 | 76.7 / 79 | 38.3 / 81 |
| One, phase | 84.0 / 191 | 69.7 / 155 | 68.8 / 145 | 37.3 / 76 |
| Ten, Zipf | 53.8 / 157 | 51.5 / 157 | 47.1 / 138 | 37.3 / 264 |
| Ten, phase | 49.2 / 152 | 60.9 / 191 | 50.6 / 161 | 32.5 / 186 |

All single-worker runs recorded 894,058 Zipf hits and 917,612 phase
hits per 1,048,576 requests. The two .NET routes still spend substantially
more wall time on those traces than Caffeine.

## Does a full switch cost more?

The 144-cell comparison showed three increases larger than one
percentage point versus Cape. A [larger repeat](room-broad.csv)
uses four processes of 24 new seeds from 69,123,833 per cell with
the skewed weights and the size limit. `broad` trains on every
survivor, `coldbroad` starts with the same survivors without the
expired cohort, and `abandon` replaces the training set for the
rest of the run. Its final 3N requests stay on the new keys.

| Mode and trace | 0.9.2 | Twin | Cape | LearnNew | LearnAll |
| --- | ---: | ---: | ---: | ---: | ---: |
| TTL, skew, broad | 24.14 | 24.13 | 24.08 | 24.27 | 23.95 |
| Variable, skew, coldbroad | 24.23 | 24.33 | 24.27 | 24.15 | 24.18 |
| TTI, size, abandon | 24.96 | 24.81 | 24.82 | 26.16 | 26.21 |
| TTL, size, abandon | 24.87 | 24.71 | 25.00 | 26.22 | 26.26 |
| TTI, size, shrink | 5.81 | 8.00 | 7.84 | 1.71 | 1.71 |
| TTL, size, shrink | 8.34 | 7.17 | 7.58 | 1.75 | 1.72 |
| TTL, skew, shrink | 6.22 | 7.94 | 8.35 | 1.47 | 1.44 |

The two skewed increases shrank below 0.2 points. The increase on
an abandoned size-bounded set persisted with both fixed clocks.
With TTL, Cape retained an average 1,088 of the 2,048 old hot keys
after 2N requests for other keys. LearnNew retained 1,405. None of
them received another hit on that trace.

## Does delaying promotion help?

The [probation controls](room-probation.csv) use 72 seeds from
45,079,873 per TTL cell. PrairieC also checks that the mapping has
a policy node before consuming a hit inline. The following alternatives
change probation while the cache has free capacity.

| Mean misses, % | PrairieC | Hold in probation | Hold first visit | Ignore protected repeats |
| --- | ---: | ---: | ---: | ---: |
| Size, abandon | 26.34 | 30.72 | 26.38 | 25.97 |
| Size, return | 20.92 | 19.47 | 20.94 | 21.02 |
| Uniform weight, abandon | 24.39 | 34.10 | 24.45 | 24.46 |
| Skewed, short | 40.15 | 44.86 | 44.48 | 40.15 |

Holding a node moves it to the newest end of probation. PaceHoldC
also samples its repeats. PaceFirstC defers only the first promotion.
PaceLightC skips repeat samples on protected and window entries.
PaceMoveC combines holding with ignoring repeats and also regressed
on short scans. Keep ordinary promotion.

## A read burst can revisit old keys

[ReaderShift](ReaderShift.cs) uses a capacity of 16,384, weight two,
a manual TTL clock and three disjoint hot groups of 2,048 keys each.
Expire 4,096 keys and leave 8,192 residents. Read A for 128 passes,
B for another 128 with one, two or ten workers, then C or A for just
four passes with the original caller. Immediately lower the weight
limit to 4,096. Count survivors with quiet lookups. Every trial checks
532,480 hits without a miss, all expired removals and the final count,
weight and backlog. Keep 14 rounds per direction per process after
six warmups. Use three processes per case.

The [first run](room-turns.csv) exposed a split between seeing a
new key and seeing a formerly hot key. PrairieC applied the first
observation immediately, but older protected keys still competed for
a one-in-eight sample. The [second run](room-modes.csv) varied only
repeat handling. The table reports median elapsed and process CPU
ns per initial hit and mean survivors out of 2,048 after the ten-reader
burst. The two survivor columns come from separate trials.

| Strategy | First phase, ns / CPU | C | Return to A |
| --- | ---: | ---: | ---: |
| 0.9.2 | 49 / 148 | 1,033 | 1,463 |
| PrairieC, sample protected hits | 28 / 28 | 1,967 | 968 |
| RelayReadC, count up to four locally | 38 / 38 | 1,950 | 1,978 |
| DoubleReadC, two | 44 / 45 | 2,047 | 2,048 |
| InviteReadC, every visit | 55 / 56 | 2,039 | 2,048 |
| SharedReadC, remove sampling during contention too | 36 / 37 | 1,991 | 2,018 |

Counting up to four also has a cost after switching. When the first
caller returns to A it takes 54 ns per visit, up from 44 on 0.9.2,
while process CPU drops from 133 to 65 ns per visit. The two-worker
cut takes 1.27 ms compared to 0.63 ms. That cut includes physical
retirement of 6,144 mappings.

On [72 other seeds](room-coalescing.csv) per TTL cell, the change
from PrairieC to RelayReadC kept uniform-weight shrink misses below
0.02%. The miss increase on abandoned size-limited workloads still
appeared, from 24.42% in 0.9.2 to 26.04%.

## How many visits are needed?

The four-pass test happens to line up with one of the coalescing
periods. Apply [this change](reader-visits.diff) to ReaderShift to vary
the number of visits per key between one and sixteen. Use 36 rounds,
discard the first six and retain five of each length in each of three
processes. Each process uses a matching sequence across engines. The
[3,240 phase results](room-visits.csv) report each trial separately.
The table shows mean survivors when the original caller returns to A
after ten readers worked on B.

| Visits | 0.9.2 | PrairieC | RelayReadC | DoubleReadC | AgeReadC |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 577 | 215 | 1,048 | 670 | 192 |
| 2 | 932 | 436 | 1,600 | 1,811 | 453 |
| 3 | 1,343 | 692 | 2,007 | 2,048 | 647 |
| 4 | 1,462 | 940 | 2,006 | 2,048 | 943 |
| 7 | 1,902 | 1,398 | 2,006 | 2,048 | 1,381 |
| 16 | 2,006 | 2,006 | 1,758 | 2,048 | 2,006 |

For RelayReadC the median at sixteen was 2,011, but two trials retained
only 104 and 39. The return phase can overlap a consumer, and a full
buffer can drop observations. The timings cannot assign those two
outliers to a specific interleaving.

AgeReadC advanced a locality stamp after one population of direct
observations. GraceReadC allowed an extra interval of reuse. A stale
hit bypassed the sampler. With only one reader, one visit on return
retained an average of 2,008 keys on both builds. With concurrent B
reads most observations used the buffers, so the direct count stopped
measuring how long A had been away.

## Age the same observation window on both paths

The [repeat](room-aging.csv) includes two ways of letting consumer
drains advance the very same window. TurnReadC counts each consumed
observation once and uses no grace period. RollingC uses two half-size
windows. SpanGapC keeps the preceding window as a grace period, charges
each local replay once and charges each buffered replay at the repeat
sampling interval of eight. This estimate accounts for sparse feedback
under contention. It only ages a hint. The sketch still receives the
ordinary hit evidence.

| Return to A after ten readers | 0.9.2 | TurnReadC | RollingC | SpanGapC | RelayReadC |
| --- | ---: | ---: | ---: | ---: | ---: |
| 1 visit | 540 | 1,224 | 1,159 | 1,550 | 947 |
| 2 visits | 961 | 1,885 | 1,733 | 2,007 | 1,630 |
| 3 visits | 1,366 | 1,539 | 1,889 | 1,986 | 2,002 |
| 4 visits | 1,503 | 1,800 | 1,679 | 2,007 | 1,993 |
| 7 visits | 1,850 | 1,845 | 1,906 | 1,973 | 2,005 |
| 16 visits | 2,004 | 2,006 | 2,007 | 2,006 | 2,014 |

The low at sixteen on SpanGapC was 1,996. RelayReadC's earlier
outliers did not recur. A larger test is needed to quantify their
frequency. In trials ending on a new group C, independent medians
across all six visit counts for 0.9.2 and SpanGapC were as follows.
Elapsed and process CPU are ns per request. The last column is the
full synchronous cost of lowering the limit.

| Phase | Elapsed | CPU | Cut, µs |
| --- | ---: | ---: | ---: |
| A, one caller | 48.8 → 30.6 | 147 → 31 | |
| B, ten callers | 11.0 → 9.7 | 75 → 61 | |
| C, original caller | 42.5 → 62.1 | 126 → 79 | 675 → 611 |

Put a cost on transition latency. The first few visits to a different
working set cost more elapsed time, even as aggregate CPU fell and
C's average survivors rose from 1,008 to 1,822.

A [matched TTL check](room-retention.csv) used three processes and
72 seeds per cell. TurnReadC increased misses on a broad size-limited
training set by 2.60 points. SpanGapC reduced them by 1.30 points
and cut skewed shrink misses from 9.16% to 1.14%. It still increased
abandoned size-limited misses from 24.32% to 25.51%. We selected
SpanGapC for the integrated run. The new recency test fails on both
Cape paths and on AgeReadC's buffered path. It passes with shared
aging and checks order after a single visit per returning key.

## Integrated results on Peak

The [selected build](selected.md) ran the [same sweep](reader-visits.diff)
with five processes for each middle phase. Each process uses six warmup
rounds and 30 measured rounds for both returning and new groups. Each
entry below is a pair of medians, 0.9.2 / Peak, from the
[1,800 measured sequences](peak-reader-turns.csv). The original reader
visits A 262,144 times. The group visits B the same number of times in
total. One reader returns to A or visits C before cutting capacity
from 16,384 to 2,048 entries. Elapsed time includes all three timed
visits and the cut. Process CPU covers the three visits only.

| Readers in B | A, ns/read | B, ns/read | B CPU, ns/read | Total elapsed, ms | Visit CPU, ms |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 48.4 / 29.7 | 44.8 / 29.0 | 135.1 / 29.1 | 25.69 / 16.29 | 75.36 / 16.00 |
| 2 | 49.1 / 29.9 | 27.9 / 23.6 | 108.2 / 85.3 | 21.65 / 15.25 | 68.64 / 31.36 |
| 10 | 49.0 / 30.0 | 11.1 / 10.1 | 77.0 / 66.3 | 17.48 / 12.00 | 60.92 / 26.86 |

The short final phase is more expensive when a single visit has to
protect each key. With ten readers in B, the following medians include
that first visit. Survivors are arithmetic means over 25 trials per
row, out of 2,048 keys. This is a probe of active keys retained under a
cut. It does not count future hits or assume the keys will be reused.

| Group | Visits/key | Final ns/read | Final CPU ns/read | Cut µs | Survivors |
| --- | ---: | ---: | ---: | ---: | ---: |
| A | 1 | 44.2 / 99.2 | 134.8 / 151.9 | 620 / 558 | 544 / 1,628 |
| A | 4 | 43.5 / 53.3 | 131.6 / 68.1 | 594 / 522 | 1,529 / 2,006 |
| A | 16 | 46.0 / 33.0 | 137.1 / 36.2 | 587 / 495 | 1,999 / 2,007 |
| C | 1 | 47.9 / 117.9 | 127.4 / 168.0 | 659 / 633 | 285 / 1,275 |
| C | 4 | 40.2 / 58.4 | 116.2 / 73.7 | 672 / 605 | 982 / 1,968 |
| C | 16 | 43.2 / 36.1 | 128.7 / 39.9 | 664 / 601 | 1,963 / 1,967 |

First visits to C cost an extra 70 ns per read in the one-pass case.
This is a latency and CPU regression even though the whole sequence
costs less. With sixteen visits the elapsed time and CPU both fall.
The direct path only operates with headroom and records the first
use after a change of group. Full and contended caches retain buffered
feedback.
