# Stability of 0.5.0

## Independent writes on build P

On 20 December 2026 the [release image](parallel/validation.md)
passed all 12 macOS arm64 fixtures in the [frozen profile](../../v1-endurance-profile.md).
The six .NET 8.0.34 [fixtures](parallel/soak.csv) ran concurrently
and completed 660,387,328 operations. The six .NET 10.0.16 fixtures
then completed 932,965,632 operations.
Each ran for at least 1,800 seconds. Totals count workload-complete
records once. Both runtimes used identical source and core digests.

**Endurance pending at handoff.** A separate .NET 10 process started at
09:20:07 UTC. Only 28,800 continuous seconds on build P followed by
a passing retention analysis and verified manifests will qualify.
The original host stores the run in
`artifacts/perf-scaling-20261219/stability-10-allP`. Check
`heartbeat.jsonl` and `endurance.log` for progress. Use the terminal
`summary.json` and `evidence-manifest.json` for the decision. The
recorded HEAD is `67ae5c7` with the measured working-tree changes.
The runner compares source bytes again on exit. Use another checkout
for edits while it runs.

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
