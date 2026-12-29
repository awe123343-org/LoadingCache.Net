# LoadingCache scaling probe

This diagnostic runs one public-API workload per process. It emits JSON
with the cache and driver SHA-256 hashes, runtime, architecture, GC mode,
parameters and every sample. Use the same Release driver for compatible
revisions. Use `--reference-driver` for a matching workload built against an incompatible API.

```sh
dotnet build tools/LoadingCache.ScalingProbe -c Release -f net10.0
probe=tools/LoadingCache.ScalingProbe/bin/Release/net10.0/LoadingCache.ScalingProbe.dll
dotnet "$probe" nested 4096 6 7 4 warm on
dotnet "$probe" nested 4096 10 7 1 cold on
dotnet "$probe" count 4096 7 5 300
dotnet "$probe" observed 131072 7 5 320
dotnet "$probe" dict-ttl 4096 7 5 320
dotnet "$probe" observed-ttl 16384 7 5 320
dotnet "$probe" observed 131072 7 5 320 loadingcache
dotnet "$probe" observed 131072 7 5 320 memorycache
dotnet "$probe" count 4096 7 5 320 memorycache
dotnet "$probe" shift 3 18 0
```

## Compare public count APIs

For `count` and `observed`, the optional last argument selects a manual
cache and preboxed keys. This matches the [JVM resident
driver](../../benchmarks/jvm/README.md). Use one process per engine.
Both .NET versions use the same ordered keys, a size limit equal to the
population and statistics off. The driver checks each miss, the exact sum
including counts, initial and final occupancy, and the complete final mapping.
Read `InclusiveMs` per operation. MemoryCache has no public drain step.

The count-only test polls `EstimatedCount` or `MemoryCache.Count` in chunks
of 64 observations. The mixed test counts once before each group of 256
successful manual lookups, in chunks of 4,096. Its unit is one successful
lookup including its share of the count. The unqualified commands use the
native integer loading cache, with `Get` for the mixed test.

## Reproduce a reference comparison

From the repository root, build a detached source snapshot and the current
probe. The script alternates launch order across five fresh process pairs,
verifies the driver and cache hashes in every process and prints the median and
range of the process medians. It saves the input parameters, checked results
and all warmup samples in a new JSONL file. It does not modify either build.

```sh
set -eu
root=$(mktemp -d)
mkdir "$root/reference"
git archive v0.6.0 | tar -x -C "$root/reference"
dotnet build "$root/reference/src/LoadingCache" -c Release
dotnet build tools/LoadingCache.ScalingProbe -c Release -f net10.0
base="$root/reference/src/LoadingCache/bin/Release/net8.0/LoadingCache.dll"
now=tools/LoadingCache.ScalingProbe/bin/Release/net10.0/LoadingCache.dll
runner=tools/LoadingCache.ScalingProbe/compare.py
uv run --no-project python "$runner" --output "$root/ordinary.jsonl" "$base" "$now" get 4096 7 5 300
uv run --no-project python "$runner" --output "$root/observed.jsonl" "$base" "$now" observed 131072 7 5 320
uv run --no-project python "$runner" --output "$root/nested.jsonl" "$base" "$now" nested 32768 3 5 4 warm on
```

Use `--pairs 1` and `nested 512 1 2 1 warm on` for a quick wiring check.
For other workloads replace the final argument group with one of the
timed invocations below. The `shift` experiment uses paired process indices
and reports key survival, so it runs directly through the probe.

## Capacity pressure and misses

`stream-get|stream-put capacity warmups runs workers additions [readsPerAddition [ttl|tti|weight|weight-ttl|eviction] [shared]]` visits
preallocated, distinct reference keys. By default each sample starts with a new
size-bounded cache and twice its capacity in seed insertions, followed by
cleanup and an exact occupancy check. Workers start together and receive
disjoint contiguous ranges. Each timed key triggers exactly one synchronous
loader call in `stream-get` and none in `stream-put`. Capacity, identity of
returned values, load counts and the checksum are checked. Compare the
cost including final cleanup against the [JVM stream](../../benchmarks/jvm/README.md).
The loader returns its input. No invalidation or backend I/O is involved.

Omitting `readsPerAddition` runs the original stream without statistics.
Supplying 0–1,024 turns on statistics, including the zero-read control.
After each insertion a worker does that many `TryGet` calls on its own
recent keys. Worker `i` starts at `20261219 + i`. For each lookup the
32-bit state advances by `state * 1664525 + 1013904223` modulo 2³².
Use bits starting at bit 20 to select a distance in the largest power of
two up to 32 that fits the worker's history, including the current key.
The JVM uses the identical sequence with `getIfPresent`. A lookup miss
never runs the loader.

The optional mode after the read count configures both LoadingCache and Caffeine.
`ttl` and `tti` set a one-hour lifetime on the production clock so churn exercises
timer maintenance without expiring the working set. `weight` assigns weight two
to every mapping with a budget of twice the capacity and checks the final weight.
The LoadingCache count limit is twice the capacity and cannot bind first.
`weight-ttl` combines that same weight budget with one-hour write expiration.
`eviction` checks one synchronous atomic counter increment for every eviction,
including the seed insertions. Guava accepts only the original streams.

Append `shared` with or without a mode to direct every worker to the same hot set. Supply
at least one read and a power-of-two capacity of at least eight. Fill to
capacity once and touch the first eighth of the seed keys twice, draining
every 16 accesses and at the end. A larger batch can lose observations
in Caffeine's read buffer before timing. Both runtimes check every seed hit.
The timed sequence uses the same state update as above. The index is
`(state >> 8) & (hotCount - 1)` with an unsigned shift. A miss leaves
the key absent. This makes any loss of the hot set visible in the hit
fraction. Seed accesses are excluded from counters reported for the run.

Every statistics-enabled sample compares the observed requests with cache
counters, requires one eviction per addition after cleanup and checks
that all load executions ended. `Operations` includes both additions and
lookups. Use `InclusiveMs * 1e6 / Operations` for ns/op. `Misses` includes
cold loads, so the lookup hit ratio is `Hits / (Hits + Misses − BackendCalls)`
when lookups are present. `DroppedReadEvents` counts policy observations.
`LockContentions` is the process-wide monitor count delta through cleanup.
It includes the driver and does not measure wait duration.

`await-miss|task-miss cycles warmups runs on|off` measures one invalidation
and one completed async load per cycle. It alternates between a resident and
an absent mapping for the same integer key. The final argument toggles
statistics. Only `task-miss` explicitly calls `AsTask()`. Report ns and
allocated bytes per cycle for these workloads.

```sh
dotnet "$probe" stream-get 65536 4 5 10 262144
dotnet "$probe" stream-put 65536 4 5 1 262144
dotnet "$probe" stream-get 65536 4 5 10 131072 7
dotnet "$probe" stream-put 65536 4 5 10 131072 7
dotnet "$probe" stream-get 65536 3 5 10 1048576 7
dotnet "$probe" stream-put 65536 8 9 1 1048576 7 weight-ttl
dotnet "$probe" stream-get 65536 8 9 10 1048576 7 weight-ttl shared
dotnet "$probe" await-miss 327680 9 5 off
dotnet "$probe" task-miss 327680 9 5 off
```

## Short changes in locality

Use `shift warmups runs processIndex` to assess admission quality. Each
round varies the length of a second hot phase from zero to 131,072 reads.
Rotate case order, first-phase length and second region using the same
zero-based process index on every build. Each case primes a fresh 1,024-entry
cache, repeatedly reads 128 keys and moves immediately to a disjoint
128-key region. Three passes of 1,024 competing writes follow. Without
reloading any key, the probe counts the surviving first, second and idle
regions through quiet lookups. Higher second-region survival after the
shift indicates faster adaptation. The zero-read control is background
survival. Each phase checks values, counts and capacity. The dropped-event
bound includes replacements because a resident replacement also records a
policy access. This experiment measures survival, with no timed claims.

## Nested bulk loading

Use `nested parents warmups runs fanout warm|cold on|off`. One timed
`GetAll` requests N absent parents. Its synchronous loader issues F sequential
child `GetAll` calls on the **same cache**, each with N distinct keys.
The child sets are disjoint. Parent i returns the sum of the F corresponding
child values. Before every sample, all parent mappings are absent. Children
are either all resident or all absent. The last argument controls request
statistics. Capacity is (1 + F) × N, the bulk limit is N, and the pending-key
limit is 2N. This isolates nested lookups from eviction and backend I/O.

Expect one backend call with warm children or 1 + F with cold children.
The probe checks every parent and child, sum, load count, enabled request
counters, final resident count and weight. Parent invalidation and these
postconditions are outside the timing. `ChildrenMs` is a subinterval of
`ForegroundMs`. `Operations` counts **parents**. Compare whole-batch
`InclusiveMs` at the same N, F and child state. Large cases can take minutes
when the older library walks every ancestor key per nested lookup.

## Resident operations

Use `scenario residents warmups runs durationMs` with a power-of-two resident
count. Each single-worker sample consumes full batches until the deadline.
The keys are integers cycling over a full cache. Statistics are off. All
configured time policies use one hour. The loaders throw on unexpected misses.

| Scenario                            | Unit counted by Operations                                              |
| ----------------------------------- | ----------------------------------------------------------------------- |
| `count`                             | One `EstimatedCount` observation                                        |
| `dict`                              | One count on an existing dictionary view                                |
| `dict-ttl`, `dict-tti`, `dict-both` | One dictionary count with write, access or both expiration policies     |
| `copy`                              | One full dictionary `CopyTo` into a preallocated array                  |
| `observed`                          | One `Get`, with one additional `EstimatedCount` per 256 lookups         |
| `observed-ttl`                      | One `Get` under write expiry, with one dictionary count per 256 lookups |
| `get`                               | One synchronous loading-cache hit                                       |
| `async`                             | One completed `GetAsync` consumed once                                  |
| `task`                              | One successful `TryGetTask` and read of the completed result            |
| `quiet`                             | One `TryGetQuietly` on the existing policy view                         |
| `refresh`                           | One fresh hit with a one-hour automatic refresh threshold               |
| `put`                               | One changed-value replacement at unchanged weight                       |

All cases consume their results, verify the checksum and check the final
resident count and weight. Copy and replacement cases also validate the full
final contents. Use `1e6 * InclusiveMs / Operations` for ns per unit.

## Interpretation

`ForegroundMs` ends when the public operations return. `InclusiveMs` includes
the final public `CleanUp`. `AllocatedBytes` is the process-wide managed
allocation delta through cleanup and can include background work. Repeat
in fresh processes and retain warmups separately. The loops include driver
overhead. They measure aggregate costs and cannot establish tail latency.
For cross-engine hits, use [HitProbe](../LoadingCache.HitProbe/README.md).
