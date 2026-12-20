# Additional checks

[Protocol and runtime details](methodology.md) apply unless stated otherwise. The [retained records](controls.csv.gz) include discarded warmups where the driver exports them. Brackets show the minimum and maximum of process values.

## Locality and admissions

Historical read-maintenance control at 1,024 entries. Statistics off, seed 419, 262,144 requests, six processes per build, one warmup and three measured replays per process. Percentages use the mean of the process means. Differences are percentage points.

| Trace | Reference % | Candidate % | Change |
| --- | ---: | ---: | ---: |
| zipf | 87.8608 | 87.9030 | +0.0422 |
| hotset-scan | 74.3928 | 74.3916 | -0.0012 |
| phase | 99.6094 | 99.6094 | +0.0000 |
| cycle | 83.8918 | 84.7777 | +0.8859 |
| uniform | 25.3095 | 24.9306 | -0.3789 |
| scan | 0.0000 | 0.0000 | +0.0000 |

The four locality deltas average +0.2317 pp. The smallest is -0.0012 pp. The [prior screen](../read-maintenance-20260930/README.md#trace-hit-ratio-qualification) used −0.25 pp for the mean and −0.5 pp for any individual locality trace. The uniform comparator is approximately 25% at full occupancy and scan has no repeated keys.

## Short changes in locality

The [shift probe](../../../tools/LoadingCache.ScalingProbe/README.md#short-changes-in-locality) counts survivors from the first and second 128-key regions after three competing write passes. Each process contributes the mean of its measured rounds. Cells show the mean across processes with the process range. Zero reads measures survival without training the second region. The final two columns count measured rounds in which none of the second region survived.

| Second-phase hits | Reference first | Candidate first | Reference second | Candidate second | Zero survivors, reference | Zero survivors, candidate |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 0 | 128.00 [128.00–128.00] | 128.00 [128.00–128.00] | 10.54 [2.39–16.89] | 5.06 [0.00–13.00] | 92 / 108 | 99 / 108 |
| 256 | 128.00 [128.00–128.00] | 128.00 [128.00–128.00] | 70.42 [63.94–79.50] | 118.56 [114.67–121.17] | 0 / 108 | 0 / 108 |
| 512 | 128.00 [128.00–128.00] | 128.00 [128.00–128.00] | 92.84 [88.11–96.39] | 126.62 [124.94–127.94] | 0 / 108 | 0 / 108 |
| 1024 | 128.00 [128.00–128.00] | 128.00 [128.00–128.00] | 118.22 [112.72–123.28] | 127.84 [127.39–128.00] | 1 / 108 | 0 / 108 |
| 4096 | 128.00 [128.00–128.00] | 128.00 [128.00–128.00] | 127.83 [127.22–128.00] | 128.00 [128.00–128.00] | 0 / 108 | 0 / 108 |
| 8192 | 128.00 [128.00–128.00] | 128.00 [128.00–128.00] | 128.00 [128.00–128.00] | 127.96 [127.78–128.00] | 0 / 108 | 0 / 108 |
| 32768 | 128.00 [128.00–128.00] | 128.00 [128.00–128.00] | 128.00 [128.00–128.00] | 128.00 [128.00–128.00] | 0 / 108 | 0 / 108 |
| 131072 | 128.00 [128.00–128.00] | 128.00 [128.00–128.00] | 128.00 [128.00–128.00] | 128.00 [128.00–128.00] | 0 / 108 | 0 / 108 |

## Overlapping calls

The native asynchronous APIs receive 100 overlapping requests for one absent key. The gate opens after all expected loader invocations. Six processes per engine, one warmup and three measured groups each. This is a count of backend invocations per group. The barrier prevents a latency comparison.

| Backend | Calls for 100 waiters |
| --- | ---: |
| 67ae5c7 | 1 [1–1] |
| candidate | 1 [1–1] |
| MemoryCache | 100 [100–100] |

## Closed-loop response times

The [load harness](../../../tools/LoadingCache.LoadHarness/) times GetAsync through caller completion. Six processes per image with prepopulation and no timed warmup. Resident uses one million operations and four workers. Mixed uses 524,288 operations, four workers, statistics and a cancelable token. Fan-in uses 200,000 operations and groups of 100 with an intentional gate. Each cell is the median of six process values. There is no correction for coordinated omission. These exploratory results exclude external queueing delay.

| Case | Build | Requests/s | p50 µs | p95 µs | p99 µs | Backend calls |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| resident | 67ae5c7 | 20,011,221 [18,043,995–20,185,831] | 0.166 [0.125–0.166] | 0.250 [0.250–0.333] | 0.334 [0.292–0.542] | 0 [0–0] |
| resident | candidate | 21,638,100 [20,893,096–22,690,401] | 0.125 [0.125–0.125] | 0.270 [0.250–0.291] | 0.542 [0.375–0.666] | 0 [0–0] |
| mixed | 67ae5c7 | 204,979 [174,870–209,012] | 9.584 [5.167–9.834] | 76.812 [74.666–94.417] | 127.229 [124.917–151.000] | 392,340 [392,259–392,572] |
| mixed | candidate | 228,398 [221,313–231,227] | 9.416 [9.125–9.709] | 69.980 [67.458–72.000] | 116.667 [112.458–119.750] | 392,731 [392,310–392,984] |
| fan-in | 67ae5c7 | 1,221,116 [1,160,718–1,294,004] | 40.417 [36.542–42.666] | 64.896 [63.958–66.750] | 73.896 [70.333–101.333] | 2,000 [2,000–2,000] |
| fan-in | candidate | 1,227,970 [1,189,962–1,288,053] | 40.083 [36.750–41.292] | 65.105 [64.292–66.208] | 74.355 [70.666–86.959] | 2,000 [2,000–2,000] |

## Disjoint resident replacements

Each worker changes the value reference for its share of 512 preloaded keys in a size-limited cache of capacity 1,024. There are 131,072 operations per worker. Measurements include worker coordination and the final public drain. The warmup lasts at least three samples and 2.2 seconds, followed by five samples per process. Cells show the median of process medians in wall ns per write. In an earlier run the first four-writer MemoryCache process with statistics off failed the 512-resident postcondition. The final run excluded all concurrent MemoryCache replacements in advance. See the [independent resident checks](occupancy.md).

| Case | Reference | Candidate | MemoryCache |
| --- | ---: | ---: | ---: |
| changed-1-off | 58.50 [58.05–59.47] | 56.56 [56.02–57.45] | 83.82 [75.98–91.12] |
| changed-1-on | 66.19 [65.61–67.38] | 60.29 [59.19–60.80] | 76.14 [71.85–81.51] |
| changed-4-off | 52.26 [47.15–56.52] | 40.17 [37.35–42.09] | Excluded |
| changed-4-on | 51.37 [48.16–55.84] | 40.45 [39.75–42.32] | Excluded |
| changed-10-off | 28.56 [25.96–30.06] | 23.71 [22.26–24.49] | Excluded |
| changed-10-on | 29.30 [28.11–30.66] | 25.85 [24.11–27.31] | Excluded |

## JMH write batches

Caffeine write-and-drain comparison with the [write probe](../../../tools/LoadingCache.WriteProbe/README.md). Five forks, five 400 ms warmup iterations and five 400 ms measurements per fork. Each invocation writes 4,096 changed values per worker and includes bounded quiescence. Divide the mean time per invocation in each iteration by its operation count. Cells show the median and range of the fork medians. JMH and the .NET custom driver have different coordination and measurement boundaries.

| Case | Writes per batch | ns/batch | ns/write |
| --- | ---: | ---: | ---: |
| changed-w1 | 4096 | 401,803 [397,206–410,251] | 98.10 [96.97–100.16] |
| changed-w4 | 16384 | 2,050,382 [2,022,594–2,430,052] | 125.15 [123.45–148.32] |
| changed-w10 | 40960 | 7,478,609 [6,590,310–8,328,038] | 182.58 [160.90–203.32] |
