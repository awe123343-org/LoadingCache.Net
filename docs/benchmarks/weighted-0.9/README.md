# 0.9.0 on Server GC

[Timings](time.csv) · [Admission quality](quality.csv) · [Method](method.md) · [Experiments](controls.md) · [Design](../../adr/0024-weighted-admission-and-renewal.md) · [Release checks](release.md)

The largest gains came from mixed weighted traffic, hot-set changes
and deadline edits on live entries. At one worker, replacing a large
hot set and then returning to it incurred 14.95% misses, down from
29.89% on 0.8.0. Single-writer fresh loads and expiry under churn
still trail Caffeine.

These are targeted measurements on a ten-core M1 Pro with .NET 10
Server GC and Caffeine 3.3.1 using its default executor. Primary timings use
medians of three process medians and include one cleanup. The
[method](method.md) identifies reused references and [paired checks](pairs.csv)
for drift. Of 60 primary cases, 40 took less time than 0.8. Of the
59 with comparable JVM timings, 10 took over 10% less time and
28 took over 10% more. Cases differ in units, concurrency and work
per operation. Use the [release checks](release.md) for service results.

## Admission under changing demand

Each miss adds a put. Weights range over 0, 1, 4 and 12 with a
131,072-unit budget. Promote replaces the hot set for six blocks
and returns to the first set for four. Switch changes the hot set
every 65,536 requests. The column labelled “Before replacement” shows
the intermediate build with all other optimisations in place.

| Trace, hit %     | Workers |   0.8 | Before replacement |   0.9 | Caffeine |
| ---------------- | ------: | ----: | -----------------: | ----: | -------: |
| Promote          |       1 | 70.11 |              72.63 | 85.05 |    85.48 |
| Promote          |      10 | 77.30 |              77.06 | 84.28 |    84.75 |
| Promote with TTL |      10 | 73.39 |              75.25 | 76.46 |    75.83 |
| Switch           |       1 | 36.05 |              56.03 | 56.49 |    43.75 |
| Switch           |      10 | 37.69 |              57.59 | 56.45 |    43.64 |
| Switch with TTL  |      10 | 48.84 |              58.07 | 58.54 |    57.56 |
| Bursts           |       1 | 35.16 |              38.35 | 38.34 |    35.10 |
| Hot set and scan |      10 | 71.83 |              71.79 | 71.77 |    66.21 |

On single-worker promote, displacing old protected entries cut misses
by 45.4% relative to that intermediate build. This is about
124,208 fewer inserts per million requests. Caffeine missed on
14.52%. See the [phase breakdown](controls.md#which-phase-loses-hits)
and the strict control that drained each request.

Among 26 repeated cases the largest loss against 0.8 was 1.06
percentage points on the ten-worker size-only switch with TTL. That
trace has a one-hour expiry and differs from the weighted, actively
expiring rows above. The largest loss in 20 single-process screens
was 0.21 points on ten-worker cycle with mixed weights. The [separate policy replays](shifts.csv)
include five new seeds at twice the development size. In those tests
a short burst of unequal-weight requests lost a median 1.40 points
against the intermediate build. This is a different input from Bursts above.

## Mixed streams

Start full at 65,536 residents. Each addition puts or loads a new key,
then reads seven keys from that worker's last 32 or a shared set of 8,192.
Each lookup and addition counts as one operation. Weight is two.
The one-hour TTL exercises index maintenance without active expiry.

| Stream in ns/op           | Workers |    0.8 |   0.9 | Change | Caffeine |
| ------------------------- | ------: | -----: | ----: | -----: | -------: |
| Weighted put, recent      |       1 |  72.36 | 35.28 | −51.2% |    31.24 |
| Weighted put, shared      |       1 |  92.04 | 43.51 | −52.7% |    41.86 |
| Weighted load, recent     |       1 |  81.73 | 46.55 | −43.0% |    44.33 |
| Weighted load, shared     |       1 | 101.30 | 54.46 | −46.2% |    55.78 |
| Weighted load, shared     |      10 |  35.81 | 30.75 | −14.1% |    27.89 |
| Weighted TTL put, recent  |       1 |  88.78 | 50.72 | −42.9% |    53.20 |
| Weighted TTL load, shared |       1 | 120.41 | 70.38 | −41.5% |    76.95 |
| Weighted TTL put, shared  |      10 |  36.00 | 29.67 | −17.6% |    52.82 |
| Weighted TTL load, shared |      10 |  47.21 | 39.96 | −15.3% |    65.35 |

At ten workers on shared weighted loads, dropped policy observations
fell from 6,666,735 to 87,181 per sample.
Hit statistics count these reads. The [additional processes](comparisons.csv)
show substantial JVM variation on the single-worker shared load.

## Mixed weights with active expiration

Advance a shared clock one second every 65,536 requests. Values
expire after four seconds. Check the value and age on every hit.
Hit rate affects the number of puts per request.

| Active TTL in ns/request | Workers |    0.8 |    0.9 | Change | Caffeine |
| ------------------------ | ------: | -----: | -----: | -----: | -------: |
| Switch                   |       1 | 187.29 | 227.22 | +21.3% |    76.92 |
| Switch                   |      10 | 138.37 | 130.91 |  −5.4% |   122.57 |
| Promote                  |       1 | 142.59 | 148.51 |  +4.2% |    51.50 |
| Promote                  |      10 | 100.78 |  93.61 |  −7.1% |    73.03 |
| Hot set and scan         |       1 | 146.12 | 147.23 |  +0.8% |    77.36 |
| Hot set and scan         |      10 |  98.63 |  98.32 |  −0.3% |    97.08 |
| Cycle                    |      10 |  77.28 |  77.29 |  +0.0% |    75.43 |

With ten workers on promote, the maximum extra cleanup passes
to match the live snapshot changed from 147 to 126.
Logical expiry is immediate. Physical removal can lag.

A [separate check](controls.csv) timed cleanup until two consecutive
passes left the physical count unchanged. On ten-worker promote,
a median of 13,528 expired entries remained after the first cleanup,
down from 17,708 on 0.8. Including all cleanup took 112.41 versus
138.19 ns/request in this comparison. In two instrumented processes
per engine, promote p99.9 fell from 60.10 to 21.75 µs. With the eviction
listener it fell from 66.60 to 26.95 µs. On switch the number of
requests at or above 1 ms rose from 2,306 to 2,544 per process.

## Variable expiry

The [resident probe](ResidentExpiry.cs) keeps 65,536 mappings alive.
A fake clock advances each sweep. Puts write a different preallocated
value. Renew and read use ten seconds. Edit and set alternate between
20 and ten seconds.

| Resident operation in ns/op |    0.8 |   0.9 | Change | Caffeine |
| --------------------------- | -----: | ----: | -----: | -------: |
| Put, renew                  | 176.26 | 89.95 | −49.0% |    42.09 |
| Put, edit duration          | 186.84 | 89.97 | −51.9% |    60.32 |
| Read, renew                 | 113.37 | 74.11 | −34.6% |    28.05 |
| Set duration explicitly     |  85.14 | 40.39 | −52.6% |    42.06 |

Repeated edit allocation fell from 114.322 to 0.003 B/op.
The full variable-update cycle creates a mapping, replaces it after
6 ms, reads it 6 ms later and observes a miss after 11 ms. It took
512.78 ns/cycle versus 521.15 on 0.8
and 227.44 on Caffeine. The [0.8 fixed expiry study](../churn-0.8/fixed-maintenance.md)
covers changes to global TTL and TTI.

## Fresh keys and remaining gaps

| Fresh key in ns/addition | Workers |    0.8 |    0.9 | Change | Caffeine |
| ------------------------ | ------: | -----: | -----: | -----: | -------: |
| Size put                 |       1 | 124.48 | 133.53 |  +7.3% |   108.34 |
| Size load                |       1 | 208.69 | 218.30 |  +4.6% |   119.46 |
| Size load                |      10 | 107.31 | 140.25 | +30.7% |   134.64 |
| TTL load                 |       1 | 251.56 | 262.65 |  +4.4% |   144.01 |
| Listener load            |       1 | 256.28 | 248.11 |  −3.2% |   129.15 |
| Weighted load            |       1 | 233.23 | 229.64 |  −1.5% |   131.72 |
| Weighted load            |      10 | 126.16 | 142.19 | +12.7% |   141.87 |
| Weighted put             |      10 |  90.23 | 105.34 | +16.8% |   124.57 |

### Did the large regressions reproduce?

Four cases took over 10% longer than the earlier 0.8 references.
We repeated them in [four balanced orders](order.csv). Numbers below are
medians of four full processes per engine. Each case has the same
unit as its primary table.

| Workload                  |    0.8 | Before replacement |    0.9 | Caffeine |
| ------------------------- | -----: | -----------------: | -----: | -------: |
| Size load, 10 workers     | 136.02 |             125.54 | 133.09 |   150.84 |
| Weighted load, 10 workers | 139.78 |             139.47 | 137.20 |   156.84 |
| Weighted put, 10 workers  | 100.48 |              98.14 |  95.07 |   139.17 |
| Switch with TTL, 1 worker | 188.57 |             187.20 | 186.06 |    79.41 |

The large ten-worker increases did not persist. Relative to the 0.8
process in each block, weighted load ranged from 20% faster to 12%
slower. The [two additional pairs](pairs.csv) also disagreed on
direction. These comparisons cannot establish a small improvement.
At one worker, both orders of the paired check showed higher costs
for fresh size loads (+3.4% overall) and TTL loads (+5.0%).
The 21% single-worker expiry-switch increase did not recur. All
four 0.9 processes took 184–189 ns/request. Caffeine took 72–81.
This remains a substantial expiry gap even at comparable hit rates.

The weighted put-and-check cycle on existing entries changed from
179.69 to 155.94 ns (Caffeine 132.53).
At a 1,024-unit budget the weighted churn cycle took
177.53 versus 103.68 ns.
[Contention and executor controls](controls.md) include the cost of
preserving recursive load detection across tasks.

## Memory and stalls

For small positive weights, fresh load allocation fell from 240 to
184 B and put from 168 to 112 B. At 131,072 residents, the
[heap cost](footprint.csv) fell from 192.24 to 136.24 B/entry for
weights 0, 1, 2 and 65,534. Weights of 65,535 and 2⁴⁰ retained
192.24 B/entry. Alternating zero and one took 163.96 B/entry.

In the [continuous test](latency.csv), which allocates caller keys,
ten weighted writers used 224 B/load versus 280 B.
Across 24 windows (12,582,912 loads per engine) mean GC pause cost
changed from 9.94 to 8.24 ns/load. The highest sampled occupancy
was 66,771 at a limit of 65,536. Every window drained to the limit.

The median weighted p99.99 rose from
1.54 to 4.45 ms. Median CPU cost per load rose from 655 to 868 ns.

The [paired latency check](pooled.csv) alternated the order of six
pairs with 25,165,824 loads per arm per case. Pooled weighted p99.99
changed from 2.81 to 3.34 ms, improving in one of six pairs.
For a single plain writer it changed from 2.83 to 2.92 µs,
improving in four pairs. In these paired windows mean weighted CPU
cost fell from 710.63 to 700.11 ns/load and mean pause from 10.48 to
7.47 ns/load. The earlier CPU increase did not persist. Monitor
contentions per window rose from 133 to 186. More calls took longer
than 1 ms in five pairs, though fewer exceeded 10 ms in all six.
Allow for the higher p99.99 on this workload.

| Calls longer than | 10 weighted, 0.8 | 10 weighted, 0.9 | One plain, 0.8 | One plain, 0.9 |
| ----------------- | ---------------: | ---------------: | -------------: | -------------: |
| 1 ms              |            3,802 |            5,413 |              9 |             10 |
| 2 ms              |            2,976 |            3,737 |              9 |             10 |
| 5 ms              |            1,749 |            1,651 |              9 |              9 |
| 10 ms             |              896 |              669 |              0 |              0 |

## Secondary checks

Fourteen shorter cases per runtime. Figures show 0.8 to 0.9 in ns/op.

| Runtime             | Weighted shared put, 1 worker | Weighted fresh load, 10 workers | Size load, 1 worker |
| ------------------- | ----------------------------: | ------------------------------: | ------------------: |
| .NET 8 Server       |                99.45 to 48.14 |                156.08 to 172.90 |    264.28 to 270.27 |
| .NET 10 Workstation |                87.57 to 41.03 |                174.98 to 206.59 |    233.56 to 250.38 |

On both runtimes the [paired repeats](pairs.csv) reversed the apparent
ten-worker weighted load regressions. The .NET 8 size load remains
inconclusive. It took 26.5% longer in one pair and 1.5% less time
in the other, for an 11.8% increase across the two-process medians.

See [release checks](release.md) for the managed matrix, paired
regressions, packages, HTTP, admission and stability.
