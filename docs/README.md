# Documentation

Start with the [project README](../README.md) for installation and an example. The API is prerelease; implementation, benchmark results and release qualification are separate claims.

## Using the cache

The [changelog](../CHANGELOG.md) covers behaviour changes. Follow the
[0.5 migration guide](migration-0.5.md) when upgrading from 0.2 or earlier.

| Topic                                                | Guide                                                                                |
| ---------------------------------------------------- | ------------------------------------------------------------------------------------ |
| Features and legal combinations                      | [Feature matrix](feature-matrix.md), [Caffeine differences](caffeine-differences.md) |
| Cancellation, refresh, invalidation and shutdown     | [Operation semantics](semantics.md)                                                  |
| Bulk loading, weak references, listeners and metrics | [Population and diagnostics](population-and-diagnostics.md)                          |
| Dictionary views, memory pressure and value leases   | [Native policies and ownership](native-policies-and-ownership.md)                    |
| Typed/named singleton registration                   | [Dependency injection](dependency-injection.md)                                      |
| ASP.NET Core, gRPC and Worker examples               | [Host samples](host-samples.md)                                                      |

## Performance and qualification

- [0.9.2 Server GC comparison](benchmarks/runtime-0.9.2/README.md), [memory and contention experiments](benchmarks/runtime-0.9.2/controls.md) and [service traffic](benchmarks/runtime-0.9.2/traffic.md)
- [0.9.1 weighted reads and fixed expiry](benchmarks/reuse-0.9.1/README.md)
- [0.9 Server GC results](benchmarks/weighted-0.9/README.md), [admission quality](benchmarks/weighted-0.9/quality.csv) and [experiments](benchmarks/weighted-0.9/controls.md)
- [0.8 Server GC results](benchmarks/churn-0.8/README.md), [fixed expiration and contention](benchmarks/churn-0.8/fixed-maintenance.md) and [Workstation GC checks](benchmarks/churn-0.8/workstation.md)
- [0.7 results](benchmarks/foundation-0.7/candidate.md), [regressions](benchmarks/foundation-0.7/self.md) and [hit rates](benchmarks/foundation-0.7/policy.md)
- [Release readiness](release-readiness.md), [0.9.2 release checks](benchmarks/runtime-0.9.2/release.md) and [performance gates](v1-performance-gates.md)
- [Benchmark methodology and earlier studies](benchmark-methodology.md), [simulator results](simulator-results.md) and [benchmark tools](../benchmarks/LoadingCache.Benchmarks/README.md)

## Contributing and releasing

- [Contribution workflow](../CONTRIBUTING.md) and [formatting](formatting.md)
- [Concurrency](concurrency.md), [resource bounds](resource-model.md), [acceptance matrix](acceptance-matrix.md)
- [Architecture decisions](adr/README.md), [research](research.md), [source provenance](upstream-map.md)
- [Package and AOT validation](package-and-aot.md), [NuGet publishing](nuget-publishing.md)
- [Compatibility](compatibility.md), [security reporting](../SECURITY.md), [changelog](../CHANGELOG.md)
