# Returning to low contention

## Weighted TTL on the same cache

The [driver](OwnershipCycles.cs) warms a weighted cache, starts the
second group behind a barrier and leaves the original thread in charge
of the last two phases. Each measured round times 262,144 new keys on
one thread and 262,144 on ten. When the group stops, it times the
next 8,192 separately from the remaining 253,952 and final cleanup.
The rate runs measure elapsed, process CPU and total allocation per op.
A separate sampling run times each individual transaction. Each result
below is the median of four process medians, six measured rounds after
five warmups in each [process](peak-handover.csv). Pairs are 0.9.2 /
Peak on .NET 10 Server GC. Times are ns/op except where marked.
See also [Caffeine and repeated cycles](peak-bursts.md) for the cost
of multiple transitions on one instance.

| Metric | Before | Ten writers | First 8,192 back | Last 253,952 |
| --- | ---: | ---: | ---: | ---: |
| Load elapsed | 250.4 / 217.7 | 130.4 / 145.8 | 243.0 / 233.3 | 278.0 / 240.8 |
| Load CPU | 255.4 / 224.3 | 377.8 / 424.3 | 271.7 / 259.4 | 470.8 / 250.9 |
| Load B/op | 88.9 / 88.8 | 232.0 / 230.9 | 232.0 / 92.6 | 232.0 / 90.9 |
| Load p99.9, µs | 1.0 / 0.9 | 2.6 / 2.2 | 42.4 / 1.9 | 39.5 / 1.1 |
| Load p99.99, µs | 1.7 / 1.6 | 1,851 / 1,306 | 48.7 / 17.2 | 51.7 / 2.9 |
| Put elapsed | 162.9 / 150.9 | 134.1 / 115.6 | 167.5 / 172.7 | 169.6 / 168.9 |
| Put CPU | 164.5 / 150.9 | 344.6 / 244.3 | 187.3 / 197.5 | 188.2 / 179.7 |
| Put B/op | 0.8 / 0.9 | 144.0 / 141.2 | 144.0 / 3.4 | 144.0 / 2.5 |
| Put p99.9, µs | 0.4 / 0.3 | 2.6 / 2.1 | 38.2 / 0.8 | 39.0 / 0.6 |
| Put p99.99, µs | 1.5 / 0.8 | 2,811 / 2,359 | 43.0 / 3.5 | 42.5 / 2.4 |
| Load + seven reads elapsed | 66.5 / 63.0 | 35.3 / 35.4 | 65.5 / 63.5 | 68.9 / 66.4 |
| Load + seven reads CPU | 72.7 / 66.6 | 113.7 / 117.8 | 93.2 / 93.9 | 102.6 / 103.1 |

Pure churn resumes entry reuse within the first 8,192 requests.
The first returning put batch costs 3.1% more time and 5.3% more CPU.
The mixed sequence stays at 29 B/op throughout on both engines since
readers can retain references. The last phase includes the final drain.
On load its median duration fell from 38.6 to 13.7 µs. On put it fell
from 32.8 to 13.1 µs.

## The ten-writer burst needs a control

The ten-writer load phase took **11.8% more time and 12.3% more CPU**
in the rate experiment. The four 0.9.2 medians span 126–154 ns and
Peak spans 121–163 ns. The [earlier experiment](writer-pressure.md#a-single-commit-after-user-code)
went the other way. The per-process medians of the worst transaction
also matter. The largest during a load burst rose from 18.1 to 20.5 ms.
On put it rose from 16.0 to 17.5 ms. Those values are maxima of
medians of round maxima, so a single stall can be worse.

To distinguish a transition cost from machine variation, use one
additional experiment with the same rate workload. Run all six orders
of Ref, Twin and Peak twice, shuffled with `random.Random(12017294)`.
Ref and Twin have identical 0.9.2 assemblies. For each of the 12 blocks,
compare Peak against the average of the two controls. Report the
median paired delta, the third and tenth ordered deltas and the
absolute Ref/Twin spread. Keep all blocks. The interval is descriptive
because neighboring processes share one host. Calculate total
ns/op per round across all 786,432 additions before taking medians.
This check supplements the four-process comparison above.

## Weighted variable expiration

The [variable version](publication.md#different-deadlines-during-a-writer-burst)
mixes 15-minute, one-hour and unbounded durations. Each round verifies
the surviving identities and deadlines. The [three-process comparison](peak-variable-shifts.csv)
uses the same phases, units and measurement windows as the fixed
expiration test.

| Metric | Before | Ten writers | First 8,192 back | Last 253,952 |
| --- | ---: | ---: | ---: | ---: |
| Load elapsed | 296.0 / 260.8 | 168.3 / 183.7 | 269.3 / 278.5 | 294.5 / 284.4 |
| Load CPU | 334.0 / 264.0 | 472.4 / 539.6 | 296.9 / 300.8 | 360.2 / 286.7 |
| Load B/op | 248.0 / 88.8 | 258.5 / 247.5 | 257.1 / 96.0 | 257.2 / 90.7 |
| Load p99.9, µs | 1.29 / 0.96 | 2.48 / 3.42 | 53.94 / 2.02 | 54.15 / 1.12 |
| Load p99.99, µs | 3.40 / 2.23 | 3,152 / 3,069 | 60.54 / 7.10 | 61.38 / 4.81 |
| Put elapsed | 232.0 / 181.5 | 133.6 / 132.3 | 216.6 / 195.5 | 219.6 / 195.0 |
| Put CPU | 284.1 / 183.0 | 272.8 / 268.9 | 237.4 / 212.7 | 243.8 / 207.9 |
| Put B/op | 160.0 / 0.9 | 170.5 / 158.3 | 169.0 / 6.8 | 169.4 / 3.7 |
| Load + seven reads elapsed | 101.5 / 97.4 | 43.8 / 37.1 | 100.5 / 97.1 | 104.1 / 102.5 |
| Load + seven reads CPU | 112.8 / 109.7 | 166.2 / 147.9 | 133.3 / 130.2 | 134.3 / 153.1 |

In the variable load burst, process CPU rose 14.2% and p99.9 rose 38%.
At p99.999 the burst cost 8.61 / 9.11 ms. The final mixed phase also
used 14% more CPU even though the elapsed times were close. Check those
three costs on the same 12-block design, shuffled with seed 30050095,
retaining the separate rate and sampling runs.

## What happens at two and 64 writers?

[Three processes per cell](peak-fanout.csv) with weighted TTL loads.
Use the same four phases, keeping five rounds after four warmups.
The pairs are 0.9.2 / Peak. The 64-worker phase oversubscribes the
ten-core host.

| Metric | One → two → one | One → 64 → one |
| --- | ---: | ---: |
| Before, ns/load | 248.5 / 213.2 | 239.9 / 220.4 |
| Burst, ns/load | 180.5 / 196.5 | 134.3 / 159.2 |
| Burst, CPU ns/load | 363.1 / 433.5 | 429.9 / 488.2 |
| Burst p99.9, µs | 82.75 / 9.33 | 2.50 / 3.08 |
| Burst p99.99, µs | 128.58 / 180.25 | 18,639 / 17,060 |
| First 8,192, ns/load | 247.6 / 238.1 | 240.9 / 248.0 |
| First 8,192, B/load | 232.0 / 89.9 | 232.0 / 135.7 |
| Remainder, ns/load | 295.2 / 235.8 | 287.5 / 243.7 |
| Remainder, B/load | 232.0 / 90.2 | 232.0 / 90.4 |
| Remainder p99.9, µs | 38.71 / 0.96 | 43.58 / 1.04 |

The original rate comparison shows two more burst costs. At two
workers CPU rose 19%, and at 64 elapsed rose 19% with all three
processes slower. Peak took longer to start reusing retired entries
after 64 writers. Apply the same balanced rate control with the
nine-round driver and seeds 12017296 and 12017358. The CPU, allocation
and elapsed totals include all phases. Timing each call can change the
contention pattern, so tail and rate results are kept separate.

## Paired controls

With [ten writers and fixed TTL](peak-burst-controls.csv), the
four-process signal survived a balanced order test. The entries
are medians of each block's percentage difference relative to its
two controls, with the third and tenth ordered values in brackets.

| Phase | Elapsed | Process CPU | B/load |
| --- | ---: | ---: | ---: |
| Before | −10.1% [−11.3, −7.8] | −11.0% [−11.9, −9.1] | ≈0% |
| Ten | +13.8% [+2.2, +24.8] | +18.7% [+11.2, +30.6] | −0.7% |
| First 8,192 | −4.7% [−6.0, −1.0] | −5.1% [−7.6, +0.1] | −60.1% |
| Last 253,952 | −11.9% [−15.2, −9.4] | −43.0% [−45.2, −41.3] | −61.0% |
| Whole round | −4.9% [−7.8, −0.3] | −7.5% [−12.5, +2.9] | −25.9% |

The ten-writer phase had median costs of 128.5 and 127.8 ns/load
on the controls, 148.5 on Peak. The median absolute control spread
was 5.0% for elapsed and 4.8% for CPU. Median GC pause charge was
zero in that phase for each engine. The lower total cost includes
less GC during the last phase.

Repeat with [two writers](peak-two-controls.csv) and
[64 writers](peak-many-controls.csv) in the same 12-block design.
These figures use the shorter nine-round driver above.

| Writers | Burst time | Burst CPU | Whole time | Whole CPU | Whole B/load |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 2 | +2.4% [−3.4, +13.7] | +8.2% [−5.6, +15.2] | −4.2% | −5.3% | −26.2% |
| 64 | +12.0% [+1.8, +28.0] | +22.3% [−3.3, +37.6] | −6.2% | −9.1% | −25.4% |

At two writers, control variation was large relative to the observed
burst difference. The median absolute difference between control times
was 14.9%. At 64 it was 3.7%. The larger burst still regressed with
essentially unchanged allocation in that phase, about 232 B/load.
Returning to one writer after 64 used 134 B/load in the first 8,192,
compared with 91 B/load after two. The 12-block trials do not
replace the per-call distributions from the smaller experiment.

[Variable duration controls](peak-vary-controls.csv) did not reproduce
the initial increase in load burst CPU. It changed by +1.0% [−12.8,
+9.2] and elapsed by −4.8% [−10.5, −2.5]. Load plus seven reads saved
13.9% elapsed and 12.8% CPU in the ten-writer phase. When the writer
returned to the last phase the same mix saved 7.4% elapsed but used
6.0% more CPU [−1.5, +10.3].

Burst p99.9 in the separate variable sampling run changed by −10.0%
[−33.5, +6.0] and p99.99 by −1.7% [−5.7, +3.0]. **p99.999 increased**
by 22% [+5.2, +29.1], from 7.44 / 7.85 ms on the two controls to
9.68 ms. In a 262,144-call window that rank is the third slowest
operation. At the same rank in the last phase, latency fell from
106 / 99 µs to 19 µs.

## Renewing existing entries as readers arrive

[RenewalTurns](RenewalTurns.cs) replaces or reads the same 65,536
entries over eight passes per phase. The rules alternate between 120
and 90 seconds. One reader starts. Ten workers take disjoint slices
of each sweep, or walk overlapping ranges for shared reads. The
original reader handles the first 8,192 and final 516,096 requests
after the burst. The [four-process experiment](peak-renewal-transitions.csv)
uses the system clock and retains five rounds after four warmups.
Pairs are 0.9.2 / Peak, ns per request.

| Operation | Before | Ten workers | First 8,192 | Last 516,096 |
| --- | ---: | ---: | ---: | ---: |
| Read | 89.1 / 72.1 | 21.7 / 21.3 | 88.4 / 92.3 | 85.0 / 73.7 |
| Read CPU | 267.1 / 72.5 | 171.8 / 168.5 | 265.6 / 104.7 | 235.9 / 74.0 |
| Shared read | 98.8 / 73.0 | 21.6 / 25.1 | 93.9 / 86.3 | 90.3 / 74.4 |
| Shared CPU | 296.3 / 73.7 | 164.2 / 175.7 | 286.2 / 95.6 | 273.1 / 74.6 |
| Replace | 102.8 / 93.9 | 25.9 / 26.7 | 101.8 / 113.2 | 94.2 / 94.8 |
| Replace CPU | 314.9 / 94.4 | 204.8 / 220.8 | 302.2 / 127.3 | 246.0 / 95.1 |

The shared phase costs 16% more time and 7% more CPU. It loses
fewer buffer events, about 436,000 down from 462,000. The first
returning replace batch takes 11% longer but uses 58% less CPU.
Once writers stop competing, registration in the shared read buffer
can give way to direct recording. Dropped records in the final phase
had a median of zero on all three Peak workloads.

[Two more processes per build and workload](peak-renewal-clock.csv)
use a manual clock. After **each** of the four phases they compare
every entry's value identity and remaining lifetime. Entries untouched
during the first returning 8,192 calls must have 89 seconds left,
while the renewed subset has 120. At equality no quiet lookup may
succeed. Cleanup must eventually retire all 65,536 entries. All
12 processes passed, including the overlap and replacement cases.
These timings remove system clock reads and include a full audit
between phases. Use the system clock trials for performance.

## Reproduce the handover

From the repository root, use the Release core library and a fresh
directory outside the checkout. Both probes use only the public API.
Build them once. For comparisons, keep the probes and runtime fixed
and copy the other build of `LoadingCache.dll` beside each probe
**after** building. The optional clock run verifies expiration across
the handover independently of timing.

```sh
drivers=docs/benchmarks/runtime-0.9.5
lab=$(mktemp -d)
cp src/LoadingCache/bin/Release/net8.0/LoadingCache.dll "$lab/"
for name in OwnershipCycles RenewalTurns
do
    mkdir "$lab/$name"
    cp "$drivers/$name.cs" "$lab/$name/Program.cs"
    printf '%s\n' '<Project Sdk="Microsoft.NET.Sdk">
      <PropertyGroup>
        <OutputType>Exe</OutputType>
        <TargetFramework>net10.0</TargetFramework>
        <ImplicitUsings>enable</ImplicitUsings>
        <Nullable>enable</Nullable>
      </PropertyGroup>
      <ItemGroup>
        <Reference Include="LoadingCache">
          <HintPath>../LoadingCache.dll</HintPath>
        </Reference>
      </ItemGroup>
    </Project>' > "$lab/$name/$name.csproj"
    dotnet build "$lab/$name" -c Release -o "$lab/bin/$name"
done

cycles="$lab/bin/OwnershipCycles/OwnershipCycles.dll"
renew="$lab/bin/RenewalTurns/RenewalTurns.dll"
DOTNET_gcServer=1 dotnet "$cycles" 11 10 load 0 rate weight-ttl
DOTNET_gcServer=1 dotnet "$cycles" 11 10 load 0 sample weight-ttl
DOTNET_gcServer=1 dotnet "$renew" 9 10 shared rate system
DOTNET_gcServer=1 dotnet "$renew" 9 10 shared rate clock
```

Check for `server=True` on stderr. Replace `load 0` with `put 0`
or `load 7` for the other writer workloads. For renewal use `read`
for disjoint slices and `put` for replacements. Phase 0 is the
initial caller, 1 the concurrent group, 2 the first returning calls
and 3 the rest. Keep the final cleanup in phase 3. Use the rate runs
for costs and the sample runs for latency. For each phase, discard
rounds 0–4 of the writer run and 0–3 of the renewal run. Take the
median within each process, then the median across processes. For
the whole cycle, combine the four elapsed times and operation
counts within each round **before** taking medians.
