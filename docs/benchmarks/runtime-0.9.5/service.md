# When a suspended request waits

The [0.9.2 service run](../runtime-0.9.2/traffic.md) recorded the time
inside the lookup and its overlap with the HTTP origin. The difference
includes time spent waiting for the caller to resume.

We rechecked the .NET 10 variable-expiry case using only suspended
lookups dispatched within 100 µs of schedule. The four paired changes
in p99 after removing the overlapping origin time were +18.8%, +12.0%,
+14.9% and +16.5%. The largest absolute difference between duplicate
builds was 6.5%. Process medians were 29.04 µs on 0.9.1 and 33.58 µs on
0.9.2. On .NET 8 the paired median was +0.4% with 8.3% variation on
duplicate builds. This filter is diagnostic. It cannot rule out
scheduling delays during a lookup.

For each raw trial, retain request indices with `!immediate[i]` and
`DispatchTicks[i] * 10000 < frequency`. Sort `lookups[i] - originOverlap[i]`
and take rank `ceil(0.99 * count)` before comparing runs. This uses the
same request indices for both intervals.

## Separating the two sides of the origin

Use the [mixed traffic procedure](../runtime-0.9.2/traffic.md) with a
fresh build of [ServiceProbe](../../../tools/LoadingCache.ServiceProbe).
The probe reuses the four timestamps already collected for each request.

- `beforeOrigin` covers the part of the lookup before its loader starts.
  A caller that joins an active fetch has zero time here.
- `originOverlap` counts only the part of the fetch inside this lookup.
- The remaining time covers publication and resumption. A caller arriving
  after the fetch finished charges its whole lookup to this interval.

Report both p99 values separately. The share after the origin uses the
same slowest 1% of suspended requests ranked by time outside the fetch.
It divides their total time after the origin by their total time outside
the fetch. None of these wall times estimates cache CPU use.

Mixed traffic and the resident probe's `--diagnostic-pacing` runs also
record `PendingAtDispatch`. This is the number of earlier requests in
flight at the client admission check. It excludes scheduled arrivals
still waiting for dispatch. An arrival finding the limit must be
recorded as rejected. Keep diagnostic runs separate from the resident
[5% budget](../../v1-service-profile.md).

## Paired HTTP traffic

Use the [0.9.2 command](../runtime-0.9.2/traffic.md) with the probe
built for the 0.9.2 assembly version. Run `--paced` with 2,000 arrivals
per second, a four-millisecond origin and a weight limit of 2,304.
Compare 0.9.2 (`fe36c7fc48e8`) with the local Release solution
(`3cabe1759374`). Each combination of runtime and expiration mode
uses four rounds of four processes. The reference and candidate form
one pair. Two additional copies of the candidate form the other.
Measure 60,000 requests per process after ten seconds of warmup.

Report the median of each arm's four p99 values and the median of
the four paired percentage changes. The latter can have a different
sign from the change between medians. The A/A column shows the largest
absolute paired change between identical builds.

All 3,840,000 measured requests across [64 trials](http-mixed.csv)
completed. The largest number in flight at dispatch was 79 of 256.
For each trial we reconstructed the intervals from the raw ticks,
checked the assembly and request log hashes, and reconciled misses
with successful loads and coalesced waiters. HTTP includes dispatch
delay. The residual is just the suspended lookup outside the origin.
All p99 values below are in µs.

| Runtime | Expiry | Interval | 0.9.2 | Candidate | Paired change | Max A/A |
| --- | --- | --- | ---: | ---: | ---: | ---: |
| .NET 10 | TTL | HTTP | 5,371 | 5,362 | −0.38% | 2.04% |
| .NET 10 | Variable | HTTP | 5,409 | 5,406 | −0.24% | 7.61% |
| .NET 8 | TTL | HTTP | 5,427 | 5,312 | −1.47% | 2.44% |
| .NET 8 | Variable | HTTP | 5,440 | 5,223 | −2.63% | 4.73% |
| .NET 10 | TTL | Residual | 31.98 | 32.42 | +3.84% | 16.36% |
| .NET 10 | Variable | Residual | 32.02 | 30.77 | −0.19% | 11.53% |
| .NET 8 | TTL | Residual | 34.19 | 35.21 | +0.20% | 6.49% |
| .NET 8 | Variable | Residual | 35.88 | 34.48 | −2.22% | 17.90% |

All eight paired changes were smaller than the corresponding A/A
spread. HTTP p99.9 varied more. With TTL it moved by −24.9% on .NET 10
and +13.1% on .NET 8 against A/A spreads of 59.0% and 35.7%.
The tests could not establish an end-to-end latency improvement.

For the same slowest 1% of suspended lookups, the median share of
residual time **after** the origin was 97.9% for TTL and 98.8% for
variable expiry on the .NET 10 candidate. In individual runs that
share could be much lower. One .NET 8 candidate TTL trial spent only
46.3% there. Separating publication from caller scheduling would need
another timestamp between those actions.

[Timely arrivals](http-split.csv) are the suspended lookups with
dispatch delay below 100 µs. Within each group of 64 requests, slots
0–3 share a key (`repeat`), 4–11 use separate cold keys (`single`)
and the rest draw from the hot set (`hot`). Empty subsets have no row.
On .NET 10 with variable expiry, the paired residual p99 changed by
+0.2% for timely arrivals and +5.3% for the repeated key, with A/A
spreads of 11.3% and 16.2%. These comparisons against 0.9.2 cannot
establish that the earlier increase over 0.9.1 has been recovered.

## Loading admission

The [loading admission profile](../../v1-loading-admission-profile.md)
passed in [all twelve processes](loading.csv). Each runtime ran three
pairs with statistics off and on. All 72,000 normal requests completed.
The highest normal p99 was 40.81 ms on .NET 8.0.34 and 42.58 ms on
.NET 10.0.16 against the 250 ms limit. In every burst, backend execution
peaked at eight, the 24 excess requests were rejected and all 64 recovery
requests completed. The independent validator rejected all 23 malformed
inputs on each runtime. This is a separate test from the resident budget.

## Resident HTTP budget

The [5% service budget](../../v1-service-profile.md) was **inconclusive**
on both runtimes. All [60 processes](service-arms.csv) completed their
20,000 warmup and 60,000 measured requests. There were no rejections,
failed responses, timeouts or origin loads in the 3,600,000 measured
arrivals. These trials used the original client timer.

Each runtime compared three pairs of identical preloaded servers (A/A)
and twelve pairs of preloaded and cached servers. The latter exercised
TTL and TTI with statistics off and on. The [paired data](service-pairs.csv)
give CPU per completed request and latency measured from scheduled
arrival. A/A columns show the largest absolute changes. Cache columns
show the largest increases over the paired preloaded control.

| Runtime | A/A CPU | A/A p99 | Cache CPU | Cache p99 |
| --- | ---: | ---: | ---: | ---: |
| .NET 10 | 11.13% | 34.47% | +5.62% | +59.78% |
| .NET 8 | 8.48% | 8.64% | +8.91% | +80.75% |

All six A/A pairs exceeded 5% on at least one metric. On .NET 10,
all three TTL pairs with statistics off had a higher cache p99.
With statistics on, all three moved in the other direction. The
control variation prevents a runtime attribution from this test.

### Client delay on the same timer

For a [separate diagnostic](resident-dispatch.csv) we retained the
two frozen probe builds and repeated just TTL with statistics off.
The only additional client flag was `--record-dispatch`. Use three
alternating pairs per runtime with fresh client and server processes.
All 720,000 measured requests completed. The maximum number pending
at dispatch was 88 against a limit of 256.

Rank by total latency within each run. Of the 7,200 requests in the
slowest 1% across the twelve runs, 6,576 were already more than 1 ms
late before the client sent them. For those same 600 requests per run,
divide the sum of dispatch delays by the sum of total times. This
share ranged from 41.1% to 61.6%. Table entries are medians of the
three runs per arm. The p99 values are in ms and do not add.

| Runtime | Server | Total p99 | Dispatch p99 | After dispatch p99 | Dispatch share of slowest 1% |
| --- | --- | ---: | ---: | ---: | ---: |
| .NET 10 | Preloaded | 10.14 | 6.17 | 5.58 | 47.7% |
| .NET 10 | Cache | 14.15 | 8.52 | 8.97 | 48.4% |
| .NET 8 | Preloaded | 9.53 | 6.06 | 4.67 | 55.7% |
| .NET 8 | Cache | 8.67 | 5.66 | 4.22 | 52.0% |

The original timer can introduce substantial delay even with just
the preloaded server. There is also variability after dispatch, which
includes loopback transport, server processing and client validation.
Keep the original budget result. To isolate server costs, the next
measurement needs a separate load generator and server timestamps.
