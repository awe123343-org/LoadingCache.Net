# Inputs and Workstation GC controls

See the [Server GC protocol](server-method.md) for the primary matrix.

## Frozen inputs

The engine changes are in [86e62d4](https://github.com/awe123343-org/LoadingCache.Net/commit/86e62d43d4bf787ff2fa107f723c2d2a2525e4c6).
Use its Release probes for both .NET images. Take the 0.7.0 library from
`lib/net8.0/LoadingCache.dll` in LoadingCache.Net 0.7.0. Keep copies of
the driver directory with only that file replaced. The stream probes
record the library and driver hashes. The scenario
driver records its library hash. The runner also checked the driver
binary on disk.

| Input          | SHA-256                                                            |
| -------------- | ------------------------------------------------------------------ |
| NuGet 0.7.0    | `128f5a1a753bcde0a82f911eec34ec5c3b540fbfcbbbef09790b7eed30863ddd` |
| Candidate      | `6bec4eebd325f84385af8142a8487fc5b88d10092deef442d0bce8c9e2938ac6` |
| Caffeine 3.3.1 | `1f916d052a3f8c0c10951f343f043f176ff2d3c2f9e380e15f0be673c5e67c48` |
| JVM probe jar  | `de62d74e2c19a9760ee089ab2712309434d4cea9e7a87a44e4910b5967ddfab4` |

The machine was an Apple M1 Pro with ten logical processors and 16 GiB
of memory, macOS 27.3 arm64. SDK 11.0.101 built the net8.0 library.
The Workstation comparison uses .NET 10.0.16 and Zulu OpenJDK 25.0.5.1,
the JVM's default collector and Caffeine's default executor. A second
.NET column uses Server GC where shown. The stream driver does not force collection
within a timed sample. The separate footprint test forces full
collections.

## Streams

Use the [scaling probe](../../../tools/LoadingCache.ScalingProbe/README.md#capacity-pressure-and-misses)
and [JVM driver](../../../benchmarks/jvm/README.md). For example, set
`ref` and `candidate` to the two library files above and `out` to an
empty output directory. Run processes sequentially.

```bash
dotnet build LoadingCache.slnx -c Release
./gradlew :jvm-benchmarks:installDist
jvm=benchmarks/jvm/build/install/jvm-benchmarks/bin/jvm-benchmarks
DOTNET_gcServer=0 uv run --no-project python tools/LoadingCache.ScalingProbe/compare.py \
    --pairs 5 --output "$out/shared.jsonl" "$ref" "$candidate" \
    stream-get 65536 8 9 10 1048576 7 shared
"$jvm" scaling caffeine stream-get 65536 20 9 10 1048576 7 shared > "$out/jvm.csv"
```

The recorded runs reverse the order of the .NET pair in alternate rounds
and rotate the JVM through the first three rounds. Repeat the JVM invocation
in a fresh process each time. Use `DOTNET_gcServer=1` for the separate
Server comparisons. The recorded JVM rounds serve as one reference for
both collectors. Each process reports the median of nine samples after
eight .NET or twenty JVM warmups. The tables take the median of those
process medians. Use the [process rows](processes.csv) to inspect spread.
There are five .NET pairs per mixed case and three pairs per pure churn
case. Use three JVM processes per Workstation case. The medians of each metric
are independent. A blank means unavailable or inapplicable. Each row
carries the SHA-256 of its local raw output.

Both drivers validate stream listener counts including prefill. The
export reconstructs these from 65,536 prefill evictions and 1,048,576
measured evictions. Scenario rows use the reported callback counts.
Pause time includes the short interval between timing and validation.

Use the job and writer count in each row. Plain runs pass an explicit
zero read count to keep statistics enabled. The recent stream passes
seven and no feature, the shared stream passes seven and `shared`.
Other features follow the zero read count. TTL and TTI both use one hour
of real time. Weight is two per mapping with twice the count as budget.
Eviction listeners increment a counter on each callback.

Each sample starts full and adds 1,048,576 unique mappings across all
writers. Charge the final drain to the time and divide by all operations,
including lookups. The probes check total requests, loader calls, checksum,
evictions and final occupancy. The shared stream seeds 8,192 keys and drains
every 16 seed reads. Recent lookups draw from at most 32 of each writer's
last additions. A lookup miss does not insert. The reported miss count
includes the fresh loads. Workstation and Server use the same workload.
Allocation and GC pause estimates cover the .NET process. Pauses are
already part of the elapsed time.

## Small-cache scenarios

Use the [scenario probe](../../../tools/LoadingCache.ScenarioProbe/README.md)
with the two frozen libraries and the same JVM driver as above. The unit
is a full scenario cycle. For example, one bulk cycle covers multiple
keys. Read its backend and hit counts before comparing elapsed times.

```bash
name=eviction-listener
cycles=1000000
args=(--scenario "$name" --capacity 1024 --seed 419 --fan-in 4 --statistics on
      --warmups 20 --runs 15 --cycles "$cycles")
DOTNET_gcServer=0 dotnet "$scenario" "${args[@]}" --output "$out/dotnet.json"
"$jvm" caffeine-scenarios "${args[@]}" --output "$out/java.json"
```

Use 1,000,000 cycles for size, listener, weight, TTL and TTI. Use 100,000
for variable expiry, automatic refresh, sync and async bulk and completed
async misses. Start three fresh processes per engine per case, alternating
the two .NET versions. Use a fresh output path for each. The .NET driver
measures CPU and allocation across the process. JVM allocation covers the
driver thread only and is omitted from the table.

## Controls

The [six .NET 8 cases](net8.csv) follow the same stream arguments and
checks with three .NET pairs, no JVM and the net8.0 build of the probe.
The [occupancy audit](occupancy.csv) uses the instrumented .NET 10
driver described below with 524,288 additions, six warmups, seven
samples and three pairs. The first worker samples count once every
1,024 additions. A final drain is included. For rows without lookups
the offered fraction and hit rate have no denominator.

Build the probes for each runtime first. Run the paired regression driver
once. The four profiles run with statistics on and off on .NET 8 and 10.
Each cell has three rounds with alternating launch order. The two control
images both use the candidate. Compare paired changes against the
[fixed budgets](../../v1-performance-gates.md) and the observed A/A range. The final column of [self.csv](self.csv)
hashes each JSON row serialized with Python's default `json.dumps`
and `sort_keys=True`, encoded as UTF-8 without a newline.

```bash
uv run --no-project python tools/LoadingCache.ScenarioProbe/self_compare.py \
    --reference "$ref" --candidate "$candidate" --output "$out/self.jsonl"
```

Generate the same eight large traces used by the 0.7 controls. Use three
pairs of the .NET 10 MemoryCacheProbe with Workstation GC, one process
per file and library. Check the input digest, requests, hits, evictions,
checksum and final occupancy.

```bash
uv run --no-project python docs/benchmarks/foundation-0.7/controls/traces.py \
    --large "$out/inputs"
DOTNET_gcServer=0 dotnet "$trace" --backend loadingcache --scenario trace \
    --trace-file "$out/inputs/promote.txt" --capacity 65536 --workers 1 \
    --operations 1048576 --statistics on --warmups 4 --runs 7 \
    --minimum-warmup-ms 2000 --output "$out/promote.json"
```

Measure the effect of visiting more key owners separately. Use the same
scaling comparison as above with five pairs and Workstation GC. The
arguments after the two libraries are shown below. Repeat at 1,024.

```text
count 65536 6 7 175 loadingcache
observed 65536 6 7 175 loadingcache
```

The first polls `EstimatedCount` continuously. The second samples it once
per 256 resident lookups and reports the cost per lookup. Both use
preboxed keys with statistics disabled. See the [count protocol](../../../tools/LoadingCache.ScalingProbe/README.md#compare-public-count-apis).

For retention use [Footprint.cs](../foundation-0.7/controls/Footprint.cs),
three pairs on .NET 10 Workstation GC. For the TTL arm, add
`.ExpireAfterWrite(TimeSpan.FromHours(1))` before statistics.
Run with 1,024 entries on one writer and 65,536 on one and ten. Retained
bytes per mapping are the difference between full and empty after full
collection divided by copies and capacity. The separate empty, cleared
and released values expose fixed costs and lifetime.

## Why we changed read replay

In a separate control using the [0.7 replay audit](../foundation-0.7/controls/README.md#cpu-occupancy-and-policy-coverage),
precompute seven indices per addition with the probe's generator. For the
partitioned control, shuffle the 8,192 hot key IDs with seed 76222, repeat
each according to its frequency, then shuffle the indices within each
worker's slice. The histogram of all lookups and the write stream stay
fixed. The number of workers touching each hot key falls from ten to
1.001 on average. Order and per-worker locality change too.

Five process pairs per operation and collector used 524,288 additions,
six warmups and seven samples each. In [these controls](locality.csv),
reducing overlap moved ten-writer load time from 51.84 to 48.48 ns/op on
Workstation and from 38.81 to 38.93 on Server. Workstation CPU fell from
180.68 to 172.16 ns/op and Server CPU rose from 156.06 to 159.77.
Only 12–20% of hits made it past the read buffer across these cases.

The [observation audit](../foundation-0.7/controls/README.md#actual-observation-counts)
counts hits applied to live policy nodes. Use two fresh processes per row
group in [coverage.csv](coverage.csv), four warmups, seven timed rounds
and 524,288 additions with seven shared reads. Include warmups in the
accounting check. Ignore elapsed times from this instrumented build.
Every round must satisfy `applied + dropped == hits`, `updates <= applied`
and zero maintenance backlog after cleanup.

## What happened under pressure

For [contention](contention.csv) collect `dotnet-trace` on the .NET
[replay audit](../foundation-0.7/controls/README.md#cpu-occupancy-and-policy-coverage).
Use the sampled-thread-time profile and
`Microsoft-Windows-DotNETRuntime:0x4001:5`. Run one process per image and
workload with 65,536 entries, four warmups, nine samples, ten writers,
524,288 additions and seven reads each. Use Server GC and shared reads
for loads, Workstation GC and recent reads for puts.

Pair contention start and stop by thread. Use the first matching method
on the start stack. Attribute all stacks containing `EnterUnderPressure`
to that site. Both setup and warmups contribute.
The file contains the four largest sites by cumulative time per process.
Each row repeats the totals for its process. All four traces had zero
lost events and zero unmatched waits. Multiple threads wait concurrently,
so these figures can exceed elapsed time. A producer stalled at
`EnterUnderPressure` is waiting for a policy pass to make room. Those
samples alone cannot tell how much of the pass the monitor costs.

In the instrumented [recent-key control](pressure.csv), run the same audit
with 1,048,576 puts, seven warmups and nine samples. After each sample
also record the difference in `WriteBufferPressure` and check zero
maintenance backlog. Full encounters count the times a producer needed
help making space. Keep the same total journal budget of 2,048 in all
builds. Use three processes per arm and collector in alternating order.

- The first two images use the same libraries as the public comparison.
- The 16 and 32 owner controls change only the return value of
  `KeyStripeCount`. The candidate gets 64 owners on this machine.
- The 64 owner control also requires `inline` before setting
  `_observeProtected` in `BeginChanges`, disabling new protected slots
  during journal replay.

The [Server GC control](server.csv) uses the same configuration except
for zero reads, with and without one-hour TTL. It compares the public
binaries with the 16 and 32 owner builds.

The audit records process CPU and samples occupancy. The peak column
takes the largest sample in each process. Offered percent counts the
fraction of hits outside the drop counter. Only the separate observation
audit above counts actual applications to policy nodes.

## TTL loads over the lifetime of a cache

The [collection audit](gc.csv) adds the deltas of `GC.CollectionCount`
for generations 0, 1 and 2 to the occupancy audit. Compare `stream-get`
with one worker, zero reads and TTL at both 524,288 and 1,048,576
additions. The driver preallocates one set of keys and reuses it across
rounds. Report the median for each metric across seven measured rounds.

The [lifetime control](WindowControl.cs) instead uses disjoint key ranges
and a single caller. Build it in an empty .NET 10 console project with
implicit usings and a direct reference to the frozen library. Use the
same binary for both versions. Replace only the library in each copy.

```bash
DOTNET_gcServer=0 dotnet Window.dll fresh
DOTNET_gcServer=0 dotnet Window.dll continuous
```

Both modes use 14 windows of 524,288 keys, including six warmups. Preload
twice the capacity outside timing. In `fresh`, dispose the cache and
repeat setup before each window. In `continuous`, keep one cache and
preload once. Each window charges the final cleanup and checks both
counts, all load outcomes, evictions, backlog and the identity returned
by every call. No control forces a GC. In the [window results](continuous.csv)
each process contributes the average time and bytes per load across
eight measured windows and the **total** GC counts for those windows.

The first control retains all 7,340,032 key objects throughout. For the
[streaming control](streaming.csv), remove the key array, its initialization,
the post-window call-count loop and `GC.KeepAlive`. In the timed loop use
`var key = new Key(j);` and check `key.Calls == 1` alongside the identity
check. This includes key allocation. The cache is the only long-lived
owner of those keys. Compare versions within the same control.

The lifetime driver sets the current culture explicitly. To check its
effect on [allocation](ambient.csv), run the preallocated continuous case
with and without the assignment to `CultureInfo.CurrentCulture`. Use two
warmups and three measured windows, one process per combination. The
extra ambient state costs about 16 B/load on both versions. Only use
this control for allocation. The public stream figures above use the
original driver's execution context.
