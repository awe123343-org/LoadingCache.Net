# Writer latency and synchronized expiration on Strand

These local tests use the same candidate on a ten-core M1 Pro.
Ref is v0.9.2. The main .NET runtime is 10.0.16 with Server GC.
Caffeine is 3.3.1 on Java 25 with its normal executor. Keep the
different experiments separate. A short burst, a continuously
saturated writer and a queue of scheduled requests can give
different answers.

## Ten continuous writers

Each build ran in four processes per operation. Use the [writer
probe](../weighted-0.9/WriterControl.cs) at ten workers with the
`weight-ttl` feature and the [put driver](../runtime-0.9.2/method.md#additional-writer-distributions).
Each process records 14 windows of 524,288
writes and discards the first six. Merge the 8,192 slowest calls
from each retained window. Verify the bound of every window is
below 100 µs before counting threshold crossings. The intervals
include all 16,777,216 measured calls per cell in their denominator.
The reported rank uses `floor((n − 1) × p)`, counting from zero.

[Combined samples](candidate-saturation.csv) and
[process results](saturation-processes.csv) include the mean of
the slowest 0.1% and 0.01%, the maximum and GC pauses. Threshold
columns in the table count calls. The CSV stores parts per million.

| Weighted TTL | p99.9 µs | p99.99 ms | p99.999 ms | >1 ms | >10 ms | >30 ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Load, Ref | 3.25 | 2.90 | 19.79 | 2,822 | 643 | 42 |
| Load, Strand | 2.63 | 2.36 | 20.39 | 2,332 | 751 | 5 |
| Put, Ref | 2.96 | 1.77 | 20.53 | 2,784 | 564 | 69 |
| Put, Strand | 1.75 | 1.26 | 19.67 | 2,038 | 538 | 2 |

For each budget B compute `sum(max(0, latency − B)) / calls`.
This counts the cost of missing a budget as well as the number of
misses. The [per-process excess](saturation-budgets.csv) includes
four thresholds. At 1 ms, excess fell from 968 to 948 ns per load
and 866 to 661 ns per put. At 10 ms it **rose** from 277 to 306 ns
per load while falling from 302 to 238 ns per put. A service with
a 10 ms load objective can lose despite fewer stalls over 30 ms.

Median load time was 192.6 → 190.9 ns/op at 638 → 658 CPU ns/op.
Median put time was 176.9 → 150.7 ns/op at 509 → 460 CPU ns/op.
Median sampled peak occupancy rose by about 500 mappings on each
stream. The configured limit was 65,536. All final drains restored
the bound. The [transition windows](handover.md#latency-during-the-transition)
also expose long waits during a burst of concurrent loads. The
[earlier controls](expiration.md#when-capacity-becomes-available)
separate waiting for already available space from policy, timer and
GC work.

## Four cohorts expire in turn

Use the [cohort workload](expiration.md#charge-the-work-of-preserving-the-next-cohort)
with 14 rounds, six warmups and three fresh processes per cell.
Time all 262,144 writes per round and include the final cleanup in
wall time. Report medians of the process medians. Unlike the
continuous test, the percentiles describe a typical round. Each
engine checks every resident and every expected live key. Oversized
bursts can force eviction of a live key before all due keys leave.
A missing live key costs a future miss. Returning an expired or
incorrect value fails the probe.

| Workers, workload | ns/call, Ref → Strand | p99 µs | p99.9 µs | p99.99 µs | Mean live keys missing |
| --- | ---: | ---: | ---: | ---: | ---: |
| 1, weighted TTL load | 349 → 377 | 0.88 → 1.46 | 12.94 → 2.02 | 37.08 → 4.71 | 0 → 0 |
| 1, weighted TTL put | 241 → 281 | 0.71 → 1.27 | 11.10 → 1.73 | 28.42 → 4.48 | 0 → 0 |
| 1, weighted variable load | 409 → 478 | 0.92 → 2.06 | 17.25 → 2.58 | 24.50 → 4.79 | 0 → 0 |
| 1, weighted variable put | 315 → 326 | 0.79 → 1.38 | 13.92 → 1.86 | 15.94 → 5.19 | 0 → 0 |
| 10, weighted TTL load | 296 → 285 | 1.63 → 1.75 | 219 → 189 | 3,401 → 3,335 | 2,179 → 0 |
| 10, weighted TTL put | 256 → 247 | 1.21 → 1.33 | 174 → 123 | 3,186 → 3,276 | 1,764 → 0 |
| 10, weighted variable load | 308 → 336 | 1.42 → 1.73 | 323 → 255 | 3,242 → 3,981 | 25,904 → 0 |
| 10, weighted variable put | 264 → 283 | 1.08 → 1.29 | 310 → 141 | 2,950 → 3,731 | 31,849 → 0 |

With one writer, shorter maintenance slices move work into more calls.
The largest increases in time per operation are **16.4%** on weighted TTL
put and **16.9%** on weighted variable load. With ten writers, the
owner spends more visits clearing due timers before choosing victims.
The candidate preserved the full live cohorts here. An occupied
stripe or a heavy insertion can still cause a loss. Counts above
1 ms rose across all four ten-writer workloads. For example, on
weighted TTL load, 3,080 → 3,692 of 6,291,456 calls exceeded 1 ms.

Default Caffeine took 251 and 253 ns/call on the one-writer TTL
and variable load workloads at 559 and 557 CPU ns/call. Strand took
402 and 550 CPU ns/call. Caffeine averaged 2,289 and 436 missing live
keys respectively. At ten writers, Caffeine's p99.9 was 5.73 and
5.25 µs with 4,208 and 2,274 missing keys. These measurements
describe different retention and scheduling costs.

## Requests on a fixed schedule

Repeat the [scheduled workload](latency.md#scheduled-requests)
with Ref, Strand and Caffeine. Each cell has four independent
processes with four warmups and eight measured windows of 327,680
requests per process. The [window records](candidate-arrival-windows.csv)
include all 10,485,760 measured arrivals per cell. Each worker
receives 64 requests at a time. Dispatch has 5,120 observations
per window. Call, queue and total use the full request count.
Queue time includes key construction. The end-to-end clock starts
at scheduled arrival.

Each row gives **Ref / Strand / Caffeine**. Means weight all requests
equally. Thresholds are percentages of all arrivals.

| Weighted TTL, arrivals/s | Mean total µs | Total >1 ms, % | Total >10 ms, % |
| --- | ---: | ---: | ---: |
| 1M put | 110 / 35 / 83 | 1.36 / 0.19 / 1.36 | 0.204 / 0.001 / 0.079 |
| 1M load | 266 / 78 / 72 | 2.78 / 0.87 / 1.16 | 0.763 / 0.065 / 0.002 |
| 3M put | 503 / 931 / 2,211 | 7.47 / 8.68 / 27.60 | 1.36 / 3.20 / 7.66 |
| 3M load | 945 / 1,064 / 18,406 | 14.74 / 11.63 / 85.14 | 2.97 / 3.91 / 56.63 |

At 1M/s every Strand process recorded fewer totals over 10 ms than
every Ref process for the same operation. At 3M/s the distributions
overlap. For puts the slowest four windows contributed 75.8% of
Strand's 335,369 totals over 10 ms. One window alone contributed
157,371. It recorded 22.1 ms of GC pauses and a 24.7 ms maximum
dispatch delay. The 3M load results also include 46,972 late requests
in a window with no measured GC pause.

At 3M/s the cache call itself averaged 1.41 → 1.22 µs for loads.
Only 55 calls on Strand took longer than 10 ms, yet 409,753 requests
had already spent that long waiting to call the cache. Several workers
and subsequent batches can be delayed by a single stall. Counts for
call and queue may overlap. These aggregate samples cannot establish
which individual stalls were caused by GC, scheduling or maintenance.
The larger 10 ms exposure at 3M/s remains a regression risk.

The [pooled ranks](candidate-arrivals.csv) use the same arrivals.
Each window retains `ceil(32 × n / 1,000) + 1` slowest observations
per stage, enough to reconstruct the global p99.9 even if every
slow request came from one window. The replay checks the window
percentiles and threshold counts before combining the retained
samples. Values below are end-to-end **ms**, Ref / Strand / Caffeine.

| Offered rate and operation | p99.9 | p99.99 |
| --- | ---: | ---: |
| 1M put | 11.33 / 3.40 / 8.96 | 13.79 / 8.67 / 15.98 |
| 1M load | 30.26 / 9.59 / 5.09 | 38.68 / 11.40 / 8.34 |
| 3M put | 15.23 / 37.64 / 31.70 | 18.25 / 42.27 / 37.40 |
| 3M load | 20.81 / 30.27 / 84.19 | 36.21 / 45.31 / 92.37 |

On this host an improvement at 1M/s gives no assurance about
3M/s. At the higher rate, even the direction relative to Caffeine
depends on which operation the service performs.

## Secondary checks with the same synchronized cohorts

The [full cohort matrix](candidate-cohorts.csv) also contains
Waves8 (.NET 8.0.34 Server GC) and WavesW (.NET 10.0.16 Workstation
GC). Values are Ref → Strand. Both checks use the same 16 waves
and 14 rounds. The last column is a typical round's p99.99 in µs.

| GC and workload | Writers | ns/call | p99.9 µs | p99.99 µs |
| --- | ---: | ---: | ---: | ---: |
| 8 Server, weighted TTL load | 1 | 416 → 476 | 16.67 → 2.31 | 40.33 → 6.08 |
| 8 Server, weighted variable load | 1 | 545 → 557 | 25.17 → 3.06 | 32.11 → 6.31 |
| 8 Server, weighted TTL load | 10 | 320 → 345 | 256 → 500 | 3,606 → 3,958 |
| 8 Server, weighted variable put | 10 | 289 → 334 | 365 → 218 | 3,080 → 4,526 |
| 10 Workstation, weighted TTL load | 1 | 575 → 615 | 11.96 → 2.06 | 33.08 → 7.33 |
| 10 Workstation, weighted variable load | 1 | 679 → 684 | 16.50 → 2.13 | 23.35 → 6.83 |
| 10 Workstation, weighted TTL load | 10 | 596 → 617 | 366 → 518 | 9,326 → 9,093 |
| 10 Workstation, weighted variable put | 10 | 486 → 509 | 389 → 275 | 7,117 → 8,825 |

Strand lost no live keys in these measured rounds. At ten writers
Ref lost an average of 2,507 and 2,455 on the respective TTL
workloads, and 34,757 and 32,957 on the two variable workloads.
The reserve for due work protects live keys at a cost. The
ten-writer TTL p99.9 reduction on .NET 10 Server GC reversed on
both secondary runtimes.
