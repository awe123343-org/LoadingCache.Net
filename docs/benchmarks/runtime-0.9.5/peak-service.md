# HTTP controls and real origin on Peak

## Precision diagnostic specified before the resident arms

Keep the [original independent budget](../../v1-service-profile.md)
and its three control pairs unchanged. Run matched arrivals to two
fresh processes separately under [the existing protocol](crossover.md#one-dispatch-clock-for-two-fresh-services).
Both series keep readiness, warmup, fixed-rate dispatch and whole
process CPU. Stop the shared-clock series for a runtime at invalid
accounting or a failed control before further comparisons.

For every **valid array versus array pair** on both runtimes, could
a single brief scheduling interruption in each 30 s window
account for an apparent difference above 5% at p99? Consider every
contiguous span of 2,000 scheduled arrivals. This is one second of
offered load. Keep the original observations, and compute the range
of nearest-rank p99 deltas *if* at most one such span were missing.
Independent runs allow each arm its own span. A shared dispatch clock
also supports a paired sensitivity check at the same request indices.
Report both bounds for paired runs. Include the unmodified delta in
every range.

If a range stays entirely above +5% or below −5%, withholding any
single span of that length cannot get those arms within tolerance.
Crossing the boundary only shows sensitivity. No sample is dropped
from the budget, no request retried, and no timing subtracted. No
independence assumption or extrapolation to longer runs is needed.
CPU is available only as a process total. It has no corresponding
short-span analysis.

Run [control_sensitivity.py](control_sensitivity.py) on two independent
`raw.json` paths or one paired `trial.json` after validating the
arms. The script checks the original p99 and slides a 2,000-request
window across all 58,001 positions. The retained p99 is the 581st
slowest request in a set of 58,000. It can only come from the 2,581
slowest original observations. Ties at that boundary have equal cost.

## Mixed traffic with an HTTP origin

The [weighted service driver](../../../tools/LoadingCache.ServiceProbe/traffic.py)
compares [the two solution binaries](selected.md#checks-on-the-selected-source)
at 2,000 requests/s. Run `--paced` on .NET 10 and .NET 8 Server GC.
Server CPU includes the endpoint and cache. The client spins to
dispatch and the loopback origin waits four milliseconds. Both
run in separate processes outside the measured CPU budget.
Both deadline policies limit weight to 2,304, count to 1,024 and
concurrent loads to 64. A request can hit, start a new load or wait
for another request loading the same key.

All [64 trials](peak-http-mixed.csv) completed 60,000 measured
requests after ten seconds of warmup, 3,840,000 total. The peak
outstanding at dispatch was 69 on .NET 10 and 76 on .NET 8 against
a limit of 256. Each TTL trial made 10,234 backend calls and each
variable trial made 8,442. Both weight and expiration removed keys
in every trial. None of the measured requests took over 50 ms.

Compare 0.9.2 to Peak in four pairs. Another four pairs compare two
copies of Peak. The times below are medians by arm. The last columns
sum requests across all four trials per arm, 240,000 each.

| .NET | Expiry | CPU µs/request | HTTP p99 ms | HTTP p99.9 ms | Over 10 ms | Identical controls over 10 ms |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| 10 | TTL | 228.60 → 226.74 | 5.35 → 5.37 | 6.88 → 9.30 | 104 → 187 | 101 / 180 |
| 10 | Variable | 222.19 → 219.56 | 5.33 → 5.36 | 6.14 → 8.61 | 69 → 156 | 86 / 214 |
| 8 | TTL | 601.28 → 597.63 | 5.35 → 5.40 | 9.08 → 7.74 | 205 → 97 | 241 / 151 |
| 8 | Variable | 559.08 → 575.28 | 5.33 → 5.41 | 7.65 → 7.00 | 117 → 161 | 95 / 121 |

The paired comparison keeps each trial next to its own control.
Cells give **median percentage change / largest absolute change between
identical builds**. The first number can differ in sign from the
change between the unpaired medians.

| .NET | Expiry | CPU | Bytes | HTTP p99 | HTTP p99.9 | Immediate p99 | Suspended residual p99 |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 10 | TTL | -0.8 / 5.4 | +0.3 / 0.3 | -0.3 / 2.8 | +34.9 / 60.2 | -5.8 / 15.0 | -3.6 / 11.2 |
| 10 | Variable | -0.1 / 1.6 | +0.2 / 0.4 | +1.2 / 3.3 | +37.1 / 114.0 | +5.4 / 20.7 | +2.4 / 11.0 |
| 8 | TTL | -0.7 / 9.7 | 0.0 / 0.2 | +0.8 / 4.7 | -17.4 / 42.0 | +3.2 / 18.4 | +1.9 / 5.2 |
| 8 | Variable | +0.6 / 11.6 | 0.0 / 0.1 | +0.2 / 5.1 | -4.2 / 19.5 | -2.4 / 65.6 | +3.6 / 22.5 |

On .NET 10 both p99.9 comparisons were worse. For TTL the four
paired changes ranged from −40% to +104%. For variable they ranged
from −19% to +90%. On .NET 8 all four TTL comparisons improved, but
the control variation was larger than the median improvement.
Each pair uses the same candidate and settings throughout.

### Time inside the lookup

Subtract only the origin interval **overlapping this request's
own suspended lookup**. The residual includes the continuation and
time waiting to be scheduled. A joiner also subtracts the part of
the shared fetch that overlaps its own lookup. The residual does
not isolate cache CPU. These are
arm medians of within-process p99s, **0.9.2 → Peak** in µs. The
component p99s can come from different requests.

| .NET | Expiry | Immediate | Before origin | After origin | Residual |
| --- | --- | ---: | ---: | ---: | ---: |
| 10 | TTL | 0.96 → 0.90 | 2.92 → 2.48 | 31.35 → 29.50 | 31.92 → 29.98 |
| 10 | Variable | 1.12 → 1.19 | 3.12 → 2.96 | 31.83 → 32.58 | 32.31 → 33.10 |
| 8 | TTL | 1.15 → 1.08 | 3.60 → 3.71 | 32.73 → 33.46 | 33.46 → 34.19 |
| 8 | Variable | 1.35 → 1.33 | 3.60 → 3.94 | 33.44 → 35.10 | 34.35 → 35.79 |

[Subgroups](peak-http-split.csv) repeat the calculation on suspended
requests sent less than 100 µs after their scheduled time. The last
columns distinguish repeat keys that can share a load from unique
keys. The first column of ratios also includes any suspended hot-key
lookups. Use the same two percentages as the paired comparison.

| .NET | Expiry | All timely | Repeat | Unique |
| --- | --- | ---: | ---: | ---: |
| 10 | TTL | -3.0 / 8.8 | -1.5 / 30.3 | -3.3 / 10.7 |
| 10 | Variable | +2.3 / 7.8 | +2.8 / 11.3 | +1.5 / 10.7 |
| 8 | TTL | +2.4 / 3.1 | +4.6 / 12.7 | +1.4 / 6.3 |
| 8 | Variable | +2.7 / 21.5 | +7.9 / 36.4 | +3.5 / 12.3 |

The variable timely residual p99 on .NET 10 changed +2.3% and
the largest absolute control difference was 7.8%. The
[earlier observation](service.md#when-a-suspended-request-waits)
compared 0.9.1 with 0.9.2. This run has a different baseline.

### Requests taking over 10 ms

Take the same request indices for every interval. The [slow request
records](peak-http-stalls.csv) retain the separate 60 longest responses
per trial as well. The four middle columns divide each part's total
elapsed time by the sum of the end-to-end times above 10 ms. Transport
covers the interval outside client dispatch and the instrumented
lookup, including server processing and response validation. The
last two columns count requests where the residual exceeds a threshold.

| .NET | Expiry | Build | Count | Dispatch % | Transport % | Origin % | Residual % | Residual >1 ms | Residual >half |
| --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 10 | TTL | 0.9.2 | 104 | 17.7 | 55.5 | 26.5 | 0.3 | 0 | 0 |
| 10 | TTL | Peak | 187 | 19.1 | 52.2 | 27.7 | 1.0 | 9 | 0 |
| 10 | Variable | 0.9.2 | 69 | 5.9 | 39.6 | 54.0 | 0.5 | 0 | 0 |
| 10 | Variable | Peak | 156 | 17.6 | 59.3 | 23.0 | 0.1 | 0 | 0 |
| 8 | TTL | 0.9.2 | 205 | 3.2 | 46.0 | 50.1 | 0.7 | 2 | 1 |
| 8 | TTL | Peak | 97 | 1.9 | 26.7 | 70.6 | 0.9 | 1 | 0 |
| 8 | Variable | 0.9.2 | 117 | 4.7 | 49.3 | 44.8 | 1.2 | 4 | 1 |
| 8 | Variable | Peak | 161 | 15.3 | 47.6 | 36.7 | 0.5 | 0 | 0 |

Of 343 slow Peak responses on .NET 10, nine spent more than 1 ms of
that time in the residual, all with TTL. None spent a majority there.
The count over 10 ms still rose on both .NET 10 profiles. The
observed intervals, direction changes between runtimes and variation
in duplicate pairs leave the cause of those counts unresolved.
Neither a lower API percentile nor a small median HTTP change
establishes a service tail improvement.

## Independent resident budget

**Inconclusive on both runtimes.** Every [fresh host](peak-resident.csv)
served its readiness request, 20,000 warmup requests and 60,000
measured requests on Server GC. All 3,600,000 measured requests
completed, no request failed, timed out or was rejected, and no
loader ran. Both arms of each A/A control serve the preloaded array.

The [signed changes](peak-resident-pairs.csv) compare the second host
with the first. The first two columns cover all three A/A pairs.
The counts show how often a cache host exceeded its matched array
host by more than 5% across TTL and TTI, with and without statistics.
Any A/A difference above 5% in magnitude on either metric prevents
a decision for that runtime.

| .NET | A/A CPU per request | A/A scheduled p99 | Cache CPU over | Cache p99 over |
| --- | ---: | ---: | ---: | ---: |
| 10 | −2.18 to +20.26% | −38.52 to −2.60% | 2/12 | 2/12 |
| 8 | −15.89 to +5.40% | −27.54 to +2.71% | 7/12 | 2/12 |

In the second .NET 10 control, CPU rose from 301 to 362 µs/request
as p99 fell from 12.20 to 7.50 ms. On the first of those hosts,
68.39% of the requests at or above p99 arose in just three of the
30 one-second arrival windows. Another .NET 10 control had 131
consecutive arrivals at or above p99. Across actual comparisons,
p99 changed by −25.24% to +36.93% on .NET 10 and −26.91% to +15.47%
on .NET 8. All measurements count toward the original result.

## Two services on the same schedule

The [shared-clock experiment](peak-shared-clock.csv) pairs requests
to two fresh hosts at each scheduled time. It changes client load
and the way latency covaries between hosts. Each pair gets its own
processes, warmups and 60,000 measured arrivals per arm. All
2,160,000 measured arrivals completed. These are ranges of signed
percentage changes from the first host to the second. End-to-end
time starts at scheduled arrival. Dispatch covers the client delay
before send. The three p99 columns need not refer to the same requests.

| .NET | Second host | Pairs | CPU | End-to-end p99 | Dispatch p99 | After dispatch p99 |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| 10 | Array | 3 | −1.07 to +1.31% | −1.33 to +2.55% | −0.58 to −0.34% | −3.84 to +7.14% |
| 10 | Cache | 12 | −0.52 to +1.83% | −4.78 to +2.07% | −0.67 to +0.47% | −13.22 to +9.31% |
| 8 | Array | 3 | −0.36 to −0.04% | −8.00 to +0.36% | −0.08 to −0.02% | −11.98 to +3.82% |

On .NET 10, all three A/A pairs and all twelve comparisons stayed
within 5% on both CPU and scheduled p99. The largest positive
change in p99 measured **after** dispatch was 7.14% even on A/A.
Shared dispatch can make end-to-end percentiles agree more closely
than the downstream times. On .NET 8 the first array pair differed
by 8.00% on scheduled p99, so we stopped after the three controls.
The independent 5% decision remains inconclusive.

## Can one bad second explain the failed controls?

The [12 comparisons](peak-sensitivity.csv) keep the measured
percentages from all controls. Each range covers 58,001 possible
one-second spans per arm and the unmodified result. Under the
independent bound the spans can differ between arms. Under the
aligned bound both arms omit the same indices. All values are
changes in scheduled p99, in percent.

| .NET | Dispatch | A/A pair | Full | Independent bound | Aligned bound |
| --- | --- | ---: | ---: | ---: | ---: |
| 10 | Shared | 1 | -1.33 | -12.66 to +11.84 | -2.52 to +0.16 |
| 10 | Shared | 2 | +0.19 | -6.50 to +7.54 | -1.12 to +2.31 |
| 10 | Shared | 3 | +2.55 | -8.20 to +13.74 | +0.81 to +3.36 |
| 8 | Shared | 1 | -8.00 | -22.06 to +14.88 | -12.34 to -0.81 |
| 8 | Shared | 2 | +0.36 | -1.27 to +1.83 | +0.01 to +0.74 |
| 8 | Shared | 3 | +0.15 | -1.74 to +2.09 | -0.26 to +0.69 |
| 10 | Independent | 1 | -7.50 | -21.86 to +7.64 | — |
| 10 | Independent | 2 | -38.52 | -42.29 to -25.48 | — |
| 10 | Independent | 3 | -2.60 | -9.47 to +9.70 | — |
| 8 | Independent | 1 | -27.54 | -33.11 to -14.27 | — |
| 8 | Independent | 2 | +2.71 | -4.32 to +8.58 | — |
| 8 | Independent | 3 | -21.84 | -26.56 to -1.34 | — |

For the largest independent differences, even the most favorable
choice of one second in **each** arm leaves a difference of 25.48%
on .NET 10 and 14.27% on .NET 8. A single brief interruption per
arm cannot account for either result. All three .NET 10 aligned
ranges remain inside ±5%. The failed .NET 8 shared pair is sensitive
to which interval is included. This does not change the test result.
