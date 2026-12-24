# Established reads under write pressure

The [first comparison](README.md#writes-and-mixed-traffic-at-65536-entries)
found a large gap when a single writer repeatedly read established keys.
Those hits cost more than recent reads even at a 100% hit rate. The
[policy counter experiment](diagnostics.md#check-the-count-inside-the-policy)
showed that several hits could share an update. This page measures
[that change](../../adr/0021-admission-and-entry-lifetime.md#repeated-reads-of-established-keys)
against the bounded-spare build with the same driver. The [build
identities and protocol](method.md) apply throughout.

The [432 process records](followup-processes.csv) give the raw-file
hashes, workload counts and medians. The [144 aggregate rows](followup-medians.csv)
also show the range of process medians. Instrumented runs are separate.

## Shared set

1,048,576 additions, seven reads per addition over a common hot set of
8,192 keys, capacity 65,536. Statistics on. The columns show the median
of three process medians in ns/op, including cleanup. Each .NET cell is
0.6.0 → bounded spares → protected observations. The Caffeine column
uses the default executor. Every lookup hit on every engine.

| Stream | Writers |        Workstation GC |             Server GC | Caffeine |
| ------ | ------: | --------------------: | --------------------: | -------: |
| Put    |       1 | 84.32 → 83.60 → 49.09 | 82.77 → 84.40 → 48.52 |    43.82 |
| Load   |       1 | 97.15 → 95.64 → 63.75 | 94.59 → 94.15 → 58.12 |    55.44 |
| Put    |      10 | 39.78 → 35.20 → 37.51 | 31.03 → 31.50 → 30.44 |    21.79 |
| Load   |      10 | 53.15 → 47.31 → 49.25 | 38.36 → 38.08 → 37.46 |    25.67 |

The new policy pass took 33–43% off elapsed time with one writer.
The ten-writer results still trail Caffeine on both collectors. Both
Workstation medians rose relative to the bounded-spare build.
The process ranges overlap for those two cases.

### Who does the work

The separate [CPU and occupancy audit](followup-replay.csv) used
524,288 puts per sample plus 3,670,016 shared reads. Each number
compares bounded spares → protected observations. Peak is the largest
sample across all timed rounds. As in the [first audit](diagnostics.md#cpu-occupancy-and-policy-coverage),
the coverage estimate subtracts dropped offers from hits. The
[direct count](diagnostics.md#check-the-count-inside-the-policy)
checks this accounting independently.

| GC          | Writers |    Wall ns/op |       CPU ns/op |      Peak count |       Coverage |
| ----------- | ------: | ------------: | --------------: | --------------: | -------------: |
| Workstation |       1 | 82.71 → 44.03 |   82.81 → 44.43 | 65,536 → 65,536 |     100 → 100% |
| Server      |       1 | 83.06 → 44.12 |   84.92 → 44.56 | 65,536 → 65,536 |     100 → 100% |
| Workstation |      10 | 36.20 → 35.40 | 126.69 → 122.25 | 67,521 → 67,412 | 15.27 → 12.55% |
| Server      |      10 | 28.21 → 29.99 | 106.53 → 111.81 | 67,406 → 67,404 | 10.99 → 11.93% |

With one writer the CPU saving tracked the wall saving. Every occupancy
sample stayed at the configured limit. Under contention, the lossy read
buffers dominate the counts. The direction of the smaller ten-writer
changes reverses between this diagnostic and the longer timed stream.

## Fresh keys and recent reads

Here and in the feature controls the arrow compares bounded spares
to protected observations. The two builds ran in rotation with the same
scaling probe. The [initial campaign](README.md#writes-and-mixed-traffic-at-65536-entries)
contains the 0.6.0 and JVM controls. Each process adds 1,048,576 keys
per sample. A worker reads from its own last 32 keys in the mixed runs.

| Stream           | Writers | Workstation GC, ns/op | Server GC, ns/op |
| ---------------- | ------: | --------------------: | ---------------: |
| Put              |       1 |       134.41 → 134.28 |  130.88 → 130.79 |
| Load             |       1 |       245.36 → 244.05 |  215.05 → 214.38 |
| Put              |      10 |       106.08 → 104.51 |    86.78 → 87.97 |
| Load             |      10 |       190.42 → 187.00 |  127.30 → 128.83 |
| Put and 7 reads  |       1 |         36.81 → 36.66 |    31.98 → 32.07 |
| Load and 7 reads |       1 |         53.54 → 53.65 |    43.20 → 43.22 |
| Put and 7 reads  |      10 |         24.64 → 22.95 |    17.26 → 18.56 |
| Load and 7 reads |      10 |         47.59 → 46.13 |    24.86 → 25.18 |

All pure-stream changes were below 2%. The ten-writer mixed put
moved in opposite directions under the two collectors. On Server GC
the ranges were 17.26–17.73 and 17.16–18.62. Neither the direction
nor the size of that change is conclusive. On the protected build,
ten-writer fresh loads allocated 86.91 B/op on Workstation and
198.34 on Server. Median GC pause costs were 47.24 and
10.13 ns/op respectively. The application
controls the collector.

## Feature controls

Fresh puts with no extra reads, statistics on, capacity 65,536.
The listener check requires exactly 1,048,576 synchronous callbacks
in addition to the prefill callbacks. Timed entries keep a live deadline
throughout. The weighted stream assigns two units per entry.

| Feature           | Writers | Workstation GC, ns/put | Server GC, ns/put |
| ----------------- | ------: | ---------------------: | ----------------: |
| Eviction listener |       1 |        168.44 → 169.02 |   162.21 → 164.85 |
| Eviction listener |      10 |        135.33 → 130.90 |   104.07 → 104.93 |
| Weight            |       1 |        150.85 → 149.20 |   149.69 → 151.37 |
| Weight            |      10 |        117.25 → 121.03 |    96.86 → 101.37 |
| TTL               |       1 |        252.62 → 252.27 |   212.61 → 213.21 |
| TTL               |      10 |        204.78 → 210.81 |   134.82 → 133.02 |
| TTI               |       1 |        255.43 → 250.89 |   206.97 → 213.45 |
| TTI               |      10 |        203.19 → 205.88 |   133.78 → 133.14 |

These streams give the new read window no hits to collect. The
largest movement was a 4.6% slowdown in the Server GC weighted case
with ten writers. The fastest process on the new build fell within
the previous range. Longer-lived timed entries still allocate about
269 B/put. Ten-writer TTL on the protected build spent 74.96 ns/put
in GC pauses on Workstation and 16.97 on Server.

### Executor and processor cost

An [instrumented control](feature-replay.csv) used the [audit drivers](controls/README.md#cpu-occupancy-and-policy-coverage)
with 524,288 fresh puts per sample. The denominator is the number
of puts. Every row has one eviction per put including the final drain.
TTL uses a one-hour deadline. Cells show elapsed / process CPU in
ns/put. Each arm has three processes and seven timed samples per
process. Workstation and Server use the protected-observation build.

| Stream            | Writers |     Workstation |          Server |        Caffeine | Caffeine direct |
| ----------------- | ------: | --------------: | --------------: | --------------: | --------------: |
| Put               |       1 | 131.02 / 131.73 | 135.63 / 208.44 | 107.93 / 150.35 | 174.21 / 179.19 |
| Eviction listener |       1 | 171.62 / 179.62 | 170.27 / 246.43 | 108.92 / 148.18 | 179.49 / 203.32 |
| TTL               |       1 | 212.28 / 212.53 | 218.51 / 304.19 | 112.49 / 167.85 | 201.71 / 204.84 |
| Put               |      10 | 102.50 / 279.42 |  96.43 / 345.51 | 113.50 / 220.51 | 122.32 / 299.08 |
| Eviction listener |      10 | 138.91 / 319.04 | 105.88 / 371.57 | 114.80 / 207.74 | 113.76 / 209.79 |
| TTL               |      10 | 152.87 / 267.57 | 136.84 / 353.37 | 127.22 / 281.35 | 123.67 / 223.61 |

For one writer, running JVM maintenance on that writer closed most of
the TTL gap and reversed the listener ranking. The default executor
still used less CPU than .NET in both feature cases. Its median sampled
occupancy for one writer was 67,247–67,261 across the three streams.
One writer on .NET and the direct executor both sampled exactly 65,536.
With ten writers, the Server GC elapsed advantage in pure puts and
listener delivery came with substantially higher CPU per put. These are
process totals and cannot attribute the difference to the GC alone.

## Small-cache controls

At capacity 1,024 the protected window stays off. The eight ScenarioProbe
medians moved by at most 1.1% in either direction. For example, size
churn went from 127.72 to 127.21 ns/cycle and TTI from 317.17 to 320.35.
The exact listener control, which checks every one of 262,144 callbacks
per sample, moved from 165.22 to 165.71 ns/put. With the listener
disabled it moved from 128.22 to 128.34. A single inline writer still
pays for synchronous listener delivery on this workload.

## Larger traces

One worker, Workstation GC for .NET, default executor for Caffeine,
1,048,576 lookups with insertion on a miss. Capacity 65,536. The table
shows ns/request and hit percentage. The [input generator](controls/README.md#shared-trace-inputs)
fixes the traffic and first-occurrence order. Each engine checks the
returned values, checksum and final size. Nine samples per process follow
at least 2.2 seconds of warmup and at least four .NET or twenty JVM
warmup rounds. Cleanup follows the timed trace.

| Traffic          |           0.6.0 |  Bounded spares | Protected observations |        Caffeine |
| ---------------- | --------------: | --------------: | ---------------------: | --------------: |
| Zipf             |  82.14 / 89.70% |  77.42 / 89.69% |         57.14 / 89.78% |  41.68 / 89.15% |
| Uniform          | 341.60 / 24.13% | 231.02 / 24.12% |        230.50 / 24.13% | 137.47 / 24.44% |
| Cycle            |  87.66 / 79.76% |  62.83 / 79.94% |         62.73 / 80.08% |  33.02 / 78.22% |
| Hot set and scan | 126.94 / 65.13% |  89.88 / 65.17% |         87.34 / 65.07% |  57.63 / 64.81% |
| Phase            |  56.86 / 93.75% |  55.87 / 93.75% |         56.65 / 93.75% |  40.10 / 93.75% |
| Switch           | 207.63 / 35.95% | 176.81 / 35.69% |        174.27 / 35.90% |  77.06 / 42.21% |
| Promote          | 138.30 / 68.18% |  97.16 / 68.16% |         96.48 / 68.19% |  66.86 / 76.31% |
| Bursts           | 268.24 / 34.68% | 181.23 / 34.65% |        177.29 / 34.61% |  73.84 / 35.30% |

Zipf benefits from repeated established reads. The allocation change
explains little of the additional gain there, with 9.90 → 9.62 B/request.
For uniform traffic, the earlier storage changes took 93.23 B/request to
16.35. On switch and promote the hit deficit predates both changes. More
misses also mean more insertions, so a comparison by request mixes
policy quality and the cost of each insertion.
The [ordered replay](policy.md) compares the same traffic under
strict per-request cleanup and records how the admission window moves.
