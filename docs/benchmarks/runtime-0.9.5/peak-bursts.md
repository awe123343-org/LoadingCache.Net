# Changing the number of writers on one cache

## A burst with both Caffeine executors

Use the [same four phases](peak-transitions.md#weighted-ttl-on-the-same-cache)
in [C#](OwnershipCycles.cs) and [Java](OwnershipCycles.java). Load
or put twice the limit before starting, then change the active writers
from one to ten and back to one. A different set of ten threads works
during the burst. The driver thread handles both single-writer phases.
Both drivers use identity equality with sequential integer hashes, a
maximum weight of 131,072, cost two, a one-hour TTL and statistics.
The mixed stream reads from the most recent 32 keys of the same writer.

Compile and run the Java driver with JDK 25 and Caffeine 3.3.1.

```sh
javac -Xlint:all -Werror -cp caffeine-3.3.1.jar OwnershipCycles.java
java -cp .:caffeine-3.3.1.jar OwnershipCycles 11 10 load 0 default
```

Use `direct` for inline replay. Replace `load 0` by `put 0` or
`load 7` for the other streams. The [24 Java processes](peak-java-turns.csv)
ran separately from the [24 .NET rate processes](peak-handover.csv).
For each build and operation take four process medians, six rounds
after five warmups. Each cell is median elapsed / process CPU ns/op.
The last column weights phases by their operation counts **within
each round** before computing medians. The return is split at 8,192
additions. Only the final segment includes explicit cleanup.

| Operation | Engine | Start | Ten writers | First 8,192 back | Last 253,952 | Whole |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| Load | 0.9.2 | 250.4 / 255.4 | 130.4 / 377.8 | 243.0 / 271.7 | 278.0 / 470.8 | 218.1 / 378.3 |
| Load | Peak | 217.7 / 224.3 | 145.8 / 424.3 | 233.3 / 259.4 | 240.8 / 250.9 | 206.5 / 334.5 |
| Load | Caffeine | 143.7 / 286.3 | 176.3 / 511.7 | 135.7 / 271.2 | 150.6 / 282.9 | 159.2 / 372.7 |
| Load | Direct | 286.8 / 307.7 | 175.3 / 411.4 | 321.4 / 321.5 | 319.3 / 328.5 | 261.5 / 347.6 |
| Put | 0.9.2 | 162.9 / 164.5 | 134.1 / 344.6 | 167.5 / 187.3 | 169.6 / 188.2 | 158.0 / 244.3 |
| Put | Peak | 150.9 / 150.9 | 115.6 / 244.3 | 172.7 / 197.5 | 168.9 / 179.7 | 144.6 / 201.5 |
| Put | Caffeine | 134.3 / 195.6 | 167.1 / 386.5 | 143.5 / 209.7 | 145.6 / 221.0 | 146.8 / 282.5 |
| Put | Direct | 209.6 / 213.4 | 140.1 / 267.5 | 211.3 / 211.3 | 210.4 / 211.2 | 187.7 / 248.5 |
| Load + 7 reads | 0.9.2 | 66.5 / 72.7 | 35.3 / 113.7 | 65.5 / 93.2 | 68.9 / 102.6 | 58.5 / 105.1 |
| Load + 7 reads | Peak | 63.0 / 66.6 | 35.4 / 117.8 | 63.5 / 93.9 | 66.4 / 103.1 | 56.1 / 101.4 |
| Load + 7 reads | Caffeine | 67.4 / 175.6 | 69.2 / 441.8 | 64.3 / 162.5 | 61.5 / 159.3 | 66.5 / 259.3 |
| Load + 7 reads | Direct | 82.0 / 85.7 | 64.6 / 369.7 | 88.0 / 88.0 | 87.7 / 91.8 | 79.2 / 183.8 |

The single-writer load phases still trail default Caffeine. Across
the whole sequence Peak spent 30% more wall time and 10% less process
CPU. Mixed elapsed time improved by 16% relative to default Caffeine.
Aggregate recent-key hits were 99.975%, 99.972%, 99.990% and 99.991%
in the order shown. On the JVM the driver checks calls per key,
statistics, evictions, count and total weight after cleanup.
Caffeine's default executor can keep working across a phase boundary
or during the untimed size observation. Its largest boundary count was
69,311. These samples do not bound intra-phase occupancy.

## What slowed the ten-writer load?

In the [balanced crossover](peak-transitions.md) the first ten-writer
load burst was slower than the accompanying control pair. Two other
experiments look at different parts of that burst. Both add measurement
overhead and can change the ranking.

The [instrumented policy owner](peak-writer-charges.csv) uses the
[timing boundaries](writer-pressure.md#time-inside-the-policy-owner)
around captured prefixes on both engines. Take counter deltas at the
start and end of the burst. Values are ns per addition and means of
batch lengths within each round. Report medians over six retained rounds
in each of four processes, then across processes. Pairs are 0.9.2 / Peak.

| Writers | Operation | Elapsed | Replay | Retire | Outside batch | Changes per batch |
| ---: | --- | ---: | ---: | ---: | ---: | ---: |
| 2 | Load | 187.6 / 175.8 | 95.8 / 103.0 | 28.6 / 23.6 | 56.6 / 46.6 | 192 / 185 |
| 10 | Load | 141.4 / 145.1 | 100.1 / 107.7 | 29.5 / 23.4 | 12.2 / 12.4 | 425 / 479 |
| 64 | Load | 140.8 / 146.5 | 94.9 / 106.1 | 30.6 / 24.9 | 13.1 / 13.7 | 384 / 462 |
| 10 | Put | 126.1 / 120.3 | 83.4 / 85.9 | 30.9 / 22.3 | 11.1 / 7.3 | 197 / 356 |

At ten load writers, 89.8 / 89.4% of captured changes were in batches
with at least one writer waiting for space. The cost of replay grew
more than the savings in victim retirement. At two writers the lower
time outside batches covered that increase. The stage medians need
not add to total elapsed time.

The [second driver](worker-progress.diff) samples each worker every
256 additions and at the boundaries on uninstrumented engines.
[All 24 measured rounds](peak-worker-progress.csv) per pair member
contribute to each median below. Gaps include descheduling. A worker
that makes progress without crossing a sample point can go uncounted
in a 0.5 ms interval. The last two columns measure each round's median
longest gap per worker and mean workers with observed progress per interval.

| Writers | Operation | ns/add | Last 10%, ms | Last 1%, ms | Gap, ms | Workers |
| ---: | --- | ---: | ---: | ---: | ---: | ---: |
| 2 | Load | 177 / 174 | 5.07 / 5.13 | 0.64 / 0.63 | 0.48 / 0.63 | 1.94 / 1.95 |
| 10 | Load | 142 / 127 | 4.70 / 4.50 | 0.65 / 0.64 | 9.92 / 9.24 | 2.63 / 2.56 |
| 64 | Load | 142 / 139 | 3.60 / 3.99 | 0.49 / 0.50 | 14.45 / 14.93 | 3.55 / 3.59 |
| 10 | Put | 129 / 120 | 3.79 / 3.59 | 0.48 / 0.43 | 8.37 / 10.48 | 2.25 / 1.86 |

The relative load times flipped in this experiment. Individual
workers could make no visible progress for many milliseconds while
others continued. The time to finish the last 1% gives little evidence
that a final straggler alone accounts for the earlier regression.

## Repeated transitions with the same workers

Apply the [repeated burst change](repeated-bursts.diff) to the C# driver.
Use `9 10 load 0 rate weight-ttl 16384` or `262144` as the last
argument. Repeat with `put` at 16,384 and `weight` without TTL at
262,144 for load. Each round alternates a single thread and the same
ten workers for 64 or four cycles respectively. Total work is 2,097,152
fresh additions. Final cleanup belongs to the last ten-writer phase.
There is no intervening reset, cleanup, clock advance or worker creation.

The [72 processes](peak-switchbacks.csv) cover all six orders of
two independent copies of 0.9.2 and Peak for each workload. Discard
four rounds of nine. Average equal-length phases of the same kind
within a round and take the median over rounds, then over processes.
Triplets are **Ref / Twin / Peak**. CPU and bytes include other threads
in the same process.

| Operation | Adds per phase | First ten, ns | Later ten, ns | Returning one, ns | All, ns | All CPU ns | All B/op |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| TTL load | 16,384 | 155 / 160 / 164 | 169 / 169 / 175 | 249 / 249 / 250 | 211 / 213 / 210 | 389 / 393 / 383 | 231 / 231 / 169 |
| TTL put | 16,384 | 150 / 154 / 146 | 157 / 159 / 162 | 188 / 188 / 185 | 173 / 173 / 174 | 299 / 299 / 312 | 143 / 143 / 80 |
| TTL load | 262,144 | 126 / 131 / 132 | 131 / 138 / 131 | 258 / 259 / 245 | 197 / 197 / 185 | 349 / 358 / 317 | 214 / 214 / 161 |
| Load without TTL | 262,144 | 115 / 120 / 122 | 129 / 122 / 125 | 232 / 231 / 244 | 183 / 180 / 182 | 344 / 334 / 324 | 179 / 179 / 141 |

Repeated ownership changes still recover allocation. The first
return to a single writer after short bursts is not free. Across
returning TTL phases, Peak averaged a median 107 B/load at 16,384
versus 94 at 262,144. Short TTL puts spent about 4% more CPU overall.
The pure weighted load without TTL saved allocation but came back
slower by about 5%. The first burst regression cannot be multiplied
by the number of load cycles to predict service time.
