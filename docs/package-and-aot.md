# Package and Native AOT validation

Both managed packages ship a single net8.0 asset. Verify real consumers on
.NET 8, 10 and 11. Native AOT has separate platform qualification. See
[the release ledger](release-readiness.md) and [publishing](nuget-publishing.md).

## Package-only consumers

From the repository root, create a local feed and compile the consumers
against those packages. The validation IDs and metadata keep this operation
independent of the release input.

```sh
run="artifacts/package/$(date +%Y%m%d-%H%M%S)"
uv run --no-project python tools/pack-release.py --local-validation \
  --version "$(head -n 1 VERSION)" --output "$run"
uv run --no-project python tools/package-consumers.py \
  --feed "$run/packages" --output "$run-consumers" \
  --core-id LoadingCache.LocalValidation \
  --di-id LoadingCache.Extensions.DependencyInjection.LocalValidation \
  --version "$(head -n 1 VERSION)"
```

Check both package and symbol archives. A local pass still leaves remote
Source Link resolution and hosted checks for the actual revision.

## Trim and native consumers

The default `tools/aot-smoke.py` matrix publishes and runs eight
self-contained `osx-arm64` apps. Each of the core and DI samples runs
trimmed and Native AOT for `net8.0` and `net10.0`. Keep NuGet audit enabled.

Extract the matching runtime-only archives into `artifacts/runtime-8.0.34`
and `artifacts/runtime-10.0.16` with `dotnet` at the root of each. Check the
pins in [the runner](../tools/aot-smoke.py) when updating the runtimes.
The SDK drives the build. The runner selects the matching runtime host
for linker and compiler child processes through `_DotNetHostDirectory`.

```sh
uv run --no-project python tools/aot-smoke.py \
  --output "artifacts/aot-smoke/$(date +%Y%m%d-%H%M%S)"
```

Use `--sample di` to limit the run to DI, or `--quick --sample core` for
one trimmed .NET 10 job. Always use a fresh output directory.

- The core sample checks all four interfaces, comparers, bulk reads,
  weight limits, cancellation and publication.
- The DI sample checks named and typed singletons, async scope disposal,
  shared loads, caller cancellation and root service-provider disposal.
- Inspect `results.json` for the source manifest, DLL and PDB hashes
  captured during publish, compiler and runtime packs, output hashes and
  execution results. The runner checks the runtime and Arm64 architecture.
  Native applications must report dynamic code disabled.

See the [0.7 results and warnings](benchmarks/foundation-0.7/qualification.md#packages-trimming-and-native-aot)
for the scope of local verification.
