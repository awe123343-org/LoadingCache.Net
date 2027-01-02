# Expiration waves and blocked writers

These are the **Spring** measurements. Ref is v0.9.2 and GuardF
is the [first 0.9.5 candidate](comparison.md). Spring adds a change to
the fixed index, the expiration budget, policy feedback with room to
grow and the journal. See [the measured decisions](follow-up.md) for
the status of later changes. The .NET 10.0.16 Server GC and JDK 25
processes ran serially on a ten-core M1 Pro. Caffeine 3.3.1 used its
default executor (`j`) or an explicit direct executor (`jd`).

## Charge the work of preserving the next cohort

[.NET](ExpirationBursts.cs) and [Java](ExpirationBursts.java) preload four
equal cohorts a second apart into 65,536 places, with a lifetime of
four seconds. Each of 16 steps advances a manual clock by one second
and writes 16,384 fresh keys. Weighted entries cost two units each.
Start with `65536 16 17 wttl load 1`. Use `put` or `load`, one or ten
writers and `wttl` or `wvar`. Also run `tti put 1`. The Java direct arm
takes an extra `direct` argument.

All 262,144 calls are timed. Elapsed ns/call includes clock steps,
worker synchronization and the last cleanup. Call times exclude the
barriers. Outside measurement we check all keys, including every
member of the four live cohorts. Returning an expired or wrong value
fails the run. A capacity eviction of a live key is legal and counts
as a loss. The workload would fit exactly if expired entries always
made way first. Caches can finish at different occupancies.

[All results](expiration-cohorts.csv) use three processes per cell.
The primary comparison discards eight of 17 rounds. The table gives
the median of per-process medians of round measurements. In particular
these percentiles describe a typical round. Threshold counts sum the
complete measured rounds. Missing is the mean count after cleanup
out of 65,536. `affected` counts rounds with any losses.

| One writer | ns/call GuardF → Spring | p99.9 µs | p99.99 µs | Calls over 50 µs |
| --- | ---: | ---: | ---: | ---: |
| Weighted TTL load | 329 → 361 | 12.58 → 1.67 | 37.13 → 4.67 | 366 → 103 |
| Weighted TTL put | 244 → 263 | 11.46 → 1.63 | 28.67 → 5.25 | 32 → 18 |
| Weighted variable load | 379 → 412 | 15.67 → 1.83 | 18.46 → 3.50 | 25 → 18 |
| Weighted variable put | 312 → 311 | 13.83 → 1.58 | 17.00 → 4.63 | 28 → 12 |
| TTI put | 258 → 251 | 14.13 → 1.42 | 29.92 → 2.25 | 39 → 11 |

The single-writer path spends eight visits before checking capacity.
If that does not make enough room it can spend the rest of its 128.
Fixed expiry packs each group of 16 slots independently. Removing a
member only moves a neighbor from that group. Reusing a hole cannot
scatter the next cohort across every leaf. At a deadline this spreads
work over multiple writes and costs some throughput. Caffeine took
269 ns and 5.33 µs at p99.99 on the first row with 2,285 live keys
missing on average. Direct took 282 ns and 64.13 µs with zero missing.
Ref took 365 ns and 39.08 µs with zero missing.

| Ten writers | ns/call GuardF → Spring | p99.9 µs | p99.99 ms | Calls over 1 ms | Missing |
| --- | ---: | ---: | ---: | ---: | ---: |
| Weighted TTL load | 300 → 282 | 208 → 178 | 3.43 → 3.44 | 3,420 → 3,954 | 2,120 → 0 |
| Weighted TTL put | 255 → 251 | 157 → 114 | 3.25 → 3.11 | 3,295 → 3,625 | 1,750 → 0 |
| Weighted variable load | 292 → 332 | 315 → 235 | 3.15 → 4.13 | 3,564 → 4,151 | 25,436 → 0 |
| Weighted variable put | 260 → 283 | 302 → 154 | 2.89 → 3.80 | 3,411 → 4,041 | 31,629 → 0 |

An owner handling thousands of changes could previously expire only
one short slice of variable timers. The capacity policy could then
discard recent keys to make room. Spring lets the owner visit more
due timers in bounded slices proportional to the captured writes.
This protects the working set in these rounds. A busy key can still
defer work and a new admission can outweigh the entries removed.
There is no guarantee that every workload will retain all live keys.

The cost is clearest on variable loads. Process CPU rose from 664 to
782 ns/call. Caffeine took 306 ns wall and 1,662 ns CPU, with 3,152
missing. Ref lost 24,783 and took 293 ns wall and 622 ns CPU. The
increase in slow calls also appears in the secondary checks. On
variable puts p99.99 went from 3.12 to 4.21 ms on .NET 8 Server and
from 7.05 to 8.45 ms on .NET 10 Workstation. Both ended with zero
missing in Spring. The fixed one-writer put improvement held on
both, from 32.5 to 4.3 µs and 30.5 to 5.9 µs respectively.

## Continuous writes without a clock step

[The saturation run](expiration-stalls.csv) uses ten writers,
four fresh processes per cell and eight measured windows of 524,288
writes per process. The slowest 8,192 calls in every window cover all
reported pooled ranks. The largest cutoff was below 100 µs. The
per-process ranges and the slowest one in 1,000 and one in 10,000
means are included. Threshold columns here are **parts per million**.

| Weighted TTL | p99.9 µs | p99.99 ms | p99.999 ms | >1 ms ppm | >10 ms ppm | >30 ms ppm |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Put, Ref | 3.00 | 1.47 | 20.46 | 137 | 29.6 | 3.87 |
| Put, GuardF | 4.71 | 1.65 | 19.74 | 155 | 29.2 | 3.10 |
| Put, Spring | 2.21 | 1.57 | 19.66 | 134 | 34.2 | 1.37 |
| Put, Caffeine | 2.58 | 5.37 | 19.24 | 177 | 47.4 | 2.15 |
| Load, Ref | 4.08 | 2.77 | 18.50 | 160 | 36.8 | 2.50 |
| Load, GuardF | 3.13 | 3.17 | 20.01 | 169 | 41.4 | 1.97 |
| Load, Spring | 2.63 | 2.05 | 20.21 | 132 | 40.8 | 0.77 |
| Load, Caffeine | 4.29 | 4.19 | 22.73 | 165 | 40.9 | 5.90 |

Spring keeps a private allowance per stripe and shares a quarter of
the large journal. Producers borrow in small chunks under their own
stripe. A slot stays charged through retirement. The physical arrays
can hold twice the nominal per-stripe allowance. The sum of
reservations stays bounded by the original budget. When assistance is
already running, another blocked writer can recheck available room
once after 20 ms. That is a chance to observe a grant, not a bound
on response time. The cluster of calls around 20 ms remains.

## What queues behind a slow operation

[Scheduled writes](expiration-arrivals.csv) repeat the
[fixed-rate protocol](latency.md#scheduled-requests) with four
processes per engine and 10,485,760 arrivals per cell. Each row
below gives total p99.9 in ms and the percentage of requests over
1 ms. Total starts at scheduled arrival. `over1ms` and `over10ms`
in the file are counts. Dispatch is per 64 requests.

| Offered rate | Ref | GuardF | Spring | Caffeine |
| --- | ---: | ---: | ---: | ---: |
| Put 1M/s | 16.40 / 1.99% | 3.59 / 0.31% | 14.83 / 0.57% | 4.45 / 0.91% |
| Put 3M/s | 17.96 / 9.13% | 21.59 / 10.27% | 16.93 / 7.32% | 44.69 / 23.61% |
| Load 1M/s | 11.75 / 1.96% | 12.06 / 1.13% | 10.70 / 1.25% | 7.49 / 1.20% |
| Load 3M/s | 19.15 / 14.28% | 51.00 / 8.88% | 21.67 / 10.13% | 70.93 / 82.57% |

The 1M put result is unstable. In [eight additional pairs and six
idle controls](expiration-order.csv), 98,120 requests took over 1 ms
on GuardF and 50,791 on Spring. Yet all 29,584 Spring requests over
10 ms fell in one of 64 measured windows. Of these, 29,265 overlapped
an earlier slow call. This is a queue amplification problem. A lower
p99.9 for the cache method is insufficient evidence of better
response time under an arrival schedule.

### When capacity becomes available

An [instrumented run](writer-waits.csv) on Sunrise recorded policy
passes, waits and caller assistance on the same clock as ten writers.
For each operation and rate there were three processes and twelve
windows of 327,680 operations each. Discard the first four windows.
Rate zero means closed loop. With a fixed rate we also accounted for
queueing behind earlier calls on the same writer.

| Weighted TTL | Calls over 1 ms | Time waiting | After a full pass | Assisting | Overlap with sketch aging |
| --- | ---: | ---: | ---: | ---: | ---: |
| Load, closed | 1,199 | 67.8% | 65.6% | 9.7% | 0.6% |
| Put, closed | 1,576 | 71.3% | 69.0% | 8.8% | 0.3% |
| Load, 3M/s | 635 | 71.3% | 64.6% | 12.6% | 1.2% |
| Put, 3M/s | 260 | 58.5% | 52.7% | 14.1% | 1.6% |

The denominator is summed wall time inside calls longer than 1 ms.
The fourth column is contained in the third. Count the interval after
the first policy pass wholly inside a wait only if at least two slots
were released on the target stripe and the writer observed room at
the end. A competing writer could take the space in between. These
intervals show where to look, without predicting a speedup.

In closed-loop puts, 111 waits lasting 15–22 ms spanned an average
of 355 passes. The first pass finished after 0.24 ms on average.
At 3M puts/s, 37% of the summed response time for requests over 1 ms
was spent behind a previous wait on that writer. This includes a
large number of otherwise short calls. Improvement requires measuring
the effect of waking a waiter on the next several passes too.

An isolated control kept one ordinary contender and woke at most
one follower on a released batch every 250 or 750 µs. A third arm
allowed one wake every 500 µs only with more than three waiters.
All kept the 20 ms fallback. Across two processes per arm using the
saturation protocol, the third rule lowered load p99.999 from 20.55
to 11.76 ms. It raised p99.99 from 2.65 to 3.93 ms and p99.9 from
2.88 to 25.21 µs. The other two rules took 52 and 34 µs at p99.9.
The 250 µs rule increased load time from 185 to 252 ns and pressure
events per window from 43 to 287. Releasing a follower resumes another
producer while the same policy owner still has to absorb its writes.
None of these additional wakeups are enabled.
