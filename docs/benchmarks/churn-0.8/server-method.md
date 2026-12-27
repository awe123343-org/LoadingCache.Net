# Server GC comparison protocol

[Results](README.md) · [All cases](server-matrix.csv) · [Independent process medians](server-processes.csv)

The primary comparisons use .NET 10.0.16 and .NET 8.0.34 with Server GC
and Caffeine 3.3.1 with its default executor. Zulu OpenJDK 25.0.5.1
selected G1 with a 4 GiB heap limit on this host. Both .NET
versions use the [same two library files](method.md#frozen-inputs) on
the ten-core M1 Pro. Each .NET report identifies its active collector.
The JVM comparison keeps its platform defaults.

## Coverage

| Group                      | Cases | Settings                                                                                                                            |
| -------------------------- | ----: | ----------------------------------------------------------------------------------------------------------------------------------- |
| Capacity streams           |    72 | One, two or ten writers. Load or put. See below.                                                                                    |
| Built-in feature scenarios |    78 | All 41 on both platforms, including 37 with statistics both on and off and four contract checks with statistics on                  |
| Resident reads             |    40 | 1,024 or 65,536 entries, one or ten readers, statistics on and off. Cycle with no expiry, TTL, TTI or both. Hot key with no expiry. |
| Count                      |     4 | Two populations, count alone or once per 256 reads                                                                                  |
| Nested bulk                |     2 | 4,096 missing parents, four child batches, warm or cold                                                                             |
| Traces                     |     9 | Eight 1,048,576-request streams and one policy-only replay                                                                          |

The [24 additional streams](server-shared.md) combine shared reads
with expiration, weight or a listener. They use separate driver copies
and the same library binaries. Together these give 229 configurations.

The 72 streams have capacity 65,536 and 1,048,576 distinct additions per
sample. Each operation and writer count has twelve cases. With counters
on, each of plain size, TTL, TTI, weight and an eviction listener runs
with zero and seven recent reads per addition. Shared reads use seven
lookups of the same established 8,192 keys per addition. One final
plain case disables counters. The drivers accept feature switches only
when counters are enabled. They cannot combine the shared-key generator
with an expiry or weight flag.

Stream time includes the drain and counts each lookup and write separately.
The probes check every returned value, the loader count and checksum,
full final occupancy and, with statistics, one eviction per addition.
The one-hour deadlines measure maintenance under capacity pressure.
[Feature cases](../../../tools/LoadingCache.ScenarioProbe/README.md)
separately exercise hard expiry, explicit cleanup, renewal and duration
changes. The stream weigher uses a constant two, while the 1,024-entry
feature cases use weights from one to four and a changing replacement
weight. Listener counts on streams include the 65,536 seed evictions.

## Running the matrix

Build the four .NET probes in Release for both targets
and install the [JVM distribution](../../../benchmarks/jvm/README.md).
Use two copies of each driver directory differing only in LoadingCache.dll. The [argument generator](matrix.py) emits one row per case.

```sh
dotnet build LoadingCache.slnx -c Release
./gradlew :jvm-benchmarks:installDist
uv run --no-project python docs/benchmarks/churn-0.8/matrix.py > cases.csv
uv run --no-project python docs/benchmarks/foundation-0.7/controls/traces.py --large inputs
```

To prepare the policy-only input, convert the first 262,144 lines to a
compact UTF-8 JSON array of integers with a final newline.

```sh
uv run --no-project python - <<'PYTHON'
import json
from pathlib import Path
keys = list(map(int, Path("inputs/promote.txt").read_text().splitlines()[:262144]))
Path("inputs/promote.json").write_text(json.dumps(keys, separators=(",", ":")) + "\n")
PYTHON
```

See the [trace digests](traces.csv) for the eight complete inputs. Each has
1,048,576 requests. Use one fresh process per engine, row and repeat.
For a row with driver X, pass the emitted arguments to
`DOTNET_gcServer=1 dotnet LoadingCache.XProbe.dll` or the installed
`jvm-benchmarks` launcher. Capture stdout for ScalingProbe and JVM
scaling commands. For the other commands append `--output` and a fresh
JSON path. The .NET MemoryCacheProbe trace uses its LoadingCache backend.

The collector, runtime and loaded library hash must match the selected
.NET arm. The .NET drivers also report their own hash. JVM scaling
emits CSV, so check its launcher, classpath and binaries separately.
Keep warmups in the raw reports and exclude them from elapsed medians.
Both runtimes perform their built-in validation on warmups as well.

Use three independent process medians per engine, with five .NET 10
pairs for shared and plain recent streams. Reverse the order of the
two .NET builds between rounds, alternate the runtime order and rotate
the JVM among the first three rounds. All timed work runs sequentially.
Seven ten-writer .NET 10 comparisons already had complete Server GC
and Caffeine data for the same binaries and commands. They cover fresh,
recent and shared loads and puts plus TTL puts without reads. Their
[original records](processes.csv) are marked `original` in the combined
export. Their .NET 8 results use the same JVM reference across runs.
The other 27 original workloads now have fresh JVM runs interleaved
with the Server GC measurements. Workstation GC remains a separate
[regression check](workstation.md).

## Reading the files

- The [matrix](server-matrix.csv) has one row per configuration. Prefix
  `10_` or `8_` denotes the runtime. `ref` is the published 0.7.0 and
  the other .NET value is the candidate. `changePct` compares medians.
  The low and high pair changes compare corresponding launch rounds.
  `jvmRatio` divides candidate elapsed time by Caffeine elapsed time.
  A value above one means the candidate took longer. Ranges are the
  minimum and maximum process medians. They provide no confidence bounds.
- In [process records](server-processes.csv), `07`, `c86` and `j`
  identify 0.7.0, 86e62d4 and Caffeine respectively. Raw SHA-256 values
  identify the local files. Wall, CPU and pause time are ns per unit.
  Allocation is managed bytes per unit, recorded independently from
  retained memory. Each metric has its own median. Empty means unavailable
  or inapplicable. JVM allocation counts cover different threads and
  are excluded.
- Scenario units are complete cycles. Their operation counts describe
  API calls within a cycle. A bulk cycle includes 16 keys. A nested
  batch covers all parents, including children. Count and hit times
  include cleanup. The hit comparison uses preboxed keys on both
  runtimes. The fan-in count is concurrent callers. Pending async
  callers need not occupy separate threads.
- Trace time is foreground ns/request, with one final drain outside
  timing. Compare hit rates and the resulting insert counts before time.
  The separate policy case cleans up after every request and reports
  hit rate only. Sync fan-in and weak-reference cleanup are contract
  checks. Automatic refresh and runtime refresh depend on scheduler
  timing. Removal listeners use different dispatch contracts. These
  cases carry no Caffeine speed ratio.
- To reproduce the [paired Server GC regression checks](server-self.csv),
  run the [self-comparison command](method.md#controls) with
  `DOTNET_gcServer=1`. It also compares two copies of the candidate to
  measure variation between processes. The service and endurance
  profiles run independently with their own runtime settings.

## Single-writer TTL over a cache lifetime

The [lifetime records](server-lifetime.csv) use the same disjoint keys,
timing boundaries and cache preparation as the [Workstation control](method.md#ttl-loads-over-the-lifetime-of-a-cache).
The standard stream resets the cache each round. This control separates
a new cache per window from a single continuous cache, and long-lived
keys from keys allocated by the caller. All four combinations load fresh
keys with one-hour TTL, statistics on and 65,536 entries. No key expires
in these windows. The last operation in each window is cleanup.

Use the [C# control](WindowControl.cs) and the streaming variant described
in the Workstation control. Build once for each of .NET 8 and 10 per
variant. Run both library images with `DOTNET_gcServer=1`. For these runs
the driver also aborts unless `System.Runtime.GCSettings.IsServerGC` is
true, and prints the runtime version to stderr before warming up.
The [Java control](WindowControl.java) uses the same Caffeine jar and
default executor as the main matrix.

```sh
jar=benchmarks/jvm/build/install/jvm-benchmarks/lib/caffeine-3.3.1.jar
javac -d "$out" -cp "$jar" docs/benchmarks/churn-0.8/WindowControl.java
java -cp "$out:$jar" WindowControl continuous streaming default
```

Use `fresh` or `continuous` as the first argument and `retained` or
`streaming` as the second. Use `default` for the main JVM comparison. A separate
`direct` control runs maintenance in the requesting thread to expose
the effects of dispatch. Keep it out of the main ratios. Each of the
72 processes validates every key's identity, loader count, misses,
evictions and final cache size.
Run six warmup and eight timed windows of 524,288 loads per process.
Each record gives the arithmetic mean across the eight timed windows
and total .NET collection counts. This includes pauses during those
windows only. Use medians over three processes per configuration.
CPU counts background threads within the interval. Process CPU can
exceed elapsed time even with a single caller.
Measure allocation within each key mode. The C# control sets an explicit
culture, which affects the managed bytes per load.
