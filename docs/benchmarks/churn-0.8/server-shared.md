# Shared hot keys with expiration, weight or an eviction listener

[Main results](README.md) · [Process medians](server-shared.csv) · [Base protocol](server-method.md)

For a service that reads the same hot keys across writers, combining
a feature with the shared read set is more revealing than averaging
a pure write stream and a separate resident lookup test. The standard
driver accepts only one feature argument. These 24 additional cases
combine sharing with each feature separately. They are excluded
from the counts and ratios in the main 205-case comparison.

Each thread loads or puts a fresh key, then performs seven lookups
from the same 8,192 keys as the other threads. All entries use the
selected feature. Each time is ns/op through cleanup, with eight
operations per addition and statistics enabled. The changes compare
0.8 with 0.7 on the indicated .NET runtime under Server GC. The ratios
divide the candidate's elapsed time by Caffeine time. A dagger (†)
indicates overlapping ranges of process medians.

| Workload      | Writers | 0.7 on 10 | 0.8 on 10 | Change | 0.7 on 8 | 0.8 on 8 | Change | Caffeine | 10 / JVM | 8 / JVM |
| ------------- | ------: | --------: | --------: | -----: | -------: | -------: | -----: | -------: | -------: | ------: |
| TTL load      |       1 |    121.33 |    120.20 |  -0.9% |   127.80 |   125.37 |  -1.9% |    74.80 |    1.61× |   1.68× |
| TTL load      |       2 |     52.77 |     51.68 |  -2.1% |    56.62 |    54.43 |  -3.9% |    55.33 |    0.93× |   0.98× |
| TTL load      |      10 |     46.22 |     44.90 |  -2.8% |    50.76 |    47.44 |  -6.5% |    71.89 |    0.62× |   0.66× |
| TTI load      |       1 |    129.84 |    128.20 |  -1.3% |   135.77 |   132.11 |  -2.7% |    78.16 |    1.64× |   1.69× |
| TTI load      |       2 |     63.37 |     60.19 |  -5.0% |    66.78 |    63.58 |  -4.8% |    56.94 |    1.06× |   1.12× |
| TTI load      |      10 |     51.15 |     46.91 |  -8.3% |    51.52 |    49.34 |  -4.2% |    73.19 |    0.64× |   0.67× |
| Weight load   |       1 |    101.45 |    102.39 |  +0.9% |   107.03 |   108.57 |  +1.4% |    56.65 |    1.81× |   1.92× |
| Weight load   |       2 |     42.06 |     40.16 |  -4.5% |    43.69 |    40.60 |  -7.1% |    35.08 |    1.14× |   1.16× |
| Weight load   |      10 |     41.52 |     36.21 | -12.8% |    44.70 |    39.01 | -12.7% |    29.49 |    1.23× |   1.32× |
| Listener load |       1 |     61.90 |     55.81 |  -9.8% |    72.16 |    67.24 |  -6.8% |    59.17 |    0.94× |   1.14× |
| Listener load |       2 |     43.01 |     33.92 | -21.1% |    48.23 |    38.17 | -20.9% |    33.31 |   1.02×† |   1.15× |
| Listener load |      10 |     41.68 |     32.36 | -22.4% |    41.68 |    33.53 | -19.6% |    28.88 |    1.12× |   1.16× |
| TTL put       |       1 |    111.97 |    108.50 |  -3.1% |   117.80 |   113.53 |  -3.6% |    63.79 |    1.70× |   1.78× |
| TTL put       |       2 |     43.69 |     40.93 |  -6.3% |    49.68 |    44.28 | -10.9% |    44.31 |    0.92× |  1.00×† |
| TTL put       |      10 |     39.94 |     36.23 |  -9.3% |    43.75 |    39.56 |  -9.6% |    55.20 |    0.66× |   0.72× |
| TTI put       |       1 |    121.41 |    119.06 |  -1.9% |   124.66 |   121.97 |  -2.2% |    64.97 |    1.83× |   1.88× |
| TTI put       |       2 |     48.43 |     47.71 |  -1.5% |    54.01 |    76.17 | +41.0% |    45.70 |    1.04× |   1.67× |
| TTI put       |      10 |     45.40 |     41.83 |  -7.8% |    48.09 |    44.50 |  -7.5% |    54.18 |    0.77× |   0.82× |
| Weight put    |       1 |     92.05 |     93.33 |  +1.4% |    99.06 |   101.28 |  +2.2% |    43.22 |    2.16× |   2.34× |
| Weight put    |       2 |     32.40 |     31.35 |  -3.2% |    32.96 |    31.97 |  -3.0% |    22.21 |    1.41× |   1.44× |
| Weight put    |      10 |     30.29 |     24.26 | -19.9% |    33.85 |    26.46 | -21.8% |    22.61 |    1.07× |   1.17× |
| Listener put  |       1 |     48.91 |     43.16 | -11.8% |    57.17 |    51.65 |  -9.7% |    46.51 |    0.93× |   1.11× |
| Listener put  |       2 |     32.67 |     27.48 | -15.9% |    35.66 |    31.01 | -13.0% |    26.25 |   1.05×† |   1.18× |
| Listener put  |      10 |     34.08 |     27.74 | -18.6% |    35.71 |    29.61 | -17.1% |    23.26 |    1.19× |   1.27× |

In this extra set, the .NET 10 candidate took at least 1.5× Caffeine
time in six of 24 cases, all with one writer. The four ten-writer
expiration cases ran in 62–77% of Caffeine time. Weighted caches still
trailed at every writer count. With ten writers, the two weighted
cases improved by 13–20% relative to 0.7. The difference between access
patterns is substantial. With one writer, TTL put plus seven recent
reads took 51.39 ns/op. Switching to the shared set raised that to
108.50. Plain size saw a much smaller change, 32.64 to 39.53.

All 360 process-median lookup hit rates were 100%. One of the 3,240
timed samples missed some hot keys. In round two, the fifth timed
Caffeine sample for a ten-writer TTI load missed 61,393 of 7,340,032
lookups (99.16% hit rate). Two warmups in the same workload also had
misses. All three samples remain in their original groups. A failed
hot lookup never triggers a replacement in this workload. Fresh-key
loads and evictions remain fixed.

The .NET 10 ten-writer load streams dropped 91.2% of read observations
at constant weight, 85.7% with TTL and 82.2% with TTI, compared with
0.92% with an eviction listener. For one writer all four dropped zero
at the median. A stable set of hot keys hides the cost of missing
feedback. The [protected entry experiment](server-shift.md) checks
the same mechanism with a change of hot set.

## Two writers on .NET 8

The TTI put with seven shared reads warrants a separate check. The
three 0.8 processes took 50.75, 76.17 and 80.27 ns/op. The latter two
dropped 3.78–3.97 million read observations, compared with 4.98 million
in the faster process. All three returned every hot key, allocated
32 B/op and spent 1.60–1.72 ns/op paused for GC. This correlation
leaves the cause of the two slower processes open.

For [six additional pairs](server-tti-pairs.csv) we alternated library
order and swapped the two original binaries into the same directory.
The .NET 8 probe, runtime, warmups and work stayed fixed. The 0.8
process was faster in all six pairs by 4.5–12.1%. The median changed
from 54.49 to 51.03 ns/op. The slow mode did not recur. Keep the
original +41.0% in the matrix and flag it as unstable.

The CSV includes the six original processes (`matrix`) and 18 follow-up
processes (`common`). Within the latter, `07` and `c86` identify the
original libraries. Three extra pairs compare two local builds
(`standard` and `crossprotected`) for the [protected read experiment](server-shift.md).
Their medians were 50.86 and 43.34 ns/op. The `order` column is the
position within a pair. The wall and CPU seconds cover the entire
follow-up process including startup and warmup. The matrix counts
only the original processes.

## Reproduction

In disposable copies of the two drivers make three substitutions.
The only change to request generation is to enable the existing shared
set in every feature run. This changes the prefill from twice capacity
to once, so no listener callback is expected before timing.

In [ScalingProbe for .NET](../../../tools/LoadingCache.ScalingProbe/Program.cs)
use the following two statements in place of the `shared` declaration
and the listener count assertion in `Stream`.

```csharp
var shared = feature is not null ? new StreamKey[capacity / 8] : null;
Check(callbacks == additions, "Wrong eviction listener count.");
```

In [ScalingProbe for the JVM](../../../benchmarks/jvm/src/main/kotlin/baseline/ScalingProbe.kt)
replace the `shared` declaration in the stream with the following line.

```kotlin
val shared = if (feature != null) Array(capacity / 8) { StreamKey(it.inv()) } else null
```

Build the .NET probe once per runtime and swap the same two library
images as the main comparison. Run each with `DOTNET_gcServer=1`.
The JVM run uses the installed classpath
with the modified ScalingProbe classes first, compiled using Kotlin
2.5.0 targeting JVM 25. Reuse the [arguments](matrix.py) for the
`ttl`, `tti`, `weight` and `eviction` streams with seven recent reads.
The new selection of the shared set applies to these copies only.
Every sample uses 1,048,576 additions, a 65,536-entry cache, one, two
or ten writers and a final cleanup. Weight is two, TTL and TTI are
one hour. Each listener run must deliver 1,048,576 callbacks.

Shuffle feature, writer count and operation combinations with
Python `random.Random(20261225)` using the order above, get before
put. Run three rounds, reversing case order for the middle round.
Within each case alternate runtime and library order and rotate the
JVM to the beginning, middle and end. Run 8 warmups on .NET or 20 on
the JVM, then 9 timed samples on both. The [export](server-shared.csv)
retains process medians for elapsed time, GC data where available,
dropped events and lookup hits out of 7,340,032. The two .NET
counters for allocation and GC pauses are per operation. All drivers
check identity, capacity, eviction count, loader calls and checksums.

The run recorded 3,744 warmups and 3,240 timed samples. SHA-256
digests identify the additional driver images. The library files are
unchanged from the [main comparison](method.md#frozen-inputs).

| Supplemental driver      | SHA-256                                                            |
| ------------------------ | ------------------------------------------------------------------ |
| .NET 8                   | `196b979d8520d137951b602d54da94c66ec6296a6911c4d226f75a7995b7880b` |
| .NET 10                  | `ca17ae89e5440c1aa6a36a7fca44e6b411105dd67a27440a1bc9d4c47b403b97` |
| Additional JVM probe jar | `9d858132533f6b17fbc7b6c4192073e3865ec9674e851f5c7b5fb3946a7fe084` |
