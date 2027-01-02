# Separating HTTP jitter from lookup cost

The [v1 service procedure](../../v1-service-profile.md) requires independent
hosts and retains its original timer. Its [last result](service.md#client-delay-on-the-same-timer)
was inconclusive. This diagnostic changes the experimental unit and has
no authority to pass that gate.

## Protocol fixed before the full crossover

Run the [block driver](../../../tools/LoadingCache.ServiceProbe/blocks.py)
once per runtime in an exclusive timing lane. Use .NET 10 first, then
.NET 8, with Server GC. The trial unit is **one warmed host and one
client**. Each runtime gets three new processes per comparison. The
negative control reads the same array on both sides. In a cache trial
the left side reads the array and the right side awaits the cache with
the HTTP cancellation token. Cover TTL and TTI, each with statistics
off and on. Preload all 1,024 keys. Each side sends the same keys and
verifies the full JSON response.

One readiness request precedes 10 seconds of warmup per side. During
measurement, alternate which side goes first in each of 16 adjacent
pairs. Reverse the opening side for process two. Rotate the comparison
order across processes. Each block offers 4,096 requests at 2,000/s
with spin pacing, a maximum of 256 pending requests and a 5 s timeout.
Each side receives 65,536 measured requests per process. No filtered
requests, outlier trimming, adjustments to the offered rate, or retries
of noisy processes. Reject incomplete measurements, unexpected loads,
unsettled cache work, mismatched binaries and incorrect responses.

Report **all** per-host CPU/request and p99 differences as right divided
by left minus one. For p99 take nearest rank across *requests* on that
side of that host. Include delay from scheduled arrival until validated
response. For CPU use server process time from opening through draining
each block, including background maintenance and excluding report
serialization and final host disposal. The idle gaps for block control
make this unsuitable for inferring independent-host latency. Keep
dispatch, sent-to-completion, lookup and peak client concurrency per
block for diagnosis. A p99 difference cannot be split by subtracting
separately ranked percentiles.

Use the same precision screen for the control as in v1. If even one
host differs by more than 5% on either metric, record that this
diagnostic also lacks precision. Report the directional agreement of
the three host pairs and the median over the 24 within-host four-block
contrasts (adjacent ABBA or BAAB, no pairs across hosts). These are
descriptive repeated observations on one machine.

```sh
probe=tools/LoadingCache.ServiceProbe
dotnet build "$probe" -c Release
for runtime in net10.0 net8.0
do
  uv run --no-project "$probe/blocks.py" --dotnet "$(command -v dotnet)" \
    --bin "$probe/bin/Release/$runtime" --output "artifacts/crossover-$runtime"
done
```

## Pure blocks

Thirty fresh processes completed 960 measured blocks. The
[per-host file](http-hosts.csv) retains all three estimates for each
comparison with the raw digests. See also the [quartets](http-quartets.csv)
and [individual blocks](http-blocks.csv). CPU differences stayed in
the range −3.64% through +2.32%. No filtering was applied.

| Runtime | Comparison | CPU change, median | Host p99 changes, % | Median quartet p99 change |
| --- | --- | ---: | ---: | ---: |
| .NET 10 | Array control | −0.68% | −2.83, −8.73, −3.33 | −0.34% |
| .NET 10 | TTL | −0.97% | +1.56, +0.62, +6.32 | −1.52% |
| .NET 10 | TTL + stats | +0.70% | +9.49, +5.91, +5.29 | +10.33% |
| .NET 10 | TTI | −0.03% | +0.61, +7.74, +5.69 | +2.39% |
| .NET 10 | TTI + stats | −0.75% | +2.01, +88.85, −11.13 | +4.91% |
| .NET 8 | Array control | −0.09% | +27.17, −8.13, +8.36 | +6.29% |
| .NET 8 | TTL | −1.99% | −2.02, −8.46, −1.85 | +0.53% |
| .NET 8 | TTL + stats | −0.40% | +23.79, −4.77, +23.68 | +13.71% |
| .NET 8 | TTI | −1.01% | +2.45, +7.19, −11.72 | −1.33% |
| .NET 8 | TTI + stats | +1.05% | +11.51, −3.66, −0.13 | +1.95% |

Both controls fail the p99 precision screen. TTL with statistics
deserves particular scrutiny because the .NET 10 result was above
5% in all three runs and the quartet shifts agreed in sign.

## Within-block test

In the second .NET 10 negative control the two array reads differed
by 8.73% at p99. Reassigning the first twelve recorded trials to
alternating groups of four requests, independent of the backend,
produced differences within 3.3%. This exploratory check motivated a
new prospective diagnostic with its own processes. The first twelve
trials do not supply its results.

Run the same command with `--paired-requests` and a fresh output
directory. Keep the same request rate, trial count, duration, warmup,
block size, clocks and controls as above. Within a left-first block,
send requests to A, B, B, A in groups of four. Reverse the pattern
for a right-first block. Every pair of adjacent requests contains
both arms. Over two adjacent blocks, every key takes both paths.
Verify the server's actual assignment for every request. Drain the
cache at the end of every mixed block. The independent unit remains
the host, with 65,536 measured requests per arm per host.

Report all three paired p99 differences, computed across requests per
host per arm. Require all three control differences to be within 5%
before interpreting their precision. Process CPU can only be measured
for the combined traffic in this experiment. The CPU comparison uses
the pure blocks above. Alternating callers now share server queues and
maintenance with the other arm and halve the cache request rate. This
can hide interference. The independent-host gate remains inconclusive.

The [30 hosts](http-paired.csv) completed 3,932,160 measured requests.
All six controls met the p99 precision screen. Of the 24 comparisons,
one .NET 10 TTL process with statistics exceeded 5%. The table keeps
the order of the three processes. See the [quartets](http-paired-quartets.csv)
and [blocks](http-paired-blocks.csv) for the distributions within hosts.

| Comparison | .NET 10 p99 change, % | .NET 8 p99 change, % |
| --- | ---: | ---: |
| Array control | −0.31, +0.24, −4.01 | −0.87, +3.01, +0.23 |
| TTL | +0.35, −1.43, +4.65 | +1.37, −0.39, +2.90 |
| TTL + stats | +8.31, +1.13, +3.10 | −1.26, −1.99, +0.17 |
| TTI | −1.87, +0.87, +3.99 | +0.44, −0.13, +0.28 |
| TTI + stats | −4.15, +0.18, +2.16 | +1.93, +1.07, −0.90 |

For the +8.31% process the scheduled p99 was 1,989 and 2,155 µs.
Removing each request's measured lookup interval and ranking again
gave 1,989 and 2,153 µs. Ranking each request from dispatch instead
gave 1,407 and 1,399 µs. This diagnostic does not identify which
component delayed dispatch. Server queues, the first send in a burst
and the scheduler can all affect later arrivals. The admission metric
includes the full delay.

## Separate CPU sets

This control isolates a second question. Does taking the client off
the server's CPUs make fresh processes sufficiently repeatable? Use
the same frozen application as the paired requests. Run loopback in
one Linux arm64 container per pair member with no external network.
Give Kestrel logical CPUs 0–3 and the client 4–7, verify the masks and
check the loaded runtime, ASP.NET Core, probe and cache binaries.
The Docker VM still shares host scheduling and memory.

Use timer pacing at 2,000 requests/s with 10 seconds of warmup and 30
seconds of measurement. Record dispatch delays. For each runtime start
with three pairs of independent array controls. For each pair compute
the second labelled cost divided by the first minus one, reversing run
order for pair two. Stop that runtime after the three pairs if any CPU
or p99 absolute difference exceeds 5%. Otherwise run three more pairs
per TTL / TTI and statistics configuration against the array. Keep all
trials, including failed controls. This is a precision experiment with
dispatch instrumentation. The [v1 gate](../../v1-service-profile.md)
uses its own independent hosts and timing protocol.

All twelve runs returned every response and had identical binaries
within runtime. Both runtimes stopped after the three array pairs.
Disjoint logical CPUs did not provide the required precision.

| Raw results | CPU/request differences, % | Scheduled p99 differences, % |
| --- | ---: | ---: |
| [.NET 10](http-split-10.csv) | −0.26, −7.27, +5.02 | −12.54, +20.14, +57.42 |
| [.NET 8](http-split-8.csv) | −0.44, −6.35, +13.96 | −24.11, −0.52, −5.46 |

## One dispatch clock for two fresh services

This experiment isolates client drift while preserving two independent
server CPU counters and the full request rate. Start two fresh Kestrel
processes from the frozen paired build on the Mac. One client sends
each scheduled arrival to both servers, alternating first send in an
ABBA pattern. Reverse startup and first send in the middle repetition.
Both calls share the scheduled timestamp. Neither waits for the other
response before sending the next request.

Use one readiness request, 10 s of warmup and 30 s at 2,000/s **per
server**, timer pacing, 256 pending slots per arm and a 5 s timeout.
Require full delivery, the expected origin count, Server GC, matching
assembly hashes and verified dispatch order. Run three fresh array
pairs per runtime first. Stop after those controls on any absolute CPU
or p99 difference above 5%. Otherwise compare each TTL / TTI and
statistics combination to the array in three more pairs. Retain
failed controls. Common dispatch delays and simultaneous demand for
CPU can change both distributions. This is an independent precision
check with different resource sharing from the v1 gate.

### Checking for common dispatch delays

With timer pacing, the .NET 10 array p99 varied from 5.77 to 24.01 ms
across the 15 paired hosts. In two TTI comparisons without statistics,
the p99 starting at actual dispatch increased by 9.90% and 12.25%.
This suggests that the common clock could hide a delay. It does not
establish a lookup regression. Responses can still queue behind other
requests at the server or on the client.

For a separate experiment use the same pairs and stopping rule on
both runtimes with a spinning client (`--paced`). Keep the service
binaries, per-host rate, schedules, send order and all outcomes.
Report the original timer measurements regardless of this result.
Check dispatch to completion separately for all pairs, including the
array controls, before interpreting directional differences. The
spinning dispatcher consumes a client core outside server CPU time.

#### Timer-paced pairs

[.NET 10](http-twins-10.csv) and [.NET 8](http-twins-8.csv) both used
the frozen Kestrel builds from the block tests. Each row below shows
the minimum and maximum **pair difference** across three fresh pairs.
CPU includes the whole server process. Scheduled p99 starts at the
offered time. The last column starts immediately before the actual
send. The two percentiles need not come from the same request.

| Runtime | Second host | CPU/request, % | Scheduled p99, % | After dispatch p99, % |
| --- | --- | ---: | ---: | ---: |
| .NET 10 | Array | −2.66 to −0.41 | −0.67 to +2.36 | −0.05 to +1.25 |
| .NET 10 | TTL | −0.25 to +0.95 | +0.60 to +1.21 | −5.97 to +6.09 |
| .NET 10 | TTL + stats | +0.45 to +1.77 | −0.72 to +2.40 | −4.22 to +3.47 |
| .NET 10 | TTI | −0.21 to +1.91 | +0.92 to +2.15 | +3.25 to +12.25 |
| .NET 10 | TTI + stats | +0.26 to +3.05 | −1.91 to +1.53 | −3.09 to +4.85 |
| .NET 8 | Array | −0.16 to +0.47 | −0.96 to +1.03 | −5.40 to +4.29 |
| .NET 8 | TTL | +0.68 to +1.29 | −0.32 to +0.61 | −1.75 to +4.14 |
| .NET 8 | TTL + stats | −1.04 to +1.48 | +0.02 to +0.18 | +0.77 to +2.70 |
| .NET 8 | TTI | −0.28 to +1.18 | +0.25 to +4.38 | +0.68 to +11.67 |
| .NET 8 | TTI + stats | +0.11 to +0.75 | −0.25 to +0.86 | +0.06 to +2.94 |

All 3,600,000 measured responses validated. Scheduled service p99 and
CPU/request stayed within 5% for every pair. The first array's
dispatch p99 alone was 3.28–10.42 ms on .NET 10 and 1.27–1.28 ms on
.NET 8. On .NET 8 even an array control exceeded 5% in magnitude after
dispatch. These data bound relative cost **under the paired load**.
They leave the original independent-host budget inconclusive.

#### Shared clock with a spinning client

The [second .NET 10 series](http-shared-spin-10.csv) and
[second .NET 8 series](http-shared-spin-8.csv) used the same frozen
binaries as the timer pairs. In the three control pairs on each
runtime both sides ran the array. All 720,000 responses validated.

| Runtime | CPU/request difference | Scheduled p99 difference | After dispatch p99 difference |
| --- | ---: | ---: | ---: |
| .NET 10 | −1.13 to +0.17% | −26.86, −0.45, +1.10% | −16.97 to +1.46% |
| .NET 8 | −0.48 to +0.39% | +25.40, −11.42, −16.05% | −18.41 to +12.51% |

The first arm's dispatch p99 fell to 14–18 µs. Differences between
identical services still exceeded 5% after dispatch on both runtimes.
The stopping rule excluded the cache comparisons. Even the post hoc
[placebo partitions](http-placebo.csv) of the same control requests
can fail. Alternating two sends per host (`within`) left a −6.32%
scheduled p99 difference on .NET 8. Do not choose a partition by its
fit to these six pairs. CPU/request was repeatable under shared pacing.
An end-to-end p99 change of 5% remains unresolved.

Build [SharedClock.cs](SharedClock.cs) as a console program for the same
runtime as the service with nullable and implicit usings enabled. Run
[twin_hosts.py](twin_hosts.py) with `--dotnet` pointing to dotnet,
`--server` to the service output directory, `--client` to the client
DLL and `--output` to a fresh directory. Add `--paced` for spin pacing.
Use `--verify` on the same inputs to recheck saved measurements.
