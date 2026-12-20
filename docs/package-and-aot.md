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
  --version 0.5.0 --output "$run"
uv run --no-project python tools/package-consumers.py \
  --feed "$run/packages" --output "$run-consumers" \
  --core-id LoadingCache.LocalValidation \
  --di-id LoadingCache.Extensions.DependencyInjection.LocalValidation \
  --version 0.5.0
```

Check both package and symbol archives. A local pass still leaves remote
Source Link resolution and hosted checks for the actual revision.

## Trim and native consumers

Prepare the two runtime hosts in [the validation protocol](aot-validation.md).
Then run the full matrix on macOS arm64.

```sh
uv run --no-project python tools/aot-smoke.py \
  --output "artifacts/aot-smoke/$(date +%Y%m%d-%H%M%S)"
```

Each job builds from project references and checks the published application.
The core smoke exercises the public personalities, comparers, bulk reads,
weight limits, cancellation and publication. The [DI consumer](di-aot-smoke.md)
checks scoped loaders and lifetime management. Native jobs must observe
dynamic code disabled. Trimming and AOT analyzers remain enabled in the
library build.

See [0.5 local results](benchmarks/redesign-20261219/candidate/validation.md#packages-and-native-smoke) for
the exact runtimes, platform warnings and outstanding checks. Earlier
release results are recorded under their own revisions in the ledger.
