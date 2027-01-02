# HTTP costs of the 0.9.5 candidate

The production-style test compares two cache versions under load.
The independent [resident budget](../../v1-service-profile.md)
compares a cache with an array. A version comparison within 5%
cannot establish the overhead of using a cache.

## Weighted traffic with a real HTTP origin

Use [the mixed service](../../../tools/LoadingCache.ServiceProbe/traffic.py)
with `--paced`, separate .NET 10 and .NET 8 builds, and the two
[local DLLs](qualification.md#build-identity) Ref and SolutionQ.
The client spins to dispatch 2,000 requests per second. That core
is additional to the CPU charged to the server. Each fresh host
uses a weight limit of 2,304, a count limit of 1,024 and a maximum
of 64 concurrent loads. The HTTP origin waits four milliseconds.
The trace combines hits, unique loads and requests sharing a key.

Each of [64 processes](candidate-http-mixed.csv) completed 60,000
measured requests after ten seconds of warmup, for 3,840,000 total.
Peak outstanding requests at dispatch were 78 on .NET 10 and 68
on .NET 8, below the limit of 256. TTL caused 10,234–10,238 backend
calls per trial and variable expiry caused 8,442. All runs included
both expiration and eviction for weight. Counters reconciled
successful origin calls, coalesced waiters and misses.

The table shows the median of four paired percentage changes from
0.9.2. Alongside each, the second value is the largest absolute
change in four identical-candidate pairs. Times include dispatch
delay. Positive changes are worse.

| Runtime | Expiry | CPU/request | Scheduled p99 | Scheduled p99.9 |
| --- | --- | ---: | ---: | ---: |
| .NET 10 | TTL | +0.17 / 4.92 | −0.41 / 2.95 | +16.83 / 44.53 |
| .NET 10 | Variable | +0.35 / 5.98 | −0.17 / 3.72 | −1.44 / 60.46 |
| .NET 8 | TTL | −0.01 / 4.69 | +0.31 / 2.83 | −8.87 / 44.44 |
| .NET 8 | Variable | −0.68 / 9.70 | +0.51 / 4.48 | −19.06 / 32.31 |

Each median CPU and p99 movement is under 0.7%. All are smaller
than the corresponding control variation. The tail is less stable.
In particular, .NET 10 TTL p99.9 went from 6.28 to 18.77 ms in
the third pair and from 7.93 to 5.90 ms in the fourth.
The median of paired changes can differ in sign from a comparison
of the two unpaired medians.

| Runtime | Expiry | CPU µs/request | p99 ms | p99.9 ms | More than 10 ms, Ref → candidate | Identical controls |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| .NET 10 | TTL | 227.52 → 230.07 | 5.43 → 5.39 | 7.05 → 8.23 | 80 → 175 | 133 / 125 |
| .NET 10 | Variable | 217.09 → 218.02 | 5.31 → 5.35 | 6.58 → 6.20 | 111 → 88 | 85 / 141 |
| .NET 8 | TTL | 589.67 → 593.06 | 5.35 → 5.30 | 7.16 → 7.31 | 88 → 85 | 235 / 188 |
| .NET 8 | Variable | 571.76 → 562.59 | 5.31 → 5.37 | 10.97 → 7.80 | 253 → 149 | 138 / 206 |

Times here are per-arm medians. Counts sum all four trials per
arm (240,000 requests). Neither the ten-millisecond counts nor
the extreme percentiles have a consistent direction across arms.

### Dissecting the long responses

[Split waits](candidate-http-split.csv) measure time outside the shared
origin interval in the same lookup. On .NET 10 TTL, p99 of that residual
for suspended requests was 31.31 µs on Ref and 31.98 µs on SolutionQ.
The median paired increase of 1.68% was below the 9.7% maximum absolute
control movement.

Use [the same request indices](candidate-http-stalls.csv) for every
component of a slow response. Subtract dispatch lateness and the server
lookup interval from total latency to obtain the remaining client,
transport and host time. Split the lookup by overlap with the origin.
No subtraction of independently ranked percentiles is involved.

Of the 175 responses over 10 ms on .NET 10 TTL, 87 occurred in one
100 ms block of the third candidate trial, including 63 immediate
lookups. Dispatch took more than half the time on seven responses,
the origin on 74, and other client, transport and host time on 85.
The remaining nine had no majority component. On Ref the corresponding
counts were 0, 54, 24 and 2. Time in lookup outside the origin made up
0.53% of the total slow-response time on the candidate and 2.12% on Ref.
Across all 2,280 slow responses including controls, that residual never
took a majority. These measurements locate the extra delay in the request
timeline. They cannot establish why the host or client paused.

## Independent resident budget

**Inconclusive on both runtimes.** The [independent controls](candidate-resident-pairs.csv)
exceeded the precision limit before interpreting any cache costs.
The [sixty arms](candidate-resident.csv) each completed all 60,000
requests with zero loader calls, timeouts, rejections or failures.
This is a separate set of 3.6 million measured responses.

Use [run.py](../../../tools/LoadingCache.ServiceProbe/run.py) once
per framework with no smoke or pacing override. It compares identical
arrays and also an array versus a preloaded cache under TTL and
TTI, with statistics off and on, across three rounds. Use the
original client timer. An absolute difference over 5% in CPU or
p99 between any two paired controls makes the runtime inconclusive.

| Runtime | A/A CPU % range | A/A p99 % range | Cache pairs over 5% CPU | Cache pairs over 5% p99 |
| --- | ---: | ---: | ---: | ---: |
| .NET 10 | −5.34 to +2.06 | −5.65 to +6.72 | 3/12 | 2/12 |
| .NET 8 | −2.79 to +7.09 | −7.92 to +33.92 | 2/12 | 4/12 |

Keep all outcomes. For example .NET 10 TTI with statistics off
gave CPU changes of −4.54%, +22.15% and −0.40%. The
p99 changes were −11.5%, −54.9% and −7.4%. Neither a median across
these trials nor a change of dispatch timer qualifies the original
5% target.

## Same clock, separate processes

[Paired diagnostics](candidate-twin-clocks.csv) use [one client](SharedClock.cs)
and [two fresh hosts](twin_hosts.py) per pair. Both hosts see the same 2,000
scheduled arrivals/s for 30 s after 10 s of warmup. Alternate send order by
request and reverse the initial order on repetition two. Stop at invalid
accounting. The change in concurrency and client rules out substituting this
for the original gate.

| Runtime | A/A CPU range | A/A p99 range | Valid cache pairs | Cache CPU range | Cache p99 range |
| --- | ---: | ---: | ---: | ---: | ---: |
| .NET 10 | −1.29 to +1.81% | −3.01 to +0.97% | 12 of 12 | −0.65 to +2.96% | −2.40 to +1.73% |
| .NET 8 | −0.17 to +0.07% | +0.08 to +0.91% | 10 of 12 | −0.57 to +0.99% | −2.64 to +2.48% |

The .NET 8 TTI pair with statistics on stopped the run at repetition two.
At request index 10,768 the two sends were 420.83 and 420.64 ms late.
Both client queues reached the limit of 256 at 619 identical indices.
The control rejected 622 and the cache rejected 619 of 60,000. The CSV
retains both invalid rows and excludes them from the ranges. Repetition
three did not run. No automatic retry.

The valid pairs show less scatter in scheduled p99. Dispatch can mask
differences. The p99 **after** dispatch changed by up to +8.00% on
.NET 10 and +9.04% on .NET 8, with a −6.47% swing in a .NET 10 A/A pair.
That diagnostic includes client and transport work. It cannot isolate
server processing or establish a universal 5% bound.
