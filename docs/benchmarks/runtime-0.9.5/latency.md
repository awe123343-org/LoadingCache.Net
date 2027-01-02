# When a caller falls behind

These measurements use a ten-core M1 Pro, .NET 10.0.16 Server GC
and Caffeine 3.3.1. Ref and Twin use the same 0.9.2 assembly.
GuardF includes the changes in [this investigation](README.md).

## Scheduled requests

Use [PacedWriters](../runtime-0.9.2/method.md#scheduled-writes) with
65,536 keys at weight two and a 20-minute TTL. The fourth arm is
another copy of 0.9.2. Use the four balanced orders for puts and
reverse each for loads. The [80 processes](scheduled-processes.csv)
include one idle control per rate and runtime per pass.

The coordinator signals ten workers in turn, 64 requests at a time.
Queue time starts at the scheduled arrival and includes key allocation.
Call time starts immediately before invoking the cache. Total covers
both. Each [pooled percentile](scheduled.csv) covers all 10,485,760
requests from four processes and eight measured windows per process.
We verified the retained upper ranks against each window and summed
counts from the complete windows. The process file reports medians
of window percentiles, which can miss infrequent stalls.

Each cell lists **Ref / GuardF / Caffeine / Twin**. The two time
columns use different units.

| Workload and rate | Call p99.9 µs | Total p99.9 ms | Total over 1 ms, % |
| --- | ---: | ---: | ---: |
| Put, 1M/s | 25.54 / 2.46 / 3.25 / 26.00 | 13.33 / 21.85 / 5.11 / 11.23 | 1.73 / 0.97 / 0.80 / 1.93 |
| Load, 1M/s | 28.54 / 2.92 / 6.21 / 27.17 | 12.54 / 14.09 / 16.87 / 11.92 | 2.04 / 1.55 / 1.22 / 1.98 |
| Put, 3M/s | 77.79 / 82.58 / 3.88 / 89.21 | 38.28 / 23.39 / 40.46 / 18.92 | 8.42 / 7.41 / 22.15 / 8.41 |
| Load, 3M/s | 128.00 / 82.62 / 5.71 / 169.79 | 21.16 / 17.85 / 81.35 / 19.31 | 17.70 / 8.19 / 82.48 / 16.41 |

At 1M/s the cache call improved at p99.9 on both streams. The
complete request got slower at that percentile even though fewer
requests waited over 1 ms. On puts, 0.38% of requests waited over
10 ms compared with 0.29% and 0.22% on the controls.

In [the original 1M/s put windows](put-windows.csv), 39,246 of the
40,084 requests over 10 ms on GuardF occurred in two of 32 windows.
In 40,069 cases the caller had already waited over 10 ms before it
entered the cache. The same could happen if one long call blocked
many later arrivals on that lane. Sorting the samples loses that order.

| Build | Windows with a GC pause | Windows with requests over 10 ms | Requests over 10 ms | Of those, in windows with no recorded pause |
| --- | ---: | ---: | ---: | ---: |
| Ref | 12 | 9 | 30,464 | 14,148 |
| GuardF | 0 | 3 | 40,084 | 40,084 |
| Twin | 12 | 12 | 22,769 | 1,286 |

Pause time is the change in `GC.GetTotalPauseDuration()` for the
whole window, rounded to 1 µs. A positive value alone cannot tell us
whether a specific request overlapped a collection.

At 3M loads/s GuardF cut the share above 1 ms by roughly half.
Caffeine had much shorter calls at p99.9 but built up a longer
queue. The median time to finish 327,680 arrivals was 133.9 ms for
Caffeine and 110.7 ms for GuardF against 109.2 ms of arrivals.
With no cache calls at all, .NET total p99.9 reached 6.98 ms at
1M/s and 5.15 ms at 3M/s. Scheduling alone can produce substantial
delays on this host. Do not subtract an idle percentile from a
workload percentile.

## Who was using the lane?

We repeated just the 1M/s weighted TTL put on .NET 10 Server GC. Use
the [original driver](../runtime-0.9.2/PacedWriters.cs) with the same
clock samples. After each measured round, before the first `Report`
sorts anything, save `dispatch`, `queued` and `calls` in index order.
We used 64-bit integers and prefixed each window with the clock
frequency, round, rate, worker count, batch width and calls per worker.
No new timer or logging ran inside a timed window.

For every request, reconstruct the lane's call interval by adding
`queued[i]` to its scheduled time, then adding `calls[i]` to that
start. Split total time into four non-overlapping parts.

1. Delay before the coordinator signals this batch of 64.
2. Overlap with earlier calls on the same lane **after** that signal.
   Clip any call still running at dispatch to just its remaining time.
3. All other time before the current call, including signaling, waking
   the worker, key allocation and scheduling gaps.
4. The current call, including any time descheduled inside it.

These are elapsed intervals. A long call can delay many requests.
Sum intervals over the same requests to measure their waiting cost.
The sums include overlap between requests and cannot estimate CPU
use or time spent holding a lock.

In the first six repetitions use every ordering of Ref, GuardF and
an idle control without cache calls. Alternate the two cache builds
for six additional pairs. We verified all [30 processes](order.csv)
against their measured windows, including the percentile ranks,
threshold counts and time sums. Each cache arm covers 31,457,280
arrivals in 96 windows.

| Build | Total p99.9 pooled | Requests over 1 ms | Requests over 10 ms | Windows with a GC pause | Journal pressure events |
| --- | ---: | ---: | ---: | ---: | ---: |
| 0.9.2 | 11.50 ms | 501,671 (1.59%) | 64,822 (0.206%) | 36 | 457 |
| GuardF | 3.34 ms | 58,425 (0.19%) | 12,374 (0.039%) | 0 | 54 |

The original 1M/s put p99.9 regression did **not** repeat. GuardF
had lower p99.9 in 11 of 12 pairs. In the remaining pair its p99.9
was 28.33 ms against 9.71 ms. All 12,374 requests over 10 ms came
from just two candidate processes. Retain both comparisons.

Within the requests over 10 ms, the percentages below divide the
sum of elapsed time into the four intervals above. An earlier slow
call has duration over 1 ms, even when only part of it overlaps the
request. CSV columns `crossed` count requests with any such overlap.

| Build | Dispatch | Earlier slow calls | Other earlier calls | Gaps | Own call |
| --- | ---: | ---: | ---: | ---: | ---: |
| 0.9.2 | 51.72% | 42.28% | 2.96% | 2.95% | 0.09% |
| GuardF | 2.24% | 79.73% | 2.63% | 15.30% | 0.10% |

On GuardF, 11,357 of the 12,374 requests overlapped an earlier slow
call. A trace of the **earlier** calls would distinguish blocking
inside the runtime from a descheduled worker. The aggregate timings
alone cannot do this. We did not repeat the 1M/s load comparison.

## Continuous replacement

Ten workers repeatedly fill a 65,536-entry weighted TTL cache. Use
[WriterControl](../weighted-0.9/WriterControl.cs) with the
[put variant](../runtime-0.9.2/WriterControl-put.patch). Each process
keeps the same instance for 14 windows of 524,288 operations. Drop
the first six. Pool the upper 8,192 samples from each window and use
the rank in the complete population. The verifier checks the cutoff
and reconciles the count above 1 ms for each window. For other
counters in the [process records](saturated.csv) use medians over
windows and then processes. Per-call timing and fresh key allocation
make this a separate test from the throughput stream.

The first comparison used three processes per arm. The candidate
had a longer put p99.99, so we repeated puts with the three orders
reversed and again in their original rotation. One extra reverse
series overlapped analysis of the scheduled trial and was replaced
in full. Each load cell covers 12,582,912 calls, each put cell
37,748,736. Entries show Ref / GuardF / Twin.

| Operation | p99.9 µs | p99.99 ms | Calls over 1 ms per million |
| --- | ---: | ---: | ---: |
| Load | 3.83 / 2.88 / 3.17 | 2.46 / 2.74 / 2.99 | 145 / 158 / 168 |
| Put | 3.17 / 2.58 / 3.21 | 1.56 / 1.74 / 1.62 | 148 / 163 / 155 |

Put p99.9 fell by about 19%. Put p99.99 rose by 8–12%, with
9–16 more calls per million above 1 ms. At the next percentile,
p99.999, put took 21.32 / 20.34 / 20.51 ms. Keep the longer
p99.99 visible even though aggregate elapsed and CPU cost fell
between the two controls.
