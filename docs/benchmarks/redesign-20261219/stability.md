# Stability of 0.5.0

## Independent writes on build P

On 20 December 2026 the [release image](parallel/validation.md)
passed all 12 macOS arm64 fixtures in the [frozen profile](../../v1-endurance-profile.md).
The six .NET 8.0.34 [fixtures](parallel/soak.csv) ran concurrently
and completed 660,387,328 operations. The six .NET 10.0.16 fixtures
then completed 932,965,632 operations.
Each ran for at least 1,800 seconds. Totals count workload-complete
records once. Both runtimes used identical source and core digests.

**Eight-hour endurance passed.** The same .NET 10.0.16 process ran from
09:20:07 to 17:20:07 UTC without interruption (28,800.023 seconds). It
completed 28,915,454,976 operations and 3,529,773 clear rounds in 96
cycles. The admission limits accounted for 310,609,115 expected rejections.
The maximum observed loader peak was four per cache. The largest sampled
notification queue was one. The probe checks progress and retention.
Use the [fixed streams](parallel.md) for throughput comparisons.

| Retention check | Observed | Limit |
| --- | ---: | ---: |
| Post-warmup samples | 92 | At least 60 |
| First complete window | 1,384,976 B | Baseline |
| Maximum median growth above baseline | 142,904 B | 16 MiB |
| Linear trend | +12,286 B/hour | 1 MiB/hour |
| Old targets still reachable | 0 across 96 observations | No two consecutive positives |

The analysis excludes four warmup cycles. Eighteen complete windows of
five post-disposal GC samples determine the slope. The last two samples
stay in the record. The exercise covers four cache interfaces with
listeners and load limits. The [independent-writer histories](parallel/validation.md#concurrency-and-policy)
cover the eligibility-specific races separately.

The [archived records](parallel/stability.jsonl.gz) contain the two
input identities, fixture results, command exits, per-cycle totals,
retention samples, terminal result and manifest digests. Both runners
exited 0. Their recorded base is `67ae5c7` with the measured changes
later committed as `db136a5`. The deployment inputs and runtime files
matched on exit. All 77 source files matched that commit byte for byte.
The measured Release core is
`dcd77a95fc305f874fe9cb9368303ff148d3ed1044f2e03a5701e4493e86fa25`.
Run `uv run --no-project python docs/benchmarks/redesign-20261219/verify.py`
from the checkout to cross-check the fixture table and recompute the trend.

## Historical build I

The [profile](../../v1-endurance-profile.md) requires six 30-minute
fixtures per runtime on .NET 8 and 10 and one continuous eight-hour
endurance run. The short tests on macOS and Linux passed on I. The macOS
runner smoke on both runtimes also passed.

On 20 December 2026, all six macOS arm64 fixtures ran for at least
1,800 seconds per runtime. The runner verified six passes on 8.0.34
(657,198,848 operations) and six on 10.0.16 (935,169,792 operations).
These totals come from the workload-complete rows.

**Endurance incomplete.** The .NET 10 run began at 04:09 UTC.
We interrupted it at 05:19 UTC to reopen the writer architecture.
The runner recorded `KeyboardInterrupt` and exited with status 130.
The last complete progress record reported 4,180 seconds and
4,106,324,480 operations. Thirteen retention observations cannot
qualify this build. The interrupted run earns no time toward a later
attempt. These records apply only to the [I binary](final.md).
See the [release ledger](../../release-readiness.md).
