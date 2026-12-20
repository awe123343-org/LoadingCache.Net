# Independent writes in 0.5.0

**Ten workers loading one fresh key per seven reads took 62 ns per operation,
down from 133 ns with one structural writer.** Pure loads improved from
307 to 216 ns. Pure puts did not show the same benefit, and uncontended
inserts got slower. The [ownership decision](../../adr/0019-independent-key-writes.md)
explains where contention moved.

## Reading the comparisons

- The original checkout is `67ae5c7`. [Build I](final.md) already had atomic
  `Clear`, delayed allocation of shared flights, in-place replacement and
  recent-hit aggregation. It is the control for this architecture change.
  P is the new experimental Release build. Its core SHA-256 is
  `dcd77a95fc305f874fe9cb9368303ff148d3ed1044f2e03a5701e4493e86fa25`.
- The [host and protocols](methodology.md) are the same. Unless noted,
  numbers are medians of process medians on an Apple M1 Pro, macOS arm64,
  .NET 10.0.16 workstation GC and JDK 25.0.5.1. Time is elapsed ns per
  operation across all workers. It cannot predict individual request
  latency. Ranges show the process medians. Earlier data keep their
  own measurement dates. Small differences can be noise.
- Caffeine 3.3.1 uses its default executor. **Direct** runs that jar's
  maintenance inline. The executors change both occupancy and timing.
  We reuse the [prior JVM and .NET data](final.md), including Guava, and
  [earlier MemoryCache controls](tables.md). The measurements below
  apply to the indicated workloads only.

## New keys at capacity

A full cache starts with 65,536 entries. Workers insert or synchronously
load 262,144 disjoint keys. The loader returns its key. Time includes
cleanup. Statistics are off. Each of four fresh processes per P cell
includes four warmups and five measured streams. The P driver also
supports optional lookups. This run omitted that argument and checks
the original operation count, checksum and backend calls.

| Operation | Workers | Original | I | P [range] | Caffeine | Guava | P B/op |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Load | 1 | 1,091.68 | 192.52 | 220.84 [213.26–262.82] | 108.55 | 201.07 | 270.51 |
| Load | 10 | 1,064.07 | 306.60 | 215.88 [213.98–219.85] | 130.17 | 533.36 | 271.70 |
| Put | 1 | 534.38 | 118.15 | 146.27 [140.19–149.41] | 103.58 | 110.07 | 159.08 |
| Put | 10 | 385.53 | 161.36 | 171.16 [147.91–211.47] | 139.26 | 382.44 | 159.40 |

On .NET 8.0.34, P took 288.55 and 262.03 ns/load with one and ten
workers respectively. Puts took 206.86 and 194.17 ns. Both ten-worker
costs fell from I (352.47 and 230.20 ns). Both single-worker costs rose
from I (261.70 and 163.45 ns).

A single writer now owns a key stripe and tries the policy monitor.
Eviction must own the victim's stripe too. Under contention writers
can leave admission to a different thread. Replacements of stable
entries remain local to the entry. Cross-key bulk reservations, expiry,
weak references, weights, listeners, owned lifetimes and custom timing
retain coordinated publication. See [concurrency](../../concurrency.md)
for exact eligibility.

## One insertion and seven reads

Each worker inserts a disjoint key, then looks up seven of its most recent
keys with `TryGet`. The history grows to 32 keys. Statistics are enabled.
Every sample checks the loader count, the sum of hits and misses, one
eviction per addition, the checksum and a final weight of 65,536.
Measurement ends after cleanup. I and P used the same standalone CLR
driver. The [integrated probes](../../../tools/LoadingCache.ScalingProbe/README.md#capacity-pressure-and-misses)
also support this sequence. Driver identities stay separate.

| Insert via | Workers | Additions | I | P | Caffeine | Direct | P hit % | P drops per 100 hits |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Load | 1 | 131,072 | 66.99 | 66.36 | 41.22 | 73.16 | 100.00 | 0.00 |
| Load | 10 | 131,072 | 133.10 | 61.95 | 30.11 | 32.22 | 99.69 | 0.72 |
| Put | 1 | 131,072 | 40.22 | 42.88 | 31.24 | 62.65 | 100.00 | 0.00 |
| Put | 10 | 131,072 | 68.52 | 41.97 | 25.18 | 24.44 | 99.72 | 0.56 |
| Load | 1 | 1,048,576 | 66.04 | 66.72 | 38.97 | — | 100.00 | 0.00 |
| Load | 10 | 1,048,576 | 149.57 | 69.43 | 24.22 | — | 99.83 | 0.75 |

The short runs used four processes with four warmups and five measured
streams each. The long runs used three processes, three warmups and
five measurements. At ten workers the short load hit rate rose from
98.89% in I. Dropped read observations rose from 0.024% of hits.
These are lossy input to eviction. They do not affect the count of user
hits and misses. Caffeine still leads by 2.87× on the long stream.

## Capacity churn

One worker cycles through 4,096 keys for 524,288 puts with statistics,
a maximum of 1,024 and a final drain. P took **128.20 ns/put** and
allocated 118.69 B/put. Original, I, Caffeine and Direct measured
596.67, 117.98, 75.39 and 147.18 ns respectively.

[Separate capacity sampling](parallel/bounds.jsonl.gz) recorded the
live count every 257 writes in three processes with six warmups and
five measured streams each. Each row covers 30,600 samples. We kept
the [existing controls](candidate/bounds.jsonl.gz).

| Engine | Mean mappings | Peak sampled | Above limit | Mean evictions per stream |
| --- | ---: | ---: | ---: | ---: |
| I | 1,027.3 | 1,280 | 3.62% | 409,027 |
| P | 1,027.0 | 1,280 | 3.29% | 408,608 |
| Caffeine | 2,917.5 | 4,096 | 99.83% | 318,000 |
| Direct | 1,023.3 | 1,024 | 0.00% | 413,750 |

All finished at 1,024. Default Caffeine can replace a still-present
value where a tighter occupancy envelope requires an insertion and
an eviction. It remains the faster default configuration. Direct and P
performed similar eviction counts. A sampled maximum is not a hard bound.

## Where the time went

A separate run of the same instrumented .NET 10 driver for both builds
added 262,144 keys per stream with statistics enabled. Each cell has
one process, four warmups and five measurements. Time includes cleanup.
CPU is total process CPU per operation. GC is the runtime's increase in
total pause duration divided by the operation count. **Waits** are changes
in the process-wide monitor contention count per stream. The medians are
independent. Values can overlap and must not be added together.

| Ten workers | I ns | P ns | I CPU ns | P CPU ns | I waits | P waits | P GC ns | Isolated ns |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Load | 357.65 | 220.86 | 849.56 | 649.97 | 806 | 142 | 47.52 | 119.17 |
| Put | 174.40 | 165.77 | 298.10 | 268.85 | 511 | 118 | 34.58 | 84.72 |
| Load + 7 reads | 138.11 | 67.99 | 429.50 | 151.64 | 2,494 | 264 | 29.49 | 41.92 |
| Put + 7 reads | 67.38 | 40.45 | 163.46 | 84.07 | 403 | 158 | 12.36 | 22.02 |

[Isolated](parallel/cost.jsonl.gz) gives each worker its own P cache.
The capacities still sum to 65,536. This changes locality, victim choice,
telemetry and the number of policy owners. These numbers cannot isolate
a lock cost or predict the behaviour of a single shared cache.

There is a tail cost. The driver also records the elapsed time between
checkpoints every 256 additions per worker, including the last shorter
group. On the mixed load the median interval fell from 1.985 to 0.184 ms.
The median of the stream p99 intervals rose from 14.94 to 16.53 ms.
For pure loads those p99s rose from 5.08 to 7.87 ms. This diagnostic
includes descheduling, pauses and maintenance. A fast completion rate
provides no guarantee of fair scheduling.

[EventPipe](parallel/ownership.jsonl.gz) paired each contended monitor
start with a stop on its thread. There were zero lost or unmatched events.
With ten workers, stacks containing `EnterUnderPressure` accounted for
16.60 of 19.46 summed wait seconds in pure loads, and 13.78 of 17.08 in
mixed loads. Their recording sessions lasted only 5.04 and 3.85 seconds.
Workers wait concurrently. The put stacks mostly resolve to `PutCore`,
which contains several acquisitions. They cannot identify the exact
monitor from that frame alone.

In these configurations a producer encountering a full journal must
give up the key lock before waiting for admission. Once that happens
the consumer can be busy evicting an unrelated key. The
[handoff experiments](parallel/decisions.md) found no material benefit
from a second monitor, retries, background scheduling or re-enabling
inline work on a drained stripe.

## Trace and policy checks

At capacity 1,024 a single worker looks up each key and inserts on a
miss. Each timed pass contains 524,288 requests. Cost excludes final
cleanup. P used five processes per trace, each with three warmups and
five measurements. Hit rates and dropped observations come from the
timed trace.

| Trace | I ns | P ns | Caffeine ns | Direct ns | I hit % | P hit % | Caffeine hit % | Direct hit % | P drops per 100 hits |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Zipf | 73.51 | 69.15 | 44.63 | 65.21 | 88.02 | 88.04 | 87.96 | 88.02 | 24.15 |
| Hot set and scan | 82.01 | 88.46 | 27.65 | 77.96 | 74.69 | 74.86 | 74.60 | 74.90 | 58.96 |
| Cycle | 66.57 | 56.22 | 33.10 | 77.44 | 86.30 | 85.89 | 87.01 | 77.98 | 35.34 |
| Uniform | 131.59 | 146.33 | 34.88 | 152.75 | 25.08 | 24.97 | 65.83 | 24.96 | 0.00 |
| Phase | 24.96 | 31.34 | — | — | 99.80 | 99.80 | — | — | 72.77 |
| Burst | 39.28 | 40.79 | — | — | 96.32 | 96.38 | — | — | 68.41 |
| Tail | 31.46 | 40.89 | — | — | 99.38 | 99.39 | — | — | 73.00 |

[Occupancy sampling](parallel/occupancy.csv) observed 1,023 mappings
on average for P on uniform, compared with [2,457 for default Caffeine
and 1,023 for Direct](../scaling-20261219/occupancy.md). A larger live
set changes the amount of work on this trace. The cycle traded 0.41
percentage points of hit rate for higher throughput relative to I.
Dropped policy observations rose on Zipf and phase. High hit rates in
these traces do not establish the quality of decisions on a different
working set. See the [controlled replay](parallel/decisions.md).

## Memory, large writes and other loading paths

- At 65,536 integer entries, [compacted live heap](parallel/heap.jsonl.gz)
  on .NET 10 grew by 160.03 B/entry for size and statistics,
  216.06 for weight and 288.06 for fixed write expiry. The size run
  allocated 176.18 B/entry during fill. The difference from an empty
  cache fell to about 0.1 B/entry after clear. Two processes per
  configuration and runtime each include one warmup and five measured
  fills. This is a single-writer snapshot. Buffers are lazy. See
  [retention bounds](../../resource-model.md) for the additional storage.
- The common [foreground hit checks](parallel/checks.jsonl.gz) measured
  zero incremental bytes over 262,144 warmed hits in each of 300 runs
  across .NET 8 and 10. Other threads, factories and misses can allocate.
  A fresh load in the large stream costs about 112 B more than a put.
  The [logical recursion control](diagnostics.md#single-flight-start-and-logical-recursion-checks)
  showed why the load context must cross task boundaries.
- With ten workers, batched writes including cleanup took 185.47 and
  178.13 ns/write at 65,536 and 262,144 entries. The original took
  368.15 and 400.98. I took 189.26 and 176.61. These batches show no
  clear further gain over I.
- Invalidating and loading the same key with a supplied clock took
  238.02 ns sync and 312.73 ns for an already completed async load.
  I measured 207.55 and 289.67. Caffeine measured 208.96 and 307.55.
  The injected clock uses the coordinated path.
- Clearing and loading 16 keys with a bulk loader took 1.91 µs sync
  and 1.97 µs async, compared with 7.92 and 8.94 on the original,
  1.85 and 1.89 on I, and 3.02 and 5.37 on Caffeine. The mixed
  feature cycle measured 38.32 ns against 53.12 on Caffeine. Its
  workload differs from the interleaved stream above.

## Evidence and release gates

[Process medians](parallel/processes.csv) cover 109 processes and
[interleaved results](parallel/interleaved.csv) cover 22. The
[matched comparison](parallel/paired.md) ran 192 fresh .NET processes
and 960 measurements. The reference is the original checkout. All
48 candidate pairs had lower elapsed and process CPU costs. The
largest absolute A/A differences were 5.31% in wall time and 9.47%
in CPU. This regression check does not cover every comparison with I.

The [test and package results](parallel/validation.md) cover both local
platforms. The [loading and HTTP measurements](parallel/services.md)
use .NET 8 and 10 on macOS. Loading and admission passed. The resident
control arms varied too much to decide the 5% budget. The
[stability report](stability.md) tracks the long runs separately.

From the repository root run
`uv run --no-project python docs/benchmarks/redesign-20261219/verify.py`.
The [verifier](verify.py) recomputes the process tables and checks
identities, loads, occupancy, checksums, diagnostics and paired results
against the archived inputs. See [release readiness](../../release-readiness.md)
for separate package, service and stability decisions.
