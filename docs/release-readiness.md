# Release readiness

**0.8.0 is experimental.** The public API matches 0.7.0 and may change
before 1.0. The release has no support SLA.

## Upgrading from 0.7.0

Changing a fixed TTL or TTI now takes constant work per publication
attempt. A shorter limit hides expired entries immediately under
precise checks. A longer limit can keep a retained entry alive until
removal commits. Physical cleanup still takes work proportional to the
entries it examines. See [expiry semantics](semantics.md#expiration-and-refresh)
and the [changelog](../CHANGELOG.md).

## 0.8.0 coverage

The [local checks](benchmarks/churn-0.8/release.md) identify the tested
sources and binaries on macOS arm64. For the merged source, see
[Correctness](https://github.com/awe123343-org/LoadingCache.Net/actions/workflows/ci.yml)
and [NuGet release](https://github.com/awe123343-org/LoadingCache.Net/actions/workflows/publish-nuget.yml).
The release workflow builds and tests the packages before uploading them.

| Check               | Local evidence                                                                                                                                                      |
| ------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| API and correctness | Unchanged baselines. All 3,951 core, DI and stress results passed on .NET 8, 10 and 11. The .NET 10 Workstation repeat passed 1,306 core and stress tests.          |
| Loading admission   | All 12 runs passed. Worst normal p99 was 41.28 ms against 250 ms.                                                                                                   |
| Stability           | All twelve 30-minute cases passed. The eight-hour .NET 10 run completed 44.5 billion operations. Retained memory grew by 12,510 B/hour against 1 MiB/hour.          |
| Packaging           | Six package consumers and eight trim and Native AOT checks passed. The .NET 8 native builds warned about `-ld_classic`. AOT outside macOS arm64 remains unverified. |

## Performance limits

- [Server GC results](benchmarks/churn-0.8/README.md) and
  [expiry measurements](benchmarks/churn-0.8/fixed-maintenance.md)
  show gains under concurrent writes. Single-writer loads still trail
  Caffeine. Some concurrent reads with TTI enabled regressed.
- The [paired profiles](benchmarks/churn-0.8/release.md#server-gc-regression-profiles)
  showed no repeated cost increase above 10% across all three rounds.
  Size churn CPU remains inconclusive.
- The [resident HTTP budget](benchmarks/churn-0.8/release.md#resident-http-service)
  remains **inconclusive**. Identical controls varied by more than 5%.
  The client rejected 113 arrivals in one .NET 10 TTI run.

The [performance requirements](v1-performance-gates.md) and
[acceptance matrix](acceptance-matrix.md) still apply to 1.0. See the
[0.7.0 release ledger](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.7.0/docs/release-readiness.md)
for the previous version.
