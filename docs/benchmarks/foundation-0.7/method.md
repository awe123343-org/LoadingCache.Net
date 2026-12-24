# Comparing the local candidate with 0.6.0 and Caffeine

One Apple M1 Pro host, ten logical processors, 16 GB, macOS 27.3 arm64.
SDK 11.0.101, .NET 10.0.16 for throughput, .NET 8.0.34 and 10.0.16 for
the self comparison and HTTP. OpenJDK 25.0.5.1 and Caffeine 3.3.1.
Use a single timing lane. No profiling during the final comparisons.
All core libraries use the same public API and the same net8.0 target.

| Library                                             | Release DLL SHA-256                                                |
| --------------------------------------------------- | ------------------------------------------------------------------ |
| 0.6.0 source                                        | `09e3dbf8001437cc97d222c967c329cdb4ad2907dc5e4598e506918eaf69c239` |
| Second local build, HTTP and second self comparison | `02c4b5bfdf407e5dccd2be29ea09bb5b0927647c8e41d8a4ef16463604ce7309` |
| Bounded spare storage, initial comparison           | `43b614d25978da572cdc77ff430d41b2ff94806d7b81479e60b3532abe4eecfb` |
| Protected observations, follow-up                   | `c7145cac8ea85254c3756e699b411ef16dbbdd7050292d05aad73255504166fb` |
| First turnover controller                           | `0cf6a76e58fbf65d4303dae70ee6f197bd69ef5ee4fe7246401ce51d63bf7404` |
| Guarded turnover, first endurance run               | `bb66abf025acb9ea19d5da72d895b7ecc57d08cc16ced82b190fb379969d3ed8` |
| Atomic notification snapshot, local candidate       | `895c407742eb0be69332adf004835f3d302ef1abaccadbf916f0f34ae0ff9962` |

The third build limits spare storage for small caches. The fourth
coalesces repeated accesses to established keys on the inline path.
The fifth changes the [window controller](policy.md). The sixth
guards against a spurious expansion out of a one-slot window.
Only `Policy/WindowTinyLfuPolicy.cs` differs between their core sources.
The journal
diagnostics used an isolated build from the same 63 core source files.
Their hashes matched individually. The diagnostic and probe builds
have their own DLL identities.

The seventh build changes [asynchronous removal delivery](notifications.md).
It removes the separate transfer buffer, duplicate listener counter
and internal dispatch snapshot. Its 62 core source files include the
same policy and read path as the sixth. The hashes in the
[qualification record](qualification.md) distinguish their test results.

The HTTP matrix had already failed the identical-control precision requirement. Keep
those results associated with the build that ran it. No further HTTP
matrix was scheduled on this host.

## Scope of the final check

For the notification build, the listener accounting change also
removes a statistics counter. This changes the stripe stride for
every cache recording statistics. Repeat the six single-writer cases
and eight streams on the new DLL, including both collectors on the
streams. Keep the JVM and 0.6.0 controls. These 66 processes measure
the new build on the same machine, in a later session.

- Use `size-churn`, `eviction-listener`, `weight-churn`, `ttl`, `tti`
  and `variable-update` on Workstation GC. The scenario driver
  (`6b70b5efa2cc`) has the stronger accounting assertions.
- Use put, load and load with seven recent reads at both one and ten
  writers. Include put and load with seven shared reads at ten
  writers. The scaling driver is `0e453329caaf`.
- Measure [asynchronous removal](notifications.md) separately, swapping
  the guarded and notification builds under the same driver. Include
  the bounded-queue control and the full callback count. Keep the
  independent [self-regression profiles](self.md) on .NET 8 and 10.

### Guarded build

The guarded build adds an adaptive decision only at one slot in a
size-bounded controller above 512 entries. The full paired comparison
of the three traces sensitive to that decision is in [policy.md](policy.md).
Use the following smaller repeat on the guarded DLL to check whether the
other conclusions still hold. Keep the 0.6.0 and JVM runs already
collected on this host. This check cannot detect changes in host load
between campaigns.

- Workstation, capacity 1,024. Repeat `size-churn`, `eviction-listener`,
  `ttl`, `tti` and `variable-update`. Each allows the controller to
  see a different combination of hits and admissions.
- Both collectors, capacity 65,536. Repeat ten-writer load with recent
  reads and ten-writer put and load with shared reads. Seven lookups
  follow each addition. Use fresh loads with one and ten writers and
  ten-writer puts as controls with no lookup hits.
- Keep the counts, statistics, cleanup, warmups, sample counts and three
  fresh processes per cell from the first campaign. Use all 51 processes.
  Check assembly hashes and all workload assertions. The reference and
  JVM numbers retain their original process ranges. Separate the new
  comparisons from the interleaved pairs.

The small-cache driver in the guarded check was the earlier frozen
`ScenarioProbe` (SHA-256 prefix `af56b2b929b2`). It records callback
counts but lacks the two post-timing assertions for size churn and
the eviction listener. The initial campaign used `91ee42ff451d`. Its
extra assertions require evictions plus replacements plus final count
to equal the number of puts, and one callback per eviction with the
listener enabled. Retain both sets of results and use the stronger
driver for those two rows. The checks run after stopping the timer.

Build the solution in Release. Freeze a baseline DLL from the revision
in the [report](README.md). Copy each candidate probe's net10.0 Release
directory twice. Swap **only** the core DLL and its PDB in each copy.
Use the same current JVM distribution throughout. The probes check
workload invariants inside each process. In particular, a small allocation
result cannot compensate for an omitted listener callback.

Use three fresh processes per cell. Rotate engine order each round and
alternate its direction within the round. Report the median of the
three process medians. Ranges span those medians. Preserve separate
rows for the default Caffeine executor and the direct-executor control.
Set `DOTNET_gcServer=0` for the .NET throughput comparisons and
`DOTNET_gcServer=1` only for the server columns. Do not set the
collector inside the application.

## Reproduction

Examples below assume Bash, a fresh output directory in `out` and a
path to one frozen copy of each probe in `scenario`, `scaling`, `hit` and
`trace`. Change output names for each process. See also the
[paired controls](controls/README.md).

### Capacity 1,024 and one writer

Use the [scenario probe](../../../tools/LoadingCache.ScenarioProbe/README.md).
The denominator is one complete driver cycle, including the other
operations in that cycle. A cleanup cycle and an individual insertion
do different amounts of work. Statistics are enabled. The JVM only
measures driver-thread allocation. Omit it from the process allocation
comparison. The .NET process CPU includes background work.

```bash
jvm=benchmarks/jvm/build/install/jvm-benchmarks/bin/jvm-benchmarks
name=eviction-listener
n=1000000
args=(--scenario "$name" --capacity 1024 --seed 419 --fan-in 4 --statistics on
      --warmups 20 --runs 15 --cycles "$n")
DOTNET_gcServer=0 dotnet "$scenario" "${args[@]}" --output "$out/dotnet.json"
"$jvm" caffeine-scenarios "${args[@]}" --output "$out/java.json"
```

- 1,000,000 cycles for `size-churn`, `eviction-listener`, `weight-churn`,
  `weight-replace`, `ttl`, `tti`, `mixed` and `removal-listener`.
- 100,000 cycles for `variable`, `variable-put`, `variable-update`,
  `ttl-cleanup`, `tti-cleanup`, `variable-cleanup`, `sync-miss`,
  `async-completed-miss`, `refresh-auto`, `refresh-explicit`,
  `bulk-sync` and `bulk-async`.

### Capacity 65,536 and disjoint writers

Use the [scaling probe](../../../tools/LoadingCache.ScalingProbe/README.md#capacity-pressure-and-misses).
All processes use 1,048,576 additions **in total**. Use 1 or 10 workers,
`stream-put` or `stream-get`, and 0 or 7 recent reads per addition.
An explicit zero keeps statistics on. The denominator includes the
lookups. Charge final cleanup to the timed work. Evictions, actual
loader calls, lookup counts, checksums and the final capacity must match.
The .NET pause counter is sampled after the immediate validation checks,
so it approximates the pause contribution. It is not subtracted from wall.

```bash
DOTNET_gcServer=0 dotnet "$scaling" stream-get 65536 8 9 10 1048576 7 > "$out/dotnet.json"
"$jvm" scaling caffeine stream-get 65536 20 9 10 1048576 7 > "$out/java.csv"
```

For real-clock feature runs append `ttl`, `tti`, `eviction` or `weight`
to `stream-put` with 0 lookups. Both probes verify synchronous listener
counts and weight where applicable. TTL and TTI are one hour. The
Server GC feature processes form a separate comparison between the two
.NET builds. They were added after seeing the pause cost of timed
entries on Workstation GC. Compare the two collectors descriptively.
There is no paired GC-mode test or second JVM run for those features.

Append `shared` to the 7-read runs for the shared working set. Every
worker samples the same 8,192 preloaded keys. All were touched twice
before measurement. Drain every 16 seed hits on both runtimes. See the
[warmup control](diagnostics.md#shared-keys-at-the-start-of-the-stream).
A lookup miss never repopulates a lost key. Compare
the hit fraction along with time to detect a cache doing less work.

### Read and admission controls

Use the [resident probe](../../../tools/LoadingCache.HitProbe/compare.py)
with cycle order, `preboxed` keys, 350 ms per sample, 7 .NET or 20 JVM
warmups and five measured samples. Include cleanup. Measure 1,024
residents with 1 or 10 workers, stats off and on. The extra stats-off
cells use TTL, TTI or both on one worker, or 65,536 residents on ten.

```bash
args=(--workers 1 --capacity 1024 --residents 1024 --pattern cycle
      --expiration none --statistics on --runs 5 --duration-ms 350)
DOTNET_gcServer=0 dotnet "$hit" --backend loadingcache --key-mode preboxed \
    "${args[@]}" --warmups 7 --output "$out/dotnet.json"
"$jvm" caffeine-hit "${args[@]}" --warmups 20 --output "$out/java.json"
```

Generate the [shared inputs](controls/README.md#shared-trace-inputs).
The traces measure foreground lookup and insertion time, excluding
the final drain. Warm up for at least 2.2 s and the specified number of
iterations. Check hits, misses, checksum and occupancy for equal input.
Temporary overshoot can change the effective working set. A higher
hit ratio during overshoot cannot establish better victim selection.

```bash
keys="$work/traces/zipf.txt"
DOTNET_gcServer=0 dotnet "$trace" --backend loadingcache --scenario trace \
    --trace-file "$keys" --capacity 1024 --workers 1 --operations 524288 \
    --statistics on --warmups 4 --runs 9 --minimum-warmup-ms 2200 --output "$out/dotnet.json"
"$jvm" scaling caffeine trace 1024 20 9 "$keys" 2200 > "$out/java.csv"
```

The follow-up uses the same two trace commands for the eight inputs
generated with `--large`. Set capacity to 65,536 and .NET operations to
1,048,576. Keep warmup and sample counts unchanged. The intermediate
build appears as `bounded` and the protected-observation build as `0.7`.
Collector names ending in `-server` use Server GC. The other .NET
processes use Workstation GC.
