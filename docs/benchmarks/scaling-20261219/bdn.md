# BenchmarkDotNet resident lookup check

[LookupBenchmarks](../../../benchmarks/LoadingCache.Benchmarks/LookupBenchmarks.cs)
repeatedly reads integer key zero with one thread. All caches are prefilled.
Setup and teardown verify key presence and value. The candidate is the
[measured core](methodology.md). MemoryCache 11.0.1 accepts an object key
and therefore boxes the integer. BitFaster.Caching 2.6.1 uses its
ConcurrentLfuBuilder. The statistics flag applies only to LoadingCache
and MemoryCache. Dictionary is an unbounded ConcurrentDictionary. The
locked LRU is a separate reference implementation. Only the final two
methods use the asynchronous loading API.

The .NET 10.0.16 ShortRun job uses one launch, three warmup iterations
and three measurement iterations. Each row reports BenchmarkDotNet
overhead-adjusted results in ns/op and MemoryDiagnoser bytes/op.
The range covers the three measured iterations within a single process.
A displayed zero means that no allocation was resolved at this precision.
The timer excludes a final cleanup. These measurements are separate
from the [preboxed multi-process comparison](tables.md#resident-hits).
The [export](bdn.json.gz) includes the timer and overhead measurements.

Two initial attempts stopped during project discovery because multiple
archived solutions had identical project names. Neither attempt ran a
benchmark. The successful run used an isolated copy of the same benchmark
sources, SDK selection, build properties and package versions. Its project
referenced the frozen Release DLL directly. The generated benchmark's
core, BitFaster, MemoryCache and BenchmarkDotNet assemblies were compared
byte for byte by SHA-256 with the solution build. In a checkout with only
one copy of the project, the equivalent command after building is

```sh
dotnet benchmarks/LoadingCache.Benchmarks/bin/Release/net10.0/LoadingCache.Benchmarks.dll \
  --filter 'LoadingCache.Benchmarks.LookupBenchmarks.*' --job Short --keepFiles \
  --exporters json --artifacts /tmp/loadingcache-bdn
```

| Capacity | Stats | Method | Mean | Median | Range | B/op |
| ---: | --- | --- | ---: | ---: | ---: | ---: |
| 64 | off | Dictionary | 1.79 | 1.77 | 1.76–1.83 | 0.00 |
| 64 | off | LockedLru | 15.74 | 15.66 | 15.62–15.95 | 0.00 |
| 64 | off | MemoryCache | 24.25 | 24.23 | 24.06–24.45 | 24.00 |
| 64 | off | BitFaster | 12.80 | 12.82 | 12.67–12.92 | 0.00 |
| 64 | off | Manual | 10.08 | 10.07 | 10.06–10.11 | 0.00 |
| 64 | off | AsyncLoading | 11.74 | 11.74 | 11.72–11.76 | 0.00 |
| 64 | off | AsyncLoadingCancelable | 12.05 | 12.03 | 12.00–12.12 | 0.00 |
| 64 | on | Dictionary | 1.77 | 1.76 | 1.76–1.78 | 0.00 |
| 64 | on | LockedLru | 15.91 | 15.89 | 15.86–15.99 | 0.00 |
| 64 | on | MemoryCache | 25.02 | 24.99 | 24.88–25.18 | 24.00 |
| 64 | on | BitFaster | 13.37 | 13.32 | 13.11–13.68 | 0.00 |
| 64 | on | Manual | 14.50 | 14.56 | 14.36–14.59 | 0.00 |
| 64 | on | AsyncLoading | 15.68 | 15.64 | 15.60–15.81 | 0.00 |
| 64 | on | AsyncLoadingCancelable | 15.47 | 15.55 | 15.27–15.61 | 0.00 |
| 10,000 | off | Dictionary | 1.94 | 1.95 | 1.91–1.96 | 0.00 |
| 10,000 | off | LockedLru | 15.95 | 15.96 | 15.90–16.00 | 0.00 |
| 10,000 | off | MemoryCache | 24.23 | 24.27 | 24.09–24.32 | 24.00 |
| 10,000 | off | BitFaster | 12.65 | 12.61 | 12.60–12.74 | 0.00 |
| 10,000 | off | Manual | 10.51 | 10.48 | 10.47–10.57 | 0.00 |
| 10,000 | off | AsyncLoading | 12.22 | 12.20 | 12.19–12.26 | 0.00 |
| 10,000 | off | AsyncLoadingCancelable | 11.86 | 11.86 | 11.85–11.87 | 0.00 |
| 10,000 | on | Dictionary | 1.99 | 1.99 | 1.98–2.00 | 0.00 |
| 10,000 | on | LockedLru | 15.69 | 15.68 | 15.66–15.72 | 0.00 |
| 10,000 | on | MemoryCache | 24.37 | 24.37 | 24.35–24.41 | 24.00 |
| 10,000 | on | BitFaster | 13.01 | 13.16 | 12.72–13.16 | 0.00 |
| 10,000 | on | Manual | 14.41 | 14.34 | 14.34–14.55 | 0.00 |
| 10,000 | on | AsyncLoading | 16.91 | 16.91 | 16.87–16.95 | 0.00 |
| 10,000 | on | AsyncLoadingCancelable | 16.42 | 16.42 | 16.42–16.42 | 0.00 |
