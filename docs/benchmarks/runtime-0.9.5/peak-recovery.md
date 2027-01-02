# Memory recovery and asynchronous delivery

## Shrink followed by writes

[ShrinkChurn](ShrinkChurn.cs) starts full, sets a lower maximum,
runs cleanup and continues writing at the new limit. The size and TTL
profiles reduce the entry limit. Weighted TTL lowers the weight budget
to 128 and each entry weighs two units. The separate entry limit stays
unchanged. Use 65,536 calls in each of 12 windows. See the
[24 processes](peak-shrink.csv).

The table shows medians across three .NET 10 Server GC processes per
build, **0.9.2 / Peak**. Total elapsed per call includes the resize,
786,432 puts and cleanup. Steady call measurements take the median of
the final ten windows within each process. Retained MiB measures the
managed heap after collection with the cache still alive.

| Initial entries → 64 | Resize ms | Resize bytes | Total ns/put | Steady ns/put | Steady p99.9 µs | MiB |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Size, 1,048,576 | 175.7 / 127.4 | 16,784,560 / 6,896 | 4,247 / 603 | 3,726 / 170 | 2,284 / 14.3 | 8.68 / 0.81 |
| TTL, 65,536 | 20.8 / 22.4 | 1,056,512 / 7,640 | 945 / 511 | 402 / 178 | 146 / 14.0 | 1.20 / 0.84 |
| Weighted TTL, 1,048,576 | 184.3 / 209.3 | 16,785,264 / 7,664 | 536 / 605 | 304 / 176 | 0.52 / 0.29 | 8.70 / 8.70 |
| Size, 64 | 0.50 / 0.53 | 0 / 32 | 495 / 488 | 167 / 214 | 2.02 / 2.08 | 0.66 / 0.66 |

The size-only cache releases about 7.9 MiB and stops paying for the
large frequency sketch after shrink. A weighted cache must still support
cheap and zero-weight entries up to its original entry limit. It retains
8.70 MiB here. Less transient allocation during the weighted resize
does not make it faster. Total elapsed rose 13% and total CPU rose from
574 to 689 ns/put. The [earlier long run](recovery.md#shrink-and-sustained-writes-on-strand)
separates that cost from subsequent writes. The small unchanged control
also has a slower steady median, even though its all-in cost is similar.

## Caller resume time

Use [ResultDelivery](delivery.md#end-to-end-distribution) on Server GC.
Ten threads join 512 times each unless noted. Each process discards
eight warmups and measures 12 rounds on .NET 10 or ten on .NET 8.
Each cell has three processes. Values are medians of their round
medians, **0.9.2 / Peak**. The first time spans registration of
all callers. Total p99.9 runs from an individual join until resumption.
Ready p99.9 measures how long callers wait after cancellation or
release, or after the blocked pool is allowed to resume.
CPU covers the whole process, divided by the caller count.

| [.NET 10](peak-delivery-10.csv) | Register ms | Total p99.9 ms | Ready p99.9 ms | CPU ns/caller |
| --- | ---: | ---: | ---: | ---: |
| 1 key, 640 joins | 2.67 / 0.38 | 2.92 / 0.69 | 0.14 / 0.16 | 5,205 / 5,530 |
| 1 key, shared | 4.19 / 2.02 | 5.88 / 3.75 | 1.72 / 1.70 | 4,668 / 5,094 |
| 64 keys, shared | 7.66 / 3.13 | 8.10 / 3.61 | 0.56 / 0.54 | 2,786 / 2,692 |
| 1 key, cancel | 4.14 / 2.07 | 16.09 / 14.47 | 11.83 / 12.02 | 13,705 / 14,218 |
| 1 key, distinct | 0.70 / 0.72 | 2.94 / 3.07 | 2.21 / 2.24 | 5,031 / 5,209 |
| 8 keys, shared | 4.16 / 3.36 | 4.77 / 4.02 | 0.55 / 0.57 | 2,292 / 2,309 |
| 1 key, worker | 0.60 / 0.60 | 2.42 / 2.31 | 1.76 / 1.64 | 3,958 / 4,100 |
| 64 keys, cancel | 7.32 / 4.23 | 19.23 / 16.22 | 11.87 / 11.88 | 14,283 / 16,781 |
| 64 keys, blocked | 6.83 / 4.28 | 43.42 / 40.41 | 0.81 / 1.20 | 6,216 / 5,940 |
| 1 key, blocked | 4.56 / 4.98 | 42.27 / 41.51 | 2.50 / 2.45 | 8,880 / 11,147 |

A shared cancellation source benefits most at registration. For one
key the median round p99.9 of the join call alone fell from 1.28 to
0.45 ms. Allocations stayed at 185 bytes per caller. A distinct source
per caller has no such benefit. When all waiters cancel on one key,
37,021 of 184,320 took more than 10 ms after signal on Peak, up from
31,473. Ready p99.9 barely changed on 64 keys but cancellation CPU
rose 17%. The cache continues to service the owners.

The pool was actually held for about 35 ms in the blocked cases.
No gated observer resumed early. At one key, CPU rose 26% with
little change in total delay. At 64 keys the gain at registration
outweighs a longer wait after the pool opens.

| [.NET 8](peak-delivery-8.csv) | Register ms | Total p99.9 ms | Ready p99.9 ms | CPU ns/caller |
| --- | ---: | ---: | ---: | ---: |
| 1 key, 640 joins | 1.61 / 0.39 | 1.81 / 0.65 | 0.16 / 0.19 | 5,586 / 5,589 |
| 1 key, shared | 4.22 / 2.26 | 5.83 / 3.72 | 1.64 / 1.68 | 4,215 / 4,591 |
| 64 keys, shared | 7.81 / 4.20 | 8.63 / 4.70 | 0.70 / 0.54 | 4,248 / 2,373 |
| 1 key, cancel | 4.62 / 3.81 | 49.41 / 47.66 | 45.45 / 46.00 | 79,480 / 81,391 |
| 1 key, distinct | 0.71 / 0.72 | 2.85 / 2.87 | 2.07 / 2.10 | 4,706 / 4,884 |
| 8 keys, shared | 4.18 / 3.29 | 4.69 / 3.82 | 0.50 / 0.51 | 2,109 / 2,291 |
| 1 key, worker | 0.63 / 0.60 | 2.27 / 2.23 | 1.58 / 1.60 | 3,757 / 3,937 |
| 64 keys, cancel | 7.46 / 3.79 | 55.87 / 50.50 | 45.72 / 45.36 | 78,487 / 79,891 |
| 64 keys, blocked | 6.61 / 4.55 | 42.18 / 40.49 | 0.63 / 0.85 | 5,404 / 6,049 |

Cancellation takes much longer on .NET 8. The registration improvement
still leaves 45 to 46 ms after signal at p99.9 on that runtime. Treat
simultaneous cancellation and ThreadPool starvation as separate risks
from ordinary same-key delivery.

## Under a 320 MiB memory limit

Run [RecoveryCycles](RecoveryCycles.cs) for fixed TTL and variable
expiration with 65,536 residents, 768-byte arrays and ten writers
on Linux arm64, Server GC, .NET 10.0.12. One cache per isolated
container. Use the [same cycle and accounting checks](recovery.md#alternating-writes-inactivity-and-simultaneous-expiry)
with 20 live cycles at 100 ms idle and a separate ten cycles at
80 ms idle with forced collections for reachability checks. Apply
a weight reduction in even cycles, starting at cycle zero.
The [phase records](peak-recovery.csv) split cycles by this decision.

Each cell gives **0.9.2 / Peak**. The first two columns show bytes
allocated by the single writer after 196,608 concurrent writes and
an idle interval, before any shrink in that cycle. The cgroup peak
comes from one live process per build and profile. The remaining
columns give managed MiB after collection in the separate reachability
runs.

| Profile | B/put even | B/put odd | Live peak MiB | Full, odd | After shrink | Empty after shrink | Empty without shrink |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| TTL | 936 / 804 | 936 / 811 | 320 / 263 | 61.01 / 61.06 | 2.07 / 2.17 | 1.16 / 1.24 | 2.51 / 2.56 |
| Variable | 965 / 814 | 965 / 808 | 267 / 263 | 62.41 / 62.43 | 2.11 / 2.20 | 1.16 / 1.25 | 1.90 / 1.92 |

All eight processes finished. At the empty boundaries 8,960 weak
samples agreed with the empty cache. The separate shrink checks still
found some live arrays and matched them by reference to resident keys.
These are sampled payloads. The reduction in allocation on return to
one writer coexists with a slightly larger empty managed heap. Idle
alone gives no bound on collection timing or resident memory.
The live peak of the 0.9.2 fixed case reached the configured limit.
See the [lower-limit controls](recovery.md#how-close-to-the-limit)
before interpreting these runs as deployment guidance.
