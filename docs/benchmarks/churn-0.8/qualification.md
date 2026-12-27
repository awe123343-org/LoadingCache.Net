# Local verification of the 0.8 candidate

[Performance results](README.md) · [Frozen inputs](method.md#frozen-inputs)

The results below are specific to `86e62d4`. See the later checks for
the [first fixed expiry index](fixed-expiration.md#verification) and
[independent writes with prompt expiry](fixed-maintenance.md#verification) and
[0.8.0 release build](release.md).

All results here are local to macOS arm64. The runtime code is
[86e62d4](https://github.com/awe123343-org/LoadingCache.Net/commit/86e62d43d4bf787ff2fa107f723c2d2a2525e4c6).
The branch keeps the package version unchanged. No hosted PR checks or
release qualification are implied.

## Managed and native checks

| Check                                            | Result                                                |
| ------------------------------------------------ | ----------------------------------------------------- |
| Release solution build, SDK 11.0.101             | Passed with warnings as errors                        |
| Release tests on .NET 8.0.34, 10.0.16 and 11.0.1 | 1,239 core, 11 DI and 12 stress on each, zero skipped |
| Debug on .NET 10.0.16                            | 1,239 core passed                                     |
| API baseline and verifier self-test              | Passed                                                |
| Source consumers and sample hosts                | Three runtimes and three hosts passed                 |
| Local package checks                             | Core and DI consumers passed on all three runtimes    |
| Trimming and Native AOT, osx-arm64               | Core and DI passed both modes on .NET 8 and 10        |
| Native AOT on other targets                      | Not run                                               |

The [large-cache stress test](../../../tests/LoadingCache.StressTests/LargeCacheChurnTests.cs)
uses eight writers with four keys per hash and an 8,192-key shared set.
Both cases check the values and policy after two capacities of writes.
The timed case also advances a manual clock and checks that every
resident expires. All three stress runs loaded the measured library.

## Loading under pressure

The [loading probe](../../../tools/LoadingCache.ServiceProbe/loading.py)
ran six processes per runtime, three per statistics setting. Its
validator rejected all 23 faulty inputs on each runtime. The
[process records](admission.csv) include the SHA-256 of each local
report. Every process loaded the same library as the stream benchmarks.

| Runtime      | Normal completed / offered | Range of process p99, ms | Budget, ms |
| ------------ | -------------------------: | -----------------------: | ---------: |
| .NET 8.0.34  |            36,000 / 36,000 |              26.63–31.43 |        250 |
| .NET 10.0.16 |            36,000 / 36,000 |              27.41–36.15 |        250 |

Each burst peaked at eight concurrent backend executions, rejected
24 excess requests and completed 64 recovery requests. Fan-in and
expiry refresh each invoked the backend once per process. These
checks cover loading and admission. The resident service has a separate
[5% budget](../../v1-performance-gates.md).

## Server GC regression profiles

The [fixed profiles](../../v1-performance-gates.md) compare 0.7.0 with
the candidate over three launch rounds. Each round also compares two
copies of the candidate (A/A). The [192 processes](server-self.csv)
all reported Server GC. Neither elapsed time nor CPU rose by more than
10% consistently across the three rounds of any profile. The largest
median paired increases were 4.5% elapsed and 5.9% CPU. The larger
[workload matrix](server-results.md) includes regressions outside these
four profiles.

CPU was inconclusive for some configurations. On .NET 10 size churn
with statistics, paired CPU changes ran from −11.7% to +12.2%. On
.NET 8 without statistics, completed async misses had one +11.1% CPU
pair and a +3.3% median. A/A CPU differences reached 14.5% for .NET 8
mixed operations without statistics. The numbers below retain all pairs.

Times are ns/unit. Arrows show independent medians. The change columns
are medians of the three within-round percentages. A/A is the largest
absolute paired difference on identical binaries. Bytes are managed
allocation per unit. See the [secondary checks](checks.md) for Workstation GC.

| .NET | Stats | Profile              |            Wall | Change |     Range, % |  A/A |             CPU | Change |       Range, % |   A/A |           Bytes |
| ---- | ----- | -------------------- | --------------: | -----: | -----------: | ---: | --------------: | -----: | -------------: | ----: | --------------: |
| 8    | off   | resident             |   21.58 → 20.81 |  -3.6% | -6.0 to -3.2 | 0.7% |   36.53 → 35.40 |  -3.8% |   -4.3 to -2.6 |  2.1% |     0.00 → 0.00 |
| 8    | off   | mixed                |   41.69 → 41.76 |  +0.7% | -0.9 to +1.4 | 1.8% |   41.69 → 42.27 |  +1.4% |   -0.9 to +2.9 | 14.5% |   11.29 → 11.28 |
| 8    | off   | size-churn           | 153.46 → 154.92 |  +1.0% | -0.3 to +3.6 | 2.8% | 206.51 → 206.99 |  +2.9% |   -7.5 to +6.4 |  8.7% |   91.71 → 85.55 |
| 8    | off   | async-completed-miss | 376.07 → 385.88 |  +1.2% | +0.3 to +3.9 | 0.3% | 501.16 → 517.68 |  +3.3% |  +0.0 to +11.1 |  1.1% | 528.02 → 536.01 |
| 8    | on    | resident             |   24.98 → 24.01 |  -4.4% | -5.4 to -2.9 | 0.7% |   42.62 → 40.22 |  -5.6% |   -8.2 to -5.2 |  2.5% |     0.00 → 0.00 |
| 8    | on    | mixed                |   44.40 → 43.53 |  -1.8% | -2.0 to -1.2 | 0.9% |   44.60 → 43.61 |  -1.9% |   -2.4 to -0.7 |  2.0% |   11.29 → 11.28 |
| 8    | on    | size-churn           | 156.55 → 156.31 |  -0.2% | -0.4 to +0.4 | 0.9% | 205.72 → 215.67 |  +5.9% |   +4.5 to +8.8 | 11.5% |   91.64 → 85.54 |
| 8    | on    | async-completed-miss | 390.73 → 398.16 |  +2.2% | +1.9 to +3.5 | 2.4% | 523.58 → 550.41 |  +2.9% |   +0.5 to +9.6 |  6.1% | 528.01 → 536.03 |
| 10   | off   | resident             |   14.74 → 14.65 |  -0.8% | -1.6 to +0.1 | 1.2% |   20.80 → 20.67 |  -1.8% |   -2.4 to -0.1 |  0.6% |     0.00 → 0.00 |
| 10   | off   | mixed                |   30.17 → 32.11 |  +4.5% | -5.9 to +9.7 | 4.6% |   30.39 → 32.47 |  +5.7% |  -12.7 to +8.5 |  2.5% |   11.29 → 11.28 |
| 10   | off   | size-churn           | 127.38 → 126.34 |  -0.1% | -2.7 to +0.2 | 1.4% | 178.89 → 164.85 |  -0.7% |   -9.1 to +3.2 |  3.7% |   91.66 → 85.60 |
| 10   | off   | async-completed-miss | 289.99 → 290.67 |  +0.2% | -0.3 to +4.9 | 1.1% | 359.20 → 375.70 |  -1.7% |   -6.2 to +4.8 |  9.1% | 528.02 → 536.02 |
| 10   | on    | resident             |   17.93 → 17.84 |  -0.8% | -2.2 to +1.9 | 2.8% |   25.42 → 25.01 |  -0.8% |   -3.0 to +1.3 |  2.1% |     0.00 → 0.00 |
| 10   | on    | mixed                |   33.62 → 34.06 |  +1.5% | -1.3 to +3.0 | 3.2% |   33.62 → 34.16 |  +1.5% |   +1.1 to +4.2 |  3.0% |   11.29 → 11.28 |
| 10   | on    | size-churn           | 128.48 → 132.62 |  +1.5% | -0.4 to +3.5 | 2.6% | 166.09 → 162.32 |  -4.6% | -11.7 to +12.2 |  6.4% |   91.67 → 85.60 |
| 10   | on    | async-completed-miss | 305.65 → 309.03 |  +1.1% | -0.0 to +2.0 | 1.7% | 368.33 → 367.99 |  -1.2% |   -5.0 to +1.9 |  0.7% | 528.02 → 536.02 |

## Stability

The [formal stability profile](../../v1-endurance-profile.md) ran on the
frozen candidate in separate processes before the full Server GC campaign.
The [process records](stability.csv) identify the binaries, evidence
manifests and output files. These totals test stability only.

| Runtime      | 30-minute soak cases |  Operations | Eight-hour endurance              |
| ------------ | -------------------: | ----------: | --------------------------------- |
| .NET 8.0.34  |                  6/6 | 682,442,496 | Not run                           |
| .NET 10.0.16 |                  6/6 | 949,787,392 | Passed, 45,246,942,720 operations |

The [soak cases](soak.csv) exercise access, mixed operations and combined
features with statistics on and off. The eight-hour process ran all
four manual and loading cache types. It recreated them every five
minutes and recorded [96 retention samples](endurance.csv). Across
11,904 cache observations the loader peak was four. Drained caches
had no pending maintenance, listener failures or weight mismatches.
Every cycle reported zero surviving old targets.

After four warmups, 92 samples supplied 18 complete five-sample median
windows. The baseline was 1,415,008 bytes. Maximum growth was 135,688
bytes against a 16 MiB limit. The fitted slope was 14,316 bytes/hour
against 1 MiB/hour. A separate check recomputed the windows and slope,
checked the source and binary hashes, and reconciled every soak batch
with its outcomes.

## HTTP service

**Inconclusive on both runtimes.** The [resident HTTP profile](../../v1-service-profile.md)
requires identical controls to agree within 5% on both CPU/request and
p99 for each of three pairs. Both runtimes missed this precision check.
A cache/control difference here cannot establish a regression or a pass.

All 3,600,000 measured requests, 1,200,000 warmup requests and 60 readiness
checks completed. No request was rejected, timed out or failed. No loader
ran. Each [process](service-arms.csv) used a fresh host and client,
2,000 scheduled requests per second, a ten-second warmup and a
30-second sample. Latency includes delays from the scheduled arrival
through response validation. CPU includes the host's final drain.

The [pairs](service-pairs.csv) show signed percent changes from the first
arm to the second. In A/A both arms use the same array lookup. The cache
comparison uses the array as denominator, with three pairs per combination
of TTL or TTI and statistics on or off. The ranges include every pair.

| Runtime      | A/A CPU changes     | A/A p99 changes        | Cache CPU range | Cache p99 range   |
| ------------ | ------------------- | ---------------------- | --------------- | ----------------- |
| .NET 8.0.34  | +6.3%, −6.0%, +6.6% | −49.9%, +39.2%, −36.3% | −7.4% to +4.3%  | −71.8% to +226.5% |
| .NET 10.0.16 | −0.2%, +3.9%, −0.3% | −37.2%, −13.8%, −21.5% | −9.9% to +6.0%  | −16.5% to +130.4% |

Among the twelve identical-control arms, the three scheduled seconds
with the most requests at or above p99 accounted for 27.8–43.1% of that
tail. The longest run of such arrivals was 95 requests. The raw outcomes
show clustering but cannot separate client scheduling from host delays.
The earlier [client timing experiment](../foundation-0.7/service.md#what-the-client-did-before-sending)
also found excessive variation with active waiting.

Both runtime matrices ran once on the same M1 Pro, one process pair
at a time. The coordinator checked sources, runtime and assembly hashes.
An independent pass checked raw SHA-256 digests, outcome counts, p99
from successful request durations, CPU ratios and the gate decision.
