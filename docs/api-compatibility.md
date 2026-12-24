# Public API and behaviour baseline

The core and DI packages have [checked-in reference signatures](../tools/LoadingCache.ApiBaseline/baselines/).
The 0.7.0 public API matches 0.6.0. Users upgrading from 0.2 or earlier
should follow the [migration guide](migration-0.5.md) and rebuild.

## Mechanical check

`LoadingCache.ApiBaseline` uses Roslyn's metadata importer and symbol formatter
from the installed SDK selected by `global.json`. It does not load the library
for execution, hand-decode signatures, or add a dependency to either shipped
package. The check records the actual compiler version/hash,
reference assembly hashes, input argv, baseline hashes and match result.

The snapshot covers externally visible types, public/protected members,
constructors and accessors, base classes, implemented interfaces, generic
variance/constraints, nullable annotations, parameter names/default values,
constants and contract attributes (including parameter and return attributes).
Compiler metadata for nullable context is represented by decoded signatures;
implementation-only state-machine/compiler-generated attributes are excluded.
Internal/private implementation changes are outside the baseline. Any addition,
removal or alteration fails exact comparison until reviewed; `write` is an
explicit update command, never an automatic part of `check`.

Run `dotnet build LoadingCache.slnx -c Release` with the repository SDK.
Use the “Verify public API baseline against resolved compile references”
step in [CI](../.github/workflows/ci.yml) to run the mutation self-test and
compare both reference assemblies. The step runs this query at the repository
root to get the actual framework, DI, annotation and project references.

```sh
dotnet msbuild src/LoadingCache.Extensions.DependencyInjection/LoadingCache.Extensions.DependencyInjection.csproj \
  -t:ResolveReferences -p:Configuration=Release -getItem:ReferencePath
```

The check uses the parent directories of those paths. Use the references from the build under review.

For the initial reviewed snapshot, replace `check` with `write`, then run `check`.
The self-test emits small real assemblies and confirms detection of nullable,
optional-default, generic-constraint, parameter-name, accessor visibility,
flow-annotation, method visibility, sealed/abstract type and init-only changes; it confirms a private method-body
change is ignored. This validates the emitter's advertised boundaries, not the
cache implementation. A baseline mismatch prints removed/added signatures and
exits nonzero. Unavailable direct assembly references fail instead of silently
falling back to the host's framework.

This is a strict API-surface review gate, not proof that every unchanged signature
is behaviorally or binary compatible. After a published stable package exists,
also compare packed assets against that real release with the SDK's package/API
compatibility validation. No fictional previously published baseline is used.

## Behaviour and versioning policy

While experimental, review every intentional API or behaviour change and update
the related documentation, regression and baseline together. Before 1.0,
freeze the candidate surface and record the final-source test results.
Starting with 1.0, breaking documented source/binary contracts or behaviour needs
a major version; compatible API additions use minor versions, and fixes that
preserve those contracts use patch versions. An internal performance optimisation
does not authorize changing expiration, cancellation, identity or ownership.

`CacheBuilder<TKey,TValue>.EnableCoarseExpirationChecks()` is an additive, explicit opt-in API. Default expiration semantics remain unchanged. Eligible fixed-TTL value lookups can detect expiry late without an upper bound; TTI and all precise engine work retain their existing contracts. Custom `TimeProvider` combinations fail at Build. The compiler API baseline includes this method; its behaviour and example are in [semantics](semantics.md), with the decision in [ADR-0017](adr/0017-coarse-ttl-checks.md).

Existing behaviour acceptance remains authoritative:

| Contract                                                          | Documentation and representative regressions                                                                                                                                                  |
| ----------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Four personalities, options, null/loader behaviour                | `docs/semantics.md`; `LoadingCacheContractTests`, `EnginePersonalityTests`                                                                                                                    |
| Caller-only cancellation, single flight, stale completion fencing | `docs/concurrency.md`; contract/publication/flight-finalization regression fixtures                                                                                                           |
| Expiration, refresh, loader/maintenance bounds, shutdown          | `docs/semantics.md`, `docs/resource-model.md`; fixed/variable expiry, refresh, timeout and maintenance regressions                                                                            |
| Package-facing supported use                                      | `tests/LoadingCache.PackageTests/Program.cs`, linked `LoaderContractSmoke.cs` and `NativePolicySmoke.cs`; four personalities, weak references, bulk, metrics, ownership and policy operations |
| DI and AOT                                                        | DI consumer and `samples/LoadingCache.DiAotSmoke`; final candidate package/trim/native runs on each claimed platform                                                                          |

Passing the API check cannot substitute for these tests or the other
[V1 release gates](v1-performance-gates.md). Runtime and platform evidence must
remain tied to the exact candidate.
