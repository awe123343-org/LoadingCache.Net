# Uncontended and concurrent execution in 0.9.5

This is the [Cape build](ready.md) on a ten-core M1 Pro, .NET
10.0.16 Server GC and Caffeine 3.3.1 on Java 25. The release baseline
is 0.9.2. The earlier [Strand report](candidate.md) measures a
different build.

**Keep one correctness protocol and two execution paths.** Feature
selection at construction only permits the shortcut. Each key stripe
establishes whether it is safe at that instant. A synchronous miss
installs a visible reservation and executes the callback outside the
lock. The installer must check ownership again, even after a long
quiet period. A join transfers the outcome to the shared flight.
Pending writes and contention can move the stripe to buffered replay.
One busy stripe cannot force every other writer onto a shared latch.

The [architecture experiments](architecture.md) include a minimal
engine, generic policy selection and a cache-wide writer lease. The
lease helped in a steady single-writer test but cost more CPU and
wall time in a burst. Separate engine types did not pay for their
complexity. The [callback and publication experiments](publication.md)
explain the remaining cost of recursion protection and the conditions
for handing off a timer slot.

## Steady streams

[276 process records](cape-streams.csv) cover 23 cells, four
configurations and three rotations. Use the [stream driver changes](variable-stream.diff)
and the workload codes in the [earlier stream protocol](candidate.md#fresh-keys-under-capacity-pressure).
Every process starts full with 65,536 entries, statistics enabled.
We verify the result checksum, hits plus misses, backend calls and
524,288 evictions per round. A weight of two uses a budget of
131,072. One-hour deadlines keep residents live. Every mixed
transaction inserts a fresh key then issues seven lookups. Each
lookup counts as one operation.

Values are **elapsed / process CPU ns per operation**, including
cleanup. Each cell is the median of three process medians, each
from seven rounds after six .NET or twelve JVM warmups. The JVM
columns show the default executor (`j`) and inline execution (`jd`).
The percentage is the change in elapsed cost from 0.9.2. Negative
values mean a shorter elapsed time. Allocations include all managed
threads.

### One writer

| Operation | 0.9.2 | Cape | Caffeine | Direct | Change | B/op, 0.9.2 → Cape |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Weighted TTL load | 241.8 / 243.2 | 210.7 / 211.5 | 144.7 / 308.1 | 292.0 / 319.7 | -12.9% | 73.1 → 73.2 |
| Weighted TTL put | 162.3 / 165.3 | 147.8 / 149.5 | 123.0 / 184.3 | 219.9 / 244.3 | -8.9% | 1.2 → 1.3 |
| Variable load | 268.1 / 348.3 | 223.0 / 224.8 | 138.5 / 319.2 | 277.4 / 278.3 | -16.8% | 232.0 → 74.7 |
| Variable put | 228.1 / 287.3 | 171.9 / 173.7 | 114.7 / 168.1 | 206.7 / 209.5 | -24.6% | 160.0 → 2.8 |
| Listener load | 247.5 / 248.1 | 239.1 / 242.1 | 123.5 / 247.7 | 221.8 / 251.7 | -3.4% | 74.2 → 74.1 |
| Listener put | 150.7 / 155.4 | 161.8 / 164.1 | 112.3 / 164.8 | 180.8 / 185.3 | +7.4% | 2.0 → 2.0 |
| Weighted load | 210.8 / 212.4 | 195.2 / 196.8 | 137.9 / 263.5 | 225.3 / 232.5 | -7.4% | 72.9 → 72.8 |
| Weighted put | 126.9 / 128.9 | 128.9 / 130.6 | 122.4 / 175.3 | 182.2 / 207.2 | +1.5% | 0.8 → 0.8 |
| Size load | 200.6 / 204.1 | 192.7 / 194.6 | 111.6 / 237.3 | 219.4 / 252.2 | -3.9% | 74.0 → 74.5 |
| Size put | 122.0 / 125.2 | 126.8 / 132.1 | 108.8 / 159.6 | 181.3 / 184.0 | +3.9% | 2.0 → 1.9 |
| Weighted TTL load + 7 recent | 64.2 / 64.9 | 60.4 / 60.6 | 67.3 / 176.0 | 84.4 / 88.1 | -5.9% | 27.0 → 27.0 |
| Weighted TTL put + 7 recent | 52.9 / 53.4 | 51.0 / 51.6 | 51.5 / 125.4 | 74.5 / 77.1 | -3.5% | 18.0 → 18.0 |

### Ten writers

| Operation | 0.9.2 | Cape | Caffeine | Direct | Change | B/op, 0.9.2 → Cape |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Weighted TTL load | 130.7 / 414.8 | 129.2 / 385.8 | 162.7 / 446.4 | 168.5 / 353.6 | -1.1% | 216.0 → 213.2 |
| Weighted TTL put | 110.3 / 226.1 | 118.7 / 256.1 | 142.9 / 297.8 | 150.9 / 257.0 | +7.6% | 144.0 → 141.6 |
| Variable load | 158.2 / 455.2 | 153.6 / 458.5 | 165.8 / 604.4 | 142.4 / 377.5 | -2.9% | 246.3 → 231.5 |
| Variable put | 155.5 / 387.6 | 133.6 / 319.8 | 135.1 / 278.2 | 125.1 / 248.0 | -14.1% | 174.0 → 158.9 |
| Listener load | 133.3 / 501.5 | 136.7 / 584.7 | 138.0 / 375.2 | 124.2 / 288.1 | +2.6% | 176.0 → 175.7 |
| Weighted load | 118.8 / 419.6 | 116.6 / 415.3 | 145.1 / 378.3 | 143.3 / 291.5 | -1.9% | 176.0 → 172.9 |
| Weighted put | 86.0 / 193.1 | 105.1 / 240.6 | 132.3 / 244.9 | 133.2 / 233.2 | +22.2% | 104.0 → 101.9 |
| Weighted TTL load + 7 recent | 34.5 / 118.1 | 34.1 / 126.1 | 67.1 / 404.0 | 68.6 / 431.7 | -1.1% | 27.0 → 27.0 |
| Weighted TTL put + 7 recent | 26.2 / 84.3 | 26.4 / 91.5 | 52.0 / 302.7 | 51.4 / 298.8 | +0.9% | 18.0 → 18.0 |
| Weighted TTL load + 7 shared | 36.3 / 155.6 | 34.1 / 166.0 | 66.2 / 396.8 | 70.9 / 411.7 | -6.0% | 27.0 → 27.0 |
| Weighted TTL put + 7 shared | 31.5 / 138.1 | 31.1 / 137.5 | 52.9 / 312.8 | 52.3 / 261.5 | -1.3% | 18.0 → 18.0 |

The one-writer weighted TTL load still takes 1.46 times Caffeine's
elapsed time, while it consumes 31% less CPU. On the same workload
with direct Java execution, the order reverses. The executor changes
more than scheduling, including how many reads the policy processes.
It does not explain the full listener gap. At one writer the
listener load costs 239.1 ns against 123.5 by default and 221.8
with direct execution. Listener put regressed by 7.4%.

Variable expiry cut managed allocation by 157 B per fresh insertion
on one writer. A ten-writer load saves about 15 B. Reuse depends on
retirement and the absence of observers, so this is sensitive to
the mix of reads and queued writes.

At ten writers the four mixed cells were faster than the Java default
but used 6–9% more CPU than 0.9.2 for three of the four cells. All mixed
process medians hit at least 99.7% of lookups. Recent reads target up to
32 keys per writer. Shared reads target 8,192 preheated keys. Neither
exercise represents a change in demand.

The ten-writer **weighted put without TTL regressed**. All three Cape
process medians (104.5–105.7 ns) were slower than all three reference
medians (85.9–95.2). The earlier [longer Strand control](candidate.md#check-against-identical-reference-builds)
also separated all process medians. Beating the Caffeine default does
not offset this cost for existing users.

## Switching paths on the same cache

The [phase records](cape-handover.csv) use [OwnershipCycles](OwnershipCycles.cs)
with `11 10 load 0 rate weight-ttl` and its put, mixed and `sample`
variants. Four processes per arm retain six rounds after five warmups.
The cache stays live through four phases. The only timed cleanup is
at the end. Each cell reports 0.9.2 → Cape. Time and CPU are ns/op,
allocation is B/op. Latencies come from separate instrumented rounds.

| Measure | First 262,144 | Ten writers, 262,144 | First 8,192 back on one | Last 253,952 |
| --- | ---: | ---: | ---: | ---: |
| Load time | 242.8 → 218.6 | 127.0 → 142.6 | 243.7 → 236.3 | 281.7 → 244.7 |
| Load CPU | 250.8 → 224.4 | 381.9 → 453.1 | 268.8 → 260.8 | 436.5 → 256.1 |
| Load allocation | 89.0 → 88.9 | 232.0 → 231.3 | 232.0 → 93.6 | 232.0 → 91.0 |
| Load p99.9, µs | 0.97 → 0.92 | 2.22 → 2.28 | 37.76 → 1.69 | 38.57 → 1.00 |
| Put time | 163.4 → 151.0 | 133.0 → 129.6 | 163.5 → 169.3 | 169.7 → 170.1 |
| Put CPU | 166.1 → 151.1 | 354.7 → 321.3 | 178.4 → 194.8 | 185.4 → 177.9 |
| Put allocation | 0.8 → 0.9 | 144.0 → 143.2 | 144.0 → 7.2 | 144.0 → 2.8 |
| Put p99.9, µs | 0.37 → 0.29 | 2.22 → 2.19 | 35.97 → 1.25 | 36.33 → 0.65 |
| Load + 7 reads time | 67.4 → 64.0 | 35.0 → 34.5 | 61.2 → 64.5 | 65.6 → 67.3 |

The ten-writer load burst cost 12.3% more elapsed time and 18.6% more
CPU even though the steady stream did not reproduce that slowdown.
Burst p99.99 fell from 1.47 to 1.41 ms on load and rose from 2.73 to
2.86 ms on put. At p99.999 the directions reversed. Only a few requests
per window set those ranks. In the first 8,192 back on one, p99.99
and p99.999 are both the maximum.

The [two and 64 writer controls](cape-fanout.csv) use `9 2 load 0 rate
weight-ttl` and `9 64 load 0 rate weight-ttl` with three processes per
arm. The two-writer burst took 165.6 → 194.5 ns and the 64-writer
burst took 155.4 → 170.8. The 64 writers oversubscribe ten cores.
The first 8,192 calls back on one used a median of
89.5 B/load after two writers and 134.1 B after 64. The last phase
used 90.6 and 90.4 B/load, against 232.0 in both controls.
The [pressure diagnostics](writer-pressure.md) examine why a
burst can lose throughput.

### Weighted variable deadlines

[96 phase records](cape-variable-shifts.csv) use the [same transition
driver with a mix of durations](publication.md#different-deadlines-during-a-writer-burst).
Each process verifies the surviving values and their remaining lifetimes.
The medians below use three processes. Counts and units follow the table above.

| Measure | First 262,144 | Ten writers, 262,144 | First 8,192 back on one | Last 253,952 |
| --- | ---: | ---: | ---: | ---: |
| Load time | 293.5 → 242.0 | 177.8 → 172.9 | 267.6 → 256.3 | 282.3 → 260.2 |
| Load CPU | 367.4 → 243.9 | 491.5 → 511.6 | 298.6 → 278.4 | 305.7 → 264.9 |
| Load allocation | 248.0 → 88.9 | 259.0 → 247.2 | 257.5 → 92.3 | 257.7 → 91.4 |
| Load p99.9, µs | 1.17 → 1.00 | 2.81 → 2.67 | 54.96 → 2.00 | 55.52 → 1.15 |
| Put time | 235.2 → 183.3 | 140.9 → 151.2 | 217.5 → 201.8 | 221.8 → 206.3 |
| Put CPU | 316.8 → 183.2 | 282.3 → 332.3 | 241.9 → 221.1 | 267.6 → 217.6 |
| Put allocation | 160.0 → 0.7 | 170.1 → 158.0 | 169.0 → 7.1 | 169.3 → 3.2 |
| Load + 7 reads time | 102.4 → 97.0 | 42.3 → 38.7 | 102.1 → 96.9 | 109.4 → 108.8 |

The variable put burst cost 7.3% more elapsed time and 17.7% more CPU.
The last single-writer phase benefited much more in allocation than in
elapsed time. The load burst p99.999 was 8.44 → 8.31 ms.

## Renewing existing mappings

Median wall time from [three rotations](cape-renewals.csv) at 65,536
live mappings. Process CPU comes from a [separate four-process
run](cape-renewal-cost.csv). Units are ns per operation.

| Operation | 0.9.2 | Cape | Caffeine | 0.9.2 CPU | Cape CPU |
| --- | ---: | ---: | ---: | ---: | ---: |
| Read and edit | 91.61 | 69.98 | 36.91 | 284.69 | 71.79 |
| Put and renew | 100.63 | 94.00 | 43.36 | 305.95 | 95.49 |
| Replace and alternate 20 s / 10 s | 96.87 | 92.77 | 61.53 | 301.03 | 93.67 |
| Read with 2 s expiry | 56.97 | 46.89 | 32.27 | 173.70 | 49.84 |

The single reader avoids repeated worker handoffs. On the
[one to ten to one run](cape-renewal-transitions.csv), wall time for
shared reads during the burst fell from 25.6 to 23.4 ns but puts rose
from 23.6 to 27.9 ns. Put CPU during the burst rose from 173 to 214 ns.
Once the writer settled back to one, put CPU fell from 248 to 96 ns.
With a [controlled clock](cape-renewal-clock.csv), ten shared readers
cost 15.5 → 20.0 ns. On this transition the system clock changes the
direction of the result.

## Changes in demand

The [paired traces](cape-moves.csv) use the same keys and weights for
each process. Ref and Twin use the same 0.9.2 library. On the 16,384
weighted variable-expiry switch, mean miss rate fell from 69.02% and
70.21% to 48.59%. In the last two passes it fell from 52.52% and
53.28% to 14.83%.

There is still a cost to returning to old keys. On `recover8` with
8,192 weighted variable-expiry mappings, total misses fell from
51.81% and 51.96% to 37.92% but the last two passes rose from 16.26%
and 16.19% to 27.18%. For an unweighted return at 65,536, the overall
rate rose from 30.81% and 31.47% to 33.24%. Changes in admission
should be checked against both the switch and the return.
