# Local service measurements

Both profiles use the candidate core on a single macOS arm64 host. They serve different purposes in the [performance gates](../../v1-performance-gates.md). The resident comparison is against a preloaded control. The loading check uses a fixed admission and recovery specification. Neither profile measures speedup over the old cache.

## Resident HTTP requests

The [resident profile](../../v1-service-profile.md) starts a fresh server and client for each arm. There are 2,000 scheduled arrivals per second, ten seconds of warmup and 30 seconds of measurement. A/A uses two copies of the control. Each A/B row compares a cache-equipped server with a matched control. The [arm log](service.csv) records all outcomes, server CPU and client p99 including queue delay. No backend loads are expected.

Every control pair must resolve a 5% change on both metrics before a budget decision is possible. The cache budget is at most 5% added CPU per request and 5% added p99 for every pair. These tables keep the observed changes even if precision fails. No pair was retried to improve its score.

| .NET | Decision | Completed / offered | Rejected | Timed out | Failed | Valid A/A pairs | Max valid A/A CPU gap | Max valid A/A p99 gap | All A/B within 5% |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 8 | inconclusive | 1,800,000 / 1,800,000 | 0 | 0 | 0 | 3 / 3 | 9.71% | 47.56% | no |
| 10 | inconclusive | 1,800,000 / 1,800,000 | 0 | 0 | 0 | 3 / 3 | 11.53% | 26.71% | no |


The costs are medians of the arm values. The signed changes follow each original pair, in order. A positive number means more CPU or longer latency.

| .NET | Expiry | Stats | Control CPU µs/req | Cache CPU µs/req | CPU changes (%) | Control p99 µs | Cache p99 µs | p99 changes (%) |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 8 | TTL | off | 689.07 | 753.36 | +1.31, -1.46, +18.00 | 2964.92 | 3161.38 | -59.53, +31.50, +32.60 |
| 8 | TTL | on | 727.48 | 707.10 | -5.67, -2.80, +0.76 | 2827.12 | 2645.38 | -31.23, +22.40, +20.75 |
| 8 | TTI | off | 720.05 | 748.86 | -0.23, -9.82, +10.10 | 2768.88 | 3468.92 | +9.45, +28.45, +18.07 |
| 8 | TTI | on | 708.88 | 702.38 | +6.05, -2.50, -0.92 | 3198.50 | 2760.96 | -0.63, -7.66, -35.76 |
| 10 | TTL | off | 334.46 | 348.01 | +4.05, +16.53, +0.10 | 8464.42 | 8932.50 | +91.62, -0.30, -14.62 |
| 10 | TTL | on | 359.07 | 359.95 | +6.63, +7.39, -8.45 | 8436.67 | 10487.00 | +61.21, +0.44, +56.23 |
| 10 | TTI | off | 370.80 | 378.19 | +4.82, +1.88, +2.54 | 7465.21 | 8413.38 | -22.10, -30.90, +50.26 |
| 10 | TTI | on | 367.09 | 386.28 | +8.08, +8.55, -5.09 | 12487.25 | 8381.75 | -37.84, -27.59, -30.28 |


## Loading, expiry and overload

The [loading admission v2 profile](../../v1-loading-admission-profile.md) runs three times per statistics setting on each runtime. All runs passed the original validator, including drain deadlines, timeout attribution and execution bounds. The [phase log](loading.csv) retains all outcomes and all-outcome and success-only p99. Backend counts and peaks there apply to the entire case and repeat across its phases.

Normal traffic offers 200 distinct misses per second, with an asynchronous 20 ms backend, no configured execution or pending-key limit and 400 warmup calls. Normal p99 must stay at or below 250 ms, the maximum at or below one second and the drain within five seconds. The other cases use explicit limits of eight. Each recovery offers 64 requests at 100 per second after blocked work is released. Its drain must finish within five seconds. Latency cells give the median and range of per-run p99 values, in ms.

| .NET | Stats | Normal completions | Normal p99 ms | Recovery completions | Recovery p99 ms | Expected 504 | Expected 429 | Failures |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 8 | off | 18000 | 28.580 [25.482–30.568] | 192 | 24.837 [23.711–27.551] | 24 | 96 | 0 |
| 8 | on | 18000 | 28.451 [26.133–35.577] | 192 | 29.855 [23.344–31.376] | 24 | 96 | 0 |
| 10 | off | 18000 | 30.993 [28.665–31.771] | 192 | 24.767 [23.699–31.367] | 24 | 96 | 0 |
| 10 | on | 18000 | 29.267 [29.219–30.022] | 192 | 26.146 [23.483–28.332] | 24 | 96 | 0 |


In every run, 64 callers on a missing key shared one backend invocation. A stale lookup followed by 64 callers after expiry also used one backend execution. In each burst, eight admissions timed out, 24 excess requests and eight later permit checks were rejected, and the non-cooperative backends held their permits until return. Timed-out keys remained absent. The expected timeouts and rejections are counted explicitly.
