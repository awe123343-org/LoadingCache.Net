# Fresh writes on Peak

[Local comparison](peak-streams.csv) of .NET 10.0.16 Server GC and Caffeine
3.3.1 on Java 25.0.5.1, Apple M1 Pro. Each line uses three independent
processes per configuration. The four configurations have 276 process
records altogether. We used the [stream protocol](candidate.md#fresh-keys-under-capacity-pressure)
with [variable expiry support](variable-stream.diff). Trial order rotates
between processes. Each process measures seven rounds after six .NET or
twelve JVM warmups. The rows give medians of process medians.

Each run starts full with statistics on and 65,536 mappings. A weighted
mapping costs two units out of 131,072. TTL and variable deadlines are
long enough to isolate capacity eviction. Each round issues 524,288
fresh additions. We check evictions, invocations, lookup totals, operation
counts and the key checksum before using a round. The recent stream
uses up to 32 writer-local keys and the shared stream uses 8,192
preheated keys. Each mixed transaction counts as eight operations.

**Elapsed / process CPU, ns per operation** includes final cleanup.
Elapsed change compares Peak with 0.9.2. Direct runs Caffeine with the
caller's thread as executor. Both .NET runs charge managed allocations
on all threads. We have no equivalent Java allocation measurement.

## One writer

| Workload | 0.9.2 | Peak | Caffeine | Direct | Elapsed change | B/op, 0.9.2 / Peak |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Weighted TTL load | 242.9 / 243.6 | 211.2 / 213.7 | 153.5 / 334.4 | 285.8 / 314.8 | -13.0% | 73.2 / 73.2 |
| Weighted TTL put | 158.5 / 160.0 | 146.2 / 149.9 | 123.4 / 204.4 | 222.6 / 244.4 | -7.8% | 1.3 / 1.3 |
| Variable load | 273.6 / 349.7 | 230.4 / 232.5 | 144.1 / 306.5 | 263.3 / 279.6 | -15.8% | 232.0 / 74.7 |
| Variable put | 227.0 / 287.7 | 174.1 / 175.7 | 114.2 / 167.5 | 216.0 / 240.6 | -23.3% | 160.0 / 2.9 |
| Listener load | 248.0 / 249.5 | 237.7 / 240.4 | 124.2 / 250.5 | 219.1 / 246.3 | -4.2% | 73.8 / 73.9 |
| Listener put | 152.0 / 154.2 | 160.7 / 162.2 | 109.0 / 151.1 | 177.8 / 180.6 | +5.7% | 1.9 / 1.7 |
| Weighted load | 210.6 / 211.4 | 191.2 / 193.0 | 139.5 / 267.2 | 223.0 / 239.5 | -9.2% | 73.0 / 73.1 |
| Weighted put | 128.3 / 130.0 | 127.0 / 128.4 | 121.7 / 173.3 | 181.1 / 191.4 | -1.0% | 1.0 / 1.0 |
| Size load | 201.1 / 204.7 | 196.7 / 199.3 | 122.8 / 258.2 | 216.6 / 247.6 | -2.2% | 74.2 / 74.0 |
| Size put | 119.4 / 121.4 | 121.8 / 124.8 | 111.0 / 151.2 | 177.9 / 179.3 | +2.0% | 1.5 / 2.1 |
| Weighted TTL load + 7 recent | 64.7 / 73.1 | 60.2 / 71.2 | 64.8 / 170.8 | 83.7 / 86.6 | -6.8% | 27.0 / 27.0 |
| Weighted TTL put + 7 recent | 52.7 / 53.0 | 50.5 / 50.7 | 52.5 / 131.4 | 71.5 / 74.7 | -4.2% | 18.0 / 18.0 |

## Ten writers

| Workload | 0.9.2 | Peak | Caffeine | Direct | Elapsed change | B/op, 0.9.2 / Peak |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Weighted TTL load | 130.4 / 401.3 | 126.8 / 406.7 | 158.1 / 438.0 | 160.4 / 356.4 | -2.8% | 216.0 / 213.9 |
| Weighted TTL put | 118.8 / 269.1 | 106.2 / 246.9 | 145.2 / 291.1 | 136.4 / 240.1 | -10.6% | 144.0 / 143.0 |
| Variable load | 155.2 / 434.0 | 152.9 / 438.2 | 154.8 / 602.6 | 142.1 / 376.9 | -1.5% | 246.0 / 231.3 |
| Variable put | 147.2 / 346.2 | 130.1 / 293.7 | 132.1 / 344.3 | 127.0 / 251.5 | -11.6% | 173.6 / 158.2 |
| Listener load | 127.1 / 496.3 | 128.6 / 471.4 | 136.5 / 371.7 | 124.4 / 287.3 | +1.1% | 176.0 / 176.0 |
| Weighted load | 120.9 / 423.5 | 121.4 / 414.8 | 150.6 / 377.3 | 138.4 / 296.4 | +0.4% | 176.0 / 174.9 |
| Weighted put | 94.1 / 204.7 | 88.0 / 191.8 | 135.6 / 269.0 | 131.3 / 249.6 | -6.5% | 104.0 / 102.9 |
| Weighted TTL load + 7 recent | 32.5 / 112.4 | 33.4 / 116.0 | 65.2 / 412.4 | 64.8 / 393.3 | +2.8% | 27.0 / 27.0 |
| Weighted TTL put + 7 recent | 27.9 / 90.6 | 26.4 / 84.5 | 52.1 / 307.7 | 48.1 / 237.2 | -5.3% | 18.0 / 18.0 |
| Weighted TTL load + 7 shared | 34.8 / 156.7 | 33.3 / 153.5 | 64.4 / 389.1 | 66.0 / 380.2 | -4.4% | 27.0 / 27.0 |
| Weighted TTL put + 7 shared | 31.5 / 132.6 | 31.6 / 135.7 | 55.3 / 298.5 | 50.9 / 263.9 | +0.5% | 18.0 / 18.0 |

## Interpretation

One writer saves 13.0% on weighted TTL loads. The remaining gap to
default Caffeine is 57.7 ns or 38%, while Peak consumes 36% less
process CPU. The executor changes scheduling and how many observations
reach the policy. The [direct control](architecture.md#whose-time-is-measured)
puts a cost on the whole process doing that work inline. It cannot isolate
every difference between the runtimes. Synchronous listener loads are
still slower than both Java configurations and a listener put costs
5.7% more than on 0.9.2. The listener runs under the delivery contract
described in the [callback experiment](publication.md#synchronous-eviction-callbacks).

The variable timer path saves about 157 B per addition on one writer.
Concurrent churn saves 15 B per load and put. At ten writers all eleven
elapsed medians are below default Caffeine. Variable load and put are
within 2% and both trail Direct. Peak uses less CPU than the default
in nine cells and less than Direct in five. The four mixed cells have median hit rates
above 99.6% in every process on both runtimes. The
[demand shifts](read-learning.md) exercise cases where the reader
has to protect a new working set.

The earlier [Cape weighted put regression](integrated.md#steady-streams)
motivated a change in publication. With Peak the three ten-writer process
medians were 88.0, 86.0 and 97.8 ns against 94.1, 95.4 and 89.1. The
distributions overlap. This steady test does not answer how well a
single cache handles the [sudden arrival of other writers](peak-transitions.md).

## When a read changes the deadline

[Renewal measurements](peak-renewals.csv) use the [C#](../weighted-0.9/ResidentExpiry.cs)
and [Java](../weighted-0.9/ResidentExpiry.java) resident drivers.
Each process walks 65,536 residents 16 times per round. We retain
nine rounds after eight warmups. Values and deadlines are checked.
Wall times in ns/op come from three process medians. The
[separate CPU run](peak-renewal-cost.csv) uses four .NET processes
per configuration. The first three rows use the system clock. The
last advances a controlled clock two seconds at a time. Replacements
run the value update and expiry callback together.

| Operation | 0.9.2 | Peak | Caffeine | 0.9.2 CPU | Peak CPU |
| --- | ---: | ---: | ---: | ---: | ---: |
| Read and alternate 20 s / 10 s | 93.71 | 69.17 | 34.82 | 296.85 | 75.61 |
| Replace and alternate 20 s / 10 s | 102.69 | 93.64 | 59.11 | 297.13 | 95.29 |
| Replace and renew 10 s | 99.48 | 94.84 | 43.44 | 311.20 | 96.32 |
| Read with 2 s steps | 58.52 | 47.29 | 32.75 | 178.03 | 51.35 |

Read and renew saves 26% elapsed and 75% CPU. Bypassing the shared
ring for a stable reader means the read buffer loses far fewer
observations, 448 versus about 418,238 per million-operation window
in the CPU probe. A sampling decision can still coalesce repeated
reads before they reach the buffer. The earlier [Caffeine measurement](architecture.md#how-much-feedback-reaches-caffeine)
found that the default executor drained fewer than one in ten read
observations on this workload. It still had to publish valid deadlines.
A twofold wall-time difference remains. The cost of checking for
concurrent replacement and reentrant callbacks is visible in the
[ownership experiments](architecture.md#giving-an-uncontended-reader-policy-ownership).

## When the working set changes

The [weighted TTL traces](peak-traffic.csv) use a controlled clock
and 1,048,576 requests per round. Three processes retain nine rounds
each after eight .NET or twenty JVM warmups. The drivers replay the
same input, check the checksum and finish the trace within the weight
limit. Each time cell is median elapsed / process CPU ns per request.
Hits are per round for 0.9.2 / Peak / Caffeine.

| Traffic | Workers | 0.9.2 | Peak | Caffeine | Hits |
| --- | ---: | ---: | ---: | ---: | --- |
| Zipf | 1 | 89.45 / 195 | 79.04 / 84 | 32.71 / 70 | 894,058 on all three |
| Phase | 1 | 104.76 / 247 | 89.44 / 174 | 35.75 / 72 | 917,612 on all three |
| Zipf | 10 | 56.63 / 168 | 48.25 / 146 | 40.16 / 262 | 894,024 / 894,024 / 894,051 |
| Phase | 10 | 46.28 / 142 | 48.79 / 160 | 33.80 / 244 | 917,572 / 917,571 / 917,600 |

Single-threaded Zipf and phase remain 2.42× and 2.50× the Java time.
Ten-worker phase increased 5.4% in time and 12.3% in CPU against
0.9.2. The three CPU medians ranged from 140 to 208 ns on 0.9.2 and
159 to 164 ns on Peak. Earlier [experiments with fewer observations](architecture.md#what-a-single-writer-cannot-own)
lost evidence needed at the next capacity cut. The
[reader transition experiment](read-learning.md#integrated-results-on-peak)
prices that trade-off directly.

The [balanced control](peak-phase-controls.csv) checked the apparent
CPU regression on ten-worker phase traffic. It used two copies of
0.9.2 and one Peak, all six process orders twice, shuffled with
seed 101295. The reference process medians were 48.20 and 49.54
ns/request against 48.10 on Peak. Pairing each candidate with the
mean of both controls in that block gives −0.75% elapsed and +2.08%
CPU. The third and tenth ordered CPU changes were −6.75% and +12.96%.
The original 12.3% CPU increase was not stable.

## Secondary runtime and collector checks

Use the same stream driver on [Server GC with .NET 8.0.34](peak-net8.csv)
and [Workstation GC with .NET 10.0.16](peak-workstation.csv).
Elapsed ns/op, median of three process medians. Keep the original
capacity and initialization on both versions.

| Workload | Workers | .NET 8 Server, 0.9.2 / Peak | .NET 10 Workstation, 0.9.2 / Peak |
| --- | ---: | ---: | ---: |
| Weighted TTL load | 1 | 301.4 / 276.7 | 286.0 / 266.2 |
| Weighted TTL put | 1 | 220.2 / 196.0 | 165.8 / 151.4 |
| Variable load | 1 | 326.8 / 281.3 | 314.1 / 285.7 |
| Variable put | 1 | 269.2 / 225.5 | 266.4 / 178.5 |
| Weighted TTL load | 10 | 146.7 / 148.3 | 190.2 / 193.7 |
| Weighted put | 10 | 106.6 / 108.2 | 98.5 / 97.1 |

All four single-writer cells improved on both secondary runs.
The ten-writer changes were within 2% in either direction.

The same resident renewal driver with the system clock ran in
three processes per cell on [.NET 10 Workstation](peak-renewal-workstation.csv)
and [.NET 8 Server](peak-renewal-net8.csv). Median process costs in
ns/op, **0.9.2 → Peak**.

| Runtime | Operation | Elapsed | Process CPU |
| --- | --- | ---: | ---: |
| .NET 10 Workstation | Read and renew | 99.4 → 72.4 | 303.3 → 73.0 |
| .NET 10 Workstation | Replace and renew | 103.0 → 94.3 | 303.3 → 96.7 |
| .NET 8 Server | Read and renew | 104.1 → 84.4 | 354.7 → 86.7 |
| .NET 8 Server | Replace and renew | 120.0 → 95.8 | 376.2 → 99.4 |
