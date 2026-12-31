# Benchmark methodology

For 0.9.2, start with the [Server GC comparison protocol](benchmarks/runtime-0.9.2/method.md).
Compare completed and suspended loads separately. Use continuous writers
for long waits and a separate cold fill for directory growth. The
[admission and contention controls](benchmarks/runtime-0.9.2/controls.md)
include cases where faster operations cost more misses or CPU.
The [HTTP workload with an origin](benchmarks/runtime-0.9.2/traffic.md)
exercises weighted caches, coalescing and expiration. The
[resident service profile](v1-service-profile.md) remains the test
of the 5% overhead budget.

For the [0.8 performance review](benchmarks/churn-0.8/README.md),
use **Server GC** as the primary target. The
[paired matrix](benchmarks/churn-0.8/server-results.md) compares
the candidate and 0.7.0 on .NET 8 and 10 against Caffeine.
The [protocol](benchmarks/churn-0.8/server-method.md) defines the
workloads and timing boundaries. Check the [24 shared-key cases](benchmarks/churn-0.8/server-shared.md)
for services combining hot reads with expiration, weights or listeners.
Check [moving hot sets](benchmarks/churn-0.8/server-shift.md) before
accepting a change to read batching. Use the
[Workstation GC results](benchmarks/churn-0.8/workstation.md)
as a secondary regression check.

For the [0.7 results](benchmarks/foundation-0.7/candidate.md),
the [measurement protocol](benchmarks/foundation-0.7/method.md) identifies
the hardware, runtimes, builds, GC settings, warmups and commands.
Use the [self-comparison](benchmarks/foundation-0.7/self.md) to judge
regressions and [matched traces](benchmarks/foundation-0.7/policy.md)
to compare admission at equal capacity.

## Separate experiments

| Experiment              | Controls                                                                                                                    | Outputs                                                                                  |
| ----------------------- | --------------------------------------------------------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------- |
| Lookup cost             | Resident hot set; ConcurrentDictionary as a functionality lower bound, locked LRU, IMemoryCache, BitFaster and LoadingCache | ns/op, allocation and GC; token and statistics configurations                            |
| Concurrency and latency | One, several, CPU-count and oversubscribed readers; one-hot, uniform, pre-generated Zipf and mixed mutation                 | Throughput and directly sampled p50/p95/p99, queue delay, capacity overshoot and backlog |
| Policy quality          | Identical traces through LRU, SLRU, fixed/adaptive W-TinyLFU and BitFaster                                                  | Hit ratio, admission, ageing and miss-ratio curves; not identical victims                |
| Backend suppression     | Same-key fan-in, distinct misses, completed/gated loaders, TTL churn and refresh                                            | Backend invocations, request accounting, rejection, latency and retained resources       |

Pre-generate keys and request data, consume results and keep setup out of the measured section. Scan, changing hot sets, skew, expiration and failed refresh exercise different mechanisms. Network mocks, random-number generation and console output must not dominate a purported lookup measurement. HybridCache/FusionCache are relevant only where population semantics are comparable.

Aggregate wall time divided by completed operations is inverse throughput, not a request-latency distribution. Closed-loop latency includes its stated driver costs but omits independent arrival pressure and suffers coordinated omission. An open-loop harness must use scheduled arrival times, include queue delay and count every rejected or dropped request. Never derive p99 from a mean or present a closed-loop saturated run as an overload SLA.

Measure retained bytes separately from allocations: use isolated processes, fixed warm-up/quiescence, an empty-cache baseline and root/heap inspection. Record capacity, key/value types and active loaders. Weak-reference checks must isolate JIT lifetimes; one forced collection is insufficient evidence of bounded retention.

## Comparing results

- Run Release binaries without a debugger. Record source and binary identity,
  runtime, architecture, CPU, GC, warmup, capacity, occupancy and worker count.
  Keep statistics and expiry settings matched. A CI smoke run checks execution only.
- Separate single-writer batches from simultaneous callers. Measure cleanup
  and callback work, and count actual evictions and backend calls. Report
  throughput, CPU, GC pauses, allocation and retained memory separately.
- Report independent process medians and ranges. Compare identical controls
  before attributing small changes to code. Use the [service profile](v1-service-profile.md)
  for request tails and the [loading profile](v1-loading-admission-profile.md)
  for misses, timeouts and recovery.
- Apply the [release gates](v1-performance-gates.md). Keep inconclusive results
  and failed runs with the build that produced them.

## Running the load harness

See the [benchmark project](../benchmarks/LoadingCache.Benchmarks/README.md)
and [load harness](../tools/LoadingCache.LoadHarness/README.md).

```sh
dotnet run --project tools/LoadingCache.LoadHarness -c Release -f net10.0 -- --scenario resident --concurrency 4 --operations 10000 --capacity 128
dotnet run --project tools/LoadingCache.LoadHarness -c Release -f net10.0 -- --scenario mixed --concurrency 4 --operations 10000 --capacity 128 --statistics --cancelable
dotnet run --project tools/LoadingCache.LoadHarness -c Release -f net10.0 -- --scenario fan-in --concurrency 100 --operations 10000 --statistics
```

## Earlier measurements

The [v0.6.0 archive](https://github.com/awe123343-org/LoadingCache.Net/tree/v0.6.0/docs/benchmarks)
keeps the original reports, raw archives and verification scripts together.
Use the archived code to reproduce those results. For a local copy run
`git archive v0.6.0 docs/benchmarks | tar -x -C <empty-directory>`.

- [0.6.0 comparison](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/benchmarks/parity-20261221/README.md) and [rejected experiments](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/benchmarks/parity-20261221/next.md)
- [0.5.0 concurrent mutations](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/benchmarks/redesign-20261219/parallel.md) and [scaling protocol](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/benchmarks/scaling-20261219/methodology.md)
- [MemoryCache](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/benchmarks/parallel-resident-put-20260916/README.md), [Caffeine](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/benchmarks/latest-20260914/README.md) and [Guava](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/benchmarks/guava-read-20260913/README.md)
- [Earlier controls and rejected changes](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/benchmark-methodology.md#rejected-experiments-and-unresolved-causes), [performance survey](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/performance-gaps-20260930.md) and [write-path alternatives](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/write-path-options-20261002.md)
