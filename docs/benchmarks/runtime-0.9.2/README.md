# Loading and eviction in 0.9.2

[Validation and regressions](release.md) · [HTTP traffic](traffic.md) · [Design experiments](controls.md) · [Reproduction](method.md) · [0.9.5 priorities](next.md)

With ten writers, 0.9.2 took less time than Caffeine in
**24 of 24** [write streams](#writes-and-fresh-loads). It also took over 10%
longer than 0.9.1 in 4 put streams. With a single writer the
six fresh loads took **1.61–1.85×** as long as Caffeine. The
[executor comparison](#how-much-of-a-synchronous-load-runs-on-the-caller)
separates maintenance on the caller from work that can overlap.

[Ten-writer load latency](#long-stalls-during-replacement) improved at
p99.9 for 4 of 4 profiles.
With weight and TTL the results for **0.9.1 / 0.9.2 / Caffeine** were
**79.00 / 6.21 / 5.08 µs** at p99.9 and **2.83 / 3.26 / 5.05 ms**
at p99.99. A caller that takes over eviction can process multiple batches.

With one pending key and a token per worker, joining took
**375 / 30 ns** on 0.9.1 / 0.9.2.
With eight callers the [live heap](#retained-memory) went from
**1,921 to 716 bytes** per pending key.
[Variable expiry](#renewing-live-entries) retained 30.0%
less per resident. The [wide cyclic trace](#which-keys-survive)
at 8,192 needed **21.4% fewer loads**.

## Coverage

One ten-core M1 Pro with 16 GiB, macOS 27.3.1 arm64, .NET 10.0.16
Server GC and Caffeine 3.3.1 on Zulu 25.0.5.1. Java used its default
executor unless marked direct. See [assembly identities](release.md)
and the [measurement rules](method.md). The matrix covers 1,530 processes.
We ran the candidate throughout and repeated the 0.9.1 and Java
controls for all write streams and individual writer latencies.
We reused 690 archived control runs for the other families after
verifying driver and library identities. Follow-ups are separate.

Columns headed **lower** and **higher** count cases where 0.9.2 took
over 10% less or more elapsed time than the named baseline. Repeated
means at least two processes per version. The last column counts
cases that took more than 1.5 times as long as Caffeine. These are
descriptive counts. The tests overlap and include different units,
operator semantics and workloads. A threshold crossing alone cannot
establish a regression.

| Family                  | Cases | Repeated | Lower vs 0.9.1 | Higher | With Java | Lower vs Java | Higher | Over 1.5× |
| ----------------------- | ----: | -------: | -------------: | -----: | --------: | ------------: | -----: | --------: |
| Write streams           |    48 |       48 |             11 |      4 |        48 |            24 |     13 |         6 |
| Resident updates        |    25 |       25 |             19 |      0 |        25 |             2 |     21 |        11 |
| Joins and fan-out       |    17 |       17 |             15 |      0 |         4 |             3 |      1 |         1 |
| Feature cycles          |    37 |       13 |             12 |      0 |        37 |            18 |     15 |        11 |
| Load phases             |    29 |       29 |             21 |      1 |        24 |             0 |     18 |         5 |
| Clear and growth        |     9 |        9 |              9 |      0 |         9 |             6 |      2 |         0 |
| Individual writer calls |     7 |        7 |              1 |      0 |         7 |             7 |      0 |         0 |
| Replay and hits         |    38 |       38 |              4 |      1 |        28 |             9 |     13 |        10 |
| All                     |   210 |      186 |             92 |      6 |       182 |            69 |     83 |        44 |

Secondary checks covered 17 cases on .NET 8.0.34 Server GC and 19 on
.NET 10 Workstation GC. Respectively, 7 and 10 took over 10% less time
than 0.9.1, while 0 and 0 took over 10% more. Twelve .NET 8 cases used
one process per version. See [independent controls](release.md#read-regressions)
and the [paired regression suite](release.md#server-gc-regression).
All sections below use .NET 10 Server GC unless otherwise noted.

## Retained memory

An empty size cache with a limit of 65,536 went from 30,177 to 2,985
bytes per cache. With statistics enabled it went from 39,857 to 3,017
bytes before the first event. [Small caches](memory.csv) at a limit of
64 went from 435 to 214 bytes per resident when full.

For 65,536 keys, each row gives **live bytes per key** in an async
cache with statistics, after forced collections. The last column
shows the candidate after every load has returned and the caller
references have been dropped. The keys, values and backend gates
were allocated before the baseline.

| State           |   0.9.1 | 0.9.2 | Caffeine | Change | 0.9.2 ready |
| --------------- | ------: | ----: | -------: | -----: | ----------: |
| Plain           |   136.6 | 124.3 |    112.2 |  −9.1% |       124.3 |
| Weighted + TTL  |   186.6 | 174.3 |    128.2 |  −6.6% |       174.3 |
| TTL + TTI       |   188.6 | 176.3 |    136.2 |  −6.6% |       176.3 |
| Variable expiry |   280.7 | 196.6 |    128.2 | −30.0% |       196.6 |
| Exposed task    |   208.7 | 196.4 |    112.2 |  −5.9% |       196.4 |
| Completed load  |   136.7 | 124.4 |    112.1 |  −9.0% |       124.4 |
| Pending load    |   512.7 | 492.4 |    184.1 |  −4.0% |       212.5 |
| Cancellable     |   696.7 | 620.4 |    248.2 | −10.9% |       220.5 |
| Eight callers   | 1,920.7 | 716.4 |    632.0 | −62.7% |       292.5 |

Caffeine's synchronous size cache retained 80.2 B per key.
The async comparison includes future storage. The cancellable trial
uses a single shared token. Eight callers use one plain wait and
seven waits on that token. Java gives these seven calls separate
copies of the future. The [heap samples](memory.csv) include task
access, allocations and what remained with the cache still reachable
after clearing and disposal.

After a scan, the [limit reduction](reduction.csv) took the cache
from 262,144 entries to 8,192. Sparse TTL first invalidated the
excess entries. All figures below are live MiB. The three middle
columns give memory after reducing the limit and settling eviction.
The final two show the candidate after individual invalidations
and then after `Clear`.

| Cache          | 0.9.2 before | 0.9.1 | 0.9.2 | Caffeine | Empty | Cleared |
| -------------- | -----------: | ----: | ----: | -------: | ----: | ------: |
| Size           |        31.02 |  6.92 |  2.98 |     8.51 |  2.16 |    0.02 |
| Weighted + TTL |        43.52 |  9.73 |  3.39 |    12.70 |  2.26 |    0.02 |
| Variable       |        49.09 |  8.05 |  3.51 |     8.64 |  2.13 |    0.08 |
| Sparse TTL     |         8.65 |  9.73 |  3.32 |     8.63 |  2.19 |    0.08 |

## Async loading and single-flight

At a limit of 8,192, each line measures **ns and allocated bytes per
loaded key**, including the return to all callers. A prebuilt task
excludes its construction cost. The completed case includes it. For
pending tasks the loader returns a gate that opens after all callers
join. Listener cases wait for every notification.

| Profile                 |   0.9.1 | 0.9.2 | Caffeine | Time change |          .NET B |
| ----------------------- | ------: | ----: | -------: | ----------: | --------------: |
| Sync                    |   215.2 | 209.7 |    126.2 |       −2.6% |    200.0 → 90.6 |
| Prebuilt task           |   322.6 | 218.0 |    198.9 |      −32.4% |    432.0 → 90.6 |
| Completed task          |   325.9 | 221.5 |    211.1 |      −32.0% |   504.0 → 162.6 |
| Pending task            |   443.5 | 389.6 |    355.1 |      −12.1% |   656.0 → 439.0 |
| Pending with token      |   888.1 | 402.0 |    330.2 |      −54.7% |   792.0 → 487.1 |
| Eight callers           |   758.0 | 573.0 |    470.9 |      −24.4% |   656.0 → 438.9 |
| Eight with token        | 4,279.0 | 754.5 |    750.3 |      −82.4% | 1,920.0 → 487.0 |
| Completed, weight + TTL |   414.3 | 338.6 |    237.8 |      −18.3% |   544.0 → 204.9 |
| Pending, weight + TTL   |   530.8 | 473.9 |    370.6 |      −10.7% |   696.0 → 479.9 |
| Completed, eviction     |   423.7 | 316.3 |    188.3 |      −25.4% |   600.0 → 302.2 |
| Completed, removal      |   436.9 | 490.5 |    281.5 |      +12.3% |   504.1 → 164.8 |

In the token cases .NET callers share one cancellable token. Java
returns a separate copy of the future to each caller. Compare plain
waits across runtimes first. When the backend schedules continuations
on the pool, the single pending request took 3,588.6 / 2,908.2
ns and eight callers took 4,978.5 / 2,190.9 ns per key in 0.9.1
and 0.9.2 respectively. [More load profiles](operations.csv) include
ambient context, disabled statistics and a capacity of 65,536.

### Contended waits

Ten threads joined a pending key. The TTL cases used 64 pending keys.
Cells show **0.9.1 / 0.9.2**, with Caffeine last where applicable.
The timer for joins excludes backend completion. The last column
measures delivery for a whole batch of 327,680 uncancellable or
81,920 cancellable waits. Values are medians of window statistics.

| Source            |                 ns/join |     CPU ns/join |       p99.9 µs |  Delivery ms |
| ----------------- | ----------------------: | --------------: | -------------: | -----------: |
| Free              | 192.82 / 17.35 / 118.86 |   753.0 / 110.2 |  361.23 / 0.77 |  0.91 / 0.86 |
| Free, 64 keys     |  67.11 / 23.37 / 118.62 |   587.2 / 169.0 |    5.23 / 1.38 |  0.99 / 0.90 |
| Token per worker  |      375.43 / 30.41 / — | 1,900.2 / 209.5 |  320.69 / 1.17 | 39.63 / 0.23 |
| One token for all |     376.69 / 218.89 / — | 1,549.0 / 473.0 |  242.54 / 6.08 | 34.54 / 0.23 |
| Token per request |      377.48 / 45.61 / — | 1,934.6 / 316.7 |  513.98 / 4.94 | 27.94 / 2.11 |
| Per worker, TTL   |      132.09 / 45.60 / — | 1,042.6 / 327.9 |    9.17 / 2.17 |  8.11 / 0.43 |
| Shared, TTL       |     317.31 / 317.50 / — | 1,419.3 / 359.7 | 11.17 / 663.62 | 19.70 / 1.55 |
| Per request, TTL  |      141.68 / 56.69 / — | 1,070.9 / 404.0 |   91.02 / 5.27 |  8.11 / 2.51 |

With TTL and one source shared across the ten workers, the change
in time per join was +0.1%. Median time for registration and delivery
combined went from 44.72 to 27.73 ms per window.
A [second test](release.md#repeatability-of-stalls-and-renewals) also
found shorter batch times and a larger p99.9 for registration.
The p99.99 for individual joins went from 3,137 to 3,764 µs.

[One source](controls.md#can-cancellation-alone-cause-long-waits) can
still serialise registrations across different keys.

The [delivery test](fanout.csv) starts an unrelated writer as the
first continuation posts. With 4,096 distinct tokens on the same key
stripe the writer's median put time went from 770.30 to 3.20
µs. Median delivery time went from 2,510.7 to 2,457.9 µs.
[Other contention profiles](latency.csv) time growth, joins and
fan-out with pool continuations and include measured maxima.

### Batches of concurrent misses

[FanBurst](FanBurst.cs) measures workers × keys per batch × callers
per key. Cells show **0.9.1 / 0.9.2** per key. Pool rows queue the
backend continuation. Workers use one token each or a separate token
per caller position. Percentiles start just before backend completion
and include the wait until the worker sees every result for that key.
Timing and CPU also include setting up the waits.

| Batch                     |            ns |        CPU ns |             B |          p99 µs |          p99.9 µs |
| ------------------------- | ------------: | ------------: | ------------: | --------------: | ----------------: |
| 1 × 1 × 8                 |   4,475 / 838 |  24,081 / 840 |   1,960 / 528 |     5.92 / 0.38 |      11.54 / 0.50 |
| 8 × 4 × 4                 |   1,007 / 484 | 8,008 / 2,275 |   1,328 / 536 |  64.29 / 165.73 | 1,089.64 / 310.10 |
| 8 × 4 × 4, pool           | 1,185 / 1,145 | 7,215 / 4,655 |   1,328 / 588 | 104.64 / 370.73 | 1,531.91 / 617.25 |
| 8 × 4 × 4, pool, separate |   1,296 / 819 | 8,084 / 5,802 | 1,328 / 1,026 | 165.60 / 181.71 | 2,167.57 / 323.58 |
| 8 × 8 × 8, pool, separate |   1,148 / 824 | 9,975 / 6,800 | 1,960 / 1,626 | 144.23 / 214.40 | 1,026.12 / 469.14 |

For the largest batch with pool continuations, the changes were
−31.8% in CPU time, +48.7% at p99 and −54.3% at p99.9.
A [longer comparison](release.md#fan-out-latency) repeats the two
batches with separate tokens and counts registration time as well.

## Writes and fresh loads

At 65,536 residents, 0.9.2 took less time than Caffeine in
24 of 24 ten-worker streams and 8 of 24 single-worker streams.
The six fresh load cases with one worker took 1.61–1.85 times
as long as Caffeine. Changes against 0.9.1 ranged from
-10.2% to +4.0%.

Selected medians in ns/op, including final cleanup. **Recent** adds
seven reads from the same worker's last 32 keys. **Shared** adds seven
reads from a hot set of 8,192 keys. Each addition and each lookup
counts as one operation. Shared hit rates rounded to 100% and recent
hit rates reached at least 99.70% across the three engines. Keys and values
were allocated before timing.

| Stream                    | Workers |  0.9.1 |  0.9.2 | Caffeine | Time change |     .NET B/op |
| ------------------------- | ------: | -----: | -----: | -------: | ----------: | ------------: |
| Size put                  |       1 | 130.01 | 120.45 |   105.66 |       −7.4% |   112.0 → 4.2 |
| Size load                 |       1 | 216.29 | 210.85 |   129.07 |       −2.5% |  184.0 → 76.2 |
| Weighted load             |       1 | 224.01 | 215.53 |   132.45 |       −3.8% |  184.0 → 73.4 |
| TTL load                  |       1 | 252.74 | 226.86 |   135.74 |      −10.2% |  224.0 → 78.5 |
| TTI load                  |       1 | 253.72 | 234.12 |   143.52 |       −7.7% |  224.0 → 79.2 |
| Weight + TTL load         |       1 | 263.98 | 237.13 |   146.99 |      −10.2% |  224.0 → 73.8 |
| Eviction listener load    |       1 | 242.64 | 252.23 |   136.09 |       +4.0% |  184.0 → 76.2 |
| Weighted put, recent      |       1 |  33.83 |  36.01 |    32.22 |       +6.4% |   14.0 → 13.0 |
| Weighted put, shared      |      10 |  21.79 |  19.64 |    22.34 |       −9.9% |   14.0 → 13.0 |
| Size put                  |      10 |  85.90 |  96.76 |   114.84 |      +12.6% | 112.0 → 104.0 |
| Weighted put              |      10 |  87.81 |  95.87 |   126.32 |       +9.2% | 112.0 → 104.0 |
| TTL put                   |      10 |  97.86 | 118.10 |   136.81 |      +20.7% | 152.0 → 144.0 |
| TTI put                   |      10 |  96.38 | 120.83 |   131.80 |      +25.4% | 152.0 → 144.0 |
| Size load                 |      10 | 108.09 | 105.76 |   131.82 |       −2.2% | 184.0 → 176.0 |
| Weighted load             |      10 | 124.61 | 107.30 |   147.46 |      −13.9% | 184.0 → 176.0 |
| Weight + TTL load         |      10 | 155.59 | 115.93 |   154.16 |      −25.5% | 224.0 → 216.0 |
| Weight + TTL put          |      10 |  97.04 | 109.41 |   140.39 |      +12.8% | 152.0 → 144.0 |
| Weight + TTL put, shared  |      10 |  30.53 |  31.73 |    53.05 |       +4.0% |   19.0 → 18.0 |
| Weight + TTL load, shared |      10 |  38.29 |  31.19 |    65.77 |      −18.5% |   28.0 → 27.0 |

The single writer can reuse retired entries during cold turnover.
Window hits turn off this allocation strategy for the next interval.
Stripes that buffer concurrent writes stop recycling. The [heap pressure control](controls.md#memory-pressure-during-single-writer-turnover)
shows why this distinction matters for GC and long stalls.

Across [48 streams](timing.csv), 4 took at least 10% longer
than 0.9.1. The [paired comparisons](release.md#matched-write-controls)
also track CPU and journal pressure. The comparison against Caffeine uses its default
executor. The [maintenance experiments](controls.md#fresh-loads-and-backpressure)
explain why moving work to another thread can raise CPU and tail
latency. The synchronous load also preserves cross-thread recursion
detection, which [cost 72 B per miss](../weighted-0.9/controls.md#fresh-loads-and-variable-deadlines)
in an earlier isolated comparison.

### How much of a synchronous load runs on the caller?

These are ns per fresh load, including the final cleanup. Caffeine's
default executor can overlap eviction with loading the next keys.
The [direct executor](release/single-direct.csv) runs maintenance
on the caller. The last two columns divide 0.9.2 elapsed time by
the respective Caffeine result. The main comparison uses the default.

| One writer        | 0.9.1 | 0.9.2 | Default | Direct | vs default | vs direct |
| ----------------- | ----: | ----: | ------: | -----: | ---------: | --------: |
| Size              | 216.3 | 210.8 |   129.1 |  224.9 |      1.63× |     0.94× |
| Weight            | 224.0 | 215.5 |   132.5 |  227.5 |      1.63× |     0.95× |
| TTL               | 252.7 | 226.9 |   135.7 |  269.0 |      1.67× |     0.84× |
| TTI               | 253.7 | 234.1 |   143.5 |  259.9 |      1.63× |     0.90× |
| Weight + TTL      | 264.0 | 237.1 |   147.0 |  289.9 |      1.61× |     0.82× |
| Eviction listener | 242.6 | 252.2 |   136.1 |  229.4 |      1.85× |     1.10× |

We reuse three direct processes per workload from the previous block.
The runner, JAR, counts and outputs were checked by hash or value. Substitute "caffeine-direct"
for "caffeine" in the JVM stream command. Scheduling can change the
amount and timing of maintenance. The difference between these
columns cannot be subtracted as a fixed executor cost. See the
[single-writer experiments](controls.md#what-a-synchronous-miss-has-to-pay-for)
for the cost of keeping recursive-load checks and statistics.

## Long stalls during replacement

Three processes contributed 12,582,912 individual fresh loads per
profile and engine. These runs time each request. The stream tests
above time entire batches. Each cell uses the order **0.9.1 / 0.9.2 / Caffeine**. CPU includes all threads. The percentiles use pooled
samples across all three processes.

| Profile          |       CPU ns/load |            p99.9 µs |                      p99.99 µs |             Over 1 ms |
| ---------------- | ----------------: | ------------------: | -----------------------------: | --------------------: |
| Single size      |   347 / 330 / 872 |  1.79 / 1.96 / 1.46 |             3.71 / 5.58 / 4.88 |            6 / 4 / 19 |
| Single weighted  |   370 / 339 / 825 |  1.29 / 1.67 / 1.42 |             3.21 / 3.50 / 4.42 |            5 / 6 / 22 |
| Single listener  |   377 / 374 / 960 |  1.88 / 2.00 / 1.50 |             4.17 / 4.58 / 6.25 |            9 / 0 / 20 |
| Ten size         | 666 / 580 / 1,466 | 58.50 / 2.79 / 3.83 | 2,265.62 / 2,068.88 / 2,091.21 | 1,875 / 1,919 / 1,473 |
| Ten weighted     | 659 / 647 / 1,087 | 57.17 / 6.00 / 3.38 | 2,326.04 / 2,678.17 / 3,972.29 | 1,751 / 2,331 / 2,048 |
| Ten weight + TTL | 754 / 697 / 1,567 | 79.00 / 6.21 / 5.08 | 2,827.96 / 3,264.79 / 5,052.12 | 1,714 / 2,606 / 2,579 |
| Ten listener     | 786 / 645 / 1,201 | 78.88 / 3.04 / 3.79 | 3,618.71 / 2,057.58 / 4,233.33 | 2,842 / 1,761 / 2,842 |

For weighted TTL the median window p99 was 1.30 / 1.35 / 2.92 µs.
In the same order, **45,182 / 11,734 / 6,225** calls exceeded 10 µs and
**552 / 457 / 545** exceeded 10 ms. At this sample size p99.9
covers about 12,583 calls. Concentrating replay on fewer callers
can move p99.9 sharply while p99.99 rises.

[All writer tails](writer.csv) include calls above 2, 5 and 10 ms,
observed peak occupancy and Caffeine direct-executor controls.
[Traces from the design experiments](controls.md#how-much-of-a-slow-load-is-a-gc-pause)
separate waits for the policy lock from GC pauses.

### Stalls beyond p99.9

In both tables below the order is **0.9.1 / `eb5461a` / 0.9.2 /
Caffeine**. The second build predates the change to journal grants.
The [put comparison](release/put-summary.csv) rotates four processes
per engine through every position. Each profile contributes
16,777,216 timed calls per engine.

| Ten writers, put |                     p99.9 µs |                 p99.99 ms |                     Over 1 ms |            Over 10 ms |
| ---------------- | ---------------------------: | ------------------------: | ----------------------------: | --------------------: |
| Size             |  44.00 / 44.83 / 4.46 / 6.92 | 1.95 / 2.37 / 1.54 / 3.46 | 2,145 / 2,362 / 2,458 / 2,736 | 351 / 395 / 434 / 499 |
| Weight           | 48.67 / 44.29 / 10.42 / 9.12 | 2.69 / 1.83 / 1.66 / 5.21 | 2,728 / 2,146 / 2,546 / 3,680 | 351 / 387 / 425 / 546 |
| Weight + TTL     |  58.75 / 44.67 / 3.04 / 2.50 | 3.14 / 1.09 / 1.61 / 4.27 | 4,024 / 1,722 / 2,571 / 2,729 | 240 / 390 / 487 / 678 |
| Listener         |  48.00 / 46.62 / 4.04 / 3.75 | 1.47 / 1.75 / 1.84 / 4.21 | 1,870 / 2,030 / 2,199 / 3,031 | 435 / 457 / 418 / 592 |

Against 0.9.1, 4 of the four profiles improved at p99.9
and 3 improved at p99.99. With weight and TTL, the number of puts
taking more than 10 ms went from 240 to 487. On Caffeine,
p99.9 was 2.50 µs with 678 calls over 10 ms.
A separate single-writer weighted TTL **load** control measured
1.88 / 2.00 / 2.12 / 1.62 µs at p99.9 and
4.75 / 4.62 / 5.29 / 5.83 µs at p99.99.

This [breakdown](release/writer-risk.csv) averages the slowest
one call in a thousand. Use the call counts above for puts and
12,582,912 for loads. The earlier build's load samples came from
its own qualification run.

| Ten writers        |      Mean of slowest 0.1%, µs |      Calls over 10 ms |
| ------------------ | ----------------------------: | --------------------: |
| 10-plain-load      |       977 / 964 / 1,009 / 968 | 323 / 346 / 371 / 283 |
| 10-weight-load     |   1,042 / 954 / 1,196 / 1,305 | 393 / 376 / 414 / 526 |
| 10-weight-ttl-load |   1,280 / 993 / 1,337 / 1,603 | 552 / 396 / 457 / 545 |
| 10-listener-load   | 1,317 / 1,085 / 1,028 / 1,362 | 352 / 416 / 299 / 380 |
| 10-plain-put       |       835 / 910 / 923 / 1,069 | 351 / 395 / 434 / 499 |
| 10-weight-put      |       922 / 853 / 948 / 1,400 | 351 / 387 / 425 / 546 |
| 10-weight-ttl-put  |     1,057 / 801 / 979 / 1,330 | 240 / 390 / 487 / 678 |
| 10-listener-put    |       852 / 937 / 955 / 1,202 | 435 / 457 / 418 / 592 |

## Filling and clearing a cache

The [growth test](GrowthStress.cs) fills an empty weighted cache to
its limit. Timing includes a lookup every 32 puts and the final cleanup.
Individual latencies measure the put only. Each cell shows **0.9.1 /
0.9.2 / Caffeine**. The last column is the single slowest measured put.

| Workers | Entries |                ns/key |             p99 µs |             p99.99 ms |                Max ms |
| ------- | ------: | --------------------: | -----------------: | --------------------: | --------------------: |
| 1       | 262,144 | 231.7 / 185.7 / 230.0 | 0.50 / 0.50 / 0.54 | 0.003 / 0.004 / 0.009 |   12.91 / 3.54 / 7.28 |
| 4       | 524,288 | 193.0 / 136.1 / 201.3 | 0.79 / 0.81 / 0.96 | 0.307 / 0.365 / 0.098 | 31.73 / 14.21 / 11.12 |
| 10      | 262,144 | 185.3 / 128.3 / 222.5 | 0.92 / 0.88 / 8.53 | 4.003 / 2.251 / 2.812 | 25.86 / 19.15 / 18.81 |

The four-worker fill changed p99 by +2.5% and p99.99
by +18.5%. With ten workers, time per key changed
by −30.8%, with −14.4% in CPU time.

The [incremental transfer
experiment](controls.md#where-to-move-the-directory) shifted work
onto other calls and increased CPU.

At 262,144 entries, clearing a weighted cache took
58.41 / 38.01 / 41.64 ns per key.
The calling thread allocated
2,098,280 / 1,192 / 19,923,040 bytes per **call**.
With TTL at 4,096 entries, clearing took
98.94 / 88.08 / 68.12 ns per key.
[Clears](operations.csv) exclude refills and later maintenance.
[Growth](latency.csv) reports arrival through cleanup separately
from the individual put latencies.

## Feature costs

These [scenarios](../../../tools/LoadingCache.ScenarioProbe/README.md)
use 1,024 residents. Each number covers a **whole cycle** in ns
or allocated bytes. These eleven cases use three processes per
engine. [All feature samples](timing.csv) include single-process
checks. The listener streams above match the number of callbacks
more closely than the listener scenarios.

| Profile              |   0.9.1 |   0.9.2 | Caffeine | Time change |            .NET B |
| -------------------- | ------: | ------: | -------: | ----------: | ----------------: |
| Variable             |   489.2 |   350.3 |    239.5 |      −28.4% |     256.0 → 160.1 |
| Variable update      |   506.0 |   347.5 |    225.9 |      −31.3% |     256.0 → 160.1 |
| Variable put         |   260.9 |   220.0 |    140.6 |      −15.7% |     256.0 → 160.1 |
| Weighted churn       |   176.1 |   176.9 |    104.8 |       +0.5% |      104.9 → 92.7 |
| TTL                  |   277.3 |   253.1 |    149.9 |       −8.7% |     152.0 → 144.0 |
| Completed async miss |   314.4 |   232.1 |    288.1 |      −26.2% |     536.0 → 352.1 |
| Pending async miss   |   393.4 |   364.9 |    406.5 |       −7.2% |     688.0 → 552.1 |
| Four callers         |   557.9 |   443.6 |    593.1 |      −20.5% |     712.0 → 576.1 |
| Sync bulk            | 1,988.2 | 2,007.4 |  3,006.4 |       +1.0% | 4,976.0 → 4,984.1 |
| Async bulk           | 2,098.9 | 2,055.9 |  5,337.3 |       −2.0% | 5,128.0 → 5,136.1 |
| Automatic refresh    | 3,968.3 | 3,718.7 |  7,900.3 |       −6.3% |     816.0 → 520.0 |

## Renewing live entries

At 65,536 residents, the first six rows use variable expiration.
The last four replace values in a weighted async cache with and
without fixed expiry. Times are
ns per operation with allocation on .NET. System clocks apply
unless marked otherwise. Duration changes alternate between
ten and twenty seconds. The duration-only operation updates a
single mapping.

| Profile                    | 0.9.1 | 0.9.2 | Caffeine | Time change |      .NET B |
| -------------------------- | ----: | ----: | -------: | ----------: | ----------: |
| Renew value                | 113.3 |  99.3 |     50.0 |      −12.4% |   0.0 → 0.0 |
| Change value and duration  | 120.3 |  96.7 |     63.1 |      −19.6% |   0.0 → 0.0 |
| Put with explicit duration | 179.2 |  68.7 |     61.9 |      −61.7% | 256.0 → 0.0 |
| Change duration only       |  52.8 |  34.2 |     41.9 |      −35.2% |   0.0 → 0.0 |
| Read and change duration   | 106.0 |  96.1 |     35.4 |       −9.3% |   0.0 → 0.0 |
| Read, test clock +2 s      |  76.5 |  56.7 |     32.6 |      −25.9% |   0.0 → 0.0 |
| Untimed replacement        |  45.8 |  46.9 |     41.0 |       +2.4% |   0.0 → 0.0 |
| TTL replacement            | 133.5 |  78.7 |     49.9 |      −41.0% |  80.0 → 0.0 |
| TTI replacement            | 133.6 |  77.3 |     49.0 |      −42.2% |  80.0 → 0.0 |
| TTL + TTI replacement      | 132.4 |  81.7 |     58.5 |      −38.3% |  80.0 → 0.0 |

The two-second clock step matters. In [a one-key control](controls.md#do-both-libraries-renew-on-every-hit)
Caffeine could skip small extensions. With the two-second step
both caches renewed on every sweep. With system clocks, all 65,536 Caffeine
entries in the median ordinary-read sample had deadlines earlier than
the last sweep's lower bound. The .NET samples had none. The
[resident probes](operations.csv) also include one-second sweeps
and alternating deadlines with a test clock.

## Shorter variable deadlines

We also [reduced deadlines on 16 consecutive sweeps](method.md#repeated-deadline-reductions)
of 65,536 keys, with statistics on. Each key moves from 128 to 64 seconds.
A worker owns its keys. Each ten-worker sweep starts at a barrier.
The [process medians](release/shortening.csv) include final cleanup.
The elapsed columns give ns/edit for **0.9.1 / 0.9.2 / Caffeine** on
the system clock. Allocation covers both .NET versions in B/edit.

| Workers | Edit            |                 Elapsed |    Allocation |
| ------: | --------------- | ----------------------: | ------------: |
|       1 | SetExpiresAfter |  112.97 / 51.46 / 44.65 |   0.00 / 0.00 |
|       1 | Explicit put    |  180.75 / 99.43 / 65.56 | 256.00 / 0.01 |
|       1 | Update callback | 286.08 / 125.85 / 66.30 |   0.00 / 0.01 |
|       1 | Read callback   | 257.96 / 123.97 / 36.82 |   0.00 / 0.01 |
|      10 | SetExpiresAfter |  80.27 / 22.03 / 158.74 |   0.02 / 0.02 |
|      10 | Explicit put    | 177.05 / 38.85 / 152.39 | 256.02 / 0.12 |
|      10 | Update callback | 117.82 / 45.62 / 141.78 |   0.12 / 0.12 |
|      10 | Read callback   |  107.37 / 39.85 / 62.95 |   0.10 / 0.12 |

An entry keeps its precise deadline. After two edits, bringing a
scheduled visit forward can cover later reductions down to half the
remaining life. Early cleanup takes the current duration again under
the entry lock. Prompt scheduling keeps the original timing. An
eligible explicit replacement also keeps the same mapping, clearing
its task view and advancing the publication revision.

A [separate run](release/lifetime.csv) charges all editing, early
visits, and draining to empty at the exact deadline. Each cell gives
**0.9.1 / before this change (`68b472b`) / 0.9.2** in ns per resident,
for the entire burst on .NET 10 Server GC with controlled time.

|         Edits |                SetExpiresAfter |                   Explicit put |
| ------------: | -----------------------------: | -----------------------------: |
|             1 |       196.16 / 193.54 / 190.41 |       265.19 / 282.81 / 277.32 |
|             2 |       302.24 / 301.65 / 298.36 |       443.77 / 485.36 / 478.37 |
|             3 |       411.99 / 414.29 / 442.75 |       607.45 / 659.99 / 698.81 |
|             4 |       510.89 / 522.41 / 477.84 |       786.98 / 843.70 / 764.66 |
|            16 | 1,827.58 / 1,809.97 / 1,068.06 | 2,954.99 / 3,200.57 / 1,507.90 |
| 3 + extension |       508.20 / 502.12 / 472.90 |     1,042.49 / 780.96 / 759.96 |

## Changing working sets

Each [weighted replay](../weighted-0.9/WeightedReplay.cs) makes
1,048,576 requests and adds a put on each miss. TTL runs advance
the clock one second per 65,536 requests. Every hit must be less
than four seconds old. Time per request includes barriers, thread
startup and one cleanup. The last column shows request hit rates
in the same order as the times.

| Trace        | Workers | 0.9.1 ns | 0.9.2 ns | Caffeine ns |                 Hit % |
| ------------ | ------: | -------: | -------: | ----------: | --------------------: |
| Zipf         |       1 |     66.3 |     64.0 |        30.1 | 89.87 / 89.87 / 88.95 |
| Zipf         |      10 |     40.4 |     36.7 |        35.8 | 89.78 / 89.77 / 89.00 |
| Zipf + TTL   |       1 |     88.3 |     88.6 |        33.8 | 85.26 / 85.26 / 85.26 |
| Zipf + TTL   |      10 |     58.0 |     55.9 |        39.1 | 85.26 / 85.26 / 85.26 |
| Promote      |       1 |     71.5 |     71.8 |        44.2 | 86.00 / 86.03 / 85.08 |
| Promote      |      10 |     49.1 |     48.7 |        47.1 | 85.26 / 84.26 / 84.75 |
| Phase        |      10 |     26.0 |     30.9 |        18.4 | 93.75 / 93.75 / 93.75 |
| Cycle        |      10 |     39.9 |     35.8 |        42.7 | 81.02 / 82.19 / 81.37 |
| Switch + TTL |      10 |    111.6 |    113.0 |       123.6 | 60.30 / 60.83 / 57.59 |
| Scan + TTL   |      10 |     91.3 |     88.2 |        95.1 | 62.94 / 62.94 / 62.16 |

Zipf with TTL took 2.62 times as long as Caffeine with one worker
and 1.43 times with ten, for nearly identical hit rates. For the
ten-worker phase trace without TTL, the change against 0.9.1 was
+19.1%. The [read controls](release.md#read-regressions)
repeat this comparison with two identical builds alongside each pair.

The cycle over 65,536 preloaded keys uses a size limit and has no
misses. It cost 20.89 / 22.16 ns
per hit with one reader in 0.9.1 and 0.9.2. With ten readers it
cost 4.15 / 2.65 ns. [Timing data](timing.csv)
separate these hits from replay with admission and eviction.

## Which keys survive

On the original seven inputs at n = 32,768, the median miss rate
on the mixed loop scan went from 39.10% to 38.99%.
On rotating hot keys it went from 16.25% to 16.30%.
A new run of the reference can differ from the
[0.9.1 report](../reuse-0.9.1/README.md#where-the-misses-went).
The caches choose their own internal seeds.

The broader test replayed 12 blocks per input, including cold fill.
There were 28, 18 and 14 inputs per trace at 1,024, 8,192 and
32,768 respectively. The three hit columns are **mean request hit
percentages**. The last columns show the relative change from 0.9.1
in misses and in the mean fraction of requested weight loaded.
Negative values save work. A weight may represent bytes, CPU cost
or a quota in a particular service.

| Trace and weights |      n | 0.9.1 | 0.9.2 | Caffeine |  Misses | Loaded weight |
| ----------------- | -----: | ----: | ----: | -------: | ------: | ------------: |
| loopScan mixed    | 32,768 | 60.66 | 60.57 |    53.65 |  +0.23% |        +1.10% |
| rotating mixed    | 32,768 | 83.68 | 83.65 |    53.37 |  +0.21% |        +0.21% |
| twoPass mixed     | 32,768 | 74.97 | 74.98 |    73.53 |  −0.06% |        +0.95% |
| loopScan wide     | 32,768 | 58.54 | 59.55 |    50.05 |  −2.44% |        +0.45% |
| cyclic wide       | 32,768 | 86.89 | 89.28 |    82.15 | −18.28% |        −4.22% |
| cyclic wide       |  1,024 | 77.60 | 85.38 |    84.46 | −34.71% |       −21.69% |
| rotating wide     |  1,024 | 70.92 | 69.17 |    70.80 |  +6.04% |        +6.32% |

Across [48 comparisons](admission.csv), 33 had fewer misses
and 23 loaded a smaller fraction of the requested weight.
6 saved at least 5% of misses. The largest increases were
6.04% in misses and 6.32% in loaded weight.
The [admission controls](controls.md#which-misses-matter) include
the setting that lost hits under frequent cleanup.

The median across the 48 mean occupancy readings was
100.18 / 100.17 / 108.34% of the budget in
0.9.1, 0.9.2 and Caffeine respectively. The highest samples reached
134.18 / 135.42 / 450.75%. Sampling includes pending
eviction. Each run reconciled loaded and evicted weight with actual
contents after cleanup and stayed within its settled limits.

### Repeatability

We compared the same 960 input and weight combinations across
[five builds](release/policy-history.csv). Each percentage is a relative
change against 0.9.1 in the fraction of requests missed or requested
weight loaded. The first two builds used separate 0.9.1 runs.
The last three reused the second reference. Internal sampling and
scheduling vary, so the results show which changes persisted.

In all five builds, 6 of 48 cases cut misses by more than 5%
and 4 cut them by more than 10%, including the wide cyclic
trace at all three capacities. 0 cases increased misses by more
than 1% in every build. The corresponding count for loaded weight
was 0. On the wide core trace at 1,024, that fraction increased
by 0.66–2.60% across the five builds.

The executor matters most for small caches. The table counts traces
where 0.9.2 served a larger share of requests or requested weight
than Caffeine, out of 16 traces per capacity. The [direct executor
runs at 1,024](release/quality-direct.csv) use the same 28 seeds
and the same Java binary as the earlier comparison. Both Java modes
at 8,192 are in the [full matrix](admission.csv).

| Size   | Requests vs default | Weight vs default | Requests vs direct | Weight vs direct |
| ------ | ------------------: | ----------------: | -----------------: | ---------------: |
| 1,024  |                   5 |                 4 |                 14 |               14 |
| 8,192  |                  11 |                11 |                 14 |               15 |
| 32,768 |                  14 |                14 |            Not run |          Not run |

At 1,024 on the wide loop scan, 0.9.2 hit on 59.53% of requests
with mean sampled weight at 101.14% of the limit. Caffeine hit on
75.05% at 159.54% with the default executor and 52.44% at 98.77%
with a direct executor. The executor changes both when the cache
evicts and how long it can keep extra entries. The difference cannot
be attributed to eviction choices alone.
