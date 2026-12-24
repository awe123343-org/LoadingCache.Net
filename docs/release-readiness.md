# Release readiness

**0.7.0 is experimental.** The public API matches 0.6.0 and may change
before 1.0. The release has no support SLA.

## 0.7.0 coverage

The [local qualification](benchmarks/foundation-0.7/qualification.md)
identifies the tested binaries on macOS arm64. For the exact commit
that ships, check [Correctness](https://github.com/awe123343-org/LoadingCache.Net/actions/workflows/ci.yml)
and the [NuGet release](https://github.com/awe123343-org/LoadingCache.Net/actions/workflows/publish-nuget.yml).
The release workflow validates the merged source and runs consumers
against the packages before uploading them.

| Check               | Local evidence                                                                                                                                                                                   |
| ------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| API and correctness | Unchanged reference baselines. All 3,729 core, DI and stress results passed across .NET 8, 10 and 11.                                                                                            |
| Loading admission   | 12 runs passed on .NET 8 and 10. Worst normal p99 was 36.86 ms against 250 ms.                                                                                                                   |
| Stability           | All twelve 30-minute soaks passed. Eight hours on .NET 10 completed 45.8 billion operations. Retained memory grew by 12,711 B/hour against a 1 MiB/hour limit.                                   |
| Packaging           | Six package consumers passed. Eight trim and Native AOT runs passed on macOS arm64. Both .NET 8 native jobs emitted a linker warning about `-ld_classic`. Other AOT platforms remain unverified. |

## Performance limits

- [Churn and expiry](benchmarks/foundation-0.7/candidate.md) improved on
  .NET 10. Single-writer fresh loads and shared-key traffic still trail
  Caffeine on this host. The application selects the GC.
- [Paired tests](benchmarks/foundation-0.7/self.md) found slower resident
  reads, mixed mutations below capacity and .NET 8 size churn. No increase
  over 10% repeated. Two .NET 8 CPU results remain **inconclusive**.
- The [resident HTTP study](benchmarks/foundation-0.7/service.md) completed
  3.6 million requests. Even identical uncached controls exceeded the 5%
  p99 precision threshold. The budget remains **inconclusive**.

The [performance requirements](v1-performance-gates.md) and
[acceptance matrix](acceptance-matrix.md) still apply to 1.0. Verify
runtime, architecture and platform coverage on the proposed release.

## Upgrading from 0.6.0

In 0.6.0 an asynchronous removal in transit could be absent from
`NotificationStatistics` even after producers stopped. Version 0.7.0
accounts for the entire batch during transfer. The [reproduction](benchmarks/foundation-0.7/notifications.md#a-reproducible-empty-snapshot)
uses the published 0.6.0 DLL. The fix passed 11,904 post-drain checks.
A bounded removal queue can still drop events under pressure.

See the [0.6.0 release ledger](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/release-readiness.md)
for earlier qualification results, failed runs and their original limits.
