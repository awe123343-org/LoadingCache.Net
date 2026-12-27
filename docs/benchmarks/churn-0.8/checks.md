# Workstation GC and secondary checks

[Primary Server GC results](README.md) · [Workstation comparisons](workstation.md) · [Inputs and commands](method.md)

## Paired regression checks

The [self-comparison](self.csv) ran 192 fresh processes on .NET 8.0.34
and 10.0.16 with the frozen libraries. For each row, change is the
median of three paired increases in time per unit against 0.7. A/A shows
the largest absolute difference between two candidate processes in the
same round. The four profile definitions are in the
[self-comparison driver](../../../tools/LoadingCache.ScenarioProbe/self_compare.py).

No profile showed a reproducible regression over the
[10% budget](../../v1-performance-gates.md). The largest median increases
were 2.2% for elapsed time and 3.0% for CPU. Async completed misses
allocated 536 instead of 528 B/cycle. Resident hits remained below
0.01 B/op in every round.

CPU for size churn with statistics is inconclusive. On .NET 8 its three
paired changes were −0.06%, −0.63% and +12.45%. One same-version pair
differed by 12.10%. On .NET 10 the apparent 11.4% CPU improvement also
falls within the observed A/A spread.

| .NET | Stats | Case                 |  Wall |  A/A |    CPU |   A/A |
| ---: | ----- | -------------------- | ----: | ---: | -----: | ----: |
|    8 | off   | resident             | -2.6% | 0.5% |  -2.9% |  3.4% |
|    8 | on    | resident             | -4.0% | 0.4% |  -4.5% |  1.0% |
|    8 | off   | mixed                | -1.5% | 4.4% |  -1.5% |  4.3% |
|    8 | on    | mixed                | +0.2% | 1.1% |  +0.3% |  0.7% |
|    8 | off   | size-churn           | +1.6% | 1.2% |  +0.7% |  3.5% |
|    8 | on    | size-churn           | +1.4% | 1.0% |  -0.1% | 12.1% |
|    8 | off   | async-completed-miss | +2.2% | 2.8% |  +2.4% |  2.7% |
|    8 | on    | async-completed-miss | +1.1% | 1.0% |  +0.7% |  1.6% |
|   10 | off   | resident             | -0.5% | 1.7% |  -1.4% |  1.2% |
|   10 | on    | resident             | -0.4% | 3.3% |  +0.0% |  0.5% |
|   10 | off   | mixed                | +0.6% | 3.7% |  +0.9% |  2.2% |
|   10 | on    | mixed                | -2.0% | 1.0% |  -2.0% |  1.0% |
|   10 | off   | size-churn           | -0.1% | 1.0% |  -0.9% | 10.0% |
|   10 | on    | size-churn           | -0.7% | 2.5% | -11.4% | 12.1% |
|   10 | off   | async-completed-miss | +2.0% | 1.1% |  +2.5% |  2.4% |
|   10 | on    | async-completed-miss | +2.0% | 0.9% |  +3.0% |  0.2% |

## .NET 8 under capacity pressure

The [minimum-runtime check](net8.csv) uses the public stream
probes and three fresh process pairs on .NET 8.0.34. These are
Workstation runs at capacity 65,536 with 1,048,576 additions.
Each column shows the 0.7 median followed by the 0.8 median.

| Workload        | Writers | GC          |           ns/op |          B/op |   Pause ns/op |
| --------------- | ------: | ----------- | --------------: | ------------: | ------------: |
| Load + 7 shared |      10 | Workstation |   50.56 → 40.06 |  10.67 → 9.09 |   5.61 → 5.05 |
| Put + 7 shared  |      10 | Workstation |   39.62 → 28.52 |   1.71 → 0.08 |   2.28 → 0.00 |
| Put + 7 recent  |      10 | Workstation |   28.87 → 24.48 |   2.14 → 0.84 |   3.12 → 3.47 |
| Put + TTL       |       1 | Workstation | 308.51 → 226.08 | 269.76 → 0.27 |  62.76 → 0.00 |
| Put + TTL       |      10 | Workstation | 215.91 → 168.76 | 269.96 → 4.70 |  69.38 → 7.15 |
| Load            |       1 | Workstation | 289.19 → 287.31 | 86.30 → 72.10 | 43.14 → 38.31 |

The shared set improved on both runtimes. The recent-key put was
13.1–15.6% faster in the three .NET 8 pairs. On .NET 10 the median
went in the other direction. Single-writer fresh loads barely moved
on either runtime.

## Working set and capacity

The [audit](occupancy.csv) samples occupancy every 1,024 additions by
the first worker. Each run has 524,288 additions, six warmups and seven
measured rounds. Values show 0.7 → 0.8. Use the median of three process
medians, except that peak is the largest observation in any measured
round. A sample can miss a transient excursion.

| Workload        | Writers | GC          |           ns/op |       CPU ns/op |   Pause ns/op |    Mean count |  Sampled peak |
| --------------- | ------: | ----------- | --------------: | --------------: | ------------: | ------------: | ------------: |
| Load + 7 shared |      10 | Workstation |   49.88 → 38.47 | 167.89 → 164.23 |   7.33 → 5.92 | 65974 → 66272 | 67425 → 67262 |
| Put + 7 shared  |      10 | Workstation |   36.86 → 21.04 |  125.70 → 82.28 |   1.14 → 0.00 | 66093 → 66145 | 67433 → 67301 |
| Load + 7 shared |      10 | Server      |   36.89 → 27.38 | 150.03 → 136.71 |   1.86 → 0.00 | 66187 → 66220 | 67356 → 67408 |
| Put + 7 shared  |      10 | Server      |   31.20 → 23.31 | 112.72 → 108.43 |   0.00 → 0.00 | 66155 → 66225 | 67413 → 67271 |
| Load + TTL      |       1 | Workstation | 304.63 → 323.05 | 305.50 → 337.48 | 30.46 → 46.10 | 65536 → 65536 | 65536 → 65536 |
| Load + TTL      |      10 | Workstation | 219.46 → 217.97 | 606.82 → 524.38 | 56.18 → 53.65 | 66500 → 66223 | 67509 → 67387 |
| Put             |      10 | Workstation |  116.46 → 91.57 | 290.84 → 231.24 |  27.71 → 0.00 | 66242 → 66353 | 67173 → 67280 |

The new candidate used less process CPU on every ten-worker
workload shown here. Mean occupancy was sometimes higher, by up to
298 mappings on the shared load stream. All shared reads hit. Both
libraries returned to 65,536 mappings through the final drain.

### Why a shorter TTL run was slower

The [collection audit](gc.csv) reproduced the single-writer slowdown
at 524,288 loads. Doubling the stream reversed it. Each row compares
0.7 → 0.8 under .NET 10 Workstation GC with a new cache per round.
Times are ns/load. Collection counts are per measured round.

|     Loads |            Wall |             CPU |         B/load |        Pauses | Gen 0/1/2        |
| --------: | --------------: | --------------: | -------------: | ------------: | ---------------- |
|   524,288 | 297.82 → 320.99 | 302.84 → 334.59 | 343.13 → 72.24 | 28.50 → 45.41 | 29/2/0 → 7/3/2   |
| 1,048,576 | 353.66 → 300.29 | 359.77 → 311.32 | 341.84 → 72.28 | 64.81 → 36.11 | 59/13/3 → 13/4/2 |

Two observations matter here. First, the allocation savings persist
at both lengths. Second, even two Gen 2 collections can cost more
than many short collections. These counters show how the time shifted.
They cannot attribute the entire slowdown to GC.

### Keeping the cache versus keeping the keys

A [separate control](method.md#ttl-loads-over-the-lifetime-of-a-cache)
uses eight consecutive 524,288-load windows and disjoint keys.
The first two rows keep every key alive. The last two construct the
keys on demand and include the cost of doing so. Within each pair,
the only change is whether the cache survives between windows.
Each cell is the median of three process averages, except Gen 2
which counts collections across all eight windows per process.
All times are ns/load.

| Keys                       | Cache      |            Wall | Change |             CPU |          B/load |         Pauses |  Gen 2 |
| -------------------------- | ---------- | --------------: | -----: | --------------: | --------------: | -------------: | -----: |
| [Retained](continuous.csv) | Rebuilt    | 399.61 → 470.42 | +17.7% | 404.66 → 512.53 |  359.10 → 88.22 | 79.50 → 117.23 | 6 → 16 |
| Retained                   | Continuous | 521.26 → 296.08 | −43.2% | 532.66 → 297.99 |  356.09 → 88.48 | 173.65 → 12.87 | 12 → 0 |
| [On demand](streaming.csv) | Rebuilt    | 324.40 → 319.58 |  −1.5% | 325.56 → 322.25 | 383.07 → 112.21 |  34.93 → 35.18 | 9 → 12 |
| On demand                  | Continuous | 431.20 → 357.24 | −17.2% | 433.91 → 363.06 | 380.19 → 112.49 | 102.10 → 70.17 | 46 → 8 |

All three pairs with a persistent cache improved for each key lifetime.
The case that consistently regressed rebuilds the cache while retaining
over seven million keys. A service with one long-lived cache creating
its own keys is closer to the last row. These controls use one-hour
deadlines and measure capacity eviction, so they say little about
frequent expiry or a timer firing during a load.

## Traces

Eight fixed input sequences at capacity 65,536. The
[trace records](traces.csv) report elapsed ns/request and hit rate
for each of three pairs. The input hashes and request checksums matched.
The capacity check follows the final drain. Some runs had outstanding
admissions just before that drain.

| Input       | ns/request, 0.7 → 0.8 | Hit rate, 0.7 → 0.8 |
| ----------- | --------------------: | ------------------: |
| promote     |       112.29 → 118.00 |   70.575% → 70.653% |
| switch      |       166.65 → 159.36 |   50.693% → 50.660% |
| zipf        |         55.75 → 55.84 |   89.775% → 89.776% |
| cycle       |         66.47 → 62.13 |   80.493% → 80.502% |
| uniform     |       228.12 → 235.24 |   24.146% → 24.136% |
| phase       |         56.63 → 55.45 |   93.750% → 93.750% |
| hotset-scan |         86.58 → 78.48 |   65.717% → 65.885% |
| bursts      |       168.90 → 141.09 |   34.469% → 34.534% |

The candidate was faster in every burst pair and slower in every
promotion pair. The uniform pairs changed direction. The largest median
hit-rate change was +0.17 percentage points on the hot set with a scan.
The switch trace lost 0.03 points. These results include the timing of
maintenance. Use [ordered replay](../foundation-0.7/policy.md) for a
strict capacity comparison.

## Cost of reading EstimatedCount

Each row uses [five pairs](counts.csv). Count polls continuously.
Observed runs one count before every 256 successful lookups and charges
that cost to the lookups.

| Mode     | Capacity | ns/unit, 0.7 → 0.8 |
| -------- | -------: | -----------------: |
| count    |    1,024 |      14.18 → 15.28 |
| count    |   65,536 |      14.20 → 20.36 |
| observed |    1,024 |      14.50 → 14.20 |
| observed |   65,536 |      16.45 → 16.14 |

At the larger capacity, polling visits 64 owners instead of 16 and
costs 6.16 ns more per call. The observed workload did not slow down
at either capacity. Applications polling on each operation should
budget for the isolated increase.

## Retained managed memory

The [heap control](retained.csv) uses an eviction listener with
a callback count check. Keys and values remain alive throughout the
experiment. Values below are medians of three process results per
image. All columns compare 0.7 → 0.8.

| Mode | Capacity | Writers | Full minus empty, B/resident | Empty, KiB/cache | Cleared minus empty, KiB/cache |
| ---- | -------: | ------: | ---------------------------: | ---------------: | -----------------------------: |
| size |    1,024 |       1 |                301.6 → 290.1 |      37.1 → 37.4 |                    -0.1 → -0.1 |
| size |   65,536 |       1 |                265.0 → 251.7 |      37.3 → 78.1 |                      0.1 → 0.1 |
| size |   65,536 |      10 |                269.1 → 255.8 |      37.3 → 78.1 |                  145.3 → 163.6 |
| TTL  |    1,024 |       1 |                558.8 → 581.5 |      61.5 → 61.8 |                    -0.1 → -0.1 |
| TTL  |   65,536 |       1 |                541.7 → 536.2 |    557.7 → 598.5 |                      0.1 → 0.1 |
| TTL  |   65,536 |      10 |                544.2 → 542.4 |    557.7 → 598.5 |                  161.3 → 164.0 |

A large cache pays for wider ownership up front. Its per-resident
saving depends on occupancy. The small TTL cache holds more memory
when full, including the retained spare entries and timer nodes.
After a concurrent fill, Clear releases mappings but keeps reusable
infrastructure such as the journal arrays. Every cleared cache had zero
entries and zero write backlog. After disposal and dropping the caches,
the measured heap delta across all copies ranged from −24 to +1,904
bytes. This short experiment cannot detect slow growth.
