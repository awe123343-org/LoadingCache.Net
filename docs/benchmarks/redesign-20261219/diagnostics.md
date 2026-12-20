# Diagnostics and trade-offs

These measurements address different questions from the timed comparisons.
They add counters, change maintenance or measure individual requests.
The [protocol](methodology.md) records the inputs and old controls.

## Retained managed memory

Each fresh process fills 65,536 integer keys and integer values. Values below
are bytes per original entry relative to an empty cache in the same process
after compacting collections. The allocation columns count total managed
bytes during fill and drain. They include growth. The clear time covers
the call itself. Occupied bytes exclude unallocated committed space and
are sensitive to other live objects. Small negative deltas are possible.

| .NET | Mode | Original filled | D filled | 0.5 filled | After reads | After clear | Disposed | Original fill alloc | 0.5 fill alloc | 0.5 clear ns |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 8 | size | 417.90 | 353.20 | 160.00 | 160.08 | 0.08 | 0.01 | 588.15 | 200.05 | 61.38 |
| 8 | stats | 417.90 | 353.20 | 160.00 | 160.08 | 0.08 | 0.01 | 588.22 | 200.05 | 64.13 |
| 8 | weight | 409.89 | 377.20 | 216.00 | 216.07 | 0.07 | 0.01 | 580.15 | 256.05 | 98.81 |
| 8 | ttl | 481.89 | 417.20 | 288.00 | 288.08 | 0.07 | 0.01 | 644.50 | 328.05 | 188.33 |
| 10 | size | 417.89 | 353.20 | 160.00 | 160.08 | 0.08 | 0.01 | 468.07 | 176.04 | 64.68 |
| 10 | stats | 417.89 | 353.20 | 160.00 | 160.08 | 0.08 | 0.01 | 468.07 | 176.04 | 64.76 |
| 10 | weight | 409.89 | 377.20 | 216.00 | 216.07 | 0.07 | 0.01 | 460.07 | 232.03 | 93.85 |
| 10 | ttl | 481.89 | 417.20 | 288.00 | 288.08 | 0.07 | 0.01 | 596.24 | 304.03 | 99.66 |

For the 18 standard resident cases, the 90 process medians ranged
from 0.000000204 to 0.000076168 managed B/hit. That measurement
includes the harness and background threads over the read interval.
It cannot prove zero allocation in every thread or callback. All measured
process medians for the separate count, dictionary count, observed-read and
resident put cases were zero B/op. See [allocation checks](validation.md).

## Read observations

The read transport has a bounded, lossy queue. Here the reader repeatedly
cycles through 1,024 residents. The denominators include every completed
hit, even when the queue is full. Counter snapshots cover foreground work.
A reservation can be consumed after that interval. These percentages are
specific to this workload. The policy still sees every required write.

| Workers | Stats | Original reserved % | D reserved % | 0.5 reserved % | 0.5 consumed % | 0.5 full % | 0.5 failed % |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | off | 24.6578 | 1.8124 | 1.5945 | 1.5943 | — | — |
| 1 | on | 30.1367 | 2.2337 | 2.0039 | 2.0036 | 97.9961 | 0.0000 |
| 10 | off | 3.3803 | 0.0773 | 0.0535 | 0.0535 | — | — |
| 10 | on | 4.6350 | 0.1053 | 0.0694 | 0.0691 | 99.9306 | 0.0000 |

In a separate process, one stripe of 64 slots is drained every 64 hits.
All 524,288 offers per sample must succeed. Each total adds time inside
the public cleanup calls to the read time. It excludes the diagnostic
scaffolding between calls. These controlled costs are higher than the
saturated reader figures. They isolate a workload where observations
cannot be dropped.

| Stats | Expiry | Original ns | D ns | 0.5 ns | 0.5 read ns | 0.5 drain ns |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| off | none | 90.94 | 67.64 | 63.65 [62.36–63.88] | 28.07 | 35.58 |
| off | write | 103.59 | 75.74 | 80.46 [79.08–80.97] | 44.70 | 35.76 |
| on | none | 93.42 | 70.62 | 66.92 [65.63–69.97] | 31.06 | 35.86 |
| on | write | 105.28 | 79.50 | 81.22 [80.92–82.43] | 45.73 | 35.49 |

The last column is a difference of medians. `write` uses a one-hour TTL.
With TTL enabled the intermediate build D had a lower controlled total.
The standard read table alone would hide this trade-off.

## Locality changes and eviction

We replayed the earlier locality experiment. First train a region of 128
keys with 196,608 reads. Then read a disjoint region of the same size
before three competing write passes. The first region kept all 128 keys
in every measured 0.5 round. Each column below gives the mean number of
surviving keys in the second region across six processes and the range of
their means. Each process has 18 measured rounds. Zero reads is a control
for survival without training.

| Second-region reads | Original | D | 0.5 | Original zero / 108 | 0.5 zero / 108 |
| --- | ---: | ---: | ---: | ---: | ---: |
| 0 | 10.54 [2.39–16.89] | 5.06 [0.00–13.00] | 5.67 [1.33–9.78] | 92 | 95 |
| 256 | 70.42 [63.94–79.50] | 118.56 [114.67–121.17] | 115.61 [113.39–116.94] | 0 | 0 |
| 512 | 92.84 [88.11–96.39] | 126.62 [124.94–127.94] | 124.83 [123.39–126.94] | 0 | 0 |
| 1,024 | 118.22 [112.72–123.28] | 127.84 [127.39–128.00] | 127.94 [127.67–128.00] | 1 | 0 |
| 4,096 | 127.83 [127.22–128.00] | 128.00 [128.00–128.00] | 128.00 [128.00–128.00] | 0 | 0 |
| 8,192 | 128.00 [128.00–128.00] | 127.96 [127.78–128.00] | 128.00 [128.00–128.00] | 0 | 0 |
| 32,768 | 128.00 [128.00–128.00] | 128.00 [128.00–128.00] | 128.00 [128.00–128.00] | 0 | 0 |
| 131,072 | 128.00 [128.00–128.00] | 128.00 [128.00–128.00] | 128.00 [128.00–128.00] | 0 | 0 |

The isolated simulator agreement is stronger and narrower. For each of
six capacities, two seeds and six input distributions, the first four
policy results matched the frozen reference exactly over 100,000 requests.
The fixed and adaptive variants each supplied 7,056 window observations.
The separate implementation comparison on both runtimes also matched
all 1,183,519 victims in each 3,682,264-operation run. These checks hold
the policy input constant. Live schedulers can deliver different histories.

## Occupancy during mixed reads and writes

Capacity is 1,024. The diagnostic samples every 257th operation. Each row
pools the measured replays from three processes with five equal-length
replays each. The table gives the pooled hit rate, the average sampled
population, the largest sample, the percentage of samples over capacity,
and the count after cleanup. Direct uses the calling thread as the Caffeine
executor. Periodic inserts a cleanup every 256 requests. Earlier peer runs
use the [same input digests](../scaling-20261219/occupancy.md).

| Trace | Engine | Mode | Hits % | Mean | Peak | Over % | After |
| --- | --- | --- | ---: | ---: | ---: | ---: | ---: |
| uniform | 0.5 | native | 24.972 | 1,023.2 | 1,096 | 0.09 | 1,024 |
| uniform | Caffeine | native | 59.932 | 2,456.8 | 3,720 | 99.80 | 1,024 |
| uniform | Caffeine | direct | 24.941 | 1,023.1 | 1,024 | 0.00 | 1,024 |
| uniform | 0.5 | periodic | 25.280 | 1,035.7 | 1,222 | 33.58 | 1,024 |
| uniform | Caffeine | periodic | 27.126 | 1,112.6 | 1,231 | 99.64 | 1,024 |
| zipf | 0.5 | native | 87.932 | 1,024.1 | 1,280 | 68.26 | 1,024 |
| zipf | Caffeine | native | 87.841 | 1,064.8 | 1,953 | 98.87 | 1,024 |
| zipf | Caffeine | direct | 88.031 | 1,020.8 | 1,024 | 0.00 | 1,024 |
| hotset-scan | 0.5 | native | 74.687 | 1,018.3 | 1,278 | 1.57 | 1,024 |
| hotset-scan | Caffeine | native | 74.596 | 1,791.6 | 4,870 | 83.66 | 1,024 |
| hotset-scan | Caffeine | direct | 74.902 | 1,017.5 | 1,024 | 0.00 | 1,024 |
| cycle | 0.5 | native | 85.454 | 1,029.8 | 1,152 | 35.16 | 1,024 |
| cycle | Caffeine | native | 86.706 | 1,060.1 | 1,152 | 96.22 | 1,024 |
| cycle | Caffeine | direct | 78.034 | 1,023.2 | 1,024 | 0.00 | 1,024 |
| phase | 0.5 | native | 99.805 | 767.2 | 1,024 | 0.00 | 1,024 |
| phase | Caffeine | native | 99.805 | 767.2 | 1,024 | 0.00 | 1,024 |
| phase | Caffeine | direct | 99.805 | 767.2 | 1,024 | 0.00 | 1,024 |

The timed uniform hit rates in [the main table](tables.md) differ sharply.
The default Caffeine scheduler sometimes holds many more than 1,024
mappings during requests. With direct execution, the same workload returns
to about 25% hits. The timed figures reflect each engine's own behaviour
including different backend counts. This diagnostic does not estimate
what either timed driver would cost under a hard instantaneous bound.

## Occupancy during the fresh-key stream

Every inserted key is unique. Temporary retention therefore cannot create
a hit in this workload. One in 257 key indices records the live mapping
count after access. With ten workers those indices need not complete in
order. The maximum is a sampled peak across 15 measured streams, with
1,020 observations per stream. The count at join precedes explicit cleanup.
All 324 streams, including warmups, ended at 65,536 after cleanup.

| Operation | Workers | Engine | Mean | Peak | Over % | Highest at join |
| --- | --- | --- | ---: | ---: | ---: | ---: |
| get | 1 | 0.5 | 65,536.0 | 65,536 | 0.000 | 65,536 |
| get | 1 | Caffeine | 67,154.4 | 69,617 | 99.967 | 67,882 |
| get | 1 | Caffeine direct | 65,536.0 | 65,536 | 0.000 | 65,536 |
| get | 10 | 0.5 | 65,536.0 | 65,537 | 0.092 | 65,536 |
| get | 10 | Caffeine | 67,146.1 | 69,637 | 100.000 | 67,683 |
| get | 10 | Caffeine direct | 67,015.2 | 69,524 | 99.196 | 65,536 |
| put | 1 | 0.5 | 65,536.0 | 65,536 | 0.000 | 65,536 |
| put | 1 | Caffeine | 67,257.2 | 69,617 | 99.980 | 68,632 |
| put | 1 | Caffeine direct | 65,536.0 | 65,536 | 0.000 | 65,536 |
| put | 10 | 0.5 | 65,536.0 | 65,537 | 0.072 | 65,536 |
| put | 10 | Caffeine | 67,190.0 | 69,637 | 100.000 | 67,537 |
| put | 10 | Caffeine direct | 67,052.0 | 69,616 | 99.235 | 65,536 |

A direct executor alone does not keep concurrent Caffeine writers at the
nominal capacity. In the separate single-worker direct run the sampled
count stayed at 65,536. These are diagnostic observations rather than an
API bound. Neither implementation promises to match the observed peak.

## Single-flight start and logical recursion checks

To separate part of the gap in fresh synchronous misses, we ran a two-factor
experiment on disposable builds. The only supported row is 0.5. `StartOnly`
replaced the activation lock with a volatile shutdown check and an atomic
counter. `NoEC` skipped installing the key in the logical load context.
`BothBounds` did both. Four rounds use the stream-get configuration and
the unmodified .NET 10 driver. The variants are excluded from the main
comparisons and every qualification run.

| Build | 1 worker ns | 10 workers ns | 1 worker B | 10 workers B |
| --- | ---: | ---: | ---: | ---: |
| 0.5 | 245.92 [244.99–264.74] | 448.92 [330.86–533.64] | 399.28 | 399.76 |
| StartOnly | 236.97 [229.88–256.41] | 375.71 [362.36–388.09] | 399.55 | 399.28 |
| NoEC | 206.13 [201.41–216.85] | 265.54 [254.64–271.08] | 287.33 | 287.50 |
| BothBounds | 197.09 [183.18–198.60] | 303.39 [257.61–368.45] | 287.27 | 287.74 |

Eliminating the activation lock alone saved little at one worker. At ten
workers it lost two of four pairs and the distributions overlap. It also
split the update of the running gauge from the reservation snapshot.
Bypassing the logical chain saved about 112 B/miss, but a nested loader
could then try to wait on its own key after a task hop. The remaining gap
even without either check points to more than those two costs. The
supported path still installs the placeholder and publishes the result
under a shared structural lock. The user callback runs between those
critical sections. A different design must still let helpers win startup,
respect one global load limit, and order bulk reservations, clear and
retirement against the same generation.

## Response time on a preloaded cache

The closed-loop harness uses four workers and one million requests per
round, with 1,024 integer keys and a fixed input seed. The instrumentation
records a duration around each async get. The first round includes startup
effects. For the warmed result, take the median of the per-round
percentiles from rounds 34–38. The table then shows the median and range
of six process values, in microseconds. Both layouts have the same keys.
Only the position in the timing array changes. The partitioned layout
gives each worker a private contiguous range.

| .NET | Layout | Phase | Original p99 | 0.5 p99 | Original p99.9 | 0.5 p99.9 | Higher p99 / 6 |
| --- | --- | --- | ---: | ---: | ---: | ---: | ---: |
| 8 | interleaved | first | 0.687 [0.583–0.750] | 0.688 [0.583–0.875] | 1.105 [1.042–1.208] | 1.208 [1.000–1.250] | 2 |
| 8 | interleaved | warm | 0.250 [0.167–0.458] | 0.125 [0.125–0.125] | 0.583 [0.458–0.958] | 0.250 [0.208–0.375] | 0 |
| 8 | partitioned | first | 0.709 [0.375–0.750] | 0.750 [0.458–0.875] | 1.083 [0.750–1.208] | 1.187 [1.000–1.416] | 3 |
| 8 | partitioned | warm | 0.270 [0.167–0.375] | 0.125 [0.084–0.125] | 0.645 [0.542–0.833] | 0.271 [0.209–0.333] | 0 |
| 10 | interleaved | first | 0.459 [0.333–0.834] | 0.292 [0.250–0.584] | 0.688 [0.542–1.250] | 0.542 [0.500–0.834] | 1 |
| 10 | interleaved | warm | 0.187 [0.125–0.417] | 0.083 [0.083–0.084] | 0.500 [0.416–0.875] | 0.125 [0.125–0.208] | 0 |
| 10 | partitioned | first | 0.375 [0.334–0.459] | 0.605 [0.250–0.667] | 0.646 [0.541–0.916] | 0.917 [0.625–1.084] | 4 |
| 10 | partitioned | warm | 0.250 [0.125–0.375] | 0.083 [0.042–0.083] | 0.604 [0.458–0.792] | 0.146 [0.125–0.292] | 0 |

The .NET 10 first-round median p99 rose from 0.375 to 0.605 µs in the
partitioned case. It fell from 0.459 to 0.292 µs in the interleaved case.
The direction depends on the measurement layout. A startup improvement
is unproven. The warmed median p99 improved in both layouts on both
runtimes. These individual calls exclude the external service, client
queue and network. The [HTTP profile](services.md) has separate budgets.
