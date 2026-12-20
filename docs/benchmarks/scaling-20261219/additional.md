# Additional controls

The [protocol](methodology.md) defines the workloads, scopes and limitations. These are separate processes from the [main matrix](tables.md). Medians summarise process medians except for the survivor counts, which are means. Brackets span the process medians. The [compressed samples](additional.csv.gz) include warmups.

## Read scheduling

The immediate version differs from the candidate only by disabling the one-shot read delay. It retains the same read transport, locality hints, batch size and full-stripe shortcut. The two instrumented cases enable statistics and diagnostics. The other cases have statistics off. Values include cleanup, in ns per hit.

| Case | 67ae5c7 | immediate | candidate |
| --- | ---: | ---: | ---: |
| cycle1 | 24.87 [24.38–25.04] | 26.63 [25.59–27.01] | 14.63 [14.50–14.81] |
| cycle10 | 2.81 [2.71–2.84] | 3.19 [3.17–3.33] | 1.75 [1.72–1.85] |
| write1 | 39.68 [38.96–40.17] | 39.44 [39.39–40.29] | 22.47 [22.35–22.56] |
| access1 | 41.22 [41.14–41.43] | 41.36 [40.91–41.70] | 24.42 [24.20–24.58] |
| diag1 | 31.76 [30.73–32.05] | 31.03 [30.68–31.10] | 18.45 [18.44–18.59] |
| diag10 | 4.42 [4.01–4.57] | 6.65 [6.02–7.42] | 3.04 [2.41–3.47] |

## Instrumented read events

Events per 100 hits at the worker boundary. Consumption may lag reservations. The CPU column uses whole-process CPU seconds per foreground second.

| Case | Build | Accepted | Consumed | Full | Failed | CPU cores |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| diag1 | 67ae5c7 | 27.017 | 27.017 | 72.983 | 0.000 | 3.017 |
| diag1 | immediate | 34.026 | 34.026 | 65.974 | 0.000 | 3.027 |
| diag1 | candidate | 2.270 | 2.270 | 97.730 | 0.000 | 1.393 |
| diag10 | 67ae5c7 | 4.951 | 4.951 | 95.049 | 0.000 | 9.553 |
| diag10 | immediate | 3.861 | 3.861 | 96.139 | 0.000 | 9.514 |
| diag10 | candidate | 0.124 | 0.124 | 99.876 | 0.000 | 9.129 |

## Fixed request streams

Cells give foreground ns/request, hit percentage and dropped observations per 100 hits. Every miss invokes one backend operation. The five built-in traces use 524,288 requests each. Burst and tail use the same longer traces as the main matrix.

| Trace | 67ae5c7 | immediate | candidate |
| --- | ---: | ---: | ---: |
| zipf | 201.47 / 87.98 / 0.40 | 178.50 / 88.01 / 0.21 | 185.01 / 88.02 / 0.40 |
| hotset-scan | 183.22 / 74.69 / 67.65 | 126.72 / 74.69 / 55.35 | 128.00 / 74.70 / 56.31 |
| cycle | 163.45 / 84.37 / 17.68 | 141.60 / 84.93 / 7.47 | 150.99 / 84.98 / 7.76 |
| uniform | 601.45 / 25.07 / 0.24 | 249.12 / 24.97 / 0.03 | 251.44 / 24.96 / 0.02 |
| phase | 32.52 / 99.80 / 58.47 | 28.99 / 99.80 / 53.70 | 29.88 / 99.80 / 55.10 |
| burst | 70.10 / 96.39 / 67.62 | 55.13 / 96.37 / 65.26 | 52.66 / 96.40 / 64.62 |
| tail | 37.79 / 99.38 / 69.98 | 37.60 / 99.38 / 64.67 | 34.35 / 99.37 / 64.69 |

## Hot regions after a longer read phase

Mean survivors out of 128 in the second region after 3,072 puts. Each column represents a different number of hits to that region before the puts. Each cell has 24 measurements.

| Initial reads | Build | 0 | 256 | 512 | 1024 | 4096 | 8192 | 32768 | 131072 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 128 keys | 67ae5c7 | 10.54 | 61.12 | 82.38 | 121.04 | 128.00 | 128.00 | 128.00 | 128.00 |
| 128 keys | candidate | 5.21 | 124.38 | 120.71 | 124.54 | 128.00 | 128.00 | 128.00 | 128.00 |
| 1,024 keys | 67ae5c7 | 124.96 | 126.46 | 127.04 | 127.96 | 128.00 | 128.00 | 128.00 | 128.00 |
| 1,024 keys | candidate | 124.38 | 124.58 | 125.21 | 124.79 | 124.75 | 124.58 | 125.96 | 128.00 |
| 1,024 then 128 | 67ae5c7 | 123.04 | 125.00 | 124.50 | 127.50 | 128.00 | 128.00 | 128.00 | 128.00 |
| 1,024 then 128 | candidate | 122.96 | 123.33 | 124.58 | 122.58 | 123.96 | 123.08 | 124.58 | 128.00 |

## Occupied managed heap

Bytes per original entry, relative to an empty cache kept alive in the same process. Filled, read, cleared and disposed are occupied deltas after compacting collections. Allocated counts all managed allocation through the fill and its drain. The last column covers the Clear call only.

| .NET | Mode | Build | Filled | After reads | Cleared | Disposed | Allocated | Clear ns/entry |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 8 | size | 67ae5c7 | 417.90 | 417.92 | 9.92 | 9.91 | 588.15 | 242.07 |
| 8 | size | candidate | 353.20 | 353.28 | 0.08 | 0.01 | 500.94 | 60.99 |
| 8 | stats | 67ae5c7 | 417.90 | 417.92 | 9.92 | 9.91 | 588.22 | 253.41 |
| 8 | stats | candidate | 353.20 | 353.28 | 0.08 | 0.01 | 524.47 | 65.31 |
| 8 | weight | 67ae5c7 | 409.89 | 409.91 | 9.91 | 9.90 | 580.15 | 233.97 |
| 8 | weight | candidate | 377.20 | 377.28 | 0.07 | 0.01 | 476.46 | 51.82 |
| 8 | ttl | 67ae5c7 | 481.89 | 481.92 | 9.91 | 9.89 | 644.50 | 124.31 |
| 8 | ttl | candidate | 417.20 | 417.29 | 9.28 | 9.21 | 540.72 | 214.03 |
| 10 | size | 67ae5c7 | 417.89 | 417.91 | 9.91 | 9.90 | 468.07 | 171.86 |
| 10 | size | candidate | 353.20 | 353.28 | 0.08 | 0.01 | 404.46 | 58.74 |
| 10 | stats | 67ae5c7 | 417.89 | 417.91 | 9.91 | 9.90 | 468.07 | 261.66 |
| 10 | stats | candidate | 353.20 | 353.28 | 0.08 | 0.01 | 404.47 | 44.62 |
| 10 | weight | 67ae5c7 | 409.89 | 409.91 | 9.91 | 9.90 | 460.07 | 211.98 |
| 10 | weight | candidate | 377.20 | 377.28 | 0.07 | 0.01 | 428.46 | 97.67 |
| 10 | ttl | 67ae5c7 | 481.89 | 481.92 | 9.91 | 9.89 | 596.24 | 127.07 |
| 10 | ttl | candidate | 417.20 | 417.28 | 9.28 | 9.21 | 468.46 | 145.76 |

## Repeated fill and clear

One cache reused across all rounds in a process. Both timings include a drain. The byte count covers the two phases. The bucket count is inspected after the clear.

| .NET | Build | Fill ns/entry | Clear ns/entry | Total ns/entry | B/entry | Buckets |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 8 | 67ae5c7 | 585.07 | 102.68 | 706.36 [649.92–751.47] | 456.04 | 75431 |
| 8 | candidate | 356.06 | 44.54 | 400.12 [367.15–434.71] | 404.48 | 37 |
| 10 | 67ae5c7 | 435.60 | 81.60 | 535.67 [485.15–544.11] | 456.03 | 75431 |
| 10 | candidate | 305.68 | 42.48 | 349.70 [333.47–409.09] | 404.49 | 37 |

## Integer loader keys

One load and one invalidation per cycle, statistics enabled. The async loader returns a completed task. Both include final cleanup.

| .NET | Method | Build | ns/cycle | B/cycle |
| --- | ---: | ---: | ---: | ---: |
| 8 | sync | 67ae5c7 | 658.65 [642.77–660.51] | 633.34 |
| 8 | sync | candidate | 421.47 [414.92–430.61] | 568.02 |
| 8 | async | 67ae5c7 | 567.21 [564.13–575.19] | 793.38 |
| 8 | async | candidate | 480.46 [473.48–491.11] | 728.22 |
| 10 | sync | 67ae5c7 | 658.95 [650.90–686.27] | 633.32 |
| 10 | sync | candidate | 398.78 [393.16–403.22] | 568.04 |
| 10 | async | 67ae5c7 | 550.55 [549.74–557.74] | 793.48 |
| 10 | async | candidate | 453.95 [452.29–466.86] | 728.18 |

## Lookup key types

Single reader, 8,192 keys, statistics off, no expiry. The cost in ns/hit includes cleanup. Native integer and Guid keys require boxing through the MemoryCache API.

| Key | 67ae5c7 | candidate | MemoryCache |
| --- | ---: | ---: | ---: |
| random-box | 27.43 [27.23–27.46] | 16.74 [16.73–16.78] | 22.37 [22.34–22.53] |
| box-copy | 23.59 [23.58–23.79] | 14.78 [14.71–14.78] | 22.15 [22.09–22.23] |
| int | 25.56 [25.54–26.00] | 15.60 [15.02–15.87] | 30.32 [29.83–30.91] |
| step | 26.18 [26.10–26.25] | 15.40 [15.05–15.42] | 24.26 [24.23–24.60] |
| text | 37.60 [37.57–37.88] | 32.22 [32.12–33.33] | 32.57 [32.56–33.22] |
| text-copy | 41.88 [41.70–41.93] | 36.50 [36.37–36.61] | 36.32 [36.28–37.20] |
| long | 119.49 [118.51–120.10] | 106.53 [105.47–106.87] | 108.31 [106.26–108.38] |
| guids | 38.40 [38.17–38.63] | 25.48 [25.28–25.80] | 28.43 [28.26–29.63] |
