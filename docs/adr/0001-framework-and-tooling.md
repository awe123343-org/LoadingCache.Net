# ADR-0001 — .NET 8 baseline and development tooling

Accepted 12 September 2026. The [compatibility policy](../compatibility.md)
covers target-specific dependency constraints.

Ship a single `net8.0` asset per package. The implementation is shared
across .NET 8, 10 and 11. Run tests and package consumers on each runtime.
Use the SDK in [global.json](../../global.json) with C# 12.

TUnit runs each case independently on Microsoft.Testing.Platform. Limit
core test parallelism to `max(2, ProcessorCount)` by default. At four
times the CPU count, ten watchdogs failed on .NET 8. Process-wide GC
controls stay in a separate allocation probe to isolate concurrent tests.

FluentAssertions was upgraded to 8.11.0 on 19 September 2026 with explicit maintainer approval. It is used only to test this open-source project under the Xceed Community licence, rather than Apache-2.0. All references are private development dependencies; neither published package references or redistributes it. The Renovate major-version restriction remains removed. See the [upstream licence](https://github.com/fluentassertions/fluentassertions/blob/9ed9dc02c47e6ad6bb0b00401fe8ab21b6fd60eb/LICENSE).

Use [repository-local formatting tools](../formatting.md). The
[dependency evidence](../dependency-evidence.json) records the versions
and licences reviewed at adoption.
