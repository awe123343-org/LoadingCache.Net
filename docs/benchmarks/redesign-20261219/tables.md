# Costs by workload

Each cell shows the median of fresh process medians. Brackets show the smallest
and largest process medians. An em dash means the cell was not measured or lacks
a comparable contract. Speedup divides the original median by the 0.5 median.
The original is `67ae5c7`. D is the intermediate design. The selected 0.5
build is E. The [protocol](methodology.md) identifies the two campaigns,
work per operation, runtimes, instruments and timing boundaries.

The default runtime is .NET 10. JVM comparisons use Java 25. For parallel tests
the cost is elapsed time divided by completed operations across all workers.
Use the [latency histograms](diagnostics.md) for individual response times.

## Misses, eviction and bulk loads

The seven workloads include the final drain. Statistics are enabled.
Bulk costs cover a 16-key cycle. The two miss cycles explicitly invalidate
a prior result. The fresh-key stream below avoids that invalidation.
The last two columns show .NET process allocations in bytes per cycle.
JVM driver-thread bytes have a different scope.

| Cycle | Original ns | D ns | 0.5 ns | Speedup | Caffeine ns | Original B | 0.5 B |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| size-churn | 596.67 | 224.89 | 118.61 [116.70–124.13] | 5.03× | 75.39 | 345.1 | 119.2 |
| sync-miss | 643.93 | 416.38 | 193.81 [191.17–199.17] | 3.32× | 208.96 | 609.7 | 384.0 |
| async-completed-miss | 576.51 | 469.99 | 243.79 [242.81–253.53] | 2.36× | 307.55 | 794.1 | 568.0 |
| bulk-sync | 7,917.32 | 2,660.39 | 1,823.42 [1,802.75–1,875.99] | 4.34× | 3,021.00 | 14,270.0 | 5,455.9 |
| bulk-async | 8,944.72 | 2,835.76 | 1,858.24 [1,854.84–1,883.26] | 4.81× | 5,366.72 | 18,779.1 | 5,608.1 |
| mixed | 73.87 | 50.75 | 36.26 [36.03–37.87] | 2.04× | 53.12 | 44.2 | 14.5 |
| quiet-lookup | 30.55 | 17.45 | 13.30 [13.15–13.59] | 2.30× | 20.80 | 0.0 | 0.0 |

## New keys at capacity

All four workloads use a fresh resident set of 65,536 entries followed by
262,144 distinct new keys. The loader returns the key itself. Every get misses.
Every put inserts. These results include the drain. Default Caffeine and
four-segment Guava were measured in this campaign. JVM costs apply to both .NET
rows. See the [separate occupancy run](diagnostics.md) for overshoot.

| Stream | .NET | Original ns | 0.5 ns | Speedup | Caffeine ns | Guava ns | Original B | 0.5 B |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| get-w1 | 8 | 1,409.13 | 276.13 [270.32–302.97] | 5.10× | 108.55 | 201.07 | 778.6 | 399.5 |
| get-w1 | 10 | 1,091.68 | 253.09 [246.20–266.66] | 4.31× | 108.55 | 201.07 | 780.2 | 399.4 |
| get-w10 | 8 | 1,226.68 | 416.38 [397.12–423.88] | 2.95× | 130.17 | 533.36 | 765.5 | 399.9 |
| get-w10 | 10 | 1,064.07 | 409.01 [367.97–521.69] | 2.60× | 130.17 | 533.36 | 773.3 | 399.9 |
| put-w1 | 8 | 582.13 | 156.17 [145.36–166.01] | 3.73× | 103.58 | 110.07 | 440.2 | 158.8 |
| put-w1 | 10 | 534.38 | 121.23 [115.72–139.22] | 4.41× | 103.58 | 110.07 | 440.8 | 159.1 |
| put-w10 | 8 | 470.40 | 203.01 [175.36–221.07] | 2.32× | 139.26 | 382.44 | 433.4 | 159.1 |
| put-w10 | 10 | 385.53 | 172.88 [149.81–298.65] | 2.23× | 139.26 | 382.44 | 433.2 | 159.5 |

## Write batches

Changed values. Statistics disabled. The cost per write includes a drain
after each batch. The Caffeine column comes from five JMH forks and uses the
same per-worker batch size for the 1,024-entry cases. Worker coordination and
timing differ. Read this as a comparison of batch cost. The stream above is
the stronger test of identical start and completion boundaries.

| Capacity | Workers | Writes / worker / batch | Original ns | D ns | 0.5 ns | Speedup | JMH ns | Original B | 0.5 B |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1,024 | 1 | 4,096 | 324.34 | 220.69 | 104.58 [101.50–110.03] | 3.10× | 98.10 | 417.0 | 147.7 |
| 1,024 | 4 | 4,096 | 307.44 | 248.66 | 139.29 [130.82–146.07] | 2.21× | 125.15 | 417.9 | 148.3 |
| 1,024 | 10 | 4,096 | 301.27 | 240.12 | 137.56 [136.54–164.35] | 2.19× | 182.58 | 417.3 | 148.4 |
| 65,536 | 1 | 32,768 | 360.81 | — | 125.89 [124.52–129.63] | 2.87× | — | 291.0 | 94.1 |
| 65,536 | 10 | 8,192 | 368.15 | — | 173.36 [171.65–179.20] | 2.12× | — | 386.9 | 136.7 |
| 262,144 | 10 | 32,768 | 400.98 | — | 173.67 [170.99–175.93] | 2.31× | — | 381.6 | 137.0 |

## Completed async loads

All calls invalidate the preceding entry before loading. The task variant
calls `GetAsync(key).AsTask()`. The await variant consumes the returned
`ValueTask` directly. A coalesced pending call can already have a shared task.
The allocation delta in this table applies to the completed case.

| Cycle | .NET | Original ns | 0.5 ns | Original B | 0.5 B |
| --- | ---: | ---: | ---: | ---: | ---: |
| await-miss-off | 8 | 530.99 | 209.09 [207.07–211.58] | 793.5 | 448.0 |
| await-miss-off | 10 | 496.25 | 194.21 [192.13–200.36] | 793.7 | 448.0 |
| await-miss-on | 8 | 587.06 | 247.76 [246.87–248.93] | 793.3 | 448.0 |
| await-miss-on | 10 | 559.66 | 237.23 [232.60–240.20] | 793.5 | 448.0 |
| task-miss-off | 8 | 527.81 | 213.98 [212.54–214.10] | 793.4 | 520.0 |
| task-miss-off | 10 | 498.80 | 199.75 [197.65–202.12] | 793.5 | 520.0 |
| task-miss-on | 8 | 581.15 | 253.10 [252.17–253.43] | 793.2 | 520.0 |
| task-miss-on | 10 | 566.12 | 240.73 [240.30–241.06] | 793.4 | 520.0 |

## Nested bulk loading

One parent batch invokes one or four disjoint child groups in sequence.
In `32768x4-warm` each of the four groups has 32,768 ready children. The first
table uses the short warmup protocol common to the original and both new
versions. The times cover the full batch and drain. The memory columns give
allocated bytes per **parent**, including the work in its child groups.

| Batch | Original ms | D ms | 0.5 ms | Speedup | Original B | 0.5 B |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 512x1-warm | 8.40 | 0.57 | 0.36 [0.36–0.37] | 23.35× | 1,135.0 | 195.2 |
| 4096x1-cold | 68.96 | 6.48 | 2.01 [2.00–2.06] | 34.29× | 1,701.4 | 368.0 |
| 4096x4-warm | 136.40 | 5.21 | 1.66 [1.64–1.69] | 82.21× | 2,388.6 | 242.4 |
| 16384x4-warm | 2,588.05 | 23.25 | 5.94 [5.88–6.15] | 435.77× | 1,858.9 | 252.1 |
| 32768x4-warm | 10,125.69 | 49.57 | 9.63 [9.56–10.28] | 1,051.34× | 1,891.3 | 241.5 |

The second protocol warms longer and takes nine measured samples in each of
six fresh processes. Guava uses one segment. All four columns use this same
protocol. Do not combine those samples with the rows above.

| Batch | D ms | 0.5 ms | Caffeine ms | Guava ms |
| --- | ---: | ---: | ---: | ---: |
| 4096x1-cold | 5.47 | 1.80 [1.79–1.81] | 1.27 | 1.89 |
| 4096x4-warm | 5.42 | 1.51 [1.51–1.53] | 1.21 | 2.05 |
| 16384x4-warm | 17.41 | 5.26 [4.23–5.52] | 3.80 | 8.03 |
| 32768x4-warm | 40.01 | 9.50 [8.35–11.46] | 7.04 | 17.50 |

## Mixed request streams

One request is a lookup followed by a put on a miss. The measurement stops
before cleanup. Caffeine, MemoryCache and Guava use the five matching
foreground replays from the earlier study. Differences in admission and
occupancy change the number of backend calls. Two additional local
transitions, `burst` and `tail`, have no JVM peer here. Reported hit rates
belong to the timed runs. See [capacity observations](diagnostics.md) for
the independent diagnostic with sampling enabled.

| Workload | Original ns | D ns | 0.5 ns | Caffeine ns | MemoryCache ns | Guava ns | Original B | 0.5 B |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| zipf | 196.80 | 183.18 | 156.07 [144.65–246.33] | 44.63 | 37.85 | 74.25 | 56.48 | 18.24 |
| hotset-scan | 185.63 | 125.15 | 82.46 [79.25–84.19] | 27.65 | 48.53 | 67.64 | 112.29 | 39.32 |
| cycle | 165.29 | 141.33 | 88.79 [86.71–90.18] | 33.10 | 33.49 | 100.33 | 70.38 | 21.47 |
| uniform | 583.23 | 245.16 | 143.53 [135.67–144.40] | 34.88 | 69.97 | 112.22 | 333.61 | 114.10 |
| phase | 32.12 | 29.27 | 25.05 [24.53–25.74] | 28.68 | 23.23 | 50.35 | 1.05 | 0.37 |
| burst | 67.80 | 53.24 | 40.16 [37.95–44.53] | — | — | — | 16.24 | 5.72 |
| tail | 35.74 | 34.30 | 31.93 [31.24–33.04] | — | — | — | 2.82 | 0.96 |

| Workload | Original hit % | D hit % | 0.5 hit % | Caffeine hit % | MemoryCache hit % | Guava hit % | 0.5 backend calls | 0.5 drops / hit |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| zipf | 88.051 | 88.058 | 88.074 | 87.962 | 86.969 | 84.839 | 62,528 | 0.0076 |
| hotset-scan | 74.694 | 74.693 | 74.692 | 74.595 | 74.893 | 68.750 | 132,687 | 0.5791 |
| cycle | 84.248 | 84.901 | 85.154 | 87.006 | 86.534 | 0.000 | 77,835 | 0.1719 |
| uniform | 25.080 | 24.992 | 24.979 | 65.825 | 24.917 | 24.936 | 393,325 | 0.0003 |
| phase | 99.805 | 99.805 | 99.805 | 99.805 | 99.805 | 99.805 | 1,024 | 0.5709 |
| burst | 96.368 | 96.385 | 96.327 | — | — | — | 39,901 | 0.6944 |
| tail | 99.376 | 99.362 | 99.376 | — | — | — | 20,586 | 0.7159 |

## Large resident sets

Ten workers, preboxed keys, no expiry, statistics off. Each engine must
hold the entire population. A Guava default-segmentation preflight retained
261,962 of 262,144 entries, so the reported Guava results use a single
segment. The results come from five fresh processes per cell in this campaign.

| Capacity | Original ns | 0.5 ns | Speedup | Caffeine ns | MemoryCache ns | Guava ns |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 262,144 | 3.577 [3.447–4.012] | 2.121 [2.003–2.209] | 1.69× | 1.797 [1.652–1.988] | 32.219 [14.560–38.604] | 261.765 [250.268–263.153] |
| 1,048,576 | 3.917 [3.893–4.022] | 1.990 [1.973–2.053] | 1.97× | 1.669 [1.587–1.836] | 33.602 [16.338–41.061] | 274.283 [250.394–285.898] |

## Standard resident sets

All engines have the same residents. The default is 1,024 at capacity.
`cycle` scans the working set. `hot` repeats one key. `half` uses 512 entries
in all engines and four-segment Guava. Other Guava cases use one segment.
The final digit or `w` suffix gives the worker count. `write` enables TTL,
`access` enables TTI and `both` enables both. These are all hits. The Caffeine
and 0.5 columns show the process ranges to make close comparisons visible.

| Case | Original ns | D ns | 0.5 ns | Caffeine ns | MemoryCache ns | Guava ns |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| cycle1 | 24.465 | 14.492 | 12.766 [12.615–12.891] | 17.897 [17.502–18.803] | 22.184 | 37.471 |
| cycle4 | 6.001 | 3.845 | 3.262 [3.192–3.349] | 4.980 [4.948–5.374] | 6.720 | 91.425 |
| cycle10 | 2.774 | 1.743 | 1.519 [1.499–1.552] | 2.060 [2.006–2.446] | 58.233 | 261.967 |
| stats1 | 30.641 | 18.415 | 17.053 [16.962–17.178] | 24.519 [23.871–24.953] | 23.670 | 39.885 |
| hot1 | 27.886 | 13.924 | 12.545 [12.478–12.726] | 16.487 [16.091–17.215] | 22.182 | 35.461 |
| half1 | 25.937 | 14.143 | 12.653 [12.541–12.786] | 18.080 [17.597–21.291] | 22.113 | 36.448 |
| 16384-w1 | 23.909 | 14.879 | 12.567 [12.543–12.762] | 17.876 [16.962–18.182] | 22.134 | 44.666 |
| 65536-w1 | 25.293 | 16.601 | 13.548 [13.461–13.691] | 17.313 [16.998–18.076] | 22.311 | 47.834 |
| stats10 | 4.194 | 2.306 | 2.254 [2.149–2.291] | 2.655 [2.432–3.171] | 26.183 | 262.260 |
| hot10 | 3.431 | 1.678 | 1.501 [1.476–1.571] | 1.591 [1.542–1.634] | 28.458 | 261.773 |
| half10 | 3.005 | 1.680 | 1.495 [1.476–1.534] | 2.319 [2.216–2.502] | 36.790 | 92.096 |
| 16384-w10 | 2.862 | 1.863 | 1.506 [1.484–1.511] | 1.583 [1.498–1.638] | 13.001 | 262.597 |
| 65536-w10 | 4.626 | 2.722 | 1.630 [1.587–1.834] | 1.620 [1.521–1.720] | 11.756 | 262.477 |
| write1 | 39.402 | 22.664 | 19.960 [19.820–20.476] | 35.414 [30.429–38.614] | 22.675 | 50.663 |
| access1 | 41.084 | 24.393 | 21.175 [21.074–22.009] | 34.754 [33.566–37.762] | 23.218 | 48.866 |
| both1 | 41.249 | 24.170 | 21.563 [21.522–21.768] | 36.069 [34.111–39.725] | 23.251 | 49.662 |
| write10 | 4.660 | 2.732 | 2.414 [2.389–2.439] | 59.863 [57.581–61.616] | 28.212 | 264.371 |
| access10 | 5.010 | 4.007 | 3.093 [2.999–3.134] | 59.452 [58.930–61.417] | 27.259 | 263.501 |

## Additional .NET comparisons

`native` uses integer keys. MemoryCache accepts object keys and can box an
integer. Other rows have preboxed keys. `net8` means the .NET 8 counterpart
of a standard cycle, TTL or TTI hit. The default worker count is one.

| Case | Original ns | D ns | 0.5 ns | MemoryCache ns | 0.5 B / hit |
| --- | ---: | ---: | ---: | ---: | ---: |
| net8-w1 | 25.704 | 20.879 | 20.053 [19.997–20.302] | 23.226 | 0.000003 |
| native8-w1 | 26.717 | 14.761 | 13.971 [13.934–14.073] | 25.473 | 0.000002 |
| net8-w10 | 4.488 | 2.476 | 2.370 [2.348–2.552] | 30.659 | 0.000001 |
| native8-w10 | 4.300 | 1.764 | 1.652 [1.639–1.677] | 7.083 | 0.000000 |
| net8-write | 40.452 | 25.465 | 23.484 [23.292–23.551] | 23.527 | 0.000003 |
| net8-access | 40.516 | 26.112 | 24.370 [24.062–24.776] | 23.598 | 0.000003 |
| native10-w1 | 22.218 | 12.942 | 11.463 [11.320–11.759] | 24.371 | 0.000002 |
| native10-w10 | 2.606 | 1.543 | 1.361 [1.328–1.414] | 7.328 | 0.000000 |

## Count observations and replacement

Single worker on .NET 10. `count` calls `EstimatedCount` at 4,096 entries.
`dict` observes the count of the strong untimed dictionary view. `observed`
performs a count every 256 lookups across 131,072 entries. `put` replaces a
resident value. None of these ratios describes an ordinary cache hit.

| Case | Original ns | D ns | 0.5 ns | Speedup | Original B | 0.5 B |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| count | 18,368.581 | 1.830 | 1.806 [1.806–1.809] | 10,172.16× | 0.000 | 0.000 |
| dict | 106,318.967 | 14.007 | 14.023 [13.980–14.220] | 7,581.95× | 32,848.000 | 0.000 |
| put | 47.339 | 30.725 | 19.958 [19.858–20.463] | 2.37× | 0.000 | 0.000 |
| observed-131072 | 4,221.320 | 20.824 | 13.068 [13.010–13.473] | 323.03× | 0.000 | 0.000 |

[Protocol](methodology.md) · [Process medians](processes.csv) · [Paired CPU and wall time](paired.md) · [Diagnostics](diagnostics.md)
