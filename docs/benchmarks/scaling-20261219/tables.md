# Observed costs and controls

The tables use the [measurement protocol](methodology.md). The cost columns give the median and the range of the process medians. Lower costs are better. Speedup compares the reference and candidate. A comparison with the lowest-cost external backend is marked “Overlap” whenever the process ranges intersect. Labels describe the data on this host only.

## Resident hits

Cleanup-inclusive wall ns per completed lookup, .NET 10 and JDK 25. The number following w is the worker count. The half-capacity rows use Guava at concurrency level 4. All other rows use level 1. Expiry uses one-hour thresholds. Statistics are off except for the two stats rows.

| Case | 67ae5c7 | candidate | MemoryCache | Caffeine | Guava | Speedup | Vs fastest external |
| --- |  ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Cycle w1 | 24.46 [23.93–24.72] | 14.49 [14.26–14.62] | 22.18 [22.10–22.64] | 17.90 [17.50–18.80] | 37.47 [37.04–38.01] | 1.69× | Lower vs Caffeine |
| Cycle w4 | 6.00 [5.68–7.21] | 3.85 [3.82–3.91] | 6.72 [6.62–7.11] | 4.98 [4.95–5.37] | 91.42 [89.39–96.53] | 1.56× | Lower vs Caffeine |
| Cycle w10 | 2.77 [2.68–2.85] | 1.74 [1.72–1.79] | 58.23 [16.19–67.92] | 2.06 [2.01–2.45] | 261.97 [260.00–263.15] | 1.59× | Lower vs Caffeine |
| Stats w1 | 30.64 [29.88–31.25] | 18.41 [18.18–18.66] | 23.67 [23.16–24.96] | 24.52 [23.87–24.95] | 39.89 [38.80–40.23] | 1.66× | Lower vs MemoryCache |
| Hot w1 | 27.89 [27.54–28.08] | 13.92 [13.80–13.97] | 22.18 [22.12–22.51] | 16.49 [16.09–17.21] | 35.46 [35.19–35.51] | 2.00× | Lower vs Caffeine |
| Half w1 | 25.94 [25.72–26.17] | 14.14 [14.11–14.39] | 22.11 [22.11–22.36] | 18.08 [17.60–21.29] | 36.45 [36.38–37.02] | 1.83× | Lower vs Caffeine |
| 16384 w1 | 23.91 [23.46–24.23] | 14.88 [14.75–15.13] | 22.13 [22.12–22.87] | 17.88 [16.96–18.18] | 44.67 [44.16–44.93] | 1.61× | Lower vs Caffeine |
| 65536 w1 | 25.29 [24.98–37.79] | 16.60 [16.35–16.90] | 22.31 [22.27–22.69] | 17.31 [17.00–18.08] | 47.83 [47.69–49.01] | 1.52× | Lower vs Caffeine |
| Stats w10 | 4.19 [4.00–4.88] | 2.31 [2.28–3.94] | 26.18 [15.14–65.09] | 2.65 [2.43–3.17] | 262.26 [255.46–262.71] | 1.82× | Overlap vs Caffeine |
| Hot w10 | 3.43 [3.22–3.61] | 1.68 [1.66–1.81] | 28.46 [28.36–28.89] | 1.59 [1.54–1.63] | 261.77 [259.99–261.91] | 2.04× | Higher vs Caffeine |
| Half w10 | 3.01 [2.81–3.18] | 1.68 [1.68–1.75] | 36.79 [24.81–53.38] | 2.32 [2.22–2.50] | 92.10 [87.06–92.56] | 1.79× | Lower vs Caffeine |
| 16384 w10 | 2.86 [2.82–2.87] | 1.86 [1.85–1.89] | 13.00 [6.89–60.27] | 1.58 [1.50–1.64] | 262.60 [261.79–264.26] | 1.54× | Higher vs Caffeine |
| 65536 w10 | 4.63 [4.31–4.70] | 2.72 [2.48–2.86] | 11.76 [7.98–17.02] | 1.62 [1.52–1.72] | 262.48 [259.85–264.45] | 1.70× | Higher vs Caffeine |
| TTL w1 | 39.40 [39.11–39.82] | 22.66 [22.44–22.72] | 22.68 [22.60–23.54] | 35.41 [30.43–38.61] | 50.66 [49.76–50.72] | 1.74× | Overlap vs MemoryCache |
| TTI w1 | 41.08 [40.76–41.72] | 24.39 [23.80–24.51] | 23.22 [22.77–23.73] | 34.75 [33.57–37.76] | 48.87 [48.13–49.12] | 1.68× | Higher vs MemoryCache |
| TTL and TTI w1 | 41.25 [41.02–41.63] | 24.17 [23.95–24.26] | 23.25 [22.82–23.26] | 36.07 [34.11–39.73] | 49.66 [49.32–50.34] | 1.71× | Higher vs MemoryCache |
| TTL w10 | 4.66 [4.62–5.17] | 2.73 [2.71–3.15] | 28.21 [19.62–31.19] | 59.86 [57.58–61.62] | 264.37 [257.16–264.90] | 1.71× | Lower vs MemoryCache |
| TTI w10 | 5.01 [4.90–5.12] | 4.01 [3.93–4.22] | 27.26 [13.88–72.26] | 59.45 [58.93–61.42] | 263.50 [262.55–264.45] | 1.25× | Lower vs MemoryCache |

## .NET runtime and key controls

Cleanup-inclusive ns per lookup. Native uses int keys on both public APIs. Untagged .NET 8 rows use preboxed keys.

| Case | 67ae5c7 | candidate | MemoryCache | Speedup |
| --- |  ---: | ---: | ---: | ---: |
| net8-w1 | 25.70 [25.14–27.10] | 20.88 [20.83–21.12] | 23.23 [22.82–23.39] | 1.23× |
| native8-w1 | 26.72 [26.51–27.86] | 14.76 [14.53–15.03] | 25.47 [25.14–25.66] | 1.81× |
| native10-w1 | 22.22 [21.82–22.69] | 12.94 [12.86–13.14] | 24.37 [24.01–28.12] | 1.72× |
| net8-w10 | 4.49 [4.29–4.59] | 2.48 [2.46–5.49] | 30.66 [10.11–69.38] | 1.81× |
| native8-w10 | 4.30 [4.08–4.50] | 1.76 [1.75–4.57] | 7.08 [6.76–8.23] | 2.44× |
| native10-w10 | 2.61 [2.57–2.80] | 1.54 [1.54–1.54] | 7.33 [6.51–9.39] | 1.69× |
| net8-write | 40.45 [38.97–42.03] | 25.46 [25.18–25.99] | 23.53 [23.50–23.72] | 1.59× |
| net8-access | 40.52 [40.10–41.33] | 26.11 [25.81–26.29] | 23.60 [23.52–23.97] | 1.55× |

## Same-image repeatability

Separate fresh processes using the same candidate DLL and arguments. Units are cleanup-inclusive wall ns per lookup.

| Case | First label | Second label | Second / first |
| --- |  ---: | ---: | ---: |
| repeat1 | 14.548 [14.436–14.693] | 14.534 [14.469–14.603] | 1.00× |
| repeat10 | 1.725 [1.712–1.769] | 1.737 [1.713–1.748] | 1.01× |

## Nested loading

Milliseconds per parent batch including cleanup. The child interval covers the nested GetAll calls and consumption of those results. B/parent is the process allocation delta, including child work.

| Parents × groups | Reference | Candidate | Speedup | Reference child ms | Candidate child ms | Reference B/parent | Candidate B/parent |
| --- |  ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 512x1-warm | 8.40 [8.37–8.45] | 0.57 [0.56–0.64] | 14.81× | 7.80 | 0.10 | 1,135 | 514 |
| 4096x1-cold | 68.96 [68.66–73.03] | 6.48 [6.44–6.52] | 10.64× | 65.21 | 2.72 | 1,701 | 1,017 |
| 4096x4-warm | 136.40 [135.08–137.57] | 5.21 [5.18–5.24] | 26.19× | 131.15 | 1.68 | 2,389 | 774 |
| 16384x4-warm | 2588.05 [2578.16–2621.56] | 23.25 [22.59–26.42] | 111.32× | 2,574.67 | 10.32 | 1,859 | 767 |
| 32768x4-warm | 10125.69 [10107.84–10423.16] | 49.57 [48.49–50.43] | 204.25× | 10,048.83 | 21.29 | 1,891 | 820 |

## Additional nested comparisons

Separate processes, in ms per batch. Guava uses one segment for full occupancy. All engines check the same values and statistics. See [ScalingProbe](../../../tools/LoadingCache.ScalingProbe/README.md) for each operation.

| Parents × groups | Candidate | Caffeine | Guava |
| --- |  ---: | ---: | ---: |
| 4096x1-cold | 5.47 [4.81–6.63] | 1.27 [1.11–1.35] | 1.89 [1.34–2.52] |
| 4096x4-warm | 5.42 [5.24–5.59] | 1.21 [1.13–1.42] | 2.05 [2.00–2.06] |
| 16384x4-warm | 17.41 [15.99–19.63] | 3.80 [3.26–4.54] | 8.03 [7.98–8.55] |
| 32768x4-warm | 40.01 [39.48–41.87] | 7.04 [6.71–8.44] | 17.50 [17.39–18.58] |

## Single-worker operations

Cleanup-inclusive ns per unit. Count and dict are separate count calls, copy is a full 4,096-pair snapshot, and observed adds one count per 256 gets. The remaining rows use a single hit or replacement. Values below 0.01 B/unit are displayed as zero.

| Case | Reference | Candidate | Speedup | Reference B/unit | Candidate B/unit |
| --- |  ---: | ---: | ---: | ---: | ---: |
| count | 18368.58 [17873.56–19592.48] | 1.83 [1.83–1.87] | 10035.45× | 0.00 | 0.00 |
| dict | 106318.97 [106207.62–108491.71] | 14.01 [13.95–14.34] | 7590.28× | 32,848.00 | 0.00 |
| copy | 120349.91 [119384.62–121920.98] | 18396.69 [18208.11–19643.82] | 6.54× | 98,464.00 | 32,792.00 |
| get | 22.30 [22.20–22.44] | 14.05 [13.95–14.27] | 1.59× | 0.00 | 0.00 |
| async | 24.40 [23.95–24.61] | 14.36 [14.20–14.46] | 1.70× | 0.00 | 0.00 |
| task | 42.92 [42.42–43.02] | 17.30 [17.23–17.64] | 2.48× | 0.00 | 0.00 |
| quiet | 26.70 [26.67–27.18] | 9.60 [9.58–9.63] | 2.78× | 0.00 | 0.00 |
| refresh | 57.80 [56.87–59.62] | 26.28 [26.19–26.45] | 2.20× | 0.00 | 0.00 |
| put | 47.34 [46.29–47.93] | 30.73 [30.65–31.10] | 1.54× | 0.00 | 0.00 |
| observed-1024 | 45.32 [44.77–45.80] | 13.74 [13.63–14.03] | 3.30× | 0.00 | 0.00 |
| observed-4096 | 101.18 [101.06–103.63] | 13.78 [13.74–14.01] | 7.35× | 0.00 | 0.00 |
| observed-32768 | 681.39 [651.60–762.02] | 13.62 [13.34–13.95] | 50.01× | 0.00 | 0.00 |
| observed-131072 | 4221.32 [4184.34–4424.50] | 20.82 [20.68–23.36] | 202.71× | 0.00 | 0.00 |

## Manual caches with count observations

Preboxed keys, one worker, statistics off. Count is one public count operation. Observed includes a count every 256 hits. Costs in cleanup-inclusive ns/op. Public count APIs have different consistency and implementation costs.

| Case | 67ae5c7 | candidate | MemoryCache | Caffeine | Guava | Speedup |
| --- |  ---: | ---: | ---: | ---: | ---: | ---: |
| count-4096 | 43199.33 [42955.99–43955.57] | 2.01 [2.00–2.08] | 8848.38 [8846.49–9043.31] | 7.46 [7.46–7.47] | 2.21 [2.20–2.25] | 21457.52× |
| observed-1024 | 67.66 [67.47–68.89] | 12.79 [12.72–12.91] | 30.70 [30.67–31.27] | 18.07 [17.76–22.50] | 38.00 [37.71–38.17] | 5.29× |
| observed-4096 | 198.44 [197.23–200.42] | 12.72 [12.66–13.57] | 56.86 [56.67–58.08] | 17.77 [17.32–21.73] | 39.12 [39.04–39.20] | 15.60× |
| observed-32768 | 1342.51 [1334.47–1348.54] | 14.44 [14.16–14.60] | 58.93 [58.89–59.01] | 17.11 [16.91–18.27] | 46.64 [46.24–47.28] | 92.96× |
| observed-131072 | 6418.44 [6310.42–6445.99] | 22.76 [22.25–23.45] | 58.74 [58.72–58.75] | 17.88 [17.31–18.48] | 56.13 [55.98–56.44] | 281.99× |

## Policy diagnostics

Separate runs. Accepted and consumed show ring cursor deltas divided by foreground hits. With statistics disabled the two drop counters are unavailable. Cores are the process CPU time divided by foreground wall time.

| Workers / stats | Image | ns/op | Accepted % | Consumed % | Full % | Failed % | Drain passes / M hits | CPU cores |
| --- |  ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1-off | 67ae5c7 | 24.53 | 24.6578 | 24.6578 | — | — | 3,852.79 | 3.01 |
| 1-off | candidate | 14.56 | 1.8124 | 1.8121 | — | — | 293.65 | 1.42 |
| 1-on | 67ae5c7 | 30.98 | 30.1367 | 30.1365 | 69.8633 | 0.0000 | 4,719.14 | 3.01 |
| 1-on | candidate | 18.39 | 2.2337 | 2.2333 | 97.7663 | 0.0000 | 367.85 | 1.42 |
| 10-off | 67ae5c7 | 2.82 | 3.3803 | 3.3803 | — | — | 132.06 | 9.79 |
| 10-off | candidate | 1.77 | 0.0773 | 0.0770 | — | — | 3.30 | 9.76 |
| 10-on | 67ae5c7 | 4.04 | 4.6350 | 4.6350 | 95.3650 | 0.0000 | 181.07 | 9.59 |
| 10-on | candidate | 2.42 | 0.1053 | 0.1053 | 99.8947 | 0.0000 | 4.41 | 9.82 |

## Forced read paths

Read interval only, ns per operation. Each sample uses 8,192 chunks of 64 hits. The explicit drain is measured separately and excluded here.

| Offer / statistics / expiry | Reference | Candidate | Speedup | Process ranges |
| --- |  ---: | ---: | ---: | ---: |
| accepted-off-none | 31.79 [31.75–32.45] | 31.60 [31.23–32.12] | 1.01× | Overlap |
| accepted-off-write | 43.06 [42.91–44.01] | 39.22 [39.07–40.03] | 1.10× | Lower |
| accepted-on-none | 34.08 [33.99–34.72] | 34.61 [34.32–35.04] | 0.98× | Overlap |
| accepted-on-write | 45.21 [45.17–46.00] | 41.77 [41.04–46.51] | 1.08× | Overlap |
| full-off-none | 20.07 [19.85–20.40] | 18.75 [18.65–19.08] | 1.07× | Lower |
| full-off-write | 27.47 [27.36–29.11] | 22.67 [22.53–24.39] | 1.21× | Lower |
| full-on-none | 27.01 [26.99–27.39] | 18.93 [18.90–19.34] | 1.43× | Lower |
| full-on-write | 38.23 [37.64–38.39] | 27.37 [27.35–27.91] | 1.40× | Lower |

## All observations replayed

Single reader with scheduling held under driver control. Both builds accept and drain all 524,288 observations per sample. Add the 8,192 read intervals to the cleanup intervals, including initial and final drains, then divide by operations before taking medians. Queue validation and whole-sample harness overhead remain outside this sum. Enqueue and dequeue counters are available with statistics on. With statistics off the queue transitions from empty to 64 and back for each chunk. All costs are ns per hit.

| Case | Reference with drains | Candidate with drains | Speedup | Drain only, reference | Drain only, candidate |
| --- |  ---: | ---: | ---: | ---: | ---: |
| accepted-off-none | 90.94 [90.81–93.05] | 67.64 [67.14–68.88] | 1.34× | 59.12 | 36.27 |
| accepted-off-write | 103.59 [103.18–105.63] | 75.74 [75.42–77.20] | 1.37× | 60.41 | 36.59 |
| accepted-on-none | 93.42 [92.90–95.12] | 70.62 [70.28–71.73] | 1.32× | 59.42 | 36.06 |
| accepted-on-write | 105.28 [104.99–107.10] | 79.50 [77.47–82.71] | 1.32× | 60.09 | 36.48 |

## Hit rates on bounded mixed traces

All use capacity 1,024 and statistics enabled. Cost is foreground ns/request, including insertion on a miss. Hit rates are percentages. The delta is candidate minus reference in percentage points, so a positive value means fewer misses.

| Trace | Reference % | Candidate % | Delta pp | Reference cost | Candidate cost | Speedup |
| --- |  ---: | ---: | ---: | ---: | ---: | ---: |
| zipf | 88.051 [88.046–88.114] | 88.058 [87.839–88.117] | +0.007 | 196.80 [194.31–229.41] | 183.18 [176.81–186.65] | 1.07× |
| hotset-scan | 74.694 [74.686–74.697] | 74.693 [74.682–74.694] | -0.001 | 185.63 [178.07–191.81] | 125.15 [121.09–127.19] | 1.48× |
| cycle | 84.248 [84.096–84.427] | 84.901 [84.670–85.866] | +0.653 | 165.29 [157.51–170.03] | 141.33 [140.35–191.74] | 1.17× |
| uniform | 25.080 [25.058–25.197] | 24.992 [24.956–25.015] | -0.088 | 583.23 [579.79–624.51] | 245.16 [244.69–247.63] | 2.38× |
| phase | 99.805 [99.805–99.805] | 99.805 [99.805–99.805] | +0.000 | 32.12 [31.82–32.41] | 29.27 [28.67–29.53] | 1.10× |
| burst | 96.368 [96.348–96.409] | 96.385 [96.366–96.404] | +0.016 | 67.80 [64.73–72.74] | 53.24 [52.09–56.39] | 1.27× |
| tail | 99.376 [99.353–99.395] | 99.362 [99.340–99.383] | -0.014 | 35.74 [35.15–36.17] | 34.30 [33.39–35.55] | 1.04× |

## Observation loss on the same traces

Dropped read events per 100 hits. The denominator includes cold-start bypasses. An admitted observation can refer to an entry that has since left the cache. These percentages cannot be subtracted from 100 to infer effective policy updates. Miss counts include a put on each miss.

| Trace | Reference drops | Candidate drops | Reference misses | Candidate misses |
| --- |  ---: | ---: | ---: | ---: |
| zipf | 0.631 [0.408–0.687] | 0.410 [0.309–0.561] | 62,648 | 62,612 |
| hotset-scan | 67.122 [65.195–68.381] | 56.590 [56.301–57.625] | 132,676 | 132,681 |
| cycle | 17.772 [17.512–18.582] | 7.792 [7.361–21.382] | 82,588 | 79,162 |
| uniform | 0.348 [0.223–1.088] | 0.017 [0.015–0.021] | 392,794 | 393,257 |
| phase | 57.855 [56.784–58.206] | 53.465 [52.033–57.323] | 1,024 | 1,024 |
| burst | 67.463 [66.094–67.797] | 65.166 [64.732–66.366] | 39,455 | 39,278 |
| tail | 68.998 [67.610–69.812] | 64.093 [63.127–65.021] | 20,565 | 21,031 |

## Same-stream controls

See [occupancy during replay](occupancy.md) before comparing the hit rates. Separate runs, one row per backend. Guava uses default segmentation. Miss counts reflect the number of extra insertions with no simulated I/O. The hash and checksum for each case must agree across all engines.

| Trace | Backend | Hit % | Misses | Foreground ns/request |
| --- |  ---: | ---: | ---: | ---: |
| zipf | candidate | 87.992 [87.914–88.064] | 62,954 | 209.02 [177.61–224.28] |
| zipf | MemoryCache | 86.969 [86.966–86.975] | 68,319 | 37.85 [37.73–38.26] |
| zipf | Caffeine | 87.962 [87.674–90.522] | 63,115 | 44.63 [22.03–57.76] |
| zipf | Guava-4 | 84.839 [84.839–84.839] | 79,486 | 74.25 [73.02–75.11] |
| hotset-scan | candidate | 74.698 [74.677–74.699] | 132,657 | 125.69 [121.67–128.07] |
| hotset-scan | MemoryCache | 74.893 [74.866–74.893] | 131,635 | 48.53 [47.43–49.75] |
| hotset-scan | Caffeine | 74.595 [74.458–74.778] | 133,193 | 27.65 [27.52–30.10] |
| hotset-scan | Guava-4 | 68.750 [68.750–68.750] | 163,840 | 67.64 [65.60–68.59] |
| cycle | candidate | 84.837 [84.806–84.875] | 79,500 | 144.32 [142.88–160.73] |
| cycle | MemoryCache | 86.534 [86.532–86.543] | 70,600 | 33.49 [33.38–35.04] |
| cycle | Caffeine | 87.006 [86.759–87.213] | 68,126 | 33.10 [31.66–36.47] |
| cycle | Guava-4 | 0.000 [0.000–0.000] | 524,288 | 100.33 [99.36–102.57] |
| uniform | candidate | 24.981 [24.929–25.001] | 393,313 | 246.20 [244.21–249.81] |
| uniform | MemoryCache | 24.917 [24.879–24.970] | 393,650 | 69.97 [69.38–70.45] |
| uniform | Caffeine | 65.825 [61.000–85.011] | 179,178 | 34.88 [28.91–39.74] |
| uniform | Guava-4 | 24.936 [24.936–24.936] | 393,554 | 112.22 [107.47–112.60] |
| phase | candidate | 99.805 [99.805–99.805] | 1,024 | 29.18 [28.74–29.34] |
| phase | MemoryCache | 99.805 [99.805–99.805] | 1,024 | 23.23 [23.22–23.30] |
| phase | Caffeine | 99.805 [99.805–99.805] | 1,024 | 28.68 [27.33–30.57] |
| phase | Guava-4 | 99.805 [99.805–99.805] | 1,024 | 50.35 [50.09–50.45] |

## Matched feature scenarios

Driver-inclusive ns per scenario cycle with statistics on. A cycle can include invalidation or a batch of 16 keys. The two allocation columns refer only to .NET.

| Scenario | Reference | Candidate | Caffeine | Speedup | Reference B/cycle | Candidate B/cycle |
| --- |  ---: | ---: | ---: | ---: | ---: | ---: |
| size-churn | 596.67 [575.88–859.33] | 224.89 [221.89–237.16] | 75.39 [64.77–79.97] | 2.65× | 345.12 | 276.35 |
| mixed | 73.87 [72.91–84.37] | 50.75 [50.67–50.83] | 53.12 [52.37–53.64] | 1.46× | 44.20 | 35.38 |
| sync-miss | 643.93 [636.19–646.22] | 416.38 [408.45–429.10] | 208.96 [186.68–225.07] | 1.55× | 609.68 | 592.51 |
| async-completed-miss | 576.51 [571.06–581.53] | 469.99 [468.89–485.29] | 307.55 [297.54–312.50] | 1.23× | 794.10 | 777.08 |
| bulk-sync | 7917.32 [7880.73–8092.38] | 2660.39 [2633.69–2713.65] | 3021.00 [2815.34–3118.05] | 2.98× | 14,269.99 | 9,576.40 |
| bulk-async | 8944.72 [8741.33–9150.56] | 2835.76 [2822.73–2893.11] | 5366.72 [5205.91–5600.25] | 3.15× | 18,779.09 | 10,088.55 |
| quiet-lookup | 30.55 [30.12–31.22] | 17.45 [17.08–17.73] | 20.80 [20.33–21.06] | 1.75× | 0.00 | 0.00 |

## Writes with drain

Wall ns per write for the entire coordinated batch including maintenance. The allocation delta includes the whole .NET process.

| Case | Reference | Candidate | Speedup | Reference B/write | Candidate B/write |
| --- |  ---: | ---: | ---: | ---: | ---: |
| changed-w1 | 324.34 [307.79–343.46] | 220.69 [218.95–228.58] | 1.47× | 416.98 | 335.29 |
| changed-w4 | 307.44 [304.02–310.00] | 248.66 [233.85–260.47] | 1.24× | 417.91 | 336.38 |
| changed-w10 | 301.27 [298.66–303.79] | 240.12 [239.55–240.97] | 1.25× | 417.27 | 336.13 |
