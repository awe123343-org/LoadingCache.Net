# Controls for the 0.7.0 measurements

The timed comparisons use public APIs on both sides. The
diagnostic patches instrument isolated copies. The main probes are
described [one level up](../README.md).

- **Exact** preloads twice the target count, drains, and times 262,144
  fresh puts at capacity 1,024, including the final drain. Every sample
  checks 262,144 evictions, 1,024 final mappings and either zero or
  262,144 synchronous listener calls. Keys have object identity and
  default hashes. Twenty warmups and eleven measured samples are fixed.
- **Timed** preloads 1,024 keys. It replaces the value at every key
  257 times under a one-hour TTL or TTI. Timing includes cleanup. The
  final pass verifies all values and zero evictions. Both runtimes use
  integer identity hashes here. The .NET column records managed
  allocation. Each Java row leaves that field empty.
- **Footprint** measures managed retention after capacity pressure on
  .NET 10 Workstation GC. It warms up with one instance, holds all
  caller-owned keys and values throughout and takes full-GC samples
  before construction, when empty, after churn, after clear and after
  releasing the disposed caches. Each instance must account for every
  eviction and synchronous callback. The same key objects are used
  across caches. Process-wide heap differences include runtime noise.
- **RemovalPressure** starts with 128 resident keys. Each writer replaces
  values and counts asynchronous callbacks. It checks every payload and
  accounts for each replacement through delivery or a full queue. The
  optional final argument synchronizes writers and waits for all
  notifications after each burst. See the [results](../notifications.md).
- **NotificationHandoff** holds the delivery monitor while the worker
  attempts a transfer. Use `transfer` for the 0.6.0 and guarded DLLs,
  and `exchange` for the current build. It depends on the lock names
  of these builds. The [nine checks](../listener/handoff.csv) used one
  driver per target framework, swapping only the library.

Run in Bash from the repository root after a Release build and
`./gradlew :jvm-benchmarks:installDist`. Point `frozen` at the core DLL
for the version under test. Keep the drivers unchanged across versions.

```bash
set -euo pipefail
controls="$PWD/docs/benchmarks/foundation-0.7/controls"
frozen="$PWD/src/LoadingCache/bin/Release/net8.0/LoadingCache.dll"
libs="$PWD/benchmarks/jvm/build/install/jvm-benchmarks/lib/*"
work=$(mktemp -d)
for probe in Exact Timed Footprint OrderedTrace RemovalPressure NotificationHandoff; do
    mkdir "$work/$probe"
    cp "$controls/$probe.cs" "$work/$probe/"
    printf '%s\n' '<Project Sdk="Microsoft.NET.Sdk">
      <PropertyGroup>
        <TargetFramework>net10.0</TargetFramework>
        <OutputType>Exe</OutputType>
        <ImplicitUsings>enable</ImplicitUsings>
        <Nullable>enable</Nullable>
        <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
      </PropertyGroup>
      <ItemGroup>
        <Reference Include="LoadingCache" HintPath="$(FrozenCache)" />
      </ItemGroup>
    </Project>' > "$work/$probe/$probe.csproj"
    dotnet build "$work/$probe" -c Release -p:FrozenCache="$frozen"
    if [[ -f "$controls/$probe.java" ]]; then
        javac -cp "$libs" -d "$work" "$controls/$probe.java"
    fi
done
dotnet "$work/NotificationHandoff/bin/Release/net10.0/NotificationHandoff.dll" "${handoff_mode:-exchange}"
pressure="$work/RemovalPressure/bin/Release/net10.0/RemovalPressure.dll"
for capacity in 32 1024; do
    for writers in 1 10; do
        DOTNET_gcServer=0 dotnet "$pressure" "$capacity" "$writers" 262140 11 0
    done
done
DOTNET_gcServer=0 dotnet "$pressure" 32 1 65536 11 32
for listener in on off; do
    DOTNET_gcServer=0 dotnet "$work/Exact/bin/Release/net10.0/Exact.dll" "$listener"
    java -cp "$work:$libs" Exact "$listener" jvm
    java -cp "$work:$libs" Exact "$listener" direct
done
for expiry in ttl tti; do
    DOTNET_gcServer=0 dotnet "$work/Timed/bin/Release/net10.0/Timed.dll" "$expiry" 20 11
    java -cp "$work:$libs" Timed "$expiry" 20 11
done
for capacity in 16 64 1024 65536; do
    for workers in 1 10; do
        if (( capacity < 1024 && workers > 1 )); then continue; fi
        DOTNET_gcServer=0 dotnet "$work/Footprint/bin/Release/net10.0/Footprint.dll" "$capacity" "$workers"
    done
done
```

The example runs each process once. The comparison rotates the order
across three independent processes and uses per-process medians.

## Shared trace inputs

From the repository root, use
`uv run --no-project python docs/benchmarks/foundation-0.7/controls/traces.py "$work/traces"`.
The script exports the inputs from
[`MemoryCacheProbe.CreateTrace`](../../../../tools/LoadingCache.MemoryCacheProbe/Program.cs)
with seed 419, 524,288 requests and capacity 1,024. Pass the same
newline-delimited file to both engines. The script prints its hash.

Use `--large` and a new output directory for the policy experiments at
capacity 65,536 with 1,048,576 requests. They repeat the five patterns
at the larger size and include three more traffic changes.

- `switch` moves among twelve disjoint hot sets every 65,536 requests.
  Every eighth request is unique.
- `promote` visits a set of 49,152 keys, switches to a disjoint set of
  the same size at request 393,216 and returns at request 786,432.
- `bursts` interleaves a stable set of 8,192, a band of 32,768 that
  moves by 4,096 every 8,192 requests, and unique insertions.

### Ordered replay

`OrderedTrace` takes the large inputs and inspects internal window
limits. The run has no timer. Both drivers assign integer ids by first
appearance. A block contains 65,536 requests. Compare checksum, hits,
sampled occupancy and the final window limit for corresponding blocks.
The `entries` column sums the 256 samples in a block. Round 1 warms up
each mode. The default run leaves maintenance to the library, the Java
direct run uses the caller as executor, and strict mode performs cleanup
after each request on that same thread.
The stderr records give mode, round, total hits and one engine-specific
counter. Caffeine reports consumed read-buffer events after cleanup.
LoadingCache reports dropped offers. Neither counter includes hits
before the engine starts recording access events.

```bash
uv run --no-project python "$controls/traces.py" "$work/large" --large
for input in switch promote bursts; do
    keys="$work/large/$input.txt"
    DOTNET_gcServer=0 dotnet "$work/OrderedTrace/bin/Release/net10.0/OrderedTrace.dll" "$keys" > "$work/dotnet-$input.csv" 2> "$work/dotnet-$input.log"
    java -cp "$work:$libs" com.github.benmanes.caffeine.cache.OrderedTrace "$keys" > "$work/java-$input.csv" 2> "$work/java-$input.log"
done
```

### Turnover control

Use the same .NET 10 driver for each revision. It maps input keys to
first-occurrence ids, uses a lazy sketch and replays every hit once the
sketch is ready. Each pass checks node identity, evictions and the
capacity bound. This isolates the policy from scheduling and GC. Keep
the [ordered replay](#ordered-replay) for cross-runtime comparisons.

```bash
set -euo pipefail
controls="$PWD/docs/benchmarks/foundation-0.7/controls"
work=$(mktemp -d)
uv run --no-project python "$controls/traces.py" "$work/inputs/broad" --large
uv run --no-project python "$controls/turnover.py" "$work/inputs"
for name in v06 current; do
    dst="$work/$name"
    mkdir "$dst"
    cp "$controls/Turnover.cs" "$dst"
    if [[ $name == v06 ]]; then
        git archive v0.6.0 src/LoadingCache/Policy | tar xf - -C "$dst" --strip-components=3
    else
        cp src/LoadingCache/Policy/*.cs "$dst"
    fi
    printf '%s\n' '<Project Sdk="Microsoft.NET.Sdk">
      <PropertyGroup>
        <OutputType>Exe</OutputType>
        <TargetFramework>net10.0</TargetFramework>
        <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
        <ImplicitUsings>enable</ImplicitUsings>
        <Nullable>enable</Nullable>
      </PropertyGroup>
    </Project>' > "$dst/Turnover.csproj"
    dotnet build "$dst" -c Release --source "$dst"
    for src in "$work"/inputs/*; do
        group=${src##*/}
        limit=${group#*-}
        limit=${limit%%-*}
        [[ $group != broad ]] || limit=65536
        DOTNET_gcServer=0 dotnet "$dst/bin/Release/net10.0/Turnover.dll" \
            "$src" "$limit" 5 > "$dst/$group.csv"
    done
done
```

The inputs comprise 8 large traces, 63 initial and follow-up trials,
27 mixed traces and 32 longer stress cases. Match group, case, limit
and seed, checking equal request counts, checksums and final counts.
For each revision divide the median hit count by the request count.
The tables for the [first turnover build](../turnover.csv) and the
[guarded build](../guarded.csv) subtract these percentages and also
report the range of the five paired differences. The input hashes
are SHA-256 of the original newline-delimited files. To reproduce
the first turnover build, apply [this delta](turnover-only.patch)
to a disposable copy of the current source tree before copying the
three policy sources. It touches only the one-slot decision.

### Independent uniform inputs

Use the same compiled drivers. Create a separate input directory and
run two policy seeds per file. The five input seeds start at 1,204,331.
For each seed draw with replacement from key ranges of 8, 4, 2 and
4/3 times the capacity, rounded down. Run 64 blocks of 8,192 or 16
blocks of 65,536 requests. File prefixes give the nominal resident
share in twenty-fourths. The driver's `distance` is the sum of absolute
changes in the window limit measured after every request, starting
from the initial limit. This counts changes to the split. It cannot
measure CPU time or distinguish individual queue transfers.

```bash
uv run --no-project python "$controls/turnover.py" "$work/random" --uniform-only
for name in v06 current; do
    for n in 8192 65536; do
        DOTNET_gcServer=0 dotnet "$work/$name/bin/Release/net10.0/Turnover.dll" \
            "$work/random/uniform-$n" "$n" 2 > "$work/$name/random-$n.csv"
    done
done
```

In the [paired records](../random-window.csv) `release` is v0.6.0,
`turnover` uses the delta above and `guarded` uses the current source.
The diagnostic `flat` changes the right hand side of the squared rate
comparison to `1`. The other rules stay the same.

## CPU, occupancy and policy coverage

Apply [the audit patch](replay-audit.patch) in a disposable copy of
the measured source tree. It adds probes to the .NET and JVM stream
drivers. The JVM helper uses internal types from Caffeine 3.3.1.
From the root of that copy run the following commands.

```bash
git apply docs/benchmarks/foundation-0.7/controls/replay-audit.patch
dotnet build tools/LoadingCache.ScalingProbe -c Release -f net10.0
./gradlew :jvm-benchmarks:installDist
probe=tools/LoadingCache.ScalingProbe/bin/Release/net10.0/LoadingCache.ScalingProbe.dll
jvm=benchmarks/jvm/build/install/jvm-benchmarks/bin/jvm-benchmarks
for gc in 0 1; do
    DOTNET_gcServer=$gc dotnet "$probe" stream-get 65536 8 7 1 524288 0
    for workers in 1 10; do
        DOTNET_gcServer=$gc dotnet "$probe" stream-put 65536 8 7 "$workers" 524288 7 shared
    done
done
for executor in caffeine caffeine-direct; do
    "$jvm" scaling "$executor" stream-get 65536 20 7 1 524288 0
    for workers in 1 10; do
        "$jvm" scaling "$executor" stream-put 65536 20 7 "$workers" 524288 7 shared
    done
done
```

The example shows one process per arm. Rotate arms across three
processes. Join the per-round `Audit` records from stderr to stdout in
order, including warmups. Each line reports process CPU nanoseconds,
occupancy sample count, sum, peak and policy reads. Discard warmups
from both streams together. Check 524,288 evictions on every round,
the complete checksum, all shared hits and the expected loader count.
Divide CPU and inclusive elapsed time by 524,288 or 4,194,304 operations.
Use the median of each process's seven samples and retain the largest
observed count separately. The [report](../diagnostics.md#cpu-occupancy-and-policy-coverage)
explains the coverage estimate for this driver.

For the feature comparison use the same patched executables and
process counts. In both `stream-put` loops replace `7 shared` with
`0`, `0 eviction` and `0 ttl` in turn. A zero requests statistics with
no lookups. Keep both worker counts. All three cases have the same
eviction count. The listener variant also checks one synchronous
callback per eviction.

## Actual observation counts

Use a disposable copy of the protected-observation build without the
CPU patch. This control instruments the policy directly and checks
the count after draining. It is specific to a shared working set that
is already resident. A recent-key stream can count reads directly at
admission and would need a different counter. The build has exactly
one live policy owner. The extra totals never enter the main engine.

```bash
git apply docs/benchmarks/foundation-0.7/controls/observation-audit.patch
dotnet build tools/LoadingCache.ScalingProbe -c Release -f net10.0
probe=tools/LoadingCache.ScalingProbe/bin/Release/net10.0/LoadingCache.ScalingProbe.dll
for gc in 0 1; do
    for workers in 1 10; do
        DOTNET_gcServer=$gc dotnet "$probe" stream-put 65536 2 5 "$workers" 524288 7 shared
    done
done
```

Each stderr `Coverage` row contains hits, drops, applied hits, calls to
the policy and maintenance backlog. Keep both warmups in the
[raw count table](../coverage.csv). Ignore the timing of these builds.

## Journal pressure

Apply each diagnostic separately in a disposable checkout of the
turnover build. Neither changes the production benchmark.

- [Concurrent prefill](concurrent-prefill.patch) starts ten publishers
  behind a barrier, joins them, cleans up and checks that writes actually
  reached the journals. Time the following **one** writer with
  `stream-put 65536 6 6 1 524288 7 shared` or the matching `stream-get`.
  Run with both collectors.
- [Capture intervals](pressure.patch) samples a full journal just
  before the writer releases its stripe. Under the gate, look up the
  first completed capture scan at or after that sample. One cache
  per round. This instrument has room for 65,536 scans per round.
  Apply it to the four ten-writer streams below.

```bash
git apply docs/benchmarks/foundation-0.7/controls/pressure.patch
dotnet build tools/LoadingCache.ScalingProbe -c Release -f net10.0
probe=tools/LoadingCache.ScalingProbe/bin/Release/net10.0/LoadingCache.ScalingProbe.dll
for gc in 0 1; do
    for stream in "put 7 shared" "get 7 shared" "put 7" "put 0"; do
        read -r job reads feature <<< "$stream"
        name="$out/pressure-$gc-$job-$reads-$feature"
        DOTNET_gcServer=$gc dotnet "$probe" "stream-$job" 65536 6 6 10 1048576 "$reads" ${feature:+"$feature"} > "$name.json" 2> "$name.log"
    done
done
```

Sum counts and ticks across the last six rounds. Each `Wake` line
reports captures, ticks from first capture to acquisition, waits across
multiple scans, waits across any scan and those still full after a scan.
`Pressure` gives ticks per second, total and still-full waits, total and
still-full ticks, time after the most recent capture for relieved writers,
then coordinator calls, continuations and additional cleanup ticks.
`Batch` gives origin, attempts, nonempty passes, changes, then ticks
in capture, initial read replay, write replay, finish and retirement.
Origins 0–4 are assisting writers, blocked writers, maintenance,
timer and other callers. Sum each phase over origins and divide by
the number of changes. Cold inline writes have no journal cost.
See [intervals](../pressure.csv) and [interpretation](../diagnostics.md#waiting-for-journal-capacity).
