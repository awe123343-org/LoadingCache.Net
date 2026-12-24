# Compatibility policy

Both packages ship one `net8.0` assembly. Tests and consumers target
.NET 8, 10 and 11. The [SDK pin](../global.json) controls development.
A newer SDK does not raise the runtime minimum. Binary compatibility
and runtime servicing have separate lifecycles.

The API may change before 1.0. Use the [API baseline](api-compatibility.md)
to review signatures and [release readiness](release-readiness.md) to
check actual platforms. Native AOT requires a publish and execution on
each claimed platform. Managed package verification runs independently.

## Dependency upgrades

The DI package uses the Microsoft.Extensions line selected for `net8.0`.
Keep its compatibility cap separate from packages for newer targets.
Retain the .NET 10 consumer runtime in CI when updating the SDK.
Dependency support warnings fail correctness and package-consumer builds.

The [test-only workaround](../tests/TUnit.Net8Compatibility.props) supplies
`Microsoft.Bcl.AsyncInterfaces` for TUnit on .NET 8. Its private reference
and file-scoped Renovate rule keep the cap local. Remove the imports, file
and rule together once upstream supplies the dependency and all .NET 8
tests pass without the workaround.
