# Matched feature scenarios

This executable complements the resident-read and drained-write probes. It shares
its scenarios, key/value shapes, input sequence and assertions with
`../../benchmarks/jvm/src/main/kotlin/ScenarioProbe.kt`.

```sh
dotnet build tools/LoadingCache.ScenarioProbe/LoadingCache.ScenarioProbe.csproj -c Release -f net8.0 --artifacts-path /private/tmp/scenario-build -m:1
artifacts/runtime8/dotnet /private/tmp/scenario-build/bin/LoadingCache.ScenarioProbe/release_net8.0/LoadingCache.ScenarioProbe.dll --scenario async-gated-fanin --cycles 1024 --capacity 1024 --fan-in 16 --warmups 2 --runs 3 --statistics on --output /private/tmp/scenario.json
```

Use `-f net10.0`, `release_net10.0` and the actual .NET 10 host for the other target.
`--scenario all` is for bounded smoke, not isolated performance measurement.
Every option takes a value; unknown, duplicate and invalid options fail.

`--scenario trace-policy --trace-file trace.json --cycles N` replays a JSON
array of nonnegative integer keys, with exactly N items and keys <= 1,000,000.
Each request performs a lookup, inserts on miss and drains maintenance. Compare
hit rate, not throughput. The report includes the ordered input file SHA-256.

For timed scenarios, `processCpuTicks` gives whole-process CPU in 100 ns
units. The two reads bracket the wall and allocation intervals, including
maintenance and the driver's checks. Snapshot overhead and timer resolution
matter for short samples. The separate synchronous fan-in and reference
cleanup paths leave this field null. Compare like runtimes and divide by
the same unit of work, for example cycles for a multi-operation scenario.

See [the methodology](../../docs/benchmarks/caffeine-comprehensive-20260913/methodology.md)
for the complete scenario table, operation counts, contract-only cases, scheduler
and allocation caveats. All timings are closed-loop driver-inclusive wall time;
there are no per-request latency percentiles.

## Paired self-comparison

Build both this project and LoadingCache.HitProbe in Release for net8.0
and net10.0. Use both installed runtimes and a pre-change core DLL.

```sh
uv run --no-project tools/LoadingCache.ScenarioProbe/self_compare.py \
  --reference /path/to/reference/LoadingCache.dll --output self.jsonl
```

For 67ae5c7, use
`bash docs/benchmarks/redesign-20261219/reference.sh "$root/reference" Hit Scenario`
with a fresh destination. This builds both workloads against the original core.
Use `$root/reference/src/LoadingCache/bin/Release/net8.0/LoadingCache.dll`
and `--reference-tools "$root/reference/tools"`.

When comparing incompatible APIs, also pass
`--reference-tools /path/to/reference/tools`. That tree must contain the
Release builds of HitProbe and ScenarioProbe for both target frameworks.
Use the same workload and timing code with each API. Review driver changes
and retain both driver hashes. The candidate and both A/A arms always
use this checkout's tools.

The runner uses one fresh process per arm. It alternates pair order and
direction across three rounds for each runtime, workload and statistics
setting. Labels left and right run identical candidate bytes to estimate A/A
variation. The output retains every sample and each process's three medians
in wall ns, CPU ns and managed bytes per cycle. An asynchronous miss cycle
invalidates and loads one key. Resident reads use one worker, 1,024 preboxed
keys and HitProbe boundary diagnostics. Their wall cost includes final
cleanup. Their CPU and allocation counters stop at the reader rendezvous.
ScenarioProbe includes the final drain in all three metrics. The optional
`--smoke` form checks the wiring with shorter samples and one round.
