# Documentation

Start with the [project README](../README.md) for installation and an example. The API is prerelease; implementation, benchmark results and release qualification are separate claims.

## Using the cache

See the [changelog](../CHANGELOG.md) for 0.6 contract changes, the
[0.5 migration guide](migration-0.5.md) for API changes and
[ADR 0018](adr/0018-entry-ownership.md) for the API decisions.
[ADR 0019](adr/0019-independent-key-writes.md) explains key ownership,
and [ADR 0020](adr/0020-latest-state-policy.md) policy maintenance and the
remaining coordinated configurations.

| Topic                                                | Guide                                                                                |
| ---------------------------------------------------- | ------------------------------------------------------------------------------------ |
| Features and legal combinations                      | [Feature matrix](feature-matrix.md), [Caffeine differences](caffeine-differences.md) |
| Cancellation, refresh, invalidation and shutdown     | [Operation semantics](semantics.md)                                                  |
| Bulk loading, weak references, listeners and metrics | [Population and diagnostics](population-and-diagnostics.md)                          |
| Dictionary views, memory pressure and value leases   | [Native policies and ownership](native-policies-and-ownership.md)                    |
| Typed/named singleton registration                   | [Dependency injection](dependency-injection.md)                                      |
| ASP.NET Core, gRPC and Worker examples               | [Host samples](host-samples.md)                                                      |

## Results and qualification

- [0.6 comparison with Caffeine](benchmarks/parity-20261221/README.md), [qualification](benchmarks/parity-20261221/qualification.md) and [work left for 0.7.0](benchmarks/parity-20261221/next.md)
- [0.5 concurrent writes and qualification](benchmarks/redesign-20261219/parallel.md)
- [Earlier performance and memory controls](benchmarks/redesign-20261219/final.md)
- [Intermediate engine measurements](benchmarks/scaling-20261219/README.md)
- [MemoryCache comparison](benchmarks/parallel-resident-put-20260916/README.md), [Caffeine matrix](benchmarks/latest-20260914/README.md), [Guava read comparison](benchmarks/guava-read-20260913/README.md)
- [Benchmark methodology](benchmark-methodology.md), [simulator results](simulator-results.md), [benchmark tools](../benchmarks/LoadingCache.Benchmarks/README.md)
- [V1 acceptance gates](v1-performance-gates.md), [endurance protocol](v1-endurance-profile.md), [stability results](v1-stability-results-20260918.md)
- [Resident service precision limits](v1-service-precision-diagnostic-20260918.md), [release readiness and remaining gaps](release-readiness.md), [performance gaps and next steps](performance-gaps-20260930.md), [write-path options](write-path-options-20261002.md)

Dated evidence retains its original source identity, including failed runs. Older results do not qualify later code; stress totals are not throughput comparisons.

## Contributing and releasing

- [Contribution workflow](../CONTRIBUTING.md) and [formatting](formatting.md)
- [Concurrency](concurrency.md), [resource bounds](resource-model.md), [acceptance matrix](acceptance-matrix.md)
- [Architecture decisions](adr/README.md), [research](research.md), [source provenance](upstream-map.md)
- [Package and AOT validation](package-and-aot.md), [NuGet publishing](nuget-publishing.md)
- [Compatibility](compatibility.md), [security reporting](../SECURITY.md), [changelog](../CHANGELOG.md)
