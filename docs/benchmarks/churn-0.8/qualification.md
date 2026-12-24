# Local verification of the 0.8 candidate

[Performance results](README.md) · [Frozen inputs](method.md#frozen-inputs)

All results here are local to macOS arm64. The runtime code is
[86e62d4](https://github.com/awe123343-org/LoadingCache.Net/commit/86e62d43d4bf787ff2fa107f723c2d2a2525e4c6).
The branch keeps the package version unchanged. No hosted PR checks or
release qualification are implied.

## Managed and native checks

| Check | Result |
| --- | --- |
| Release solution build, SDK 11.0.101 | Passed with warnings as errors |
| Release tests on .NET 8.0.34, 10.0.16 and 11.0.1 | 1,239 core, 11 DI and 12 stress on each, zero skipped |
| Debug on .NET 10.0.16 | 1,239 core passed |
| API baseline and verifier self-test | Passed |
| Source consumers and sample hosts | Three runtimes and three hosts passed |
| Local package checks | Core and DI consumers passed on all three runtimes |
| Trimming and Native AOT, osx-arm64 | Core and DI passed both modes on .NET 8 and 10 |
| Native AOT on other targets | Not run |

The [large-cache stress test](../../../tests/LoadingCache.StressTests/LargeCacheChurnTests.cs)
uses eight writers with four keys per hash and an 8,192-key shared set.
Both cases check the values and policy after two capacities of writes.
The timed case also advances a manual clock and checks that every
resident expires. All three stress runs loaded the measured library.

## Loading under pressure

The [loading probe](../../../tools/LoadingCache.ServiceProbe/loading.py)
ran six processes per runtime, three per statistics setting. Its
validator rejected all 23 faulty inputs on each runtime. The
[process records](admission.csv) include the SHA-256 of each local
report. Every process loaded the same library as the stream benchmarks.

| Runtime | Normal completed / offered | Range of process p99, ms | Budget, ms |
| --- | ---: | ---: | ---: |
| .NET 8.0.34 | 36,000 / 36,000 | 26.63–31.43 | 250 |
| .NET 10.0.16 | 36,000 / 36,000 | 27.41–36.15 | 250 |

Each burst peaked at eight concurrent backend executions, rejected
24 excess requests and completed 64 recovery requests. Fan-in and
expiry refresh each invoked the backend once per process. These
checks cover loading and admission. The resident service has a separate
[5% budget](../../v1-performance-gates.md).
