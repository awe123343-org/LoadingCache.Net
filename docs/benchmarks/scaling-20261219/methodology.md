# Measurement protocol

The reference is commit `67ae5c72e2e7e1d040b807d49fe1f7eb24c46d8b`.
The candidate is intermediate Release build D, preceding the 0.5.0 redesign. These results
are specific to the hashes below. The upstream design reference and the
version used for measurement serve different purposes.

| Binary used in the primary comparisons | SHA-256 |
| --- | --- |
| Reference LoadingCache.dll | `09dfa1b026360085952efde1bcdf6280b1f2a9924e3298eecbb156091a6c6533` |
| Candidate LoadingCache.dll | `4fa9b9a5835b079a6c2b28b5affcbeb03967370248ecec8dbbaa1003c41d3066` |
| ScalingProbe, .NET 10 | `ef1ab00c43d3306d8d0ff20de6c459a878e9d74a857921972df9bb13deb70e8e` |
| ScalingProbe, .NET 8 | `9237e0d3335cab59311ff302b5c01c983b9048d0f60c012c077586ae69c0ff70` |
| HitProbe, .NET 10 | `7119ded9e7c209640107270c90c70b60d165deb2bf27594879b86627e6ba9947` |
| HitProbe, .NET 8 | `e6e04c661870c0cc5028a02785fd5a4af8fce704ab02c37baba666e986ced074` |
| JVM primary probe JAR | `4f0abbb5c962c2792eedb14679f336ee30c9d453769c0067c1476e666e2d7fec` |
| JVM supplementary probe JAR | `e63e096544f4fa895d5743567c6da71cf084cfb9b8d6292ece64b1bf6a98ffe8` |
| Caffeine 3.3.1 | `1f916d052a3f8c0c10951f343f043f176ff2d3c2f9e380e15f0be673c5e67c48` |
| Guava 33.8.0-jre | `97b79ec3f2c0a6313a0c2df51ce1abdf8907e6531803467b81efcaaf99b35161` |

## Host and order

Apple M1 Pro, 8 performance and 2 efficiency cores, 16 GiB RAM, macOS
27.3 arm64, AC attached. The pre-run OS check reported no thermal or
performance warnings. There was no CPU pinning, frequency lock or
dedicated host. The SDK was 11.0.101. The core targets net8.0, and the
drivers ran on .NET 10.0.16 or 8.0.34, workstation GC, with the tiering
and PGO environment overrides unset. The JVM was Azul Zulu OpenJDK
25.0.5.1+2-LTS. Different runtimes, JITs, GC behaviour, boxed values and
native maintenance strategies all contribute to elapsed time.

The main plan uses five fresh processes per engine and case. One process
runs at a time. Two-way pairs alternate order, with the starting side
alternating across cases. Larger sets rotate engine order, reversing
direction on alternate cases. The .NET path and driver bytes stay fixed
within a case. Only LoadingCache.dll is swapped between processes and
checked against the frozen image. A separate A/A series repeats the
candidate bytes under both labels. The two labels contribute no samples
to the A/B result.

Each reported cost is the median of the individual process medians after
excluding explicitly labelled warmups. Brackets give the minimum and
maximum of those process medians. The speedup is the baseline cost divided
by the candidate cost. A range describes variation between processes.
The intervals are descriptive, with no hypothesis test or correction for
multiple comparisons. A lower median with overlapping ranges is weak
evidence. No slow process is dropped. Requests within one process share
workers, JIT and GC state.

## Workloads

### Bounded resident hits

The [.NET](../../../tools/LoadingCache.HitProbe/README.md) and
[JVM](../../../benchmarks/jvm/README.md) drivers prepopulate the entire
working set and use persistent dedicated worker threads, a start barrier
and checked sums. A case has seven warmups and five measured windows of
350 ms. Every worker must complete operations, the counts must sum to
the sample total, all reads must hit, and final occupancy and enabled
counters must agree. Public statistics are configured independently of
the diagnostic switch.

The default case cycles through 1,024 keys at capacity 1,024 with no
expiry and statistics off. The hot case repeatedly reads the same key.
The 16,384 and 65,536 cases increase both capacity and population. The
deadline cases use one-hour expire-after-write (TTL), expire-after-access
(TTI), or both, with no coarse expiry option. Each worker consumes its
own results. At more than one worker, wall ns/op is inverse aggregate
throughput. It is **not** a latency percentile.

Preboxed integer keys avoid per-lookup boxing on either side. The
additional .NET native-int comparison includes boxing required by
MemoryCache's public object-key API. MemoryCache is
`Microsoft.Extensions.Caching.Memory.MemoryCache`, with unit entry sizes
and a size limit. It has no matching `CleanUp` and its cleanup time is
zero. Weight can be unavailable with statistics off. Guava's one-segment
case avoids segment imbalance at 100% occupancy. Its default four-segment
control uses 512 residents at capacity 1,024 on **all** backends. Report
these separately. Guava's weight field is the unit-weight resident count.

The primary metric includes the final public cleanup. Diagnostic processes
sample read-ring cursors and drain counters separately. Reservation and
consumption deltas use snapshots taken around the measured foreground
interval. A producer can race a snapshot. With statistics off the driver
does not classify unreserved offers as Full. The [read controls](../../../tools/LoadingCache.ReadProbe/README.md)
force accepted or full offers with a stopped scheduler, measure reads
separately and check that subsequent cleanup empties the queue.
For the all-accepted case the [additional timing](tables.md#all-observations-replayed)
adds the recorded cleanup ticks to read ticks within each sample. Every
64-hit chunk is drained before the next chunk. The manual scheduler rules
out any benefit from deferring a background consumer. The whole-sample
cost including checks is retained separately in `wholeNs`.

### Scaling and bulk loading

[ScalingProbe](../../../tools/LoadingCache.ScalingProbe/README.md) checks
each value, the checksum, final occupancy, weight and backend work.
Nested timing covers one synchronous parent batch, the child batches and
the final cleanup. Invalidation and setup are excluded. Statistics are
enabled. One child group contains as many disjoint keys as the parent
batch. The reference walks the logical parent chain per nested key. The
candidate checks a comparer-matched index while the group is active.
Expected constant-time membership depends on the comparer and key hashes.

| Parents | Child groups | Initial children | Warmups | Measured |
| ---: | ---: | --- | ---: | ---: |
| 512 | 1 | Resident | 20 | 11 |
| 4,096 | 1 | Absent | 10 | 7 |
| 4,096 | 4 | Resident | 6 | 7 |
| 16,384 | 4 | Resident | 3 | 5 |
| 32,768 | 4 | Resident | 3 | 5 |

Single-worker resident cases have 4,096 entries, seven warmups and five
300 ms measured windows, with whole-process allocated bytes through cleanup.
The observed series uses 320 ms windows, counting one lookup as one operation
and including one extra count observation every 256 lookups. It varies the
population from 1,024 to 131,072. A dictionary copy counts as one complete
copy. Neither the count-only nor the observed workload estimates an ordinary
lookup cost.

The [fixed-expiry dictionary tests](fixed-count.md) use the public
[comparison runner](../../../tools/LoadingCache.ScalingProbe/compare.py)
on both .NET versions. Each pair alternates assembly order. All keys and
values are integers. Each configured duration is one hour. The test spans
five pairs of fresh processes with seven warmups and five measured windows
of at least 320 ms each. The count series reads the same view 64 times
between clock checks. The lookup series checks the clock every 4,096 hits
and adds one dictionary count per 256 hits. The sum includes each count
and each value. The probe also validates the final population and weight.
These runs measure a resident working set within its lifetime. A possible
expiry can still require a linear freshness scan.

### Mutation, policy quality and features

The [trace driver](../../../tools/LoadingCache.MemoryCacheProbe/README.md)
starts each sample empty, uses statistics, a capacity of 1,024 and prebuilt
reference keys with reference payloads. It reads once and inserts only on
a miss, checking returned identity. Timing stops before the final drain.
Each process warms for at least three samples and 2,200 ms, then records
five samples. The request stream, its hash and the checksum must match
across engines. The count of backend calls here is the number of missing
values, with no simulated backend delay.

* The built-in streams use 524,288 requests and seed 419. Zipf has exponent
  1.1 over four capacities. Uniform uses the same universe. Cycle uses
  1,152 distinct keys. Hotset-scan interleaves six capacities of reads from
  a half-capacity hot set with two capacities of unique keys. Phase switches
  between disjoint half-capacity hot sets.
* Burst first fills the cache. Each of 32 phases draws 32,768 reads from a
  moving 128-key region, scans 1,024 unique new keys and revisits the
  region. Tail uses 16 phases of 196,608 reads, 8,192 reads from the next
  region, the same size scan and a 256-key revisit. The Python random
  seeds are 441 and 711 respectively. The [generator](traces.py) reproduces
  all seven streams and verifies the request counts and SHA-256 digests.

[ScenarioProbe](../../../tools/LoadingCache.ScenarioProbe/README.md) uses
matched action sequences and enabled statistics. It reports ns per complete
cycle including the final drain. A cycle may perform multiple public calls.
Costs include synchronous work and driver validation. Its allocation scopes
are process-wide for .NET and driver-thread only for Java.

[WriteProbe](../../../tools/LoadingCache.WriteProbe/README.md) uses
changed values, statistics off, 4,096 writes per worker, capacity 1,024,
target 393,216 writes rounded to a whole eight-window cycle, nine warmups
and five measurements. The measured time includes every batch drain.
The final backlog must be zero and resident count and weight must agree.
Worker coordination is included. A separate JVM JMH invocation measures
a batch in its own process and requires separate normalisation.

## Supplementary comparisons

The secondary JVM build adds a [native scaling driver](../../../benchmarks/jvm/src/main/kotlin/baseline/ScalingProbe.kt).
These rows use separate candidate processes. The primary comparison with
the old core and the supplementary cross-runtime comparison each use
their own warmup counts, so the candidate numbers can differ. The
supplementary JAR includes the same Caffeine and Guava versions as the
primary JAR.

* Nested loads run six fresh processes per engine and nine measurements
  per process. The four cases use 4,096 × 1 cold, 4,096 × 4 warm, 16,384 × 4
  warm and 32,768 × 4 warm with 20, 25, 12 and 10 warmups respectively.
  JVM caches use their native synchronous bulk loading APIs. Guava uses
  one segment. All engines check initial and final occupancy, counters,
  returned values, backend calls and the same checksum. Library-specific
  reservation limits and return collection implementations still differ.
* Manual count observations use preboxed keys on all five builds. These
  use `EstimatedCount`, MemoryCache `Count`, Caffeine `estimatedSize()` and
  Guava `size()`. Their consistency and complexity differ. A static, fully
  resident population gives all four APIs the same expected value. Five
  fresh processes per cell run seven warmups and five 320 ms measurements.
  The 4,096-entry count-only case checks the clock once per 64 observations.
  The combined cases check it once per 4,096 lookups and include one count
  per 256 hits. The driver validates the sum of the values and counts.
  No loader runs. The preboxed count series and the native-key scaling
  series are independent. A [separate count-only control](jvm-count.md)
  checks two clusters in the Caffeine process medians.
* The five built-in mixed traces use four fresh processes per engine. Each
  JVM process consumes the same ordered integer stream as the .NET replay,
  with one integer per line and a trailing newline. The trace digest is
  matched against the .NET driver's canonical SHA-256. Guava uses its
  default segmentation. Payload identity, checksum, request count, hit
  and miss accounting and the final capacity bound are checked. Admission
  and eviction differ across engines, so backend work can differ. Compare
  hit rate alongside foreground time. MemoryCache may decline to admit a
  new mapping at capacity.
* A separate [occupancy diagnostic](occupancy.md) samples counts while
  requests are still arriving. It uses the same input hashes and requires
  the same checksums as the timed traces. Its count samples and maintenance
  interventions change the workload. No time from that diagnostic enters
  the comparisons.

The [additional checks](controls.md) cover short changes in locality,
statistics-off traces, synchronous replacements, async fan-in and
closed-loop response times. The phase changes use paired process indices
0–5, three warmup rounds and 18 measured rounds per process. The second
region receives 0, 256, 512, 1,024, 4,096, 8,192, 32,768 or 131,072 hits.
Its survivors are counted after three competing write passes. The random
policy seed and scheduling can change the survivors even for a fixed input.
An earlier campaign stopped at the first concurrent MemoryCache
replacement process when its resident count check failed. The final
campaign includes single-writer MemoryCache and compares the two
LoadingCache builds at all three worker counts.
The independent population checks and original exclusion are documented
with the [occupancy results](occupancy.md#disjoint-replacements).

## Additional controls

The [additional measurements](additional.md) use separate processes.
They probe scheduling, policy quality, occupied memory, repeated fills,
integer loaders and the choice of lookup key. They do not contribute to
the primary comparison. The [sample file](additional.csv.gz) uses the
same build labels as the main tables.

### Scheduling and eviction

The immediate build starts at the candidate source and returns false
from `ShouldPaceReadsLocked` when the read pacing clock is present.
This disables the new one-shot delay while preserving the transport,
full-stripe shortcut, locality sampling and ordinary coordinator. Its
LoadingCache.dll SHA-256 is
`dd0035f7c929d357d20ad937f6789ceb5902fa45eb9a1e703e87eb5774f388e4`.
Three rotated rounds compare this build, the reference and the candidate.
Timing and input parameters match the six corresponding resident cases
and seven mixed streams above. The diagnostic cases use statistics on.
Parallel scheduling can still change which events get consumed.

Two deterministic comparisons separate the policy from read transport.
The first compiles the reference policy in its own namespace beside the
candidate, with the original sketch, nodes and policy source from the
reference commit. Each of 96 configurations takes 20,000 fixed-seed
steps on .NET 8 and again on .NET 10. Capacities are 1, 2, 5, 32, 257 and
1,024, with both weighted and unit-weight modes, lazy and eager sketch
initialisation and seeds 0, 7, 441 and 7,123. Compare victim order,
snapshots, frequency, adaptive state and node membership as work proceeds.

The second comparison runs the [policy simulator](../../../tools/LoadingCache.Simulator/README.md)
from both builds on .NET 8. Each stream has 100,000 requests. Cross the six
workloads with capacities 1, 2, 8, 64, 128 and 1,024 and seeds 20260912 and
20261219. Compare LRU, SLRU, fixed and adaptive Window TinyLFU including
the two window histories sampled every 1,024 operations and at completion.
The optional BitFaster row does not enter this equality check.

The longer survivor test uses capacity 1,024, integer keys and statistics
on. It fills the cache, then performs 2,621,440 to 2,686,975 prelude hits.
The three preludes visit 128 keys, all 1,024 keys, or all keys for 16,384
reads followed by 128 keys. A second 128-key region receives 0 to 131,072
hits. Keys advance by 67 within each region. Insert keys 1,024 through
2,047 three times with a cleanup after each pass. Count survivors with
quiet lookups after drainage. Some puts replace earlier admissions.
The sample records those separately. Each cell includes three processes,
each with three warmup rounds and eight measured rounds. Offsets and
the prelude length vary by process and round, identically across builds.
Compare the same column across builds. The zero-hit column measures how
many keys from that region would have survived without the second burst.

### Memory and repeated operations

The heap study creates a new bounded integer cache per iteration at
capacity 65,536. Record an empty baseline after cleanup, then checkpoints
after filling, reading each value once, clearing and disposing. Drain and
validate the cache at each live boundary. Keep the disposed object alive
through the final snapshot. Use a blocking compacting full collection
and subtract fragmented bytes from `GC.GetGCMemoryInfo().HeapSizeBytes`.
Subtract the same iteration's empty baseline, then divide by 65,536.
The process includes other managed objects. These deltas are estimates
of occupied managed heap and can be slightly negative. They exclude
native memory and unused reserved space. The raw log also retains
`GC.GetTotalMemory`, which disagreed with the compacted live-heap
measurements during the pilot and is excluded from the estimate.

The size case has no expiration or statistics. The other three cases
independently add statistics, a one-hour TTL, or a weight limit with
unit weights and a matching resident cap. Each build and runtime has
three processes per case, one warmup and five measured iterations.
Time the clear call separately from subsequent cleanup.

For repeated use, a single statistics-enabled cache performs 36 warmup
and nine measured fill/clear cycles per process, five processes per build
and runtime. Check every value quietly outside the timers. Inspect the
private bucket array outside the timers only to explain the retained
storage on these runtime versions. The integer loading test issues
262,144 load/invalidate cycles over 256 keys with capacity 1,024 and
statistics on. Six warmups and five measured samples in five processes
per runtime and API check exact misses, starts, sum, final count and
flight balance. The async method uses a completed task.

### Key types

The local key-type control adapts HitProbe for 8,192 live keys in a
single-reader size cache. Use .NET 10, statistics off, no expiry,
six warmups, five measurements of 250 ms and three processes per build.
The prebuilt keys use a fixed shuffle seeded with 389 except for
`box-copy`, which cycles through equal, independently boxed integers in
order. `random-box` uses the same boxed objects for setup and lookup.
`int` and `step` use native integers, with `step` shifting by ten bits.
`text` uses the same strings, `text-copy` uses distinct equal strings,
and `long` increases the zero-padded numeric suffix from 12 to 220
characters on distinct equal strings. `guids` uses native Guid keys.
Every lookup is checked against the position of the key in the setup
order. These tests cover several key representations on this machine.
They do not establish performance for adversarial hash collisions.

## Self-regression and service profiles

The [paired runner](../../../tools/LoadingCache.ScenarioProbe/self_compare.py)
uses the four workloads in the [v1 budgets](../../v1-performance-gates.md)
on both target runtimes, with statistics off and on. Each cell has three
alternating A/B pairs and three A/A pairs of identical candidate DLLs.
The pair run first and the order within each pair reverse each round.
These processes are separate from the main comparison.

| Profile | Unit | Work per sample | Warmups | Measurements |
| --- | --- | ---: | ---: | ---: |
| Resident | One preboxed hit, one worker | 350 ms | 7 | 5 |
| Mixed | One put, invalidation or lookup | 786,432 cycles | 21 | 5 |
| Capacity | One put into a four-capacity key space | 524,288 cycles | 6 | 5 |
| Async | Invalidate and load using a completed task | 327,680 cycles | 9 | 5 |

All use capacity 1,024. Compare the process medians per paired round for
wall cost and CPU. Report both the three ratios and their median alongside
the same-image variation. Flag any cost increase above 10% for inspection.
The project budget concerns repeatable regressions beyond A/A noise.
Keep unstable measurements inconclusive. Do not repeat an unfavourable
comparison selectively. Wall cost includes cleanup. HitProbe boundary
diagnostics capture CPU and allocation through the reader rendezvous,
excluding final cleanup. ScenarioProbe captures CPU and allocation through
the drain. CPU includes all process threads. It can exceed wall time.

An [earlier set of 192 process medians](interrupted-pairs.csv) is
retained separately. The machine entered idle sleep at 17:43:34 UTC
and repeatedly entered sleep and dark wake until the last process
finished at 19:07:23 UTC. The operating system log places the first
sleep after the primary, supplementary, JMH and BenchmarkDotNet runs.
All paired processes produced output. The interrupted set includes
a 163% wall-time increase on one .NET 8 asynchronous comparison and
a 225% CPU difference between identical DLLs in a .NET 10 comparison.
The whole experiment was repeated under a process-scoped idle sleep
assertion on AC power. No part of the interrupted run contributes to
the [paired results](paired.md). Both runs used the same plan, images
and validation rules.

The [resident HTTP profile](../../v1-service-profile.md) and
[loading profile](../../v1-loading-admission-profile.md) use the unmodified
decision rules from their runners. A separate isolated loading build links
the exact core and probe sources, binaries, build logs and SDK evidence.
The timeout-origin review compared `EngineTimeout.cs` against the reference.
Both branches still read the clock into `TimeoutStartTimestamp` before
`CreateTimer`, with no other provider timestamp read between them. Only
failure propagation to the bulk group changed in this file.

## Rechecking the evidence

Run `uv run --no-project python docs/benchmarks/scaling-20261219/verify.py`
from the repository root. Only the Python standard library is needed.
The verifier reads the retained CSVs, checks sample counts, warmup flags,
per-worker checksums, process medians, matched traces, expected work and
control identities, and prints the case summaries. It needs no .NET or JVM
installation. An example trace replay after building the drivers follows.

```sh
root=$(mktemp -d)
uv run --no-project python docs/benchmarks/scaling-20261219/traces.py "$root/inputs"
probe=tools/LoadingCache.MemoryCacheProbe/bin/Release/net10.0/LoadingCache.MemoryCacheProbe.dll
jvm=benchmarks/jvm/build/install/jvm-benchmarks/bin/jvm-benchmarks
dotnet "$probe" --backend loadingcache --scenario trace --trace-file "$root/inputs/zipf.txt" \
  --statistics on --capacity 1024 --operations 524288 --minimum-warmup-ms 2200 \
  --warmups 3 --runs 5 --output "$root/loadingcache.json"
"$jvm" scaling caffeine trace 1024 3 5 "$root/inputs/zipf.txt" 2200
"$jvm" scaling guava trace 1024 3 5 "$root/inputs/zipf.txt" 2200
```

For fresh timings use the [paired runner](../../../tools/LoadingCache.ScalingProbe/README.md#reproduce-a-reference-comparison)
or the [resident hit matrix](../../../tools/LoadingCache.HitProbe/README.md#repeat-the-five-backend-comparison).
The examples build a reference snapshot and run a common driver from one
temporary path. Rebuilds can have different hashes, so retain the new
hashes and treat the new observations as a separate experiment.
