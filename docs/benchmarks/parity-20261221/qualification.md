# Qualification of 0.6.0

Run on 22 December 2026 on the i7-13700, Ubuntu 24.04, SDK 11.0.101. Every
check except the HTTP service used the final `src` tree,
`ca4c1947b97eeef0b9e904d5ef9a013f4b9c5cf3`. `git rev-parse HEAD:src` prints it.
The managed runs shared one Release core,
SHA-256 `af02dcda82f00aebb8f7f11b44fce5b502d3d390686109b631481227db6f6f04`.

An earlier tree, `57af76f709f65b69337a99f14641fb5c0327745d`, passed those checks too.
Reviews then found two deadlocks with eviction listeners and an entry that a
refresh timeout left outside the policy. Fixing them changed `src`, so the checks
were repeated. The HTTP service was not.

| Check | Result |
| --- | --- |
| Core, DI and stress tests on .NET 8.0.34, 10.0.16 and 11.0.1 | 1,148, 11 and 10 passed on each |
| 30-minute fixtures on .NET 8 and 10 | 12 of 12 passed |
| Eight-hour endurance on .NET 10 | Passed |
| Loading admission on .NET 8 and 10 | 12 of 12 runs passed, after a fix to the probe |
| Native AOT on Linux x64, .NET 8 and 10 | Core and DI passed without warnings |
| Resident HTTP service on .NET 8 and 10 | **Inconclusive** on both, before the last three fixes |
| API baseline, packages, package consumers, sample hosts | Passed |

## Stability

The [fixtures](soak.csv) follow the [frozen profile](../../v1-endurance-profile.md).
Six ran at once for 1,800 seconds per runtime, completing 1,135,298,048
operations on .NET 8 and 1,411,194,112 on .NET 10. The profile asks for one
runtime at a time. Here both ran together on separate performance cores.

The **eight-hour endurance run passed** on .NET 10.0.16. One process ran for
28,800 seconds on the efficiency cores and completed 62,205,394,944 operations.
It rebuilt its caches 96 times. [Every check](endurance.csv) found no retired
object still alive. Other checks in this document ran on the same machine
during that time, so its operation count is not a throughput result.

| Retained memory | Measured | Limit |
| --- | ---: | ---: |
| Growth above the 672,784-byte baseline | 57,880 bytes | 16 MiB |
| Slope | 6,012 bytes per hour | 1 MiB per hour |

## Loading, expiry and overload

The [loading profile](../../v1-loading-admission-profile.md) ran three times for
each statistics setting on each runtime. The limit for normal p99 is 250 ms.

| .NET | Normal completions | Normal p99 ms | Recovery p99 ms | Expected 504 | Expected 429 | Failures |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 8 | 36,000 of 36,000 | 22.2 | 22.2–22.8 | 48 | 192 | 0 |
| 10 | 36,000 of 36,000 | 22.1–22.2 | 22.3–24.2 | 48 | 192 | 0 |

All three injected faults were caught on each runtime, and the validator rejected
all 23 altered records. [Every phase](loading.csv).

**The first .NET 8 attempt failed.** The probe's stand-in backend used
`Task.Delay(20)`, which can fire early on Linux. Ten of 6,464 delays in one run
were under the 19 ms the validator requires. No cache code is involved. The
backend now waits for the full 20 ms, the threshold is unchanged, and the whole
matrix was run again. The probe also pins the hash of `EngineTimeout.cs`. Its
timeout still starts just before the timer is created. Only later steps changed:
the lock around them, and what happens to a refreshed entry after the timeout. The
pin was updated.

## Resident HTTP requests

The [5% budget](../../v1-service-profile.md) is still open, as it was for 0.5.0.
The probe's client refuses work beyond 256 requests in flight, and any refusal
makes an arm invalid. Most arms were invalid, including those without a cache.
These runs used the earlier tree.

| .NET | Backend | Valid arms | Measured completions | Refused | Refused in warm-up | Timeouts, failures, loads |
| ---: | --- | ---: | ---: | ---: | ---: | ---: |
| 8 | Control | 8 of 18 | 1,079,954 of 1,080,000 | 46 | 3,253 | 0 |
| 8 | Cache | 7 of 12 | 720,000 of 720,000 | 0 | 2,003 | 0 |
| 10 | Control | 4 of 18 | 1,080,000 of 1,080,000 | 0 | 740 | 0 |
| 10 | Cache | 1 of 12 | 720,000 of 720,000 | 0 | 707 | 0 |

The control arms alone prevent a decision, so this neither shows nor excludes a
cost from the cache. The profile forbids repeating a run until it passes. The
endurance process was running on the efficiency cores at the time. [Every
arm](service.csv).

## Not run

macOS native builds and the .NET 8 eight-hour run, which the profile makes
optional.
