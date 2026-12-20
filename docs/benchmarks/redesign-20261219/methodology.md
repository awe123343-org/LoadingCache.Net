# 0.5 measurement protocol

This protocol identifies build E. The [I](final.md) and [P](parallel.md) comparisons
identify the subsequent binaries and the inputs reused for 0.5.0.

## Which builds ran

All measurements are local. The host was an Apple M1 Pro with 8 performance
cores, 2 efficiency cores and 16 GiB of memory, on macOS 27.3 arm64. These
are Release builds made with SDK 11.0.101. The core targets net8.0.
The probes used workstation GC on .NET 8.0.34 or 10.0.16 and Zulu
OpenJDK 25.0.5.1+2-LTS. CPU frequency, scheduling and JIT decisions were
not fixed. A range is the span of process medians, not a confidence interval.

| Role | Identity |
| --- | --- |
| Original checkout | `67ae5c72e2e7e1d040b807d49fe1f7eb24c46d8b` |
| Original core | `09dfa1b026360085952efde1bcdf6280b1f2a9924e3298eecbb156091a6c6533` |
| Intermediate D | [Earlier study and binary identities](../scaling-20261219/methodology.md) |
| 0.5.0-dev core E | `007089a220cb5c2c274bd937962af84fd28424d144938436d8e5fa969c8d076d` |
| Caffeine 3.3.1 | `1f916d052a3f8c0c10951f343f043f176ff2d3c2f9e380e15f0be673c5e67c48` |
| Guava 33.8.0-jre | `97b79ec3f2c0a6313a0c2df51ce1abdf8907e6531803467b81efcaaf99b35161` |

MemoryCache uses `Microsoft.Extensions.Caching.Memory` 11.0.1 on .NET 10
and 10.0.16 on .NET 8. We use a size limit and positive unit sizes.
The comparison uses the public cache APIs, including each engine's
maintenance strategy and type representation. The earlier Caffeine
revision in [the design record](../../adr/0018-entry-ownership.md) identifies
upstream design provenance. It is independent of the jars used here.

## What we reused

The [earlier process medians](../scaling-20261219/processes.csv) supply
the original and D results for matching workloads. They also supply the
unchanged peers for standard resident reads, feature cycles, nested
batches and mixed request streams. The [earlier JMH forks](../scaling-20261219/controls.md)
provide a separate write comparison. The earlier [retention](../scaling-20261219/additional.md)
and [occupancy](../scaling-20261219/occupancy.md) controls use the same
capacities and input profiles. No D measurement is reported as a result
for 0.5. Time-separated measurements can include machine drift.

New measurements cover E on those inputs, the two largest resident sets
on all five engines, fresh-key streams, larger write batches, completed
async load consumption, paired self-regression checks and the diagnostics.
The paired tests use both core images in the same campaign. Each process
runs one workload. We rotate or reverse order within comparisons where
possible. The large resident peers include separate runs after a Guava
preflight failed its initial count. The retained UTC fields identify run
order. We do not infer significance from a narrow lead.

## Timing and work

The [cost tables](tables.md) take the median after warmup in each process,
then the median of those process values. Wall cost on a multi-worker
workload is the inverse of aggregate throughput. Individual task durations
are available separately for [the async-hit experiment](diagnostics.md).
All reported speeds include what the harness measures. In particular a
cycle can include validation, invalidation, multiple calls or cleanup.
We never multiply a batch speedup by a per-key speedup.

| Series in `processes.csv` | Processes per build and case | Measurement |
| --- | ---: | --- |
| `features` | 5 | One cycle, stats on, 1,024 entries, final drain included |
| `writes` | 5 | Changed values, 4,096 writes per worker per batch, 1,024 entries, drain after every batch |
| `large-writes` | 4 | 65,536 or 262,144 entries, 8,192 or 32,768 writes per worker between drains |
| `stream` | 4 | 262,144 distinct keys, 65,536 entries, one final cleanup |
| `materialization` | 3 | 262,144 invalidation and completed async load cycles, direct await or `AsTask` |
| `nested` | 5 | One parent batch including synchronous children and drain |
| `extra-nested` | 6 | Same contract with longer warmup and nine measured batches |
| `trace` | 5 | One request, lookup then put on miss, timing ends before cleanup |
| `hit`, `net`, `large` | 5 | Resident reads, seven warmups and five 350 ms measurements with final cleanup |
| `resident` | 4 | Single worker, seven warmups and five 300 ms or 320 ms windows |
| `diag` | 3 | Read-queue instrumentation on 1,024 residents |
| `large-diagnostic` | 1 | Exploratory large working sets and key shapes, excluded from the comparison medians |
| `control` | 5 | 8,192 groups of 64 hits with forced replay after each group |

The [resident driver](../../../tools/LoadingCache.HitProbe/README.md)
uses persistent workers, validates the expected per-worker sum and checks
that all residents remain present. The preboxed-key comparisons use
object keys on both sides. Native integer keys are separate. The larger
working sets retain the same validation and 350 ms windows. The measured
Guava segment count is explicit. Its default layout was unable to hold
all 262,144 resident keys in the initial full-occupancy trial.

The [write driver](../../../tools/LoadingCache.WriteProbe/README.md)
requires matching final resident count and weight, with no work left
after draining. Large cases target 524,288 operations rounded to whole
batch cycles. The fixed-capacity churn in [ScenarioProbe](../../../tools/LoadingCache.ScenarioProbe/README.md)
instead rotates through four times capacity. Its `mixed` case uses
70% reads, 20% puts and 10% invalidations. Each 16-key bulk cycle
constructs the request array, clears the cache, executes a real bulk
loader and checks the result. Synchronous and already-completed async
miss cycles invalidate one key before requesting it again.

The [scaling driver](../../../tools/LoadingCache.ScalingProbe/README.md)
and [JVM counterpart](../../../benchmarks/jvm/src/main/kotlin/baseline/ScalingProbe.kt)
prebuild distinct reference keys with the same integer hashes. Before each
fresh-key stream, two capacities of other keys fill the cache and exercise
eviction. After cleanup each engine must have exactly 65,536 residents.
A common start signal releases one or ten workers over disjoint ranges.
Every synchronous get must return the original key object with exactly
one backend call. Puts must invoke no backend. The final count, call
counts and arithmetic checksum are checked outside timing. Elapsed time
includes the final public cleanup. There are four warmups and five
measured streams per process. We retain both elapsed and foreground costs.
The JVM CSV carries the result of the driver checks. The .NET reports
also carry process allocations.

The same driver measures nested calls with integer keys and statistics on.
The [original warmup table](../scaling-20261219/methodology.md#scaling-and-bulk-loading)
applies to `nested`. The longer warmups for `extra-nested` are 20, 25, 12
and 10 batches for `4096x1-cold`, `4096x4-warm`, `16384x4-warm` and
`32768x4-warm` respectively. Their original and JVM measurements use
different warmups. We keep them in separate tables. Byte counts are
per parent across the full invocation, including child work.

The [trace generator](../scaling-20261219/traces.py) and
[trace semantics](../scaling-20261219/methodology.md#mutation-policy-quality-and-features)
are unchanged. We check ordered input hashes and checksums. The built-in
traces use 524,288 requests. Burst and tail include scans and revisits.
Hit rate and backend work can differ between implementations. Count
sampling runs separately to avoid inserting extra observations into the
timed stream.

## Controls

The [paired series](paired.md) uses three rotated rounds of four
processes per configuration. The two A/A labels use E. The A/B labels
use the original and E, with a driver compiled for each API. A resident
operation is one successful hit. Mixed, capacity pressure and completed
async loading use the cycles above. Stats-off and stats-on pairs stay
separate, as do .NET 8 and 10. The resident CPU interval ends at the
worker rendezvous. The other CPU intervals include the final drain.
The [fixed budgets](../../v1-performance-gates.md) apply to changes
against the original, with explicit A/A noise controls.

[Diagnostics](diagnostics.md) keep observations, capacity, retention,
tail latency and deliberately incomplete variants separate from the main
measurements. All temporary attribution builds used the same workload
and driver. They have distinct hashes and no release status. The
[service profile](services.md) uses fresh processes and an open arrival
schedule with its own measurement windows and thresholds.

## Reproduction

From the repository root, run these checks to recompute the evidence
without rerunning the load generators. They use Python's standard library.

```sh
uv run --no-project python docs/benchmarks/scaling-20261219/verify.py
uv run --no-project python docs/benchmarks/redesign-20261219/verify.py
```

The public records include [measurements](measurements.jsonl.gz),
[process medians](processes.csv), [paired runs](pairs.jsonl.gz),
[latency histograms](latency.jsonl.gz), [retention](heap.jsonl.gz),
[simulation](simulation.jsonl.gz), [locality changes](transition.jsonl.gz),
[mixed occupancy](occupancy.csv), [stream occupancy](stream-occupancy.csv)
and [diagnostic variants](attribution.jsonl.gz). Machine-local paths
and environment dumps are omitted. Checks cover the numeric inputs and
workload invariants. They cannot reconstruct an unrecorded host condition.

To compare a new build with the old interface, use a checkout containing
the original commit. The [reference helper](reference.sh) exports that
commit into a new directory and applies an [API-only driver patch](reference.patch).
The cache source in that export is unchanged. Use separate builds for
each side because the signatures differ.

```sh
root="$(mktemp -d)"
bash docs/benchmarks/redesign-20261219/reference.sh "$root/reference" Hit Scaling Scenario Write
dotnet build tools/LoadingCache.ScalingProbe -c Release -f net10.0 -m:1
base="$root/reference/src/LoadingCache/bin/Release/net8.0/LoadingCache.dll"
now="src/LoadingCache/bin/Release/net8.0/LoadingCache.dll"
old="$root/reference/tools/LoadingCache.ScalingProbe/bin/Release/net10.0/LoadingCache.ScalingProbe.dll"
uv run --no-project python tools/LoadingCache.ScalingProbe/compare.py \
  --reference-driver "$old" --pairs 4 --output "$root/stream.jsonl" \
  "$base" "$now" stream-get 65536 4 5 10 262144
```

Use the [hit comparison](../../../tools/LoadingCache.HitProbe/README.md)
and [paired harness](../../../tools/LoadingCache.ScenarioProbe/README.md)
for the other paired workloads. The [JVM instructions](../../../benchmarks/jvm/README.md)
cover the independent JVM drivers. Builds made elsewhere can have
different PDB, path and revision metadata. Verify the measured binaries
in each run before comparing them.
