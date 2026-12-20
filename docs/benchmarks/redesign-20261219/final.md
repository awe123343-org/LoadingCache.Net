# Measurements before the writer split (build I)

Historical results. See [independent writes](parallel.md) for the newer candidate.

**A fresh load allocates one fewer shared object in the common synchronous
case.** At 65,536 entries that saved about 128 bytes per miss on .NET 10.
Mixed traffic benefited most from changing when a writer accounts for
earlier reads. Ten writers issuing one load and seven lookups now take
133 ns per operation, down from 241 ns after the clear fix. Default
Caffeine takes 30 ns. The gap grows on longer streams.

This is a local experimental build. [Qualification](candidate/validation.md)
covers the release checks. [Migration](../../migration-0.5.md) describes
the breaking API. See [design decisions](candidate/decisions.md) for the
alternatives, counterexamples and hit-rate tradeoffs.

## Which comparisons answer which question

- **Original** is `67ae5c7`. [E](README.md) is the earlier 0.5 development
  build. The earlier [tables](tables.md) include Guava, MemoryCache,
  resident throughput and heap measurements. Those results retain their
  original binary identities.
- **H** includes atomic clear, the pending-write handoff, short read replay
  and a first adaptation change. It is the control immediately before
  deferring shared flight creation and combining recent hits.
- **I** was the 0.5.0 Release assembly before the writer split. H and I have SHA-256 digests
  `325d01b430209a23310b202a24813ff88593b116dea35c212c9e3c4a5138e690` and
  `a853d320548a5c8163c3a931ef60dee9eda1c7b6fab696ec612d62e28487097e`.
- The [host, inputs and prior identities](methodology.md) are unchanged.
  Values below are medians of process medians on macOS arm64, Apple M1 Pro,
  .NET 10.0.16 and JDK 25.0.5.1 unless stated otherwise. Brackets give
  the range of process medians. Runs took place at different times.
  Small differences may reflect scheduling, GC or compilation.
- All times use elapsed nanoseconds per operation across all workers.
  A single request may take much longer. **Default** is Caffeine 3.3.1
  with its normal executor. **Direct** runs the same jar's maintenance
  tasks inline as an extra control. The executor changes concurrency as
  well as occupancy. The default remains the primary public comparison.

## New keys at capacity

Each run preloads 65,536 entries, inserts or loads 262,144 new keys
and drains the cache. The sync loader returns its input. Four candidate
processes per cell, three for H, each with four warmups and five measured
streams. JVM, E and original results come from the [same stream protocol](tables.md#new-keys-at-capacity).

| Operation | Workers | Original | E | H | I [range] | Default | Guava |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Load | 1 | 1,091.68 | 253.09 | 272.85 | 192.52 [181.04–202.70] | 108.55 | 201.07 |
| Load | 10 | 1,064.07 | 409.01 | 418.54 | 306.60 [291.50–441.93] | 130.17 | 533.36 |
| Put | 1 | 534.38 | 121.23 | 126.44 | 118.15 [117.05–131.96] | 103.58 | 110.07 |
| Put | 10 | 385.53 | 172.88 | 182.58 | 161.36 [158.49–170.93] | 139.26 | 382.44 |

The ten-worker load ranges overlap between H and I. The allocation change
is more consistent. Load costs went from 399–400 B/op to about 272 B/op
with either worker count. Put stayed near 159 B/op. These are process
allocation deltas. An entry reuses its flight reference for the factory
and the running marker. The 128-slot observation array is per eligible
cache, and each token reuses its existing 32-bit observation stamp.
The [heap measurements](diagnostics.md#retained-managed-memory) of
160 B per integer entry apply to E. We did not repeat that retained-size
test on I. See [resource bounds](../../resource-model.md).

On .NET 8.0.34, one and ten workers took 261.70 and
352.47 ns/load, and 163.45 and 230.20 ns/put respectively.

For a strong, untimed synchronous load the installer can own the result
on its stack. Installation still charges the load budget immediately.
A helper can start the work or join it in progress. Either event creates
a shared flight. A detached installer keeps its own result even if a later
refresh has already started. The callback runs outside the locks. Logical
recursion checks and execution permits still apply. See the
[concurrency contract](../../concurrency.md) and [ownership decision](../../adr/0018-entry-ownership.md).

## One insertion and seven reads

This test uses statistics and a full cache of 65,536 entries. Each worker
owns disjoint fresh keys. After a load or put it looks up seven keys from
its most recent power-of-two range, growing to 32. A lookup miss does
not invoke a second loader. A barrier starts the workers and timing ends
after cleanup. Every sample checks the checksum, loader calls, read counts,
evictions and final weight. There must be one eviction per new key.
Each short run used 131,072 additions and 917,504 lookups, four warmups
and five measurements in each of four processes.

The [.NET](../../../tools/LoadingCache.ScalingProbe/README.md#capacity-pressure-and-misses)
and [JVM](../../../benchmarks/jvm/README.md) scaling probes now accept the
same workload as `stream-get 65536 4 5 10 131072 7` or `stream-put` with
those parameters. Omit the last argument for the statistics-off stream.
The recorded mixed timings below use the original standalone C# and Java
drivers. The integrated probes implement the same sequence and checks
with the standard probe output formats. Keep driver identities separate
when comparing new runs.

| Insert via | Workers | E | H | I | Default | Direct | I read hit % | Default read hit % |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Load | 1 | 239.11 | 122.28 | 66.99 | 41.22 | 73.16 | 100.00 | 100.00 |
| Load | 10 | 233.93 | 241.19 | 133.10 | 30.11 | 32.22 | 98.89 | 99.58 |
| Put | 1 | 66.79 | 80.54 | 40.22 | 31.24 | 62.65 | 100.00 | 100.00 |
| Put | 10 | 156.45 | 167.14 | 68.52 | 25.18 | 24.44 | 99.48 | 99.62 |

A longer stream used 1,048,576 additions, 7,340,032 lookups, three
warmups and five measurements in three fresh processes. One worker
took 66.04 ns/op for I and 38.97 for default Caffeine. Ten workers took
149.57 and 24.22. Read hit rates were 99.85% and 99.90%. This is the
largest remaining throughput gap. E took 173.80 ns/op with ten workers,
but hit only 74.57% of reads and dropped 58.48% of hit observations.

H already addressed the collapse of the initial window. I combines
up to 15 observations for each of at most 128 recent admissions when
the window has room. The policy owner replays counts before reuse.
Readers fall back to stripes on saturation or contention. At ten
workers on the short stream, I dropped 0.024% of load-side hit observations
and 0.14% on puts. Compared with H, the load-side hit rate lost 0.53
percentage points and the put-side rate gained 0.24. Timing and observation
quality both matter. See [read transport](../../adr/0014-cas-read-transport.md).

## What still serializes

The structural gate orders reservations, directory changes and eviction.
An uncontended fresh synchronous load enters it three times. First it
installs the placeholder and reserves capacity. Then the installer or a
helper claims execution. Only the winner calls the loader, outside the
gate. It reacquires the gate to check the generation, publish and handle
retirement. A queued write can require a final handoff before delivery.
An ordinary strong hit can complete without acquiring the gate.

[EventPipe records](candidate/ownership.jsonl.gz) cover separate sessions
using the sampled-thread-time profile and CLR contention and GC events.
Each ten-worker load trace includes six warmups and 37 fresh streams.
Each mixed trace includes four warmups and 21 short streams. Sessions
include priming, coordinator work and cleanup. Wait times are summed
across threads, so they can exceed session time. There were no orphaned
or unmatched contention events or reported losses.

| Ten workers | H waits | I waits | H summed wait, ms | I summed wait, ms | H session, ms | I session, ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Fresh load | 76,568 | 44,106 | 37,684 | 27,378 | 6,947 | 5,769 |
| Load plus reads | 131,715 | 70,367 | 50,636 | 32,121 | 8,725 | 6,233 |
| Put plus reads | 12,943 | 12,462 | 34,122 | 14,622 | 6,239 | 3,308 |

The load traces expose different pressure at the same gate. The table
breaks down I's summed waiting time by the visible stack, in milliseconds.
Charge a stack with both `CompletePrivateLoad` and `RunInstalledLoad` to
completion only. Optimized frames sometimes show the worker but no
individual cache method. Those waits remain in the last column.

| Ten workers | `TryResolveMiss` | `RunInstalledLoad` alone | `CompletePrivateLoad` | Other or unresolved |
| --- | ---: | ---: | ---: | ---: |
| Fresh load | 651 | 4,532 | 19,867 | 2,328 |
| Load plus reads | 5,111 | 2,986 | 10,902 | 13,122 |

Publication dominates the identified fresh-load waits. H reported
58,015 stacks containing `CompleteSuccess`. I reported 31,622 containing
`CompletePrivateLoad`. For mixed loads, optimizing the start claim alone
would leave the publication waits and the large unresolved share.
Mixed puts spent 14,594 of 14,622 ms in `PutCore` and 11 ms in
`DrainPolicyMaintenance`. The count of waits barely changed from H but
their total duration fell. These are sites where threads waited. They
do not identify which thread held the lock or the duration of a critical
section. The uninstrumented runs above provide the throughput numbers.

[Writer progress controls](candidate/decisions.md#should-fewer-writers-compete-for-the-gate)
then varied how writers wait. An extra monitor reduced mixed load
cost but raised fresh load cost by 66% in that trial. Yielding helped
workers finish closer together on puts at a substantial cost to overall
throughput. The candidate keeps the existing acquisition protocol.

## Capacity churn

One writer cycles through 4,096 keys with a configured maximum of 1,024,
524,288 puts and statistics enabled. Original, E, H and I took 596.67,
118.61, 126.62 and 117.98 ns/put. Default Caffeine took 75.39 ns,
direct Caffeine 147.18 ns. I allocated 118 B/put. Timing includes the
final drain. H's separate single-writer session recorded 58 ms of
monitor waits over 3,501 ms. Reducing writer contention cannot explain
the whole difference here.

We separately sampled the live mapping count every 257 puts and recorded
eviction totals through cleanup. Each engine contributed 30,600 samples
from 15 measured streams in three processes. These runs [include the
samples](candidate/bounds.jsonl.gz) and have no timing role.

| Engine | Mean mappings | Peak sampled | Samples above limit | Mean evictions per stream |
| --- | ---: | ---: | ---: | ---: |
| I | 1,027.3 | 1,280 | 3.62% | 409,027 |
| Default | 2,917.5 | 4,096 | 99.83% | 318,000 |
| Direct | 1,023.3 | 1,024 | 0.00% | 413,750 |

All finished at 1,024. With the default executor Caffeine could update
a mapping where I had to create one and evict another. The faster default
time includes that benefit. The direct comparison shows that I can sustain
a similar eviction count at a lower cost than the inline control. Neither
engine promises the sampled peak as a hard bound.

## Mixed request traces

One worker looks up a key, inserting on a miss. Timing ends before cleanup.
Each cost is ns/request. The direct controls used three processes and the
candidate used five, each with five measured passes after warmup.

| Trace | E | H | I | Default | Direct | I hit % | Default hit % | Direct hit % |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Zipf | 156.07 | 76.66 | 73.51 | 44.63 | 65.21 | 88.02 | 87.96 | 88.02 |
| Hot set and scan | 82.46 | — | 82.01 | 27.65 | 77.96 | 74.69 | 74.60 | 74.90 |
| Cycle | 88.79 | 69.13 | 66.57 | 33.10 | 77.44 | 86.30 | 87.01 | 77.98 |
| Uniform | 143.53 | 137.52 | 131.59 | 34.88 | 152.75 | 25.08 | 65.83 | 24.96 |

[Independent occupancy probes](../scaling-20261219/occupancy.md) saw
2,457 live mappings on average for default Caffeine on the uniform trace,
and 1,023 for direct. [I averaged 1,027](candidate/occupancy.csv). The
number of backend calls differs accordingly. These probes are independent
of the timing runs and have different hit rates.

Zipf and cycle improved after a writer could replay earlier reads and
admit directly instead of scheduling another owner. Under pressure the
policy can still miss observations. On Zipf the dropped fraction rose
from 0.76% in E to 8.21% in I, and on cycle from 17.19% to 38.35%.
These drops concern policy samples. User hit/miss statistics and hard
expiration use separate paths. Phase, burst and tail were within 2% of
E at 24.96, 39.28 and 31.46 ns/request.

## Other workloads and tradeoffs

- **Large writes** with ten workers measured 189.26 and 176.61 ns/write at
  65,536 and 262,144 entries, including a drain per batch. Original costs
  were 368.15 and 400.98. E took 173.36 and 173.67. At 65,536 the final
  range was 173.78–206.10 ns/write. There is no evidence of an additional
  win over E on these batches.
- **Repeated invalidation** followed by a load cost 207.55 ns for sync and
  289.67 ns for an immediately completed async load. E took 193.81 and
  243.79. Default Caffeine took 208.96 and 307.55. This probe injects a
  clock and counts both invalidation and load in each cycle. The deferred
  synchronous path requires the system clock. Pending writes now receive
  their maintenance handoff before successful delivery. A shared async
  promise is needed through that interval. Allocation in the async case
  increased from 568 to 592 B/cycle.
- **Bulk** clear and reload of 16 keys took 1.85 µs sync and 1.89 µs async
  against 3.02 and 5.37 µs for default Caffeine. Original results were
  7.92 and 8.94 µs. The existing mixed feature cycle took 36.66 ns against
  53.12 for default Caffeine. It is a different workload from the seven
  lookups per insertion above.

## Records and checks

[Process summaries](candidate/processes.csv) cover 27 H and 109 I
processes. The [interleaved table](candidate/interleaved.csv) contains
98 processes. [Direct controls](candidate/direct.jsonl.gz) contain the
additional 15 JVM processes. Reused comparisons keep their original
scope and dates. There is no blanket 100× speedup or universal win.

Run `uv run --no-project python docs/benchmarks/redesign-20261219/verify.py`
from the repository root. The [verifier](verify.py) reads compressed
records, checks inputs and outcomes and recomputes the process tables.
The [paired tests](candidate/paired.md), [service measurements](candidate/services.md)
and [endurance](stability.md) have separate acceptance criteria.
