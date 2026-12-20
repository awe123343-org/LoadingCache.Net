# Local service measurements on P

Both profiles use the candidate core on a single macOS arm64 host. They serve different purposes in the [performance gates](../../../v1-performance-gates.md). The resident comparison is against a preloaded control. The loading check uses a fixed admission and recovery specification. Neither profile measures speedup over the old cache.

## Resident HTTP requests

The [resident profile](../../../v1-service-profile.md) starts a fresh server and client for each arm. There are 2,000 scheduled arrivals per second, ten seconds of warmup and 30 seconds of measurement. A/A uses two copies of the control. Each A/B row compares a cache-equipped server with a matched control. The [arm log](service.csv) records all outcomes, server CPU and client p99 including queue delay. No backend loads are expected.

Every control pair must resolve a 5% change on both metrics before a budget decision is possible. The cache budget is at most 5% added CPU per request and 5% added p99 for every pair. These tables keep the observed changes even if precision fails. No pair was retried to improve its score.

| .NET | Decision | Completed / offered | Rejected | Timed out | Failed | Valid A/A pairs | Max valid A/A CPU gap | Max valid A/A p99 gap | All A/B within 5% |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 8 | inconclusive | 1,800,000 / 1,800,000 | 0 | 0 | 0 | 3 / 3 | 5.71% | 71.73% | no |
| 10 | inconclusive | 1,800,000 / 1,800,000 | 0 | 0 | 0 | 3 / 3 | 19.43% | 50.16% | no |

The costs are medians of the arm values. The signed changes follow each original pair, in order. A positive number means more CPU or longer latency.

| .NET | Expiry | Stats | Control CPU µs/req | Cache CPU µs/req | CPU changes (%) | Control p99 µs | Cache p99 µs | p99 changes (%) |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 8 | TTL | off | 770.74 | 749.23 | -2.00, -11.28, -0.33 | 3350.38 | 3770.75 | -49.58, +39.50, +29.70 |
| 8 | TTL | on | 773.79 | 788.39 | -7.44, +1.05, +14.20 | 4624.25 | 4005.00 | -13.39, -1.17, -77.27 |
| 8 | TTI | off | 767.45 | 714.71 | -15.33, +12.04, -2.75 | 2611.12 | 4936.38 | +116.35, +13.48, +34.39 |
| 8 | TTI | on | 748.86 | 749.31 | +2.66, +0.07, -11.24 | 6411.21 | 7199.92 | -7.21, +90.90, +12.30 |
| 10 | TTL | off | 388.92 | 394.25 | +3.34, -2.02, +0.36 | 5793.88 | 6838.96 | +19.73, +6.29, -48.71 |
| 10 | TTL | on | 396.24 | 379.06 | -3.95, -4.66, -1.70 | 5643.33 | 10390.42 | +95.12, +35.18, +24.59 |
| 10 | TTI | off | 388.20 | 385.83 | -0.61, +0.44, +6.32 | 7645.67 | 6852.71 | -10.37, +7.32, -2.66 |
| 10 | TTI | on | 373.38 | 390.98 | +6.29, -0.79, +3.71 | 13269.71 | 8121.75 | -42.40, +31.91, -38.79 |

### Why the control pairs lack precision

We revisited all 12 control arms using the saved arrival order. Each
contains 60,000 requests. The [control tails](control-tails.csv) group
the 600 slowest by scheduled arrival second, resolving ties in arrival
order. The last two columns count requests in the three busiest seconds
and the longest streak of consecutive arrivals in that set. Each cell
lists the two control arms in order.

| Runtime | Pair | p50 (µs) | p99 (µs) | Top three seconds | Longest streak |
| --- | ---: | ---: | ---: | ---: | ---: |
| 8 | 0 | 945 / 977 | 16553 / 4679 | 577 / 185 | 40 / 46 |
| 8 | 1 | 963 / 975 | 3947 / 3001 | 233 / 174 | 47 / 43 |
| 8 | 2 | 972 / 972 | 5613 / 4143 | 268 / 187 | 80 / 54 |
| 10 | 0 | 1089 / 1083 | 12223 / 9470 | 346 / 233 | 78 / 52 |
| 10 | 1 | 1029 / 987 | 9437 / 5045 | 279 / 196 | 113 / 36 |
| 10 | 2 | 1000 / 1006 | 14257 / 7106 | 389 / 191 | 44 / 55 |

In .NET 8 pair 0, three of the 30 seconds account for 577 of the slowest
600 arrivals in the first control and 185 in the second. In .NET 10 pair
2 the split is 389 versus 191. Both arms use an array and bypass the cache.
One delay can affect many scheduled arrivals. The end-to-end timestamps
do not isolate dispatch, transport or server time, or explain the CPU
variation. The A/A result leaves the 5% budget unresolved.

## Loading, expiry and overload

The [loading admission v2 profile](../../../v1-loading-admission-profile.md) runs three times per statistics setting on each runtime. All runs passed the original validator, including drain deadlines, timeout attribution and execution bounds. The [phase log](loading.csv) retains all outcomes and all-outcome and success-only p99. Backend counts and peaks there apply to the entire case and repeat across its phases.

Normal traffic offers 200 distinct misses per second, with an asynchronous 20 ms backend, no configured execution or pending-key limit and 400 warmup calls. Normal p99 must stay at or below 250 ms, the maximum at or below one second and the drain within five seconds. The other cases use explicit limits of eight. The [fault and mutation checks](controls.json) cover backend failure, wrong results, a stuck backend and 23 invalid records on each runtime. Each recovery offers 64 requests at 100 per second after blocked work is released. Its drain must finish within five seconds. Latency cells give the median and range of per-run p99 values, in ms.

| .NET | Stats | Normal completions | Normal p99 ms | Recovery completions | Recovery p99 ms | Expected 504 | Expected 429 | Failures |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 8 | off | 18000 | 28.030 [27.991–28.789] | 192 | 24.744 [24.280–54.265] | 24 | 96 | 0 |
| 8 | on | 18000 | 26.990 [25.271–27.718] | 192 | 24.293 [24.263–25.124] | 24 | 96 | 0 |
| 10 | off | 18000 | 29.426 [27.147–31.814] | 192 | 30.055 [26.358–34.434] | 24 | 96 | 0 |
| 10 | on | 18000 | 28.982 [27.229–31.804] | 192 | 25.488 [24.539–28.405] | 24 | 96 | 0 |

In every run, 64 callers on a missing key shared one backend invocation. A stale lookup followed by 64 callers after expiry also used one backend execution. In each burst, eight admissions timed out, 24 excess requests and eight later permit checks were rejected, and the non-cooperative backends held their permits until return. Timed-out keys remained absent. The expected timeouts and rejections are counted explicitly.
