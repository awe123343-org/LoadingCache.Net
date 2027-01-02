# Writer latency with and without an arrival schedule

## Continuous replacement

Four processes per operation, each running ten workers and 14 windows
of 524,288 writes. Discard the first six. The [pooled results](peak-saturation.csv)
use 16,777,216 operations per cell on .NET 10 Server GC. Each window's
8,192 slowest transactions cover all reported ranks and every call
above 100 µs. We check this before combining windows. Time and process
CPU are medians of process medians in ns/op. The [driver](../weighted-0.9/WriterControl.cs)
times each transaction. Use the [put variant](../runtime-0.9.2/method.md#additional-writer-distributions)
for explicit writes.

| Operation | Build | Time | CPU | p99.9 µs | p99.99 ms | p99.999 ms | p99.9999 ms | Max ms |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Load | 0.9.2 | 197.4 | 646 | 5.13 | 2.88 | 19.40 | 38.10 | 61.7 |
| Load | Peak | 182.8 | 587 | 2.33 | 1.22 | 20.03 | 24.55 | 32.5 |
| Put | 0.9.2 | 164.4 | 487 | 3.08 | 1.50 | 20.00 | 45.23 | 68.7 |
| Put | Peak | 146.2 | 432 | 1.83 | 1.33 | 19.52 | 22.77 | 54.2 |

The frequency above 30 ms fell from 2.68 to 0.12 per million loads
and from 4.29 to 0.24 per million puts. Above 10 ms it changed from
40.05 to 39.40 for loads and from 29.15 to **31.77** for puts. The
longest of the measured puts still took 54 ms. A one-time timed
recheck for a blocked writer helps explain the cluster near 20 ms.
No timeout guarantees completion by that point. See the
[wait attribution](expiration.md#when-capacity-becomes-available),
[wake-up experiments](controls.md#notifying-waiting-writers) and
[burst test](peak-transitions.md) for the limits of this result.

## Arrivals at a fixed rate

Ten workers receive 64 requests per batch. The clock starts at the
scheduled arrival, including late dispatch, any wait after dispatch
and key construction. Each operation and engine has four processes
at each rate, four warmups per process, then eight windows of 327,680
requests. The [schedule and pooling method](stalls.md#requests-on-a-fixed-schedule)
give 10,485,760 measured requests per cell. The table gives
**0.9.2 / Peak / Caffeine**. Counts refer to requests, including
those whose cache call was fast.

| Weighted TTL per second | Mean µs | Over 10 ms | p99.9 ms | p99.999 ms |
| --- | ---: | ---: | ---: | ---: |
| 1M put | 143 / 31 / 128 | 25,669 / 0 / 30,971 | 11.71 / 0.94 / 17.11 | 17.10 / 7.97 / 29.30 |
| 3M put | 754 / 467 / 1,739 | 274,944 / 141,822 / 584,590 | 23.15 / 16.49 / 32.83 | 30.61 / 23.53 / 39.80 |
| 1M load | 137 / 144 / 68 | 31,264 / 49,529 / 430 | 11.85 / 19.48 / 4.67 | 15.01 / 31.55 / 11.90 |
| 3M load | 1,285 / 665 / 15,377 | 351,411 / 233,614 / 5,360,778 | 21.89 / 23.13 / 77.49 | 26.41 / 31.56 / 84.53 |

See [pooled ranks and counts](peak-arrivals.csv) and the
[384 windows](peak-arrival-windows.csv). At 1M loads per second
only eight Peak calls took more than 10 ms. 49,493 requests had
already waited that long at the point of call. Process three, round
nine accounts for 30,330 of the 49,529 late totals. There was no
recorded GC pause in that window, the last dispatch was up to
16.32 ms late and the longest wait before calling was 32.75 ms.
Peak's four process totals over 10 ms were 3,772, 8,063, 35,652
and 2,042 against 11,190, 7,304, 6,508 and 6,262 on 0.9.2.
We keep that window. Attribution to a specific lock, collector or
scheduler would need a timeline from that occurrence.

Peak reduced both the mean and the count over 10 ms at 3M loads/s,
but the slowest 0.1% still took longer. Even a small number of stalls
can delay thousands of requests. The favorable steady-state call
results for loads do not establish lower end-to-end tail latency.

### A different duration for each insertion

Apply the [two driver changes](variable-arrivals.diff) and keep the
same weights and arrival schedule. One in eight keys never expires,
three receive 15 minutes and the other four receive one hour. This
exercises publication and replacement under the variable policy
without deadlines expiring during the stream.

| Weighted variable per second | Mean µs | Over 10 ms | p99.9 ms | p99.999 ms |
| --- | ---: | ---: | ---: | ---: |
| 1M put | 99 / 75 / 84 | 2,315 / 15,466 / 12,921 | 8.32 / 11.46 / 11.49 | 15.91 / 26.78 / 37.31 |
| 3M put | 1,776 / 583 / 3,598 | 560,059 / 180,575 / 1,301,196 | 42.05 / 20.85 / 70.44 | 62.30 / 28.47 / 81.01 |
| 1M load | 127 / 172 / 64 | 19,633 / 47,089 / 0 | 10.96 / 23.84 / 4.57 | 14.20 / 39.83 / 7.65 |
| 3M load | 1,219 / 813 / 18,993 | 316,077 / 239,688 / 5,809,302 | 24.57 / 23.86 / 128.81 | 29.56 / 31.34 / 144.71 |

The [window results](peak-variable-windows.csv) and
[pooled ranks](peak-variable-arrivals.csv) show two different regimes.
At 1M/s the slower load and put tails both matter. Twelve load calls
and two puts exceeded 10 ms on Peak. The slowest window contributed
25,719 late load requests and included 9.47 ms of GC pauses. At 3M/s,
both operations reduced the count over 10 ms. The load p99.999
still went up.

## Does the 1M/s regression repeat?

Keep the same drivers and one million requests per second. Run all
six permutations of two independent copies of 0.9.2 and one Peak,
twice. Rotate the three workload orders too. These [108 processes](peak-arrival-controls.csv)
are additional data. No result above was discarded. Check each
window, reconstruct the ranks of each process from its eight windows,
then take medians across the twelve processes. Triplets give
**0.9.2 Ref / 0.9.2 Twin / Peak**. The last column sums the complete
counts over 31,457,280 measured requests per build and workload.

| Weighted workload | Call p99.9 µs | Total p99.9 ms | Mean total µs, median process | Total over 10 ms |
| --- | ---: | ---: | ---: | ---: |
| TTL load | 27.29 / 27.00 / 3.04 | 13.22 / 12.30 / 11.31 | 207.85 / 148.84 / 113.05 | 205,620 / 146,689 / 97,971 |
| Variable load | 40.04 / 36.69 / 2.77 | 12.99 / 14.75 / 10.94 | 188.70 / 197.86 / 94.48 | 157,041 / 170,732 / 60,851 |
| Variable put | 36.04 / 35.35 / 3.02 | 9.81 / 8.23 / 2.14 | 105.67 / 83.73 / 37.21 | 53,318 / 10,283 / 29,347 |

Against the midpoint of its accompanying controls, Peak reduced call
p99.9 in all 36 blocks. For the totals the counts of lower p99.9
were nine, eight and nine out of twelve. Median absolute differences
between the two controls were 3.16, 7.15 and 1.22 ms on that metric.
For both load cases the number over 10 ms fell in ten of twelve
blocks. Eight Peak variable put processes had no requests over 10 ms.
The four others together exceeded the entire Twin count. This check
supports a reduction in cache call stalls. It does not demonstrate
a consistent reduction in extreme end-to-end latency.

### Pooling all 96 windows

The [pooled counts and quantiles](peak-arrival-pool.csv) weight every
request equally. A single bad window can dominate a pooled percentile.
One Peak TTL load window alone contributed 31,439 totals above 10 ms.

Each window retained its slowest calls. For some pooled p99.9 ranks
the retained data cannot exclude faster calls omitted in another
window. Replacing every omitted time by zero gives a lower bound.
The larger of this value and the maximum retention cutoff bounds the
rank from above. Exact values have matching bounds. The p99.99 and
p99.999 ranks are covered in every case. These are total times in ms.

| Workload | Build | p99.9 range | p99.99 | p99.999 |
| --- | --- | ---: | ---: | ---: |
| TTL load | Ref | 17.75–23.87 | 31.94 | 36.66 |
| TTL load | Twin | 14.09–15.73 | 26.81 | 30.80 |
| TTL load | Peak | 12.78–26.05 | 34.64 | 44.34 |
| Variable load | Ref | 14.21–32.18 | 41.72 | 49.17 |
| Variable load | Twin | 17.18–19.72 | 28.04 | 39.56 |
| Variable load | Peak | 11.89–12.36 | 18.45 | 22.23 |
| Variable put | Ref | 11.43–14.60 | 21.27 | 27.01 |
| Variable put | Twin | 8.63 | 11.62 | 13.60 |
| Variable put | Peak | 9.70 | 15.47 | 18.21 |

At the same arrival rate and sample size, TTL load p99.999 grew
beyond both controls while variable load p99.999 fell below both.
The baseline spread alone was almost a factor of two on variable
put. A single fixed-rate experiment cannot isolate a runtime pause
from scheduling and cache work.
