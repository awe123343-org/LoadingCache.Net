# Reproducing the runtime comparison

Use Release builds and an idle host. Run one process at a time, rotate the
order of the engines, and reverse the workload order on alternate passes.
The [coverage notes](README.md#coverage) identify unchanged control processes
carried over from the first run. Take the median of the retained rounds within each process, then the median
of the process medians. The reports keep the individual process medians.
Fractions of requests served and bytes retained have separate denominators.

## Standalone drivers

Set `previous` and `current` to absolute paths to the 0.9.1 and candidate
`LoadingCache.dll`. Compile once against the older public surface in a
fresh directory under `artifacts`. Use the same binaries for both arms.
From the repository root, with JDK 25 on the path, run the following in Bash.

```bash
d=docs/benchmarks/runtime-0.9.2
w=docs/benchmarks/weighted-0.9
r=docs/benchmarks/reuse-0.9.1
mkdir -p artifacts
o=$(mktemp -d "$PWD/artifacts/runtime-probes.XXXXXXXX")
cp "$previous" "$o/LoadingCache.dll"
for source in "$d"/*.cs "$w"/{ResidentExpiry,WriterControl}.cs "$r/PublicShift.cs"
do
  probe=$(basename "$source" .cs)
  mkdir -p "$o/$probe"
  cp "$source" "$o/$probe/Program.cs"
  printf '%s\n' '<Project Sdk="Microsoft.NET.Sdk">
    <PropertyGroup>
      <OutputType>Exe</OutputType><TargetFrameworks>net8.0;net10.0</TargetFrameworks>
      <TargetFramework /><IsPackable>false</IsPackable>
    </PropertyGroup>
    <ItemGroup><Reference Include="LoadingCache"><HintPath>../LoadingCache.dll</HintPath></Reference></ItemGroup>
  </Project>' > "$o/$probe/$probe.csproj"
  dotnet build "$o/$probe" -c Release
done
./gradlew :jvm-benchmarks:installDist
jar=benchmarks/jvm/build/install/jvm-benchmarks/lib/caffeine-3.3.1.jar
javac -cp "$jar" -d "$o" "$d"/*.java "$w/ResidentExpiry.java" "$r/PublicShift.java"
export DOTNET_gcServer=1
run_probe() {
  local program=$1 assembly=$2
  local dir="$o/$1/bin/Release/net10.0"
  shift 2
  cp "$assembly" "$dir/LoadingCache.dll"
  dotnet "$dir/$program.dll" "$@"
}

run_probe LoadPhases "$previous" instant 12 262144 8192 weighted ttl
run_probe LoadPhases "$current" instant 12 262144 8192 weighted ttl
java -cp "$o:$jar" LoadPhases instant 20 262144 8192 weighted ttl
run_probe WriterControl "$previous" 10 weight-ttl "$o/old"
run_probe WriterControl "$current" 10 weight-ttl "$o/new"
java -cp "$o:$jar" WriterControl 10 weight-ttl "$o/jvm" default

for lib in "$previous" "$current"
do
  run_probe GrowthStress "$lib" 262144 10 10
  run_probe HerdBurst "$lib" 8192 10 10 64 token ttl
  run_probe FanBurst "$lib" 65536 14 8 4 4 pool distinct
  run_probe RequestFanout "$lib" 4096 40 distinct same
  run_probe ResetFill "$lib" 262144 10 plain weight ttl
done
```

Default Caffeine uses its own executor configuration. `direct` runs tasks
on the submitting thread and is a separate control. Use the JVM defaults
except for `LiveBytes`. Run secondary controls on .NET 8 Server GC and
.NET 10 Workstation GC (`DOTNET_gcServer=0`) in separate processes.

## Accounting

- [Scaling and feature cases](../weighted-0.9/method.md#scaling-and-feature-cases)
  use the repository tools. Set capacity to 65,536 for streams, 1,048,576
  additions, 8 warmups on .NET or 20 on Java, then 9 samples. Include
  cleanup and eviction callbacks. A mixed operation is one addition or one
  lookup, with seven lookups per addition. For scenarios use capacity
  1,024, seed 419, fan-in 4, statistics on, 20 warmups and 15 samples.
  The unit is a **cycle**. Run 1,000,000 cycles for size and weight churn,
  weight replacement, mixed, TTL, TTI, eviction listener and lookup cases,
  20,000 for expiry cleanup, 4,096 for runtime maximum and 100,000 otherwise.
- [LoadPhases](LoadPhases.cs) takes mode, rounds, key count, capacity and
  optional flags. Keep the last seven rounds. `ready` returns a prebuilt
  task, `instant` creates one inside the loader, `pending` resolves a gate
  after registration and `fan` registers eight callers before resolution.
  Count time and allocation **per key**, including all joins and final
  delivery. Hit cases count lookups. `instantC`, `request` and `fanC` use
  a cancellable token without cancelling it. [Java](LoadPhases.java)
  copies pending futures for `request` and `fanC`. It has no matching token.
  For the main comparison use capacity 8,192 and 262,144 keys over
  12 .NET or 20 Java rounds. For hits use 1,048,576 lookups. Use 10 .NET
  or 15 Java rounds of 131,072 for the listener, ambient, pool, larger
  capacity (65,536) and secondary runtime controls. Cap pool trials at
  32,768 keys. The `n` column for this probe gives the capacity.
- [WriterControl](../weighted-0.9/WriterControl.cs) measures individual
  fresh loads during continuous replacement. Keep rounds 6 through 13
  of each 14-round process. Pool the slowest 8,192 ticks per round, in
  native byte order, using the tick frequency on stderr. Compute each
  percentile against **all** 524,288 loads per retained round. Require the
  selected rank to be at least the largest per-round tail cutoff and all
  cutoffs below 10 µs. This also covers the counts above 10 and 100 µs.
  Reconcile the count above 1 ms with the full set of calls in every window.
  Report the median of the per-window p99 values separately. Average CPU
  time and allocations over all retained loads. Sum pressure events and
  process-wide monitor contentions over those windows.
- [GrowthStress](GrowthStress.cs) fills an empty weighted cache and checks
  one existing mapping per 32 inserts. The workload name gives workers
  and entries, in that order. Run ten .NET or fourteen Java rounds and
  keep six.
- [HerdBurst](HerdBurst.cs) measures
  joining pending keys with loader completion outside the timed interval.
  Compare `free` waits across runtimes. For .NET also run one cancellation
  source per worker (`token`), one for all workers (`shared`) and one per
  join (`distinct`). With cancellation use 8,192 joins per worker at four
  or ten workers, or 32,768 at one. For `free` use four times as many.
  Include a single pending key without expiry and 64 pending keys with
  TTL for each ten-worker cancellation pattern. Create sources before
  starting the timer. Include registration in elapsed time and allocation.
  Time delivery, including unregistration, separately. Keep the last six
  of ten .NET or fourteen JVM rounds in each of three processes.
  For total elapsed time, multiply the cost per join by the number of
  joins, convert to ms and add delivery time **in the same window**.
  Take the median per process, then the median across processes.
  The workload name gives workers, pending keys, cancellation pattern
  and expiry. Java covers `free` only.
- [ResetFill](ResetFill.cs) times `Clear` per entry and counts bytes per
  call. Run ten .NET or twelve Java rounds and keep six.
- [FanBurst](FanBurst.cs) measures groups of concurrent keys with multiple
  callers each. Run fourteen rounds of 65,536 keys and keep eight. The
  workload name gives workers, keys per batch and callers per key.
  The suffix `p` queues backend continuations. Each worker uses one
  cancellation source by default. With `d` it uses one per caller
  position across keys. The elapsed time per key includes registration.
  The percentile clock starts just before the backend completes and
  stops after the worker has observed every result for that key.
  For growth, joins and fan-out, report medians of window percentiles.
- [RequestFanout](RequestFanout.cs) starts an unrelated
  writer at the first continuation post and separates its wake-up, write
  and the overall delivery. Keep the last 30 of 40 trials per process.
- [ResidentExpiry](../weighted-0.9/ResidentExpiry.cs) sweeps 65,536 live
  entries in 17 .NET or 29 JVM rounds. Keep 11. The default clock advances
  one second per sweep and tests expiration at the final deadline.
  `read-2s` advances two seconds to force all ten-second renewals.
  `read-edit` alternates twenty and ten seconds on each sweep.
  Append `system` to use each runtime's monotonic clock with the original
  modes or `read-edit`. For each key, the earliest valid deadline is
  the start of the last sweep plus the requested duration. Report how
  many deadlines fall before it and the largest shortfall in µs. These
  are lower bounds. Only Caffeine's `read system` case allows a positive
  shortfall, limited to one second. Both forced controls require zero.
  [Renewals](Renewals.cs)
  uses `65536 1048576 12 plain,ttl,tti,combined write,both,read` on
  .NET and 18 rounds on Java. Keep eight.
- [LiveBytes](LiveBytes.cs) measures heap deltas after full collections,
  with keys, payloads and gates created before the baseline. Pass
  `65536 5 plain weight-ttl var completed pending wait wait8` for example.
  `wait8` adds seven callers sharing one token to a non-cancellable first
  request. Run `262144 6 reduce plain ttl weight-ttl var sparse-ttl` for
  a 32-fold reduction in the limit. Sparse mode invalidates down to the
  target first. Discard two rounds. For Java use
  `-XX:+UseG1GC -XX:G1HeapRegionSize=4m -Xms384m -Xmx2g` to stabilise
  heap deltas. Live heap, allocated bytes and OS resident memory measure
  different things. Small deltas can include unrelated runtime activity.

## Repeated deadline reductions

After the primary matrix, apply these patches in order to temporary
copies of [ResidentExpiry.cs](../weighted-0.9/ResidentExpiry.cs) and
[ResidentExpiry.java](../weighted-0.9/ResidentExpiry.java). The first
driver keeps one worker. The second partitions the same keys among ten
workers, with one barrier before each sweep. Both reduce 128 seconds by
four seconds on each of 16 sweeps. A final check covers every value and
its 64-second deadline. The controlled clock also checks expiration.

```bash
mkdir "$o/shorten"
cp "$w"/ResidentExpiry.{cs,java} "$o/shorten/"
for step in shorter workers
do
  git -C "$o/shorten" apply --no-index --unidiff-zero -p0 \
    "$PWD/$d/ResidentExpiry-$step.patch"
  cp "$o/shorten/ResidentExpiry.cs" "$o/ResidentExpiry/Program.cs"
  dotnet build "$o/ResidentExpiry" -c Release
  javac -cp "$jar" -d "$o" "$o/shorten/ResidentExpiry.java"
  for mode in read-edit edit explicit set
  do
    for lib in "$previous" "$current"
    do
      run_probe ResidentExpiry "$lib" 65536 "$mode" 10 system
      run_probe ResidentExpiry "$lib" 65536 "$mode" 6
    done
    java -cp "$o:$jar" ResidentExpiry 65536 "$mode" 10 system
    java -cp "$o:$jar" ResidentExpiry 65536 "$mode" 6
  done
done
```

Keep the second half of the rounds. Interleave three processes per
engine for system time and one for the controlled clock. To charge
the engine for early checks, also run [ExpiryLifetime](ExpiryLifetime.cs)
on the .NET assemblies. Set `prior` to the assembly from `68b472b`.

```bash
for mode in set put
do
  for lib in "$previous" "$prior" "$current"
  do
    run_probe ExpiryLifetime "$lib" 65536 "$mode" 9
  done
done
```

Run three processes and keep the last five rounds in each. In the
`-4` case the fourth pass extends the deadline to 160 seconds. A burst
pays for editing all keys, flushing writes, draining one millisecond
before expiry and draining to empty at the exact deadline. Validate
every key between drains outside the timer. Divide total time by
residents, and edit time and allocations by edits. Repeat on .NET 8
with one process of seven rounds per released baseline and candidate.

## End-to-end fan-out

For the [extended comparison](release.md#fan-out-latency), set
`before` to the core built from `eb5461a`, before the remaining runtime
changes. Apply the [timing patch](FanBurst-detail.patch) to
the scratch copy **after** collecting the primary matrix.

```bash
patch -d "$o/FanBurst" -p0 < "$d/FanBurst-detail.patch"
dotnet build "$o/FanBurst" -c Release
for lib in "$previous" "$before" "$current"
do
  run_probe FanBurst "$lib" 65536 24 8 8 8 pool distinct order
done
```

Repeat with the parameters in [each workload name](release/e2e-summary.csv).
Use all six orders of the three binaries. Reverse case order on alternate
passes. For .NET 8 replace `net10.0` with `net8.0` in `run_probe`.
`shuffle` permutes the keys once per process using seed 1087.

Standard error records an `S` row per round. After the round number, each
of four intervals reports p50, p99, p99.9 and p99.99 in µs and the number
over 1 ms. The last field counts journal pressure. For each key measure
setup through the last task conversion, backend release through the last
observed result, and the full interval from the first request through that
result. The fourth interval spans the batch. The worker awaits keys in
reverse order, so it observes the first key last. These clocks include
time spent serving or observing other keys.

Keep the last ten rounds per process. Take medians within and then across
processes. Sum event counts over retained rounds. Percentiles describe
typical windows. For the absolute frequency of long waits, divide the
total over 1 ms by the number of keys or batches, as appropriate.

## Additional writer distributions

For [put tails](release/put-summary.csv), use `before` from the
fan-out section. Keep the same clocks, cleanup and accounting as
WriterControl. Collect the one-writer `weight-ttl` **load** first,
before applying the [put-only change](WriterControl-put.patch)
to the two driver copies.

```bash
cp "$d/WriterControl.java" "$o/"
patch -d "$o" -p0 < "$d/WriterControl-put.patch"
dotnet build "$o/WriterControl" -c Release
javac -cp "$jar" -d "$o" "$o/WriterControl.java"
run_probe WriterControl "$previous" 10 weight-ttl "$o/old-put"
run_probe WriterControl "$before" 10 weight-ttl "$o/before-put"
run_probe WriterControl "$current" 10 weight-ttl "$o/new-put"
java -cp "$o:$jar" WriterControl 10 weight-ttl "$o/java-put" default
```

Repeat for `plain`, `listener` and `weight` with ten writers.
Use unique file prefixes per run. Number the arms 0 to 3 as above.
Run each case in orders 0123, 3210, 2301 and 1032. The recorded run
used separate load and put driver directories and reversed the five
case order on alternate passes. Use the same tail rules as for loads.
Each arm contributes 16,777,216 calls per case. The [process table](release/put-control.csv)
includes the hash of each CSV and a digest of the eight retained
tail hashes concatenated as lowercase hex in round order.

## Scheduled writes

Use the stand-alone builds of [PacedWriters.cs](PacedWriters.cs)
and [PacedWriters.java](PacedWriters.java). Set the .NET driver to
Server GC. Leave Caffeine on its default executor.

```bash
for rate in 1000000 3000000
do
  for op in idle put load
  do
    run_probe PacedWriters "$current" "$rate" "$op"
    if [ "$op" != idle ]; then
      run_probe PacedWriters "$previous" "$rate" "$op"
    fi
    java -cp "$o:$jar" PacedWriters "$rate" "$op"
  done
done
```

One coordinator signals a worker every 64 scheduled requests.
The ten queues receive bursts in round-robin order. All 64 requests
in a burst keep their original arrival time even if the coordinator
or a previous burst on that lane is late. Dispatch measures the
coordinator lag at the signal, once per burst. Queue covers the
time from scheduled arrival through key allocation to call start.
Total includes queue and call time. Only means can be added.
The idle control keeps signalling and recording times with no
cache operation. Both runtimes create an identity key per request.
The JIT can optimize away unused objects in the idle control.

Start with 65,536 residents of weight two and a 20-minute TTL.
Keep the cache across 12 windows of 327,680 scheduled requests.
After joining the workers in each window, stop timing and check
loads, evictions, size and weight after cleanup. Drop four warmups.
Use the element at index `floor((n - 1) × p)` of the sorted latencies
for each percentile p. Report the median across windows, then across
four processes. Sum threshold counts over all retained windows,
including those with GC pauses.

For each rate and operation, rotate the three engines and a second
copy of the candidate so each takes each position once. Starting with
reference, candidate, Caffeine, duplicate in positions 0 through 3,
the four orders are 0123, 3210, 2301 and 1032. Reverse each order
for loads. Alternate the order of workloads between repetitions.
Idle only needs one .NET and one Java process per rate and repetition.
The driver times the cache and its callers together. It does not
model request parsing, a network or a downstream service.

For the [pooled percentiles](release/arrival-tails.csv), pass a
different unused file name as the last argument to each process,
for example `"$o/current-load-3-$i.bin"` with `i` from 0 through 3.
Both drivers create the file after the last timed round. Combine
only processes for the same engine, workload, rate and build.

```bash
uv run --no-project python "$d/pool-arrivals.py" "$o"/current-load-3-{0..3}.bin
```

The first little-endian signed 64-bit integer is ticks per second.
Each retained window contributes the largest sorted tick counts
in dispatch, call, queue and total order. For a phase with n samples
per window we keep `1 + ceil(32 × n / 1000)` per window. Even if one
window contained the whole slowest 0.1% of the 32 windows, it would
include the boundary. Pool the retained samples and index from the
slow end using the **full** sample count. This gives exact p99.9 and
p99.99 for all 10,485,760 requests or 163,840 dispatches. The pooled
totals include long stalls that can disappear from a median window.

## Workload checks

Use [WeightedReplay](../weighted-0.9/WeightedReplay.cs) with the
[large inputs](../weighted-0.9/method.md#isolated-probes), 17 rounds
on .NET and 29 on Java, keeping nine. For resident hits use the
[0.9.1 setup](../reuse-0.9.1/README.md) with four warmups and five
160 ms samples.

For admission, run [PublicShift](../reuse-0.9.1/PublicShift.cs) in `cost`
mode. Include the sustained inputs from 0.9.1 to revisit the reported
miss increase on the mixed loop. Use 21, 11 and 7 seeds of the form
`31253 + 1427i` starting at i = 0 for sizes 1,024, 8,192 and 32,768
respectively. Add the seven short-trace seeds below at each size and
run in ascending order. Export the same inputs for Java. For size 8,192

```bash
seeds=(913 2381 15077 23993 30851)
for ((i=0; i<11; ++i)); do seeds+=("$((31253 + 1427*i))"); done
seeds+=(48121 70373)
run_probe PublicShift "$current" cost 8192 "${seeds[@]}"
run_probe PublicShift "$current" cost export "$o/inputs" 8192 "${seeds[@]}"
java -cp "$o:$jar" PublicShift "$o/inputs" default
```

Report the mean request hit percentage and the mean fraction of requested
weight served from cache over seeds, with paired differences in percentage
points. For continuity with 0.9.1 also report the median hit percentage
on just the original sustained seeds. Check loaded minus evicted weight
against the final cache contents.
Sample outstanding weight every 1,024 requests after the cold block. This
includes pending eviction accounting, so report it separately from settled
weight. The [resident HTTP budget](../../v1-service-profile.md) and
[origin-backed traffic](traffic.md) have independent controls.
