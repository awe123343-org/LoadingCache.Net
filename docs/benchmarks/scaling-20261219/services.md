# Local service measurements

Both profiles use the candidate core on a single macOS arm64 host. They serve different purposes in the [performance gates](../../v1-performance-gates.md). The resident comparison is against a preloaded control. The loading check uses a fixed admission and recovery specification. Neither profile measures speedup over the old cache.

## Resident HTTP requests

The [resident profile](../../v1-service-profile.md) starts a fresh server and client for each arm. There are 2,000 scheduled arrivals per second, ten seconds of warmup and 30 seconds of measurement. A/A uses two copies of the control. Each A/B row compares a cache-equipped server with a matched control. The [arm log](service.csv) records all outcomes, server CPU and client p99 including queue delay. No backend loads are expected.

Every control pair must resolve a 5% change on both metrics before a budget decision is possible. The cache budget is at most 5% added CPU per request and 5% added p99 for every pair. These tables keep the observed changes even if precision fails. No pair was retried to improve its score.

| .NET | Decision | Completed / offered | Rejected | Timed out | Failed | Valid A/A pairs | Max valid A/A CPU gap | Max valid A/A p99 gap | All A/B within 5% |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 8 | inconclusive | 1,800,000 / 1,800,000 | 0 | 0 | 0 | 3 / 3 | 10.84% | 126.87% | no |
| 10 | inconclusive | 1,799,959 / 1,800,000 | 41 | 0 | 0 | 2 / 3 | 25.59% | 209.09% | no |


On .NET 10 the control arm `aa-0-b` completed 59,959 of 60,000 requests. It rejected 41, timed out 0 and failed 0. Its pair has no score. Invalid controls keep the comparison inconclusive.

The costs are medians of the arm values. The signed changes follow each original pair, in order. A positive number means more CPU or longer latency.

| .NET | Expiry | Stats | Control CPU µs/req | Cache CPU µs/req | CPU changes (%) | Control p99 µs | Cache p99 µs | p99 changes (%) |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 8 | TTL | off | 745.78 | 762.78 | +3.47, +8.20, -3.07 | 5729.88 | 4965.42 | -14.40, -64.94, +10.54 |
| 8 | TTL | on | 722.09 | 728.37 | -3.16, +1.11, -9.54 | 5678.62 | 4506.17 | -39.60, +34.64, -40.64 |
| 8 | TTI | off | 725.50 | 722.64 | -3.29, +5.42, -4.58 | 4611.58 | 6117.00 | +34.55, +10.79, +46.90 |
| 8 | TTI | on | 723.28 | 748.46 | +3.87, +3.01, +3.48 | 8912.58 | 7422.75 | -22.21, -23.44, -16.72 |
| 10 | TTL | off | 292.94 | 310.01 | +5.20, +5.83, +0.89 | 1573.21 | 2111.50 | -38.25, +40.82, +1.31 |
| 10 | TTL | on | 291.68 | 314.61 | +7.86, +3.22, +6.95 | 2383.21 | 2693.46 | +31.83, -8.19, +13.02 |
| 10 | TTI | off | 293.63 | 309.01 | +7.42, +5.24, -3.03 | 2852.21 | 2275.46 | -23.92, +3.29, +67.13 |
| 10 | TTI | on | 291.11 | 308.94 | +3.66, +9.21, +15.28 | 2473.54 | 2532.88 | -13.45, -19.47, +146.42 |


## Loading, expiry and overload

The [loading admission v2 profile](../../v1-loading-admission-profile.md) runs three times per statistics setting on each runtime. All runs passed the original validator, including drain deadlines, timeout attribution and execution bounds. The [phase log](loading.csv) retains all outcomes and all-outcome and success-only p99. Backend counts and peaks there apply to the entire case and repeat across its phases.

Normal traffic offers 200 distinct misses per second, with an asynchronous 20 ms backend, no configured execution or pending-key limit and 400 warmup calls. Normal p99 must stay at or below 250 ms, the maximum at or below one second and the drain within five seconds. The other cases use explicit limits of eight. Each recovery offers 64 requests at 100 per second after blocked work is released. Its drain must finish within five seconds. Latency cells give the median and range of per-run p99 values, in ms.

| .NET | Stats | Normal completions | Normal p99 ms | Recovery completions | Recovery p99 ms | Expected 504 | Expected 429 | Failures |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 8 | off | 18000 | 31.315 [29.517–31.756] | 192 | 26.081 [23.018–33.859] | 24 | 96 | 0 |
| 8 | on | 18000 | 33.038 [29.757–34.736] | 192 | 23.232 [23.077–23.826] | 24 | 96 | 0 |
| 10 | off | 18000 | 30.940 [30.360–32.124] | 192 | 28.385 [25.231–38.885] | 24 | 96 | 0 |
| 10 | on | 18000 | 31.740 [30.898–31.745] | 192 | 24.595 [24.478–25.639] | 24 | 96 | 0 |


In every run, 64 callers on a missing key shared one backend invocation. A stale lookup followed by 64 callers after expiry also used one backend execution. In each burst, eight admissions timed out, 24 excess requests and eight later permit checks were rejected, and the non-cooperative backends held their permits until return. Timed-out keys remained absent. The expected timeouts and rejections are counted explicitly.
