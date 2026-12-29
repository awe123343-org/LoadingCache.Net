# Reproducing the 0.9 candidate comparison

[Results](README.md) · [Experiments](controls.md) · [Process medians](time.csv) · [Sensitivity checks](comparisons.csv)

## Inputs

The host was a ten-core M1 Pro with 16 GiB RAM on macOS 27.3 ARM64.
Use the repository SDK (11.0.101), Release builds, .NET 10.0.16 with
`DOTNET_gcServer=1`, and Zulu 25.0.5.1 with Caffeine 3.3.1 and the
default executor. There were no heap, processor count, JIT or JVM flag
overrides. The secondary runs used .NET 8.0.34 Server and .NET 10.0.16
Workstation. The library targets .NET 8 throughout.

| Measured input                    | SHA-256                                                            |
| --------------------------------- | ------------------------------------------------------------------ |
| 0.7.0 core                        | `128f5a1a753bcde0a82f911eec34ec5c3b540fbfcbbbef09790b7eed30863ddd` |
| 0.8.0 core                        | `7e3e2a44f2340dd075309cc70b86572ae063afa58a58760d2ccb620e1308b47d` |
| Intermediate M                    | `c8ee7043f58631999f817aa87fae9b34d05279be444538b21f0039d08956ee89` |
| Before protected replacement (Z9) | `9b87710acffbb089e5b25730ec1150012e9c7334319c663e42858d02237231c4` |
| Candidate RC9                     | `829ba9c3685fc0423aa874da514e0df05d4159dac7355a68603e5bb714d59510` |
| Caffeine jar                      | `1f916d052a3f8c0c10951f343f043f176ff2d3c2f9e380e15f0be673c5e67c48` |

RC9 was built in an isolated source copy based on
[7ff43ef](https://github.com/awe123343-org/LoadingCache.Net/commit/7ff43ef74909439bfabc7b99ca1dfb8e74957333).
The earlier builds were based on
[18f13ee](https://github.com/awe123343-org/LoadingCache.Net/commit/18f13ee6781510b8a3a990411aba28fba53deb99).
For each target, compile each driver once against the common API and
swap only `LoadingCache.dll` in separate copies of the output. These
runs used the 0.7 reference. Assembly digests identify the measured
binaries and can differ on a rebuild.

## Sampling

Run one process at a time. Reverse case traversal between runs and
rotate engine order for paired checks. Take the median within a process
after warmup, then the median of the process medians. Space-separated
`Runs` columns give individual process medians in repetition order.
Compare unrounded medians. Negative
time changes are faster, positive hit changes are better. The ratio is
candidate time divided by Caffeine time. Empty fields mean unavailable
or inapplicable. Statistics were on except in the heap probe.

The [timing table](time.csv) uses three fresh processes per engine on
.NET 10 Server and two per secondary runtime. The first 30 stream and
scenario references come from this host's new 0.8 versus Caffeine run.
The remaining eleven references were interleaved with the intermediate
build. Replay the final candidate separately with the identical probes,
inputs and repetition counts. Verify probe and input hashes. The final
comparison reuses the original references. Time drift remains possible.
[Paired checks](pairs.csv) repeat six full cases with 0.8 and RC9 in
both orders. The locality rows in that file compare two intermediate
builds with shorter streams. The `before` columns in [time](time.csv)
and [quality](quality.csv) retain the Z9 results from before protected
replacement. They used the same protocols in an earlier run.

The non-interleaved comparison showed four increases above 10% on
.NET 10 Server. Check these separately using [balanced orders](order.csv).
Use the same full protocols with A = 0.8, B = Z9, C = RC9 and
D = Caffeine. Run ABDC, BCAD, CDBA and DACB, alternating the traversal
of the three ten-worker streams. Each engine occupies each position
once. The expiry-switch row measures ns/request. The fresh-key rows
measure ns/addition. Keep all nine measured samples in each row and
compare medians of process medians. These checks retain the original
measurements, including losses. For the three secondary increases
above 10%, the `net8-s` and `net10-w` rows in the paired file repeat
the shorter protocol in both orders.

[Comparisons](comparisons.csv) keeps ten additional JVM checks separate,
along with the two fresh weighted 0.7 controls and four synchronous
`caffeine-direct` controls. Two shared loads moved by over 10% on the JVM
check. Two extra processes per engine show sensitivity to that variation.
No best-run selection or averaging across executors.

### Scaling and feature cases

```sh
dotnet build LoadingCache.slnx -c Release
./gradlew :jvm-benchmarks:installDist
jvm=benchmarks/jvm/build/install/jvm-benchmarks/bin/jvm-benchmarks
p=tools/LoadingCache.ScalingProbe/bin/Release/net10.0/LoadingCache.ScalingProbe.dll
DOTNET_gcServer=1 dotnet "$p" stream-get 65536 8 9 10 1048576 7 weight-ttl shared
"$jvm" scaling caffeine stream-get 65536 20 9 10 1048576 7 weight-ttl shared
```

For each `op` stream use `stream-get` for loads or `stream-put` for
puts. Use 0 reads for `none` and 7 for `recent` or `shared`. Omit the
feature for size, use `eviction` for listener, otherwise pass the
feature as named. Append `shared` only for the shared set. Change
the .NET stream parameters to 6 warmups, 7 samples and 524,288
additions for secondary checks. [ScalingProbe](../../../tools/LoadingCache.ScalingProbe/README.md)
describes exact keys, seeding, validation and timing through cleanup.
Each addition and each lookup counts as one operation. `HitPct` excludes
loader requests. `Dropped` is policy observations lost per sample.
`B` and `PauseNs` are allocated bytes and GC pause time per operation.
`MeanPauseNs` also includes the contribution from rare pauses that
can disappear from the median. It averages all measured samples, with
the same operation count per sample.

Rows marked `cycle` use [ScenarioProbe](../../../tools/LoadingCache.ScenarioProbe/README.md)
and the JVM `caffeine-scenarios` command. Use `--scenario NAME --capacity
1024 --seed 419 --fan-in 4 --statistics on --warmups 20 --runs 15
--cycles N --output FILE` in both. N is 100,000 for variable expiration
and 1,000,000 otherwise. Divide by cycles. `weight-replace` includes a
checked read. The eviction listener scenario writes a trace with a
variable number of callbacks. Use the fresh listener stream for matched
callback counts.

### Isolated probes

Each C# file in this directory is a standalone `net10.0` console
program. Give each a separate directory under `artifacts` to inherit
the repository build settings. For example, from the repository root

```sh
d=docs/benchmarks/weighted-0.9
o=artifacts/weighted-probes
mkdir -p "$o"
for probe in WeightedReplay ResidentExpiry WriterControl WeightFootprint PolicyReplay
do
  mkdir -p "$o/$probe"
  cp "$d/$probe.cs" "$o/$probe/Program.cs"
  assembly=$probe
  if [ "$probe" = PolicyReplay ]; then assembly=LoadingCache.Simulator; fi
  printf '%s\n' '<Project Sdk="Microsoft.NET.Sdk">
    <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup>
    <PropertyGroup><AssemblyName>'"$assembly"'</AssemblyName></PropertyGroup>
    <ItemGroup><ProjectReference Include="../../../src/LoadingCache/LoadingCache.csproj" /></ItemGroup>
  </Project>' > "$o/$probe/$probe.csproj"
  dotnet build "$o/$probe" -c Release
done
jar=benchmarks/jvm/build/install/jvm-benchmarks/lib/caffeine-3.3.1.jar
javac -cp "$jar" -d "$o" "$d"/{WeightedReplay,ResidentExpiry}.java
uv run --no-project python docs/benchmarks/foundation-0.7/controls/traces.py --large "$o/inputs"
DOTNET_gcServer=1 dotnet "$o/WeightedReplay/bin/Release/net10.0/WeightedReplay.dll" "$o/inputs/switch.txt" 10 weight-ttl 17
DOTNET_gcServer=1 dotnet "$o/PolicyReplay/bin/Release/net10.0/LoadingCache.Simulator.dll"
java -cp "$o:$jar" WeightedReplay "$o/inputs/switch.txt" 10 weight-ttl 29
```

- [ResidentExpiry](ResidentExpiry.cs) and [Java](ResidentExpiry.java)
  take `size mode rounds`. Use 17 rounds on .NET, 29 on Java, keep the
  last nine. A sweep advances the clock by one second. Each sample
  updates or reads 1,048,576 residents including repetitions, cleans up
  and verifies every value and exact deadline. Then advance to the
  deadline and check expiration outside timing.
- [WeightedReplay](WeightedReplay.cs) and [Java](WeightedReplay.java)
  take `trace-file workers weight|weight-ttl rounds`. Use the
  [eight trace inputs](../churn-0.8/traces.csv). A miss adds a put.
  Assign sequential IDs at first occurrence. Take the top nibble of
  `id * 0x9E3779B9` modulo 2³². Nibbles 0, 1–12, 13–14 and 15 map to
  weights 0, 1, 4 and 12. Both budgets are 131,072 weight units.
  The .NET count limit of 131,072 never bound in these runs.
- [Quality](quality.csv) uses 16 synchronized blocks of 65,536 requests.
  `mixed-ttl` advances a fake clock one second per block and expires
  after four. A hit must return the right key with age below four.
  For `repeat` and `screen` keep the final seven of 11 rounds. The
  original drivers for those rows did not time requests. `weight-2`,
  `ttl` and `tti` use the [existing](../churn-0.8/ShiftControl.cs)
  [controls](../churn-0.8/ShiftControl.java) with `trace-file feature`
  and a one-worker C# copy for constant weight. Their expiry is one hour.
- `timed` includes the matched `mixed` (no expiration) and `mixed-ttl`
  cases, with a lookup and an additional put on each miss. Use the
  last nine of 17 or 29 rounds. Divide elapsed time
  by requests including thread start, barriers, joins and one cleanup.
  With the clock frozen, finish any extra passes required to match the
  physical count to the live snapshot. `ExtraMax` gives the largest
  such count across measured rounds, outside the timer. Check total
  weight against the resident keys. Hit rates can change the amount
  of work per request.
- [WriterControl](WriterControl.cs) takes `workers plain|weight|listener`.
  Use three processes, each reusing one cache for 14 windows of 524,288
  fresh loads, retaining the last eight. [Latency](latency.csv) includes
  allocating each key and draining each window. Individual percentiles
  cover `Get` only. Sample occupancy every 1,024 additions. Report the
  highest sample as an observed peak. Pressure, monitor contentions and
  calls over 1 ms are per-window counts. The last three columns give
  mean pause time per load, total calls over 1 ms and the window count
  across all three processes.
- [WeightFootprint](WeightFootprint.cs) has no arguments. Use three
  processes and keep the last three of four fills of each shape.
  [Heap deltas](footprint.csv) exclude the preallocated key/value pool
  and include the directory and policy. On each side of the fill, force
  two blocking compacting collections and wait for pending finalizers
  between them. Use heap size minus fragmentation from the last
  blocking collection. Keeping an array and 131,072 new key objects
  alive added 5,242,904 bytes on both the live and allocation counters.
  The probe rejects calibration errors above 1% and cache heap growth
  exceeding total allocation. An earlier version using
  `GC.GetTotalMemory(true)` failed the second check and was discarded.

### Isolating admission quality

[PolicyReplay](PolicyReplay.cs) uses the existing simulator friend
assembly to run the policy without any asynchronous maintenance or
lost reads. Each of 21 traces has three phases of 4N requests. The
seed controls the requests and admission jitter. Check the live nodes,
total weight and deque invariants after each trace. All percentages
use the full sequence including cold fill.

- `plain` limits the count to N. The other cases cap it at 2N.
  `mixed` uses the weight function above and a budget of 2N. In
  `wide` a hash whose top seven bits are zero weighs 257. All other
  keys weigh one and the budget is 3N.
- Use N = 8,192 with three seeds during development. The holdout uses
  N = 16,384 with five different seeds and the same trace families.
  [Shifts](shifts.csv) reports the median of paired changes for each
  case. This can differ from the difference of medians.
- To reproduce the control on an isolated copy, replace
  `protectedCount > positive / 4` with `protectedCount > positive`
  in `SamplePressure`. This makes replacement impossible. Rebuild
  and run the same probe. This reproduced every phase total and the
  final count and weight of Z9 on all 504 inputs. No timing conclusions
  use this control.

### Supplemental controls

[Controls](controls.csv) reports diagnostic variants of the same
weighted replay. [Experiments](controls.md) explains the intermediate
builds. `Z9` precedes the change to protected replacement. Use the same clock,
budgets, keys and checks as the matched trace unless stated otherwise.

- `allocation` and `zero-runs` bracket the request loop and the first
  cleanup with `GC.GetTotalAllocatedBytes(true)`. Discard seven of 14
  rounds. `positive` and `positive-ttl` replace each zero with one.
- `toggle` and `locality` use the timed replay. `NoRecent` disables
  weighted recent counting. `NoBatch` also disables protected counting.
  `NoTurnover` disables early sampling. `NoBoth` disables all three.
- `per-block` runs save cumulative hits and resident counts at the
  barriers. Discard two of five rounds. `strict` invokes cleanup after
  every request, once the hit or miss has been handled. `direct` and
  the JVM strict run use the direct executor.
- `settle`, `budget`, `journals`, `end` and `replacement` take a second timestamp
  after finishing cleanup. Starting immediately after the timed cleanup,
  repeat it until two consecutive calls leave the estimated count
  unchanged. Validate live occupancy, weight and values afterwards.
  `settledNs` includes all calls. `drainNs` uses the median of the
  within-round differences. `left` is the physical count after one
  cleanup less the final count. `peak` is the maximum difference.
  `extra` includes both stable passes. The direct JVM switch test hit
  its 160 s timeout. The settlement comparison uses the default executor.
- The tail series additionally time each lookup and any resulting
  put into a preallocated array using `Stopwatch.GetTimestamp()`.
  When the feature is `listener-ttl`, increment a shared counter on
  each eviction. Sort after timing and select index `floor((N-1)*p)`.
  Keep seven of 13 rounds per process. Report the median of the
  per-round percentiles in µs and the median of the per-process totals
  at or above 1 ms across the seven retained rounds. Compare only within
  each instrumented series. These timings include the sampling overhead.
  `end` and `end-tail` compare Z9 with 0.8. `replacement` and
  `replacement-tail` compare RC9 with fresh 0.8 processes on the
  two changing hot sets.

### Pooled latency check

[Pooled samples](pooled.csv) address the instability of a median of
window percentiles. Use six pairs of `WriterControl` processes in
alternating order. For this check only, save the frequency and the
slowest 8,192 durations after sorting each window. The following line
goes immediately after `Array.Sort(ticks)` with a unique output prefix
in the third argument.

```cs
File.WriteAllBytes($"{args[2]}-{round}.bin", MemoryMarshal.AsBytes(ticks.AsSpan(Length - 8192)));
```

Read the native signed 64-bit ticks and convert with `Stopwatch.Frequency`.
Keep the final eight windows. For each row with N loads select index
`floor((N−1)×p)` in the full distribution, subtracting the number of
omitted values when indexing the sorted retained suffixes. Verify that
every selected value is at least as large as the first retained duration
of **each** window. Verify the omitted values are below 1 ms and that
the count above 1 ms matches the driver's full count. The thresholds
are strict. The pooled row uses all 48 measured windows per engine and
workload. Its time column is the median of window means. Its percentiles
use the combined observations.

The `mean` columns use arithmetic means over the same windows. CPU,
elapsed and pause times are per load. Pressure events and monitor
contentions are counts per window. Each window contains the same
number of loads.
