# Changing hot sets at constant capacity

The [large trace comparison](followup.md#larger-traces) identified two
cases with a hit-rate gap. The first question was whether this came from
occupancy, ordering of read observations, or the admission policy itself.

## Equal capacity

The [ordered drivers](controls/README.md#ordered-replay) process an
identical sequence of keys on each runtime. Each of the three inputs
contains 16 blocks of 65,536 requests. Every engine verified the values
and the final accounting. Checksums agreed for all blocks across all
modes. The [records](ordered.csv) retain the window limit and hits by
block. The table gives median hit percentage over three trials following
one warmup. These runs have no timing measurements. The earlier .NET
build with protected observations is `previous` in the CSV. The
first controller change is `turnover`. The final controller is
`guarded`. All .NET runs use Workstation GC.

| Traffic | Protected observations | Same, strict | Caffeine | Caffeine direct | Caffeine strict |
| ------- | ---------------------: | -----------: | -------: | --------------: | --------------: |
| Switch  |                  36.08 |        35.35 |    42.21 |           46.94 |           46.92 |
| Promote |                  68.34 |        67.39 |    76.18 |           68.74 |           68.68 |
| Bursts  |                  34.52 |        34.67 |    35.38 |           34.94 |           34.97 |

| Traffic | Turnover | Turnover strict | Guarded | Guarded strict |
| ------- | -------: | --------------: | ------: | -------------: |
| Switch  |    50.72 |           52.87 |   50.83 |          52.96 |
| Promote |    70.63 |           69.58 |   70.44 |          69.70 |
| Bursts  |    34.57 |           34.19 |   34.61 |          34.37 |

Strict means cleanup after every request. All strict runs stayed
within 65,536 at the sampling points. The Java direct executor alone
gave nearly the same results as strict on these inputs. Its differences
from the default include read coverage and admission timing as well as
temporary occupancy.

- **Switch** changes the hot set every block. The original gap widened
  to 11.57 percentage points under strict cleanup. At the end of
  block 10 (counting from one) in trial 3 the .NET window was still 656,
  and the strict Caffeine window had grown to 10,441. At the end they
  were 4,752 and 19,357. In the same trial with the final controller
  the two .NET limits were 12,207 and 24,332. Every measured strict run
  consumed or accounted for all hits with zero drops on .NET.
- **Promote** switches between sets of 49,152 keys. The gap fell to
  1.29 points under strict cleanup. Median consumed read events on the
  JVM were 85,476 against 798,765 hits with its default executor,
  and 698,807 against 720,152 hits with strict cleanup. The default
  JVM reached 68,499 mappings at a sampling point. Neither occupancy
  nor the lower replay count in isolation explains those hits.
  The guarded build still trails the JVM default by 5.74 points.
  Its default medians were 234,243 dropped offers and 738,579 hits.
  The corresponding strict hit rate was slightly lower despite full
  coverage. This trace is sensitive to event timing.
- **Bursts** interleaves a stable set, a shifting region and new keys.
  Hit rates were close in both modes.

## Separating the window decision from frequency aging

The original controller waited for ten times the capacity in policy
observations before acting. On `switch` a region lasts just one capacity
of requests. In the [revised controller](../../adr/0002-adaptive-policy.md#geometry-and-adaptation)
a full capacity of insertions can trigger an earlier decision, provided
the sample already contains at least a window's worth of hits. The old
observation limit still applies to read-heavy workloads. No new counters
are needed.

The controls narrowed the choice.

- Accelerating the clock for every workload cost 8–12 percentage points
  in some cycling workloads. Changing the sketch's aging period also
  hurt loops. Both clocks can progress independently.
- Counting only insertions triggered a contraction during prefill.
  In two Server GC processes with one writer at 65,536 entries, the
  seven recent lookups per put hit 89.58% and 90.16% of the time.
  Requiring enough hits restored 100% in both. Each process used six
  warmups and six samples of 524,288 additions.
- Preserving only the original collapse guard once the window grew
  cost 6.95 and 9.47 points on the longer `blocks` inputs at 513 and
  1,024. Using the full capacity for _every_ growth decision gave up
  the entire protected budget in the small `echo` trial. Use the
  adjustable budget for the additional decisions. The probation
  allocation stays fixed.

## Matched policy replay

The [direct driver](controls/README.md#turnover-control) runs the policy
sources from the 0.6.0 release and the local implementation on matching
seeds. Each run processes every request in order, starts cold and checks
the resident count after each operation. Across 130 inputs, five seeds
and both revisions, all 725,754,880 requests passed the checks. These
are synthetic traces. They exercise specific failure modes and carry
no production workload weights.

By median hit percentage, 74 inputs improved by at least 0.5 percentage
points, 55 moved less than 0.5 points in either direction and one lost
more than 0.5 points. The [final records](guarded.csv) include the
minimum and maximum paired differences. The [first controller](turnover.csv)
had the same number of gains and losses by that threshold. Between
those two versions all 130 medians moved less than 0.5 points.
For example, `loopWide` at
8,192 lost 0.41 points by median, with individual changes from −1.40 to
+3.86. The extremes across seeds can be larger than the median.

| Trace    | Capacity | Hits 0.6.0 | Hits 0.7.0 | Misses 0.6.0 | Misses 0.7.0 |
| -------- | -------: | ---------: | ---------: | -----------: | -----------: |
| Switch   |   65,536 |     35.86% |     50.72% |      672,578 |      516,778 |
| Promote  |   65,536 |     67.44% |     70.11% |      341,405 |      313,444 |
| Bursts   |   65,536 |     34.48% |     34.30% |      687,011 |      688,909 |
| Drift    |    8,192 |     37.06% |     69.23% |      247,505 |      120,993 |
| Rotation |    8,192 |     34.33% |     66.96% |      193,665 |       97,426 |
| Reversal |   65,536 |     49.23% |     58.06% |      598,894 |      494,746 |
| Skew     |   65,536 |     78.44% |     78.35% |      254,283 |      255,349 |
| Echo     |    1,024 |     79.49% |     78.78% |       25,200 |       26,073 |

**Echo** interleaves one reference to a stable hot set with four
repetitions of each new key. Those short runs can keep expanding the
window at the expense of the stable set. Every seed lost between 0.51
and 0.87 points here. On the same pattern at 8,192 and 65,536 the
median losses were below 0.1 points. These controls guided selection
after the initial trials. Treat them as regression evidence. The benefit
on unseen workloads remains unknown.

## Cost in the public cache

The protected-observation and first turnover builds ran through the public API with normal
maintenance. Each pair used the same trace file. Workstation GC,
one writer, statistics enabled, three fresh processes per arm and nine
timed samples per process after at least 2.2 seconds of warmup.
Time covers the foreground trace. Each process also checked count,
values and checksum. See the [174 process records](turnover-processes.csv)
and [58 group medians](turnover-medians.csv). These include 78 trace
processes and 96 stream processes. Entries below are medians of process
medians.

| Traffic at 65,536 |       Hits, % |      ns/request | Allocated B/request |
| ----------------- | ------------: | --------------: | ------------------: |
| Switch            | 35.99 → 50.72 | 174.39 → 170.68 |       21.26 → 26.38 |
| Promote           | 68.20 → 70.53 |  99.82 → 114.41 |       13.25 → 17.02 |
| Bursts            | 34.58 → 34.44 | 173.42 → 168.44 |       16.87 → 16.87 |
| Cycle             | 80.03 → 80.49 |   65.48 → 66.85 |       12.77 → 12.81 |
| Zipf              | 89.77 → 89.77 |   56.39 → 56.34 |         9.61 → 9.61 |
| Hot set and scan  | 65.13 → 65.83 |   87.01 → 86.39 |       11.99 → 11.98 |
| Uniform           | 24.13 → 24.13 | 223.62 → 280.34 |       16.43 → 21.27 |
| Phase             | 93.75 → 93.75 |   58.50 → 57.47 |         9.53 → 9.53 |

The switch trace avoided about 147,000 misses per million requests
relative to the protected-observation build. It also pinned more
window entries on their [first hit](diagnostics.md#retaining-an-identity-after-its-first-hit).
For promote the extra 14.6 ns/request would need to save roughly
630 ns of additional backend work per avoided miss to break even in
a serial service. This calculation assumes additive costs. No service
latency is inferred. Uniform had no compensating hit gain. Every
process median increased, from 223.6–226.6 to 260.9–284.5 ns/request.
At 1,024 the corresponding medians were 140.97 and 141.63.

### Recent and shared streams

With 65,536 residents and statistics enabled, each process ran eight
warmups and nine measured samples. A sample used 1,048,576 new keys,
each followed by seven lookups. Time includes cleanup. Every arm checked
all evictions, final count, backend calls and checksum. All single-writer
lookups and all shared-set lookups hit. The lowest ten-worker group
median for recent-key hits was 99.82%.

| Traffic       | Workers | Workstation ns/op |  Server ns/op |
| ------------- | ------: | ----------------: | ------------: |
| Put + recent  |       1 |     36.82 → 36.20 | 32.33 → 32.23 |
| Load + recent |       1 |     52.86 → 52.85 | 42.61 → 43.46 |
| Put + recent  |      10 |     23.59 → 23.72 | 17.20 → 16.82 |
| Load + recent |      10 |     45.83 → 47.01 | 26.66 → 25.41 |
| Put + shared  |       1 |     47.52 → 44.48 | 47.58 → 41.87 |
| Load + shared |       1 |     62.74 → 57.31 | 59.12 → 55.03 |
| Put + shared  |      10 |     37.85 → 35.60 | 30.84 → 29.08 |
| Load + shared |      10 |     49.08 → 47.77 | 38.48 → 38.62 |

The recent-key differences were small or within run-to-run variation.
Shared-set throughput remained behind [Caffeine](followup.md) at ten
workers. These rows isolate the initial change to the adaptation clock.

## Why a single random hit became expensive

The uniform trace exposed a feedback problem. One instrumented sample
fell from 21,447 to 21,268 accepted hits in successive spans of 65,536
misses. One of those 21,268 hits was in the one-slot window. The small
drop reversed the direction, grew the window from 1 to 4,097 slots
and started a series of probes that peaked at 23,006. More mappings
received their first hits while in the window, causing the engine to
retain their identities. In four out of five measured samples a single
window hit initiated growth. Those samples allocated 18.66–21.37 bytes
per request. The remaining sample stayed at or below the initial 656
slots and allocated 16.36 bytes. Instrumentation was disabled for the
timed comparison.

Requiring two window hits unconditionally removed this trigger but
cost about 2.6 percentage points on `promote` in the direct replay.
A second control treated changes within `1/sqrt(requests)` as flat
at one slot. That protected the uniform stream but lost 1.47 points
against the first turnover build on `spikes` at capacity 1,024.
Its stable region accounts for 85% of requests. The scale of a random
change in hit rate depends on the hit rate itself.

The [final guard](../../adr/0002-adaptive-policy.md#geometry-and-adaptation)
uses both observed rates. If the change is small and the window is at
one slot, a probe has to earn the proposed share of hits. A window
that shows substantial reuse can grow immediately. This comparison
runs once at a sample boundary. It adds no fields, no clock reads
and no per-hit work. On `spikes` the guarded build recovered the
first controller's 86.76% against 86.58% on 0.6.0.

### Independent random inputs

The [reproduction steps](controls/README.md#independent-uniform-inputs)
use five different input seeds and two policy seeds per file. For each
request the driver adds the absolute change in window capacity to a
running total. The table gives mean totals over those ten replays.
The second column shows the final controller's mean hit percentage.
Across the four variants every row's mean hit rates spanned less than
0.03 percentage points. See [all 80 matched records](random-window.csv).

| Limit  |   Hits | 0.6.0 | Turnover | Fixed band | Guarded |
| ------ | -----: | ----: | -------: | ---------: | ------: |
| 8,192  | 12.37% | 1,588 |    8,923 |        815 |   7,002 |
| 8,192  | 24.79% | 1,630 |    8,954 |      1,419 |   4,269 |
| 8,192  | 49.55% | 1,733 |    8,929 |      3,420 |   5,651 |
| 8,192  | 74.19% | 1,512 |    5,348 |      1,435 |   2,295 |
| 65,536 | 12.12% |   655 |   12,025 |        655 |     983 |
| 65,536 | 24.17% |   655 |   18,147 |      2,811 |   7,465 |
| 65,536 | 48.12% |   655 |   15,406 |      3,733 |   6,070 |
| 65,536 | 71.62% |   655 |    7,954 |      2,277 |   4,300 |

The final controller still adjusts more often or farther than 0.6.0
on these stationary inputs. The reason to keep early adaptation is its
effect on changing sets. The fixed band suppresses more movement at
the expense of some of those workloads.

### Matched timing on the final controller

The [new pairs](guarded-processes.csv) compare the protected-observation
build to the guarded build, using the same files and public API method
as the earlier timing table. Both binaries ran again in alternating
order. The [ranges](guarded-medians.csv) span three new processes per
cell. Use these pairs to judge the net effect of the controller.

| Traffic at 65,536 |       Hits, % |      ns/request | Allocated B/request |
| ----------------- | ------------: | --------------: | ------------------: |
| Uniform           | 24.13 → 24.13 | 237.22 → 240.23 |       16.42 → 16.39 |
| Switch            | 35.89 → 50.72 | 174.89 → 174.77 |       21.38 → 26.26 |
| Promote           | 68.19 → 70.49 |  99.40 → 106.45 |       13.36 → 17.14 |

For uniform, process medians ranged from 234.65 to 240.23 ns before
and from 238.06 to 249.98 ns after. The earlier substantial slowdown
and increased allocation did not recur. Switch avoided about 148,000
misses per million requests at similar foreground time, with another
4.88 bytes per request. Promote still has a cost. The central estimate
of 7.05 ns per request corresponds to about 307 ns of serial backend
work per miss saved. The process ranges overlap in all three pairs.
None of the traces timed an actual backend.
