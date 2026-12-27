# Server GC by workload

[Priorities](README.md) · [Protocol](server-method.md) · [205 main cases](server-matrix.csv) · [Process data](server-processes.csv) · [24 shared cases](server-shared.md)

These tables measure `86e62d4`. The [fixed expiration follow-up](fixed-expiration.md)
reports the subsequent changes to TTL and TTI.

Times are medians of process medians on the M1 Pro. Ratios divide
candidate time by Caffeine time. Lower is faster. A dagger (†) marks
overlapping ranges of process medians. These ranges describe the
observations and have no confidence level. Change compares the candidate
with 0.7.0 on the same runtime and collector.

## Capacity streams

Each timing cell is **.NET 10 / Caffeine** in ns/op. Adjacent percentages
give the .NET 10 change from 0.7.0. These 66 cases have statistics on
and charge the final drain. A stream adds 1,048,576 new mappings to a
full cache of 65,536. Mixed streams count one addition and seven reads
as eight operations. The seven recent keys are sampled with replacement
from the writer's last 32. The shared set has 8,192 established keys.

| Workload                   |        1 writer | Change |       2 writers | Change |      10 writers | Change |
| -------------------------- | --------------: | -----: | --------------: | -----: | --------------: | -----: |
| Load                       | 215.48 / 125.02 |  +0.5% | 154.98 / 139.60 |  -1.9% | 118.22 / 130.65 |  -8.6% |
| Put                        | 132.19 / 109.82 |  +1.2% |  90.63 / 112.38 |  +1.4% |  89.90 / 114.82 |  +2.5% |
| Load + TTL                 | 288.29 / 151.38 |  -5.1% | 192.93 / 159.37 |  -1.6% | 158.11 / 159.82 |  -9.8% |
| Put + TTL                  | 194.09 / 110.90 |  -9.4% | 137.67 / 127.00 |  +2.7% | 141.13 / 124.16 |  +6.2% |
| Load + TTI                 | 285.19 / 132.19 |  -4.9% | 190.22 / 152.52 |  -1.0% | 163.02 / 143.98 |  -6.9% |
| Put + TTI                  | 192.63 / 116.33 | -11.4% | 136.22 / 125.06 |  +3.1% | 140.95 / 131.50 |  +4.3% |
| Load + weight              | 239.63 / 133.12 |  +3.5% | 164.02 / 156.32 |  -1.5% | 144.56 / 141.79 | +14.1% |
| Put + weight               | 151.51 / 117.29 |  +1.5% |  97.67 / 123.83 |  +0.5% |  99.92 / 125.22 |  +2.9% |
| Load + listener            | 261.44 / 127.97 |  +0.3% | 173.39 / 147.50 |  -2.2% | 127.83 / 133.62 | -18.7% |
| Put + listener             | 164.75 / 103.68 |  -1.4% | 111.78 / 114.52 |  +0.5% |  95.64 / 109.23 |  -9.8% |
| Load + 7 recent            |   43.81 / 40.04 |  +2.0% |   26.61 / 25.56 |  -9.1% |   22.16 / 23.68 | -12.9% |
| Put + 7 recent             |   32.64 / 30.33 |  +1.1% |   21.06 / 17.70 |  -7.3% |   18.89 / 18.54 |  +6.1% |
| Load + 7 shared            |   49.81 / 56.62 |  -9.7% |   30.90 / 33.09 | -23.9% |   28.87 / 26.75 | -25.3% |
| Put + 7 shared             |   39.53 / 43.09 |  -9.2% |   24.66 / 21.93 | -24.0% |   22.90 / 21.87 | -26.3% |
| Load + TTL + 7 recent      |   64.80 / 62.92 |  -1.1% |   38.60 / 57.48 |  -5.1% |   35.28 / 75.73 |  -9.6% |
| Put + TTL + 7 recent       |   51.39 / 51.61 |  +1.0% |   32.72 / 46.00 |  -3.6% |   29.25 / 56.51 |  -6.1% |
| Load + TTI + 7 recent      |   64.71 / 68.42 |  -0.5% |   40.82 / 60.03 |  -1.4% |   37.70 / 79.46 |  -2.7% |
| Put + TTI + 7 recent       |   50.78 / 53.71 |  -2.8% |   33.27 / 47.72 |  +0.2% |   29.37 / 59.76 |  -9.1% |
| Load + weight + 7 recent   |   82.88 / 45.21 |  -1.4% |   29.50 / 31.72 |  -4.5% |   25.10 / 25.36 | -14.1% |
| Put + weight + 7 recent    |   73.41 / 31.03 |  +1.5% |   23.49 / 20.56 |  -0.8% |   21.63 / 20.67 |  +1.9% |
| Load + listener + 7 recent |   49.07 / 42.71 |  +0.9% |   29.32 / 29.36 |  -8.3% |   24.84 / 24.85 | -12.4% |
| Put + listener + 7 recent  |   37.03 / 33.64 |  +3.6% |   23.33 / 21.08 |  -5.7% |   18.28 / 19.52 |  -5.7% |

All shared lookups hit at the median. Recent lookup hit rates were
at least 99.78% on .NET 10 and 99.73% on Caffeine. Each stream
evicted one entry per addition. The constant-weight case uses a weight
of two and checks total weight. The independent resident-count bound
on .NET does not bind here.

### Statistics off

The six size-only streams use ns/op and have no interleaved reads.

| Operation | Writers | 0.7 on 10 | 0.8 on 10 | Change | Caffeine | 10 / JVM | 8 / JVM |
| --------- | ------: | --------: | --------: | -----: | -------: | -------: | ------: |
| Load      |       1 |    171.59 |    175.24 |  +2.1% |   108.69 |    1.61× |   1.96× |
| Put       |       1 |    126.86 |    127.42 |  +0.4% |   104.84 |    1.22× |   1.50× |
| Load      |       2 |    125.96 |    131.01 |  +4.0% |   115.23 |    1.14× |   1.25× |
| Put       |       2 |     91.75 |     89.48 |  -2.5% |   111.41 |    0.80× |  0.99×† |
| Load      |      10 |    120.03 |    110.70 |  -7.8% |   117.91 |    0.94× |   1.06× |
| Put       |      10 |     89.14 |     90.55 |  +1.6% |   110.65 |    0.82× |   0.96× |

## Allocation and pauses

Changes from 0.7 to 0.8 with statistics on. Allocation is managed
bytes/op. The pause counter gives process GC pause ns/op over the
measurement window, including the short validation interval after
timing. It is independent of individual request latency. Both metrics
use the same operation counts as the elapsed times. Avoid adding
pauses to elapsed time or comparing .NET process allocation with
JVM foreground-thread allocation.

| Workload                 | Writers |    .NET 10 B/op | .NET 10 pause |     .NET 8 B/op |  .NET 8 pause |
| ------------------------ | ------: | --------------: | ------------: | --------------: | ------------: |
| Load                     |       1 | 198.27 → 184.00 |   7.97 → 7.09 | 198.33 → 184.00 |  12.55 → 7.78 |
| Put                      |       1 | 126.39 → 112.00 |   7.60 → 7.19 | 126.29 → 112.00 |   8.39 → 7.58 |
| Load + TTL               |       1 | 341.76 → 328.00 | 18.20 → 16.49 | 341.82 → 328.00 | 18.30 → 15.10 |
| Put + TTL                |       1 | 269.78 → 256.00 | 13.77 → 11.64 | 269.75 → 256.00 | 15.08 → 12.67 |
| Load + weight            |      10 | 255.38 → 240.02 | 10.77 → 10.69 | 255.43 → 240.02 |   8.57 → 9.15 |
| Put + TTL                |      10 | 269.22 → 256.02 | 16.34 → 14.81 | 269.84 → 256.02 | 18.23 → 14.09 |
| Put + TTI                |      10 | 268.93 → 256.02 | 16.93 → 14.92 | 269.88 → 256.02 | 17.78 → 14.97 |
| Load + 7 shared          |      10 |   24.62 → 23.01 |   1.27 → 0.87 |   24.66 → 23.01 |   1.50 → 1.04 |
| Put + 7 shared           |      10 |   15.60 → 14.01 |   1.06 → 0.78 |   15.65 → 14.01 |   1.30 → 0.86 |
| Load + weight + 7 recent |      10 |   31.22 → 30.00 |   1.87 → 1.60 |   31.24 → 30.00 |   2.72 → 2.02 |

## Feature cycles

The following 37 scenarios each have a matching run with statistics
disabled. Times are **ns per complete cycle** with statistics on.
The last column gives the .NET 10 ratio with statistics off. Compare
only within a row. A bulk cycle covers 16 keys. Expiration scenarios
include clock advances and value checks. A duration-change cycle sets
the policy twice around a put and checks the resulting miss.

| Scenario                    | 0.7 on 10 | 0.8 on 10 | Change | Caffeine | 10 / JVM | 8 / JVM | 10 / JVM off |
| --------------------------- | --------: | --------: | -----: | -------: | -------: | ------: | -----------: |
| size-churn                  |    131.72 |    131.94 |  +0.2% |    72.57 |    1.82× |   2.19× |        1.70× |
| weight-churn                |    186.10 |    185.81 |  -0.2% |   103.85 |    1.79× |   2.22× |        1.78× |
| weight-replace              |    184.74 |    180.69 |  -2.2% |   135.06 |    1.34× |   1.50× |        1.15× |
| mixed                       |     33.35 |     33.59 |  +0.7% |    57.86 |    0.58× |   0.76× |        0.55× |
| ttl                         |    279.02 |    274.60 |  -1.6% |   151.55 |    1.81× |   2.32× |        2.11× |
| tti                         |    321.85 |    311.14 |  -3.3% |   170.50 |    1.82× |   2.25× |        2.10× |
| variable                    |    518.45 |    493.57 |  -4.8% |   236.15 |    2.09× |   2.39× |        2.32× |
| variable-update             |    514.94 |    513.68 |  -0.2% |   227.17 |    2.26× |   2.72× |        2.42× |
| ttl-cleanup                 |  4,755.67 |  4,730.48 |  -0.5% | 4,294.26 |    1.10× |   1.38× |        0.89× |
| tti-cleanup                 |  4,777.71 |  4,691.23 |  -1.8% | 4,138.52 |    1.13× |   1.42× |        0.91× |
| variable-cleanup            |  4,971.18 |  5,089.00 |  +2.4% | 4,501.78 |    1.13× |   1.41× |        0.84× |
| runtime-maximum             |  2,493.04 |  2,490.40 |  -0.1% | 6,589.79 |    0.38× |   0.46× |        0.39× |
| runtime-expiry              |    652.75 |    586.46 | -10.2% |   124.52 |    4.71× |   5.39× |        4.58× |
| runtime-access              |    656.78 |    588.95 | -10.3% |   102.79 |    5.73× |   6.50× |        5.62× |
| runtime-refresh             |  3,774.41 |  3,825.86 |  +1.4% | 8,159.25 |        – |       – |            – |
| runtime-variable            |    355.03 |    369.70 |  +4.1% |   254.25 |    1.45× |   1.75× |        1.78× |
| variable-put                |    235.44 |    237.88 |  +1.0% |   142.53 |    1.67× |   2.11× |        1.80× |
| eviction-listener           |    154.98 |    153.95 |  -0.7% |    69.31 |    2.22× |   2.87× |        2.08× |
| removal-listener            |    102.63 |    112.53 |  +9.7% |   403.69 |        – |       – |            – |
| strong-lookup               |     37.53 |     36.13 |  -3.7% |    28.48 |    1.27× |   1.60× |        1.38× |
| quiet-lookup                |     13.37 |     12.24 |  -8.5% |    21.75 |    0.56× |   0.88× |        0.57× |
| weak-key-lookup             |     84.35 |     78.13 |  -7.4% |    32.19 |    2.43× |   2.74× |        2.56× |
| weak-value-lookup           |     69.24 |     67.02 |  -3.2% |    30.04 |    2.23× |   2.63× |        2.54× |
| sync-miss                   |    229.23 |    233.16 |  +1.7% |   187.02 |    1.25× |   1.51× |        1.45× |
| manual-sync-miss            |    175.43 |    175.77 |  +0.2% |   201.71 |    0.87× |   1.17× |       0.94×† |
| async-completed-miss        |    306.58 |    316.26 |  +3.2% |   278.70 |    1.13× |   1.45× |        1.35× |
| manual-async-completed-miss |    296.76 |    300.15 |  +1.1% |   289.40 |    1.04× |   1.36× |        1.32× |
| async-gated-miss            |    382.84 |    387.17 |  +1.1% |   402.13 |    0.96× |   1.26× |        1.19× |
| manual-async-gated-miss     |    390.81 |    397.48 |  +1.7% |   419.80 |    0.95× |   1.21× |        1.21× |
| async-gated-fanin           |    553.77 |    547.97 |  -1.0% |   580.64 |    0.94× |   1.28× |        1.11× |
| manual-async-gated-fanin    |    582.83 |    579.83 |  -0.5% |   615.48 |    0.94× |   1.26× |        1.21× |
| refresh-explicit            |  2,269.34 |  2,343.41 |  +3.3% | 5,064.75 |    0.46× |   0.48× |        0.45× |
| refresh-auto                |  3,745.13 |  3,801.72 |  +1.5% | 7,821.06 |        – |       – |            – |
| bulk-sync                   |  1,946.55 |  2,004.82 |  +3.0% | 2,988.56 |    0.67× |  0.98×† |        0.66× |
| bulk-async                  |  1,976.93 |  2,062.64 |  +4.3% | 5,233.86 |    0.39× |   0.57× |        0.39× |
| prefetch-sync               |  2,068.59 |  2,159.25 |  +4.4% | 3,068.20 |    0.70× |  0.99×† |        0.69× |
| prefetch-async              |  2,146.09 |  2,190.02 |  +2.0% | 5,591.62 |    0.39× |   0.56× |        0.40× |

The eviction-listener cycle allows repeated keys. Per million puts, the
median callback counts were 757,970 for 0.7.0, 758,532 for 0.8 and 731,738
for Caffeine. Use the fresh-key listener streams for matched delivery
counts. The automatic refresh and removal listener rows omit cross-runtime
ratios because scheduling and callback contracts differ.

The two synchronous fan-in controls each verified a single loader call
for four callers. Both weak cleanup controls verified removal. The
[process records](server-processes.csv) include all four checks without
assigning a performance rank.

## Resident lookups

Each pair of numbers is **.NET 10 / Caffeine** in ns/op through cleanup.
Both drivers use preboxed keys. Every read hit. The ten-reader numbers
measure aggregate throughput. Deadlines are one hour in the future.

| Entries | Readers |         Pattern |      Stats on | Change |     Stats off | Change |
| ------- | ------: | --------------: | ------------: | -----: | ------------: | -----: |
| 1,024   |       1 |           Cycle | 17.65 / 25.35 |  -0.6% | 14.84 / 18.41 |  -1.9% |
| 1,024   |       1 |       Cycle TTL | 26.75 / 36.54 |  -3.2% | 21.98 / 36.15 |  -2.8% |
| 1,024   |       1 |       Cycle TTI | 29.36 / 36.87 |  -2.1% | 23.34 / 37.73 |  -2.0% |
| 1,024   |       1 | Cycle TTL + TTI | 29.39 / 38.21 |  -2.0% | 23.23 / 39.35 |  -2.8% |
| 1,024   |       1 |         Hot key | 16.85 / 23.14 |  -4.9% | 14.02 / 16.66 |  -3.2% |
| 1,024   |      10 |           Cycle |   3.09 / 2.35 |  -0.1% |   1.74 / 2.09 |  -5.4% |
| 1,024   |      10 |       Cycle TTL |  4.04 / 61.53 |  -2.4% |  2.67 / 59.31 |  -1.6% |
| 1,024   |      10 |       Cycle TTI |  4.52 / 59.45 |  +0.1% |  3.10 / 60.77 |  -1.7% |
| 1,024   |      10 | Cycle TTL + TTI |  4.49 / 62.58 |  -1.3% |  3.11 / 61.05 |  -2.0% |
| 1,024   |      10 |         Hot key |   2.04 / 2.22 |  -4.3% |   1.70 / 1.53 |  -1.1% |
| 65,536  |       1 |           Cycle | 19.04 / 20.28 |  -0.4% | 15.57 / 17.67 |  -2.2% |
| 65,536  |       1 |       Cycle TTL | 29.18 / 38.87 |  -2.7% | 23.56 / 35.82 |  -4.2% |
| 65,536  |       1 |       Cycle TTI | 35.21 / 31.28 |  -0.9% | 28.91 / 32.80 |  -3.5% |
| 65,536  |       1 | Cycle TTL + TTI | 33.79 / 32.42 |  -0.2% | 29.05 / 30.60 |  -1.6% |
| 65,536  |       1 |         Hot key | 17.77 / 23.15 |  -3.2% | 14.65 / 17.34 |  -2.4% |
| 65,536  |      10 |           Cycle |   4.20 / 2.24 | +36.2% |   1.82 / 1.54 | -20.0% |
| 65,536  |      10 |       Cycle TTL |  6.14 / 61.48 | +25.5% |  2.97 / 60.52 | -15.2% |
| 65,536  |      10 |       Cycle TTI | 10.43 / 60.68 |  -8.4% | 11.90 / 61.17 | +21.2% |
| 65,536  |      10 | Cycle TTL + TTI | 10.41 / 61.64 |  -5.9% | 12.04 / 61.07 | +21.5% |
| 65,536  |      10 |         Hot key |   2.16 / 2.27 |   0.0% |   1.71 / 1.51 |  -2.8% |

## Count and nested loads

Count-only polls the estimate continuously. Observed reads the count
once per 256 lookups. Statistics are off. The nested workloads have
statistics on and time one 4,096-parent request through cleanup. Each
parent depends on four children. Warm batches find every child resident
and need one bulk call. Cold batches need five. The nested times below
use **ms per batch**.

| Case                 | 0.7 on 10 | 0.8 on 10 | Change | Caffeine | 10 / JVM | 8 / JVM |
| -------------------- | --------: | --------: | -----: | -------: | -------: | ------: |
| Count 1,024 (ns)     |     14.67 |     15.61 |  +6.4% |     7.61 |    2.05× |   2.26× |
| Observed 1,024 (ns)  |     14.07 |     13.69 |  -2.7% |    17.76 |    0.77× |   1.14× |
| Count 65,536 (ns)    |     14.48 |     21.09 | +45.6% |     7.52 |    2.80× |   2.81× |
| Observed 65,536 (ns) |     15.83 |     15.65 |  -1.1% |    17.32 |    0.90× |   1.15× |
| Warm children (ms)   |     1.815 |     2.157 | +18.8% |    1.255 |    1.72× |   2.56× |
| Cold children (ms)   |     5.083 |     5.231 |  +2.9% |    2.177 |    2.40× |   4.66× |

## Key distributions

The same 1,048,576 requests drive all three engines. Misses trigger
inserts, so different hit rates imply different work. Foreground
ns/request excludes the final drain. All three hit rates are percentages.
Statistics are on and capacity is 65,536.

| Trace       | 0.7 hit | 0.8 hit | JVM hit | 0.7 ns | 0.8 ns | Change | Caffeine ns |
| ----------- | ------: | ------: | ------: | -----: | -----: | -----: | ----------: |
| promote     |   70.63 |   70.86 |   76.00 |  84.54 |  93.44 | +10.5% |       66.72 |
| switch      |   50.75 |   50.61 |   42.38 | 147.65 | 145.97 |  -1.1% |       77.26 |
| zipf        |   89.77 |   89.76 |   89.16 |  46.01 |  42.79 |  -7.0% |       43.39 |
| cycle       |   80.57 |   80.40 |   78.51 |  49.63 |  47.65 |  -4.0% |       32.21 |
| uniform     |   24.13 |   24.13 |   24.43 | 253.25 | 243.66 |  -3.8% |      141.69 |
| bursts      |   34.46 |   34.50 |   35.23 | 155.60 | 146.26 |  -6.0% |       73.09 |
| hotset-scan |   65.68 |   65.72 |   64.79 |  66.31 |  70.23 |  +5.9% |       59.53 |
| phase       |   93.75 |   93.75 |   93.75 |  45.47 |  45.66 |  +0.4% |       38.97 |

The separate policy control drained after each request over the first
262,144 keys of `promote`. At the median, .NET 10 hit rates were
81.34% on 0.7.0 and 81.34% on the candidate. Caffeine reached
81.34%. The shorter input and cleanup cadence preclude a time
comparison with the foreground trace.
