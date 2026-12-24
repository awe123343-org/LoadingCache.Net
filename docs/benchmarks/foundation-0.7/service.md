# Resident HTTP budget

**Inconclusive on both runtimes.** All 3,600,000 measured requests
completed with a valid response. Zero loads, rejections, timeouts or
failed requests. Every pair of identical no-cache controls exceeded the
5% p99 precision limit. This experiment cannot resolve the incremental
cost of a cache lookup to that precision.

## Formal run

On 23 December 2026 UTC the [second local build](method.md) ran the
[resident profile](../../v1-service-profile.md) once on each runtime.
One validated readiness GET to the business route preceded each warmup.
No scheduled warmup request was removed. All 60 readiness requests and
1,200,000 warmup requests succeeded. See the earlier
[cold-start diagnostic](diagnostics.md#resident-service-readiness).

Each arm used a fresh host and client on the same M1 Pro. At 2,000
requests/s each arm offered 20,000 warmup and 60,000 measured requests.
Server CPU includes final maintenance. Latency runs from scheduled
arrival through response validation. The [arm records](service-arms.csv)
include CPU seconds, CPU seconds/request, p50, p99, outcomes and raw
SHA-256. The [paired results](service-pairs.csv) report the signed
change in percent, second divided by first minus one. The decision
uses the absolute changes for A/A. All six comparisons must pass on a
runtime, covering both metrics for its three pairs.

| Runtime | A/A pair | p99 A, ms | p99 B, ms | CPU change | p99 change |
| ------- | -------: | --------: | --------: | ---------: | ---------: |
| 8.0.34  |        1 |      4.75 |      4.11 |     +0.00% |    −13.53% |
| 8.0.34  |        2 |     22.26 |      2.15 |     +1.72% |    −90.34% |
| 8.0.34  |        3 |      2.09 |      2.61 |    +12.34% |    +25.05% |
| 10.0.16 |        1 |      9.40 |      7.60 |     +1.25% |    −19.21% |
| 10.0.16 |        2 |      8.52 |     10.27 |     +4.14% |    +20.66% |
| 10.0.16 |        3 |      8.04 |      5.52 |     −0.82% |    −31.31% |

The .NET 8 control with a 22.26 ms p99 had 129 consecutive arrivals in
its tail. Three seconds of that 30-second run accounted for 77.9% of
requests at or above its p99. The corresponding share ranged from 37.6%
to 61.9% across the six .NET 10 controls. The [per-second observations](service-tail.csv)
use the scheduled second for each request.

The twelve cache/control pairs on .NET 8 ranged from −7.55% to +4.77%
in CPU/request and −73.8% to +42.5% in p99. On .NET 10 these ranges
were −17.09% to +7.38% and −44.7% to +211.4%. No pair was dropped or
rerun. Neither the best pair nor the worst establishes a cache effect.

The coordinator verified unchanged inputs, executing assembly hashes,
runtime and sources. Independent checks recomputed each p99 from all
successful raw ticks and each ratio from the arms. The measured
`LoadingCache.ServiceProbe.dll` files had the following SHA-256 digests.

- .NET 8.0.34 `1311686225e6a05e7d921267f6a8762d07b1c325437e42be7b808a43b9d2b8df`
- .NET 10.0.16 `955ce8ddcc8ebf4d1d2fc4578bcfd2640fcc157d5c25887e39eb73a831082d36`

## What the client did before sending

The client schedules an arrival every 500 µs. The stock wait path uses
a one-millisecond timer. The diagnostic paired
two identical no-cache runs with an active wait and included a timer
reference in each triplet. Only the scratch client changed. It recorded
an admission timestamp just before checking the concurrency limit and
used `Thread.SpinWait(32)` between clock checks for the active runs.
Each runtime alternated the order of timer, active A and active B,
reversing it in the middle triplet. The plan required all six active
A/A pairs to meet the 5% bound on both metrics before testing a cache.
The server, workload, business response, runtime and binaries under
test matched the formal run. All 1,080,000 measured responses validated.

The table shows medians across three timer arms and six active arms per
runtime. In each arm, tail share divides the total pre-dispatch delay by
the total scheduled latency for the requests at or above that arm's
scheduled p99, including ties. The two percentiles use different request
sets and cannot be subtracted.

| Runtime | Client | Dispatch p99, µs | Scheduled p99, µs | Tail share | Client CPU s per 30 s |
| ------- | ------ | ---------------: | ----------------: | ---------: | --------------------: |
| 8.0.34  | Timer  |         1,511.38 |          3,114.54 |     60.72% |                 40.57 |
| 8.0.34  | Active |             1.12 |            168.46 |     21.73% |                 55.42 |
| 10.0.16 | Timer  |         5,395.17 |          8,805.75 |     52.27% |                 21.36 |
| 10.0.16 | Active |             1.17 |            213.46 |     24.30% |                 39.86 |

Active waiting reduced dispatch delay at substantial client CPU cost.
The paired scheduled p99 changes still ranged from −41.40% to +3.36%
on .NET 8 and from −51.78% to +17.08% on .NET 10. Four of six pairs
missed the 5% precision limit. All six server CPU comparisons were within
5%. The predeclared stopping rule ended this experiment before any
cache comparison. See [all 18 arms](service-dispatch.csv). A client on
separate hardware would be a distinct experiment.
