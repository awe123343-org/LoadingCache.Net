# JVM comparison harnesses

One Kotlin module provides Caffeine and Guava comparisons independently of the
.NET build. `Main.kt` dispatches the first argument with `when` and forwards the
remaining arguments unchanged. Hit probes share coordination and reporting.
Their cache lookups are inlined into engine-specific worker loops.

The Gradle wrapper, version catalogue and dependency lockfile pin the build.
All harnesses target Azul Java 25. Kapt generates the JMH benchmark classes.
SDKMAN users can run `sdk env install`, then `sdk env`, from the repository root.

```sh
./gradlew :jvm-benchmarks:build :jvm-benchmarks:installDist
./gradlew :jvm-benchmarks:run --args='--help'
```

The distribution launcher is
`benchmarks/jvm/build/install/jvm-benchmarks/bin/jvm-benchmarks` (`.bat` on Windows).
Run these examples from the repository root:

```sh
./gradlew :jvm-benchmarks:run --args='caffeine-hit --capacity 1024 --residents 512 --pattern cycle --workers 4 --statistics on --warmups 1 --runs 2 --duration-ms 50'
./gradlew :jvm-benchmarks:run --args='guava-hit --capacity 1024 --residents 512 --pattern cycle --workers 4 --statistics on --warmups 1 --runs 2 --duration-ms 50'
./gradlew :jvm-benchmarks:run --args='caffeine-scenarios --scenario all --cycles 8 --capacity 64 --fan-in 4 --warmups 0 --runs 1 --statistics on'
./gradlew :jvm-benchmarks:run --args='caffeine-write baseline.CaffeineWriteDrainBenchmark.putBatchAndQuiesce -p workers=1 -p writesPerWorker=512 -p capacity=1024 -p statistics=off -p valueMode=same -wi 0 -i 1 -r 100ms -f 1'
```

These are execution checks, not performance evidence. Historical benchmark
archives retain their original Java source/build provenance. Kotlin and the shared
classpath require fresh measurements; do not relabel historical results.

Hit probes retain preboxed keys, persistent workers, checksum/count/statistics
checks and JSON output. As in the .NET HitProbe, `--expiration none|write|access|both`
selects one-hour fixed policies and defaults to `none`. The JSON reports the
loaded implementation version or distribution jar version alongside its hash.
Guava defaults to concurrency level 4. Use
`--concurrency-level 1` when testing full residency without segment imbalance.
Hit allocation counts cover dedicated reader threads only. Scenario allocation
counts cover the driver thread only. Neither is a whole-process allocation measure.

The `scaling` command emits CSV with one row per warmup or measured sample.
Run the installed launcher once per process and keep its exit status.

```sh
launcher=benchmarks/jvm/build/install/jvm-benchmarks/bin/jvm-benchmarks
"$launcher" scaling caffeine nested 4096 6 7 4 warm
"$launcher" scaling guava nested 4096 10 7 1 cold
"$launcher" scaling caffeine trace 1024 3 5 /tmp/keys.txt 2200
"$launcher" scaling guava trace 1024 3 5 /tmp/keys.txt 2200
"$launcher" scaling caffeine resident 4096 7 5 count 320
"$launcher" scaling guava resident 131072 7 5 observed 320
"$launcher" scaling caffeine stream-get 65536 4 5 10 262144
"$launcher" scaling guava stream-put 65536 4 5 1 262144
"$launcher" scaling caffeine stream-get 65536 4 5 10 131072 7
"$launcher" scaling caffeine-direct stream-get 65536 4 5 10 131072 7
"$launcher" scaling caffeine stream-put 65536 4 5 10 131072 7
"$launcher" scaling caffeine stream-put 65536 4 5 10 131072 0 eviction
"$launcher" scaling caffeine stream-get 65536 4 5 10 131072 7 shared
"$launcher" scaling caffeine stream-put 65536 20 9 1 1048576 7 weight-ttl
"$launcher" scaling caffeine stream-get 65536 20 9 10 1048576 7 weight-ttl shared
```

The first three numbers are the parent count or trace capacity, warmup
count and measured count. Nested runs take a fanout and child residency.
They use a synchronous bulk loader on the same cache and check the same
values, occupancy, counters and call counts as the [.NET scaling
probe](../../tools/LoadingCache.ScalingProbe/README.md) with statistics on.
Use `inclusiveNs` for a complete parent batch. Guava uses one segment here
so capacity can be fully occupied.

Stream runs take capacity, warmups, runs, worker count and total additions.
They use the default segmentation for Guava. The original stream fills a fresh cache
with twice its capacity of keys and checks full occupancy. Each worker then
visits a disjoint range of new keys exactly once. Use `inclusiveNs / operations`
for the drained cost. The [matching .NET workload](../../tools/LoadingCache.ScalingProbe/README.md#capacity-pressure-and-misses)
also checks loader calls, values and occupancy. These are custom probes.

An optional read count from 0 to 1,024 enables statistics and inserts
that many `getIfPresent` calls after every addition. It uses the same
per-worker recent-key sequence as the .NET probe. This form checks
request and eviction counts and appends `evictions` to the CSV. Divide
by `operations` including lookups. Compute the lookup hit ratio from
`hits / (hits + misses − backendCalls)` when lookups are present.
For this form, `caffeine-direct` is an additional inline-executor control.
Use `caffeine` for the ordinary asynchronous maintenance comparison.
On Caffeine, the optional mode after the read count selects `ttl`, `tti`,
`eviction`, `weight` or `weight-ttl` as in the .NET stream. The last mode
combines weight two per mapping with one-hour write expiration.
Append `shared` with or without a mode to share hot keys. This
fills to capacity and warms the first eighth of those keys for all workers.
Both drivers drain every 16 accesses during warmup to fit the read buffers.

Resident runs take the population, warmups, runs, operation and milliseconds
per window. They use manual caches with statistics off and preboxed keys.
`count` polls `estimatedSize()` or `size()`. The `observed` case adds one
count before every 256 lookups. The driver validates every lookup succeeds,
the full checksum, final population and final key/value pairs. Use
`inclusiveNs / operations` for both. Guava uses one segment here.

Trace runs take a text file with one decimal integer per line and a minimum
warmup in milliseconds. They remap keys in order of first appearance, reuse
the key and value objects, and insert on misses like [MemoryCacheProbe](../../tools/LoadingCache.MemoryCacheProbe/README.md).
Compare `foregroundNs` per request and the hit ratio. Each sample starts
empty, records statistics and validates values and capacity. Guava uses
its default segmentation in this case. The JVM's one final cleanup is
outside the foreground timing. Timing omits file input and key preparation.

Scenario reports include generated `ScenarioProbe*.class` hashes and the Caffeine
JAR hash. Record all distribution JAR hashes, JVM arguments, actual JDK and flags
with fresh measurements. `maintenanceBacklog` remains null for Caffeine because
it has no equivalent public counter. Write batches include worker coordination
and cleanup until quiescent, rather than only enqueue time.

See the [read methodology](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/benchmarks/caffeine-read-20260913/methodology.md)
and [scenario methodology](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/benchmarks/caffeine-comprehensive-20260913/methodology.md).
To update dependencies, edit `gradle/libs.versions.toml`, run
`./gradlew :jvm-benchmarks:build :jvm-benchmarks:installDist --write-locks`, and review
the lockfile diff. Formatting uses the existing ktfmt/ktlint hook.
