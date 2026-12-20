# DI and Native AOT consumer smoke

`samples/LoadingCache.DiAotSmoke` is a small executable consumer for the
public DI integration. It targets `net8.0` and `net10.0` and exercises
the following host behaviour.

- The default and keyed (`"named"`) closed-generic registrations are separate
  DI-owned singletons.
- A different closed generic service (`ICache<int, string>`) is resolved as a
  typed registration.
- Every async load creates an `AsyncServiceScope` and resolves a scoped value.
  The smoke waits for that scoped value's `DisposeAsync` before it checks the
  create/dispose counts.
- Two callers share one same-key load, while cancellation of one caller only
  cancels that caller's wait.
- Disposing the root `ServiceProvider` disposes the cache and rejects a later
  cache operation.

The loader receives the cache-owned cancellation token. It does not capture a
request token or a scoped service. The smoke's `TaskCompletionSource` gate is
only a deterministic ordering aid for the shared-load cancellation check.

## Build and run

After a Release build of the solution, run the managed consumer from the repository root.

```sh
dotnet samples/LoadingCache.DiAotSmoke/bin/Release/net8.0/LoadingCache.DiAotSmoke.dll
dotnet samples/LoadingCache.DiAotSmoke/bin/Release/net10.0/LoadingCache.DiAotSmoke.dll
```

For trim and Native AOT, prepare the matching runtime-only hosts as described
in [the runner protocol](aot-validation.md). The DI subset publishes and
executes four self-contained applications on macOS arm64.

```sh
uv run --no-project python tools/aot-smoke.py --sample di \
  --output "artifacts/di-aot-smoke/$(date +%Y%m%d-%H%M%S)"
```

The runner captures the actual input assemblies during publish. Read the
resolved compiler and runtime packages from the assets evidence. A printed
framework description alone only identifies the executing runtime.
See [0.5 local results](benchmarks/redesign-20261219/candidate/validation.md#packages-and-native-smoke) for
the selected builds and the net8 linker warning.

## Earlier checkpoint

The historical `artifacts/di-aot-smoke/results.json` used SDK 10.0.100
and `BuildProjectReferences=false`. It observed the input binary hashes
after the run. Its .NET 8.0.31 and 10.0.0 results apply only to those
prebuilt binaries. The source-integrated runner supersedes that procedure.
