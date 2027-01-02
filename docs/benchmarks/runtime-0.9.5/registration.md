# Joining a contended async load

The first waiter can hold the flight monitor while registering with a
cancellation source. A second waiter used to wait for that same monitor
to create its own group. The first waiter in each group can now install
the group independently. [The ordering argument](../../concurrency.md)
covers registration during completion. A token reset still invalidates
an old registration.

## Method

Use the [0.9.2 HerdBurst driver](../runtime-0.9.2/HerdBurst.cs) on a
ten-core M1 Pro with .NET 10.0.16 Server GC. Pass `8192 10 10`, the
number of pending keys, the token mode, then `ttl` for 64 keys or `no`
for one. Ten workers each join 8,192 times per round. Keep the last
six rounds of ten. Every round checks result identity, exact join and
load counts, and final occupancy. Finish time covers releasing the
loaders and waiting for all results, separately from registration.

Rotate the order of three processes over six repetitions per case.
Each value below is a median of six process medians. Tail percentiles
are per round. In the [process results](registration.csv), Ref and Twin
use the same 0.9.2 assembly and SteadyD includes both the waiter and
writer recovery changes. The last two columns in the CSV identify the
assembly and raw process output by SHA-256.

## Results

Each cell lists Ref, SteadyD and Twin in order.

| Cancellation source | Keys | Elapsed ns/join | CPU ns/join | p99.9 µs | p99.99 µs |
| --- | ---: | ---: | ---: | ---: | ---: |
| Shared | 64 | 299 / 263 / 301 | 563 / 703 / 672 | 47.1 / 7.5 / 34.4 | 3,467 / 3,745 / 4,353 |
| Per worker | 64 | 46.8 / 44.7 / 45.6 | 328 / 340 / 333 | 2.11 / 2.05 / 2.17 | 9.24 / 6.34 / 8.68 |
| Per join | 64 | 57.7 / 60.4 / 60.1 | 406 / 372 / 398 | 5.29 / 4.40 / 4.74 | 26.1 / 24.3 / 20.4 |
| Shared | 1 | 211 / 214 / 227 | 457 / 421 / 485 | 5.83 / 5.36 / 6.16 | 3,766 / 3,764 / 3,766 |

With one source across 64 keys, process-wide monitor contentions per
round fell from 55 and 38.5 to 1.25. Allocation held at 2.36 B/join.
CPU increased and finish time rose from 1.29 and 1.35 to 1.60 ms.
Sharing a source can still cost milliseconds at the far tail. The
[runtime-only control](../runtime-0.9.2/controls.md#can-cancellation-alone-cause-long-waits)
reproduced such delays without a cache. A source per worker or request
has a very different distribution.

### Repeat on GuardF

Changing the recovery condition left the waiter implementation
unchanged. Recheck the same four workloads on the selected build
with three repetitions in rotating order. See the
[36 process results](registration-check.csv).

| Token and keys | Ref p99.9 µs | GuardF p99.9 µs | Twin p99.9 µs |
| --- | ---: | ---: | ---: |
| Shared, 64 | 22.04 | 7.50 | 26.06 |
| Per worker, 64 | 2.21 | 1.83 | 2.06 |
| Per join, 64 | 4.83 | 4.33 | 4.98 |
| Shared, 1 | 6.54 | 7.04 | 4.33 |

With one source and 64 keys, median contentions per round were
36.5 / 1.5 / 37 in the same order. The cost persisted too. The
finish phase took 0.94 / 1.52 / 0.46 ms and registration p99.99
was 4.97 / 5.63 / 5.00 ms. The improvement is specific to the
contended part of joining a shared load.

## Time until the last caller has its result

Use the [fan-out protocol](../runtime-0.9.2/method.md#end-to-end-fan-out)
including the timing patch. The table measures the entire interval for
each key, including setup and the time spent observing other results.
Each worker issues the joins for its own keys. This complements the
registration experiment where workers race to join the same keys.
Keep ten rounds of 65,536 keys per process. Report the median of the
round p99.9s and then the median across processes, in µs. Each cell
uses a different process for each of the six possible orders.
The [252 records](fan-out.csv) cover all cases, including .NET 8.

Two .NET 10 Server GC cases with eight keys per worker, eight distinct
tokens per key and pool completion warranted a second run. Repeat all
six orders twice, alternating the case order. The candidate here and
in the [steady traffic comparisons](comparison.md) is GuardF.

| Workers and order | Processes per build | Ref | GuardF | Twin |
| --- | ---: | ---: | ---: | ---: |
| 16 sequential | 6 | 730 | 1,493 | 766 |
| 16 sequential, repeat | 12 | 1,282 | 993 | 1,622 |
| 8 shuffled | 6 | 939 | 1,033 | 842 |
| 8 shuffled, repeat | 12 | 799 | 892 | 861 |

The first 16-worker slowdown reversed on repetition. Over all
11,796,480 keys per build, the share over 1 ms was 0.253%, 0.256%
and 0.282% respectively. Median elapsed cost was 728, 728 and
738 ns per key. In the shuffled case the candidate stayed slower
at p99.9 across both series. The combined rates over 1 ms were
0.097%, 0.103% and 0.103%. Faster registration under contention
does not imply that every caller finishes earlier.
