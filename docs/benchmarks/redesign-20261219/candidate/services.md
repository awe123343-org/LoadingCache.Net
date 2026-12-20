# Local service measurements

Both profiles use the candidate core on a single macOS arm64 host. They serve different purposes in the [performance gates](../../../v1-performance-gates.md). The resident comparison is against a preloaded control. The loading check uses a fixed admission and recovery specification. Neither profile measures speedup over the old cache.

## Resident HTTP requests

The [resident profile](../../../v1-service-profile.md) starts a fresh server and client for each arm. There are 2,000 scheduled arrivals per second, ten seconds of warmup and 30 seconds of measurement. A/A uses two copies of the control. Each A/B row compares a cache-equipped server with a matched control. The [arm log](service.csv) records all outcomes, server CPU and client p99 including queue delay. No backend loads are expected.

Every control pair must resolve a 5% change on both metrics before a budget decision is possible. The cache budget is at most 5% added CPU per request and 5% added p99 for every pair. These tables keep the observed changes even if precision fails. No pair was retried to improve its score.

| .NET | Decision | Completed / offered | Rejected | Timed out | Failed | Valid A/A pairs | Max valid A/A CPU gap | Max valid A/A p99 gap | All A/B within 5% |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 8 | inconclusive | 1,800,000 / 1,800,000 | 0 | 0 | 0 | 3 / 3 | 3.93% | 96.93% | no |
| 10 | inconclusive | 1,800,000 / 1,800,000 | 0 | 0 | 0 | 3 / 3 | 11.10% | 42.42% | no |


The costs are medians of the arm values. The signed changes follow each original pair, in order. A positive number means more CPU or longer latency.

| .NET | Expiry | Stats | Control CPU µs/req | Cache CPU µs/req | CPU changes (%) | Control p99 µs | Cache p99 µs | p99 changes (%) |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 8 | TTL | off | 754.82 | 732.67 | +1.16, -4.26, -6.40 | 4124.92 | 3915.38 | +37.65, +9.31, -25.21 |
| 8 | TTL | on | 739.86 | 758.88 | -1.07, +2.57, +13.51 | 3238.58 | 4266.67 | +5.46, +147.38, +19.98 |
| 8 | TTI | off | 737.83 | 756.79 | +0.38, +2.14, +11.22 | 3843.88 | 5159.75 | +70.19, +8.99, +34.23 |
| 8 | TTI | on | 778.65 | 756.17 | -3.53, +5.08, -5.50 | 4120.92 | 3370.88 | +49.33, -76.13, -18.20 |
| 10 | TTL | off | 388.09 | 397.67 | +15.02, +2.47, -9.03 | 6259.50 | 10109.00 | -26.81, +61.50, +77.73 |
| 10 | TTL | on | 386.47 | 379.99 | -1.91, -2.82, -1.49 | 6419.00 | 6192.42 | -15.58, +1.50, -3.85 |
| 10 | TTI | off | 387.69 | 393.49 | +1.77, +1.50, +2.97 | 6857.46 | 9701.54 | -29.29, +28.69, +41.47 |
| 10 | TTI | on | 391.87 | 391.69 | -2.71, +0.83, -0.04 | 9405.71 | 6651.04 | -25.13, +16.67, -29.29 |


### Why the control pairs lack precision

We revisited all 12 control arms using the saved arrival order. Each
contains 60,000 requests. The [control tails](control-tails.csv) group
the 600 slowest by scheduled arrival second, resolving ties in arrival
order. The last two columns count requests in the three busiest seconds
and the longest streak of consecutive arrivals in that set. Each cell
lists the two control arms in order.

| Runtime | Pair | p50 (µs) | p99 (µs) | Top three seconds | Longest streak |
| --- | ---: | ---: | ---: | ---: | ---: |
| 8 | 0 | 947 / 968 | 3180 / 5021 | 188 / 250 | 47 / 43 |
| 8 | 1 | 959 / 962 | 3506 / 6905 | 215 / 381 | 40 / 64 |
| 8 | 2 | 970 / 975 | 4739 / 3628 | 233 / 288 | 54 / 76 |
| 10 | 0 | 987 / 981 | 6811 / 9700 | 237 / 334 | 68 / 96 |
| 10 | 1 | 1116 / 1081 | 13461 / 10744 | 354 / 239 | 57 / 41 |
| 10 | 2 | 1076 / 1083 | 13971 / 14785 | 239 / 198 | 90 / 51 |

For .NET 8 pair 1, the medians differ by about 3 µs. In the slower
arm, three seconds account for 381 of the 600 slowest requests. In
.NET 10 pair 0 the slower arm has 96 consecutive arrivals in its tail.
The array control runs without cache lookups. A shared delay can affect
many scheduled arrivals. The client records end-to-end latency only, so
these data cannot localize the delay to dispatch, transport or the host.
They also cannot explain the CPU spread. A new environment investigation
would need independent dispatch and server timestamps. Keep the original
end-to-end measurement and the 5% criterion.

## Loading, expiry and overload

The [loading admission v2 profile](../../../v1-loading-admission-profile.md) runs three times per statistics setting on each runtime. All runs passed the original validator, including drain deadlines, timeout attribution and execution bounds. The [phase log](loading.csv) retains all outcomes and all-outcome and success-only p99. Backend counts and peaks there apply to the entire case and repeat across its phases.

Normal traffic offers 200 distinct misses per second, with an asynchronous 20 ms backend, no configured execution or pending-key limit and 400 warmup calls. Normal p99 must stay at or below 250 ms, the maximum at or below one second and the drain within five seconds. The other cases use explicit limits of eight. Each recovery offers 64 requests at 100 per second after blocked work is released. Its drain must finish within five seconds. Latency cells give the median and range of per-run p99 values, in ms.

| .NET | Stats | Normal completions | Normal p99 ms | Recovery completions | Recovery p99 ms | Expected 504 | Expected 429 | Failures |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 8 | off | 18000 | 28.397 [28.288–39.821] | 192 | 24.482 [24.178–55.963] | 24 | 96 | 0 |
| 8 | on | 18000 | 27.572 [24.728–28.856] | 192 | 24.757 [24.420–34.864] | 24 | 96 | 0 |
| 10 | off | 18000 | 29.597 [29.318–64.223] | 192 | 26.495 [23.364–28.473] | 24 | 96 | 0 |
| 10 | on | 18000 | 29.454 [28.417–40.452] | 192 | 26.823 [26.738–34.845] | 24 | 96 | 0 |


In every run, 64 callers on a missing key shared one backend invocation. A stale lookup followed by 64 callers after expiry also used one backend execution. In each burst, eight admissions timed out, 24 excess requests and eight later permit checks were rejected, and the non-cooperative backends held their permits until return. Timed-out keys remained absent. The expected timeouts and rejections are counted explicitly.
