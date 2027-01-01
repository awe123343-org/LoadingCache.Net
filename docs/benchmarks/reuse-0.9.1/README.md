# Weighted reads and fixed expiry in 0.9.1

[Release checks](release.md) · [Request traces](traces.csv) · [Working sets](shifts.csv) · [Sustained traffic](sustained.csv) · [Streams and expiry](timing.csv) · [Paired checks](pairs.csv) · [Resident hits](hits.csv) · [Writer latency](writer.csv)

Over twelve rotations of a mixed-weight hot set at n = 32,768,
the median miss rate fell from **27.79% to 17.88%**. When requests
cycled through a range 25% larger than n, misses rose from 40.02% to
41.77%. A strong mapping with fixed expiry and no automatic refresh
now takes 32 fewer bytes. The public API is unchanged.

These are local comparisons with the published 0.9.0 package on a
ten-core M1 Pro, macOS 27.3.1 arm64, .NET 10.0.16 Server GC and Caffeine
3.3.1 on Zulu 25.0.5.1. Java uses the default executor unless marked
direct. Workstation GC and .NET 8 are secondary checks.

Of 65 timed Server GC cases against Caffeine, 39 used multiple processes per engine.
In those 39, 0.9.1 took over 10% less time than 0.9.0 in five cases.
None took over 10% more. Against Caffeine the corresponding counts
were nine faster and 21 slower, including 17 that took over 1.5 times
as long. These counts give each workload equal weight. They include
request traces, streams and full scenario cycles with different units.

## Where the misses went

A burst of repeated hits can fill a read stripe before the policy
sees an access to a different key. Under sustained turnover or
contention, [weighted caches](../../concurrency.md) sample repeat
observations of window and protected entries. First observations and
probation promotions still get an ordinary offer. Exact request
statistics and deadline checks see every read. A lower transport drop
count alone cannot establish an improvement.

Fewer protected hits also change the feedback for window sizing. While
promotions are displacing the old protected set, giving space to the
window can interrupt the replacement. The [policy](../../adr/0024-weighted-admission-and-renewal.md#reserve-feedback-for-new-demand-in-091)
holds that increase when the observed positive hits outnumber new
positive entries. In other intervals it can expand faster when demand
is moving.

We rejected growth based only on the window's share of hits. A scan
that reads each key twice gives the second read to the window, even
when it is tiny. In a [seeded replay](../../../tests/LoadingCache.Tests/WeightedPolicyTests.cs)
of 4,096 requests per phase, the two designs had 2,048 hits during
the scan. The unbounded probe grew the window to 1,641 of 2,048 weight
units. When the original keys returned it got 3,334 hits. Limiting
extra growth using hits outside the window preserved 4,065, matching
0.9.0. With an original key every 16 requests the return counts were
3,413 and 4,067.

## Sustained working sets

The [twelve-block runs](sustained.csv) use one cache per request stream,
including cold fill. Each block has 4n requests. Rotation starts a
new hot set every block, return alternates two hot sets, and the loop
cases alternate random hot reads with sequential passes. Each miss
adds a put. A block of a scan can pay for the keys displaced in the
previous block or leave that cost to the next one.

The table reports median hit percentages over seven inputs at n = 32,768.
“Sampling” is an intermediate build with the read filter and the
0.9.0 window adjustment. The miss column compares the final patch with
0.9.0 using the median hit rates before rounding. The Caffeine
[replay](PublicShift.java) reads the same key IDs as the
[.NET probe](PublicShift.cs). These runs measure hit quality only.

| Trace                        | Weights | 0.9.0 | Sampling | 0.9.1 | Change in misses | Caffeine | Direct |
| ---------------------------- | ------- | ----: | -------: | ----: | ---------------: | -------: | -----: |
| Rotating                     | Mixed   | 72.21 |    75.95 | 82.12 |           −35.6% |    53.57 |  46.49 |
| Moving range                 | Mixed   | 62.38 |    63.88 | 66.19 |           −10.1% |    42.30 |  44.50 |
| Steady core, changing fringe | Mixed   | 77.19 |    80.02 | 82.57 |           −23.6% |    74.66 |  71.80 |
| Return                       | Mixed   | 79.47 |    84.80 | 85.01 |           −27.0% |    73.21 |  68.22 |
| Steady                       | Mixed   | 73.24 |    73.24 | 73.25 |             0.0% |    75.24 |  73.21 |
| Loop, 75% of n               | Mixed   | 67.99 |    75.46 | 74.27 |           −19.6% |    67.99 |  62.10 |
| Loop, 125% of n              | Mixed   | 59.98 |    59.83 | 58.23 |            +4.4% |    54.56 |  57.27 |
| Rotating                     | Wide    | 73.08 |    75.54 | 83.41 |           −38.4% |    49.62 |  45.31 |
| Loop, 125% of n              | Wide    | 59.19 |    58.36 | 58.16 |            +2.5% |    51.87 |  57.18 |

For mixed rotation the patch gained 5.72–10.50 hit percentage points
on every input. During blocks five through twelve the sampling build
fell to 72.43% against 78.45% in 0.9.0. The new window rule reached
81.63%. Stable mixed traffic still favoured Caffeine's default executor.

Across all three sizes, 23 of 42 cases gained over 0.5 points on the
median of paired hit-rate differences. Four lost over 0.5 points. The
largest decline was the long mixed loop at 32,768. The first block
was unchanged. The paired median gained 3.23 points in blocks two
through four and lost 2.87 in blocks five through twelve.

### How often does the longer loop lose hits?

We repeated the two extreme cases with 13 new inputs and matching
policy seeds across versions. Each figure compares the hit percentages
at n = 32,768. The last column counts inputs on which 0.9.1 hit more
often. The second run called `CleanUp()` every 64 requests and checked
that neither engine dropped a read offered to its buffers.

| Cleanup  | Weights | Trace           | 0.9.0 | 0.9.1 | Median paired change, pp | Wins out of 13 |
| -------- | ------- | --------------- | ----: | ----: | -----------------------: | -------------: |
| Normal   | Mixed   | Loop, 125% of n | 60.51 | 59.95 |                    −0.97 |              4 |
| Normal   | Mixed   | Rotating        | 72.20 | 83.38 |                   +11.17 |             13 |
| Normal   | Wide    | Loop, 125% of n | 59.15 | 57.21 |                    −1.67 |              3 |
| Normal   | Wide    | Rotating        | 72.18 | 82.69 |                   +10.36 |             13 |
| Every 64 | Mixed   | Loop, 125% of n | 61.51 | 61.47 |                    −0.13 |              6 |
| Every 64 | Mixed   | Rotating        | 72.42 | 83.93 |                   +11.52 |             13 |
| Every 64 | Wide    | Loop, 125% of n | 59.57 | 59.62 |                    −0.07 |              5 |
| Every 64 | Wide    | Rotating        | 71.67 | 83.90 |                   +11.90 |             13 |

Normal maintenance lost mixed loop hits in nine inputs. Comparing
median hit rates gives 1.4% more misses in this repeat, down from
4.4% in the original seven inputs. The loss nearly disappeared with
frequent cleanup, while the rotation gains persisted. Cleanup changes
the order and timing of policy updates as well as transport losses.
This control cannot isolate a single cause.

## Short working sets

Each [short trace](shifts.csv) spans three phases of 4n requests.
A miss adds a put. At n = 65,536 with mixed weights, most of the gain on
rotation came in phase three, when old protected entries used to crowd
out the new hot set. On the moving range both later phases benefited.

| Mixed weights                | Hit % 0.9.0 | Hit % 0.9.1 | Relative change in misses | Median paired change, pp |
| ---------------------------- | ----------: | ----------: | ------------------------: | -----------------------: |
| Rotating                     |       64.68 |       82.59 |                    −50.7% |                   +17.93 |
| Moving range                 |       50.94 |       62.22 |                    −23.0% |                   +11.32 |
| Steady core, changing fringe |       73.80 |       77.87 |                    −15.5% |                    +4.08 |
| Return                       |       80.44 |       81.16 |                     −3.7% |                    +0.73 |
| Steady                       |       69.65 |       69.73 |                     −0.3% |                    −0.04 |
| Loop, 75% of n               |       71.63 |       71.38 |                     +0.9% |                    −0.25 |
| Paired scan                  |       76.42 |       76.63 |                     −0.9% |                    +0.08 |

For each engine take the median hit rate across seeds, then compare
the two miss rates. The paired column takes the median of the hit-rate
differences for matching request seeds. These statistics can differ,
especially on short traces. At this size 29 of 63 cases gained over
0.5 percentage points by the paired measure. The largest loss was
0.43 points.

### Sensitivity to cache size

We repeated the two smaller sizes with 31 new inputs per case.
Mixed rotation gained 17.52 points at n = 1,024 and 18.42 points
at n = 8,192 by the paired measure. The mixed moving range gained
0.15 and 11.27 points respectively. The benefit of faster adaptation
depends on how much room the policy has to work with.

Two paired medians at n = 1,024 fell by more than 0.5 points. The
mixed cycle lost 0.74 points. Wide rotation lost 1.03 points, with
losses over half a point on 18 of 31 inputs. Its median hit rates were
78.88% and 76.82%, giving **9.8% more misses**. Conversely the large
losses of 9.30 and 9.77 points on the wide cycle in the two initial
screens did not recur. The repeats gained 1.05 and 0.47 points.

A [diagnostic replay](feedback.csv) paired the policy seeds in addition
to the request seeds. Wide rotation at 1,024 still lost 0.83 points
with ordinary maintenance. The repeat filter skipped no observations
on 22 of the 31 inputs. At 8,192 the same trace lost 0.39 points by
the paired median and 4.54 points by the mean, with zero sampler skips.
With cleanup every 64 requests the cycle hit counts were identical on
every mixed and wide input at both sizes. Wide rotation had identical
counts on 29 of 31 inputs at 1,024 and all 31 at 8,192.

To check whether the losses generalised, we ran each version twice
on new inputs, alternating process order. Each input carries the
same number of requests. The first two columns of results below use
**mean** hit rates so the miss change counts all requests equally.
The paired column compares the two runs averaged within each input.
The last column measures ordinary variation between two runs of 0.9.0.

|     n | Trace    | Weights | Inputs | Mean hit % 0.9.0 | Mean hit % 0.9.1 | Change in total misses | Median paired change, pp | Median absolute 0.9.0 repeat difference, pp |
| ----: | -------- | ------- | -----: | ---------------: | ---------------: | ---------------------: | -----------------------: | ------------------------------------------: |
| 1,024 | Rotating | Mixed   |    512 |            69.62 |            81.97 |                 −40.7% |                   +11.14 |                                        1.23 |
| 1,024 | Rotating | Wide    |    512 |            76.48 |            76.63 |                  −0.6% |                    +0.16 |                                        2.17 |
| 1,024 | Cycle    | Mixed   |    512 |            78.42 |            78.07 |                  +1.6% |                    −0.78 |                                        2.78 |
| 1,024 | Cycle    | Wide    |    512 |            62.05 |            62.87 |                  −2.1% |                    +1.00 |                                        7.76 |
| 8,192 | Rotating | Wide    |    128 |            74.94 |            74.70 |                  +1.0% |                    −0.02 |                                        1.68 |

The 9.8% increase did not reproduce on the larger input set. Mixed
rotation improved in all four groups at 1,024. The smaller loss on
the mixed cycle changed sign between groups. At 8,192 the two median
hit rates for wide rotation were 75.29% and 73.45%, a much larger
apparent loss than the per-input comparison or the total misses show.

### Comparison with Caffeine

At n = 32,768 the [JVM replay](PublicShift.java) consumes the exact
keys exported by the .NET probe. These rows measure hit percentages.
They include cold fill. They say nothing about throughput.

| Trace            | Weight | 0.9.0 | 0.9.1 | Caffeine | Direct |
| ---------------- | ------ | ----: | ----: | -------: | -----: |
| Rotating         | Two    | 61.78 | 82.42 |    79.84 |  67.12 |
| Rotating         | Mixed  | 64.20 | 82.57 |    83.62 |  68.27 |
| Moving range     | Mixed  | 51.10 | 62.88 |    51.45 |  37.09 |
| Moving range     | Wide   | 54.75 | 62.85 |    50.07 |  35.78 |
| Steady           | Mixed  | 69.63 | 69.66 |    71.85 |  69.66 |
| Hot set and scan | Mixed  | 60.18 | 60.02 |    49.05 |  60.02 |
| Loop, 125% of n  | Mixed  | 67.31 | 67.24 |    63.18 |  59.97 |
| Loop, 75% of n   | Mixed  | 71.70 | 71.51 |    76.56 |  60.50 |

Both engines hit 81.34% in the first phase. On the shorter loop
(`twoPass`), 0.9.1 hit 36.77% in the loop and 96.11% on return.
Caffeine hit 78.61% and 68.82% respectively. With a longer loop
(`loopScan`), Caffeine still hit more often in the loop, 46.49%
against 22.45%. When the original hot set returned, 0.9.1 hit 98.15%
against 61.86%. That changed which engine had fewer total misses.
Each phase uses the median of seven inputs.

A second Caffeine run sampled occupancy every 256 requests. It still
hit 77.88% in the loop with a mean of 34,009 mappings, close to the
settled 33,819. A separate policy experiment let candidates with a
sketch count of two displace protected entries after a burst of
promotions without window hits. At n = 32,768 that gained 0.68 points
on the mixed short loop but lost 1.24 on the longer one. Requiring
prior window reuse still lost 1.13 points. The patch retains the
0.9.0 rule for displacing protected entries.

## Cost per request

The [request traces](traces.csv) use the same streams as the 0.9
study. Of 41 cases, 14 gained more than 0.5 hit percentage points
and none lost that much. Of those gains, 12 were in the 28 cases with
multiple processes. The largest losses were on the ten-worker hot
set with a scan, 0.36 points in a single-process screen with mixed
weights and 0.34 points in two processes with a constant weight of two.

These mixed-weight cases use three processes per engine. Each miss
does more work because it inserts an entry. Promote changes the hot
set once and returns. Switch changes it every block. The TTL rows
also expire entries while the load runs.

On single-worker Switch without expiry both versions reported zero
transport drops. Hit rate still rose from 56.46% to 59.71%. With ten
workers the hit rate rose from 56.50% to 61.08% and median drops fell
from 338,156 to 217,737. For comparison Caffeine hit 43.74% on the
ten-worker trace. Sampling changes which observations inform the policy
even when there is enough room in the read buffers.

| Trace, ns/request | Workers |  0.9.0 |  0.9.1 | Caffeine | Relative change in misses vs 0.9.0 |
| ----------------- | ------: | -----: | -----: | -------: | ---------------------------------: |
| Promote           |       1 |  82.40 |  79.35 |    42.74 |                              −6.7% |
| Promote           |      10 |  51.17 |  50.20 |    50.33 |                              −1.7% |
| Promote with TTL  |       1 | 120.01 | 107.93 |    52.60 |                               0.0% |
| Promote with TTL  |      10 |  81.88 |  88.70 |    71.83 |                              −0.2% |
| Switch            |       1 | 153.74 | 132.25 |   175.73 |                              −7.5% |
| Switch            |      10 |  93.61 |  87.44 |   208.65 |                             −10.5% |
| Switch with TTL   |       1 | 183.43 | 159.69 |    78.07 |                              −5.3% |
| Switch with TTL   |      10 | 114.60 | 105.41 |   121.76 |                              −4.4% |
| Bursts            |       1 | 205.59 | 171.15 |   305.25 |                              −2.6% |
| Zipf              |       1 |  72.36 |  67.19 |    27.38 |                               0.0% |

### Alternating the process order

We repeated ten request traces and the resident variable read in
[four pairs per case](pairs.csv), reversing the engine order each
time. The inputs and harness binary matched within each pair. Each
of the 16 Switch pairs improved hit rate. All eight single-worker
Switch pairs were faster, as were six of eight ten-worker pairs.

| Switch     | Workers | Hit % 0.9.0 | Hit % 0.9.1 | Change in misses | ns/request 0.9.0 | ns/request 0.9.1 |
| ---------- | ------: | ----------: | ----------: | ---------------: | ---------------: | ---------------: |
| No expiry  |       1 |       56.47 |       59.72 |            −7.5% |           162.56 |           130.49 |
| No expiry  |      10 |       56.35 |       61.12 |           −10.9% |            94.69 |            88.69 |
| Active TTL |       1 |       57.92 |       60.24 |            −5.5% |           188.47 |           165.78 |
| Active TTL |      10 |       58.55 |       60.34 |            −4.3% |           114.19 |           108.29 |

The largest initial slowdown, 12.0% on the hot set with a scan at ten
workers, fell to 1.0% in the repeats. Ten-worker Promote with TTL
went from 8.3% slower to 2.8% faster. Ten-worker Bursts improved by
10.8% on repeat, less than the initial 24.1% gain. On single-worker
Promote, 6.5% fewer misses came with a 0.9% increase in time. These
probes insert a pre-existing value on a miss. Applications that pay
for a backend request can see a different tradeoff.

### Expiry work outside the timer

For Promote with TTL and ten workers, reaching the live count took up
to 126 extra cleanup passes on 0.9.0 and 118 on 0.9.1. The cache limits
the amount of expiration work per pass. A [separate experiment](promote.csv)
during development used six processes per build.
After the timed cleanup, the median process still had about 13,900
expired mappings on both 0.9.0 and the sampling-only build. Reconciling
them cost 1.63 and 1.60 ns/request respectively, in addition to 86.50
and 81.08 ns/request inside the timer. These numbers describe the
intermediate experiment. Only the extra pass counts are available for
the final patch.

### Resident hits

The [resident probe](hits.csv) alternated the two .NET builds
over three process pairs. Every measured request hit. With one worker,
repeatedly scanning 65,536 residents took about 9% longer. The same
work with ten workers took 13–21% less time. The size-only case also
changed, even though its policy never samples repeats. These timings
include the cost of the common read path and maintenance.

| Cache, ns/hit       | Residents | Workers | 0.9.0 | 0.9.1 |
| ------------------- | --------: | ------: | ----: | ----: |
| Size                |    65,536 |       1 | 19.28 | 21.03 |
| Weight one          |    65,536 |       1 | 20.32 | 22.14 |
| Weight one with TTL |    65,536 |       1 | 29.87 | 32.61 |
| Size                |    65,536 |      10 |  2.94 |  2.33 |
| Weight one          |    65,536 |      10 |  3.96 |  3.44 |
| Weight one with TTL |    65,536 |      10 |  5.97 |  4.79 |

For a hot key among 1,024 residents, single-worker size and weight
times increased by 0.95 and 0.77 ns/hit. Both ten-worker medians
changed by less than 0.04 ns/hit.

## Streams and expiration

The [timings](timing.csv) below use .NET 10 Server GC. The last
column divides the candidate time by Caffeine's. The shared streams
use one new key followed by seven reads from a shared set with 8,192
keys. The TTL in those streams lasts an hour. The preceding Switch
and Promote traces expire entries during the run.

| Workload, ns/op unless marked | Workers | Processes per engine |  0.9.0 |  0.9.1 | Caffeine | Ratio |
| ----------------------------- | ------: | -------------------: | -----: | -----: | -------: | ----: |
| Fresh size load               |       1 |                    3 | 219.32 | 222.49 |   119.76 | 1.86× |
| With eviction listener        |       1 |                    3 | 240.95 | 245.69 |   127.56 | 1.93× |
| Fresh TTL load                |       1 |                    3 | 250.49 | 249.73 |   149.88 | 1.67× |
| Fresh weighted load           |       1 |                    3 | 224.25 | 219.08 |   139.22 | 1.57× |
| Fresh weighted load           |      10 |                    3 | 124.41 | 122.21 |   145.02 | 0.84× |
| Fresh weighted put            |      10 |                    3 |  89.74 |  85.95 |   128.73 | 0.67× |
| Weight churn, per cycle       |       1 |                    3 | 177.48 | 186.42 |   105.56 | 1.77× |
| Weighted put, shared          |       1 |                    3 |  41.19 |  40.97 |    44.62 | 0.92× |
| Weighted load, shared         |       1 |                    3 |  51.01 |  51.31 |    54.52 | 0.94× |
| Weighted TTL load, shared     |       1 |                    3 |  68.64 |  68.04 |    74.28 | 0.92× |
| Weighted TTL load, shared     |      10 |                    3 |  38.38 |  37.01 |    65.48 | 0.56× |
| Weighted TTL put, shared      |      10 |                    3 |  29.26 |  28.62 |    52.01 | 0.55× |
| Variable read, renew          |       1 |                    2 |  71.14 |  77.01 |    26.95 | 2.86× |
| Variable put, renew           |       1 |                    2 |  82.96 |  86.47 |    36.34 | 2.38× |
| Variable update, per cycle    |       1 |                    3 | 517.78 | 510.99 |   227.78 | 2.24× |

A weight churn cycle puts one key with weight 1–4. A variable update
cycle creates an entry, replaces it after 6 ms, reads it 6 ms later and
checks for a miss after another 11 ms. The callback renews the 10 ms
duration on each creation, replacement and live read. The resident-only rows
keep all 65,536 mappings live. There a read or replacement renews the
deadline without a miss.

On single-writer fresh loads, adding a listener or a fixed TTL still
costs substantially more than on Caffeine. Even the size-only load
takes 1.86 times as long. Ten writers already perform well on the same
host with weighted caches, including shared reads and TTL. The smaller
fixed clock layout took the TTL load from 256 to 224 B/load and the
shared weighted TTL load from 32 to 28 B/op. The size-only load stayed
at 184 B/load.

The largest time ratio was 2.86× on resident variable reads. This
also regressed against 0.9.0 in all four [alternating pairs](pairs.csv),
from 69.63 to 75.90 ns/op (+9.0%). The probe uses a size limit, so
weighted sampling is inactive. Resident-only timing includes renewal
via the expiry callback. Allocation stayed below 0.01 B/op. The full
update cycle changed by less than 2% against 0.9.0.

### Secondary runtimes

The nine .NET 10 Workstation GC cases each used two processes per
version. Changes ranged from 5.5% less time for one TTL loader to 4.2%
more for ten weighted TTL loaders. The six .NET 8.0.34 Server GC cases
were single-process screens, ranging from 2.9% less time for one weighted
loader to 6.0% more for ten weighted TTL loaders. The latter trace
therefore deserves a check before extrapolating the .NET 10 Server GC
result to other deployments.

## Storage and writer latency

With 131,072 strong entries, a one-hour TTL and no automatic refresh,
mixed weights took 248.15 → 216.15 B/entry allocated and 221.71 →
189.71 B/entry retained. Constant weights of two and zero both took
244.68 → 212.68 B allocated and 218.24 → 186.24 B retained. The
saving is 4 MiB at this cardinality. Weak mappings, variable expiry
and automatic refresh still use the extended clock layout.

The [continuous weighted writer test](writer.csv) alternates six
pairs, 25,165,824 loads per version and worker count. The table shows
the median over 48 timed windows, mean CPU and GC pause cost per load,
and pooled latency percentiles over individual calls.

| Version | Workers | ns/load | CPU ns/load | GC pause ns/load | p99.9 µs | p99.99 µs | Calls over 10 ms |
| ------- | ------: | ------: | ----------: | ---------------: | -------: | --------: | ---------------: |
| 0.9.0   |       1 |  334.12 |      367.54 |             7.09 |     1.21 |      3.33 |               12 |
| 0.9.1   |       1 |  328.90 |      360.93 |             6.98 |     1.17 |      4.75 |                7 |
| 0.9.0   |      10 |  182.17 |      676.10 |             7.76 |    58.96 |   2792.88 |              757 |
| 0.9.1   |      10 |  183.09 |      626.68 |             7.36 |    54.33 |   1766.25 |              807 |

At ten workers two slower 0.9.0 processes influenced both CPU time
and pooled latency. The median of six process medians was 174.47 →
181.15 ns/load. Only two pairs were faster on 0.9.1. More calls took
over 10 ms despite the lower pooled p99.99. Writer stalls remain open.

In an EventPipe capture of 0.9.0 with ten weighted loaders,
`EnterUnderPressure` accounted for 28.14 of 31.55 seconds of
aggregate monitor wait. In a separate instrumented stream, over 99%
of the wait time ended with space already available in the journal.
Retrying the monitor every millisecond cut p99.99 from 5.02 to 0.99 ms
but raised p99.9 from 85 to 688 µs. Spinning before the retry more than
doubled CPU per load.

Signalling only the stripe whose journal gained space also moved
the cost. With ten writers, waking that stripe's waiters cut p99.99
from 1.37 to 0.26 ms but raised p99.9 from 52 to 142 µs and CPU per
load from 597 to 946 ns. Waking one waiter raised CPU to 985 ns.
Both variants fell back to the policy monitor after a 1 ms timeout.
These two-process experiments use shorter streams and per-window
percentiles. The patch keeps the existing backpressure mechanism.

A separate experiment retired victims after releasing the policy
lock. Two short ten-worker runs averaged 122.87 → 117.63 ns for
weighted fresh loads and 112.93 → 154.23 ns for size-only fresh loads.
It omitted the barriers needed by management operations. The loss on
size alone ruled out pursuing this design.

## Fresh loads and variable deadlines

Removing the key, victim and policy monitor operations from an
isolated 0.9.0 build reduced a single writer's cost from 232 to 210
ns per fresh size load and from 232 to 217 ns per weighted load.
These unsafe controls used two processes and 524,288 additions per
round. They only estimate the cost of these particular uncontended
operations. The [executor and recursion controls](../weighted-0.9/controls.md#fresh-loads-and-variable-deadlines)
still apply. Loader callbacks retain logical recursion protection.

For variable expiry we tried reading an atomic value and deadline
between two revision checks, fencing writers around edits, and
scheduling the initial visit directly under key ownership. Compared
with the fixed-clock change alone, two screening processes reduced
resident reads from 82 to 73 ns at 65,536 mappings. Puts that renewed
the deadline cost 97 and 99 ns. The full create, renew and expire
cycle went from 512 to 486 ns. That left most of the gap and added
another publication protocol. The candidate retains the entry lock
and the existing timer wheel.

## How to reproduce

Use the [0.9 drivers](../weighted-0.9/method.md) and run each engine
in its own process. The net8.0 core DLLs used for comparison are
identified by SHA-256.

| Source              | SHA-256                                                            |
| ------------------- | ------------------------------------------------------------------ |
| Published 0.9.0     | `cfb43978fc6a7dda27441703fce5f3f03e6a43986dae7d21b5a078631024e1df` |
| 0.9.1 Release probe | `85978656d1a1da8f0b5e3db06e9977dae03fb67094e78e0721d6cbaacfd98e9e` |

Except where noted, times are medians of process medians. The final measurements reuse same-host
0.9.0 and JVM controls from earlier in this study. The request streams
and probe binaries match. Process order can still matter. The
[paired checks](pairs.csv) alternate engines. Empty cells mean
unmeasured. A time ratio above one favours Caffeine. Avoid combining
ns per request, operation and scenario cycle.

- Streams start full at 65,536. Use 1,048,576 additions even on
  secondary runtimes, eight warmups on .NET or 20 on Java and nine
  measured rounds. A mixed addition includes seven lookups. Each
  lookup counts as one operation. The shared range has 8,192 keys.
  The one-hour TTL exercises indexing without expiry.
- For rows marked `cycle`, use the scenario protocol at capacity 1,024,
  seed 419, fan-in four, statistics on, 20 warmups and 15 measured
  rounds. Use 1,000,000 cycles for weight churn, TTL and TTI and
  100,000 for the other expiry scenarios. For resident renewals use
  [ResidentExpiry](../weighted-0.9/ResidentExpiry.cs) at 65,536 with
  17 rounds on .NET and 29 on Java. Keep the last nine.
- For mixed request traces use `WeightedReplay`, 16 blocks of 65,536
  requests, weights 0, 1, 4 or 12 and a 131,072-unit budget. Active
  TTL is four blocks. Timing includes one cleanup. The CSV reports
  the maximum number of additional cleanup passes needed to reconcile
  physical and live counts outside the timer. Constant-weight traces
  use the original quality-only drivers.
- For heap cost use `WeightFootprint` with `two`, `mixed` and `zero`,
  adding `.ExpireAfterWrite(TimeSpan.FromHours(1))` before `.Build()`.
  Use three processes with three measured rounds each. Follow the
  [pooled procedure](../weighted-0.9/method.md#pooled-latency-check)
  for the continuous writer test.
- For [resident hits](hits.csv) use `LoadingCache.HitProbe` with
  preboxed keys, statistics on, five warmups and seven 200 ms rounds.
  For weight one, replace the size factory with
  `CreateWeighted<TKey, int>(capacity, capacity, static (_, _) => 1)`.
  Time includes cleanup. Empty CPU fields mean the probe did not
  collect CPU time.

For the sustained direct-executor control, one JVM process exceeded
the initial eight-minute timeout. We split the input directory by
trace, and by seed for rotation and the moving range. Each directory
has the same `shape.txt` and byte-identical inputs. Each cache starts
empty and sees its entire stream in one process. The default executor
ran the complete set in one process.

### Working-set inputs

Build `PublicShift.cs` like `WeightedReplay.cs` in the 0.9 recipe.
Use a fresh directory for each binary export. The driver records n
and the number of blocks in `shape.txt`. Each binary file contains
4n little-endian signed 32-bit key IDs per block. A fixed weight of two and mixed
weights both have a budget of 2n. Wide uses weight 257 on about one key
in 128 and one elsewhere, with a budget of 3n. LoadingCache also has
a 2n count limit. Caffeine has a weight bound only. Both drivers check
values, request counters and settled weight.

```sh
d=docs/benchmarks/reuse-0.9.1
o=artifacts/weighted-probes
jar=benchmarks/jvm/build/install/jvm-benchmarks/lib/caffeine-3.3.1.jar
p="$o/PublicShift/bin/Release/net10.0/PublicShift.dll"
set -- 32768 913 2381 15077 23993 30851 48121 70373
DOTNET_gcServer=1 dotnet "$p" "$@"
DOTNET_gcServer=1 dotnet "$p" export "$o/keys" "$@"
javac -cp "$jar" -d "$o" "$d/PublicShift.java"
java -cp "$o:$jar" PublicShift "$o/keys" default
java -cp "$o:$jar" PublicShift "$o/keys" direct

set -- 32768 31253 32680 34107 35534 36961 38388 39815
DOTNET_gcServer=1 dotnet "$p" sustained "$@"
DOTNET_gcServer=1 dotnet "$p" sustained export "$o/long" "$@"
java -cp "$o:$jar" PublicShift "$o/long" default
java -cp "$o:$jar" PublicShift "$o/long" direct
```

The default replay reports the three blocks separately. The
`sustained` replay reports block 1, blocks 2–4 and blocks 5–12.
It uses 21 seeds at n = 1,024, 11 at 8,192 and seven at 32,768,
starting at 31253 and adding 1427 each time. The longer run retains
the same cache throughout each workload. Rotation visits a fresh set
every block. Return alternates between two sets.

The earlier .NET runs used the generator inline. At n = 32,768
all 147 short and 49 sustained binary inputs matched the exported
streams byte for byte. The short replay uses these seeds in CSV order.

|               n | Sample  | Seeds                                        |
| --------------: | ------- | -------------------------------------------- |
|           1,024 | initial | Same as 32,768                               |
|           8,192 | initial | 98063, 347, 10931                            |
|          16,384 | initial | 11971, 1745, 7901, 1977, 5797                |
|          32,768 | public  | 913, 2381, 15077, 23993, 30851, 48121, 70373 |
|          65,536 | initial | 811, 2203, 4001, 6037, 7103                  |
| 1,024 and 8,192 | repeat  | 321001 + 1013i, i = 0 through 30             |

For the additional sensitivity check at 1,024, replay `cyclic` and
`rotating` in that order for mixed and then wide weights. Use seeds
1162703 + 1091i, i = 0 through 511. At 8,192 use only wide rotation
and seeds 3162719 + 1091i, i = 0 through 127. Divide each seed list
into four consecutive equal groups. Within a group run all inputs in
one process per build, in order A B B A for groups one and three and
B A A B for groups two and four. A is 0.9.0 and B is 0.9.1.

The diagnostic replay uses the repeat seeds (first nine at 32,768)
in trace order `cyclic`, `walk`, `rotating`, `steady`, `twoPass`,
`loopScan`, `hotScan`, grouped by weight as in the driver. In separate
diagnostic builds, set the policy seed to the low 32 bits of
`0x9E3779B9 × cache ordinal`, starting at one per process. Count
sampler skips separately from failed or full offers. The shipping
implementations choose their own seeds.

For the 13-input sensitivity check use sustained mode at 32,768 with
`loopScan` followed by `rotating` for each weight function. Use the
same deterministic policy seeds as above and request seeds
880561 + 1039i for i = 0 through 12. In the extra cleanup run,
drain after every 64th request and require zero dropped read events.

### Weight accounting for 0.9.2

Use `cost` in place of `sustained` above and a fresh export directory.
Java detects the mode from the export. Both drivers add the continuous
112.5% cycle and record requested, loaded and evicted weight. They check
that loaded minus evicted equals settled resident weight. Report the
fraction of requested weight served by hits alongside the hit rate.

Every 1,024 requests after the cold block, sample loaded weight minus
recorded evictions. Divide `weightSum` by `samples` for the mean.
`weightPeak` is the largest sample. Pending eviction accounting can
inflate either estimate. These runs measure quality only.
