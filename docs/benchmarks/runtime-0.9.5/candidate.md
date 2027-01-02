# Strand on Server GC

See [Cape](integrated.md) for the integrated timer and admission changes.

**Keep the two execution paths.** Use the configuration to decide
which operations can take a shortcut. Let the key owner decide when.
A loader runs arbitrary code. Its reservation may be shared, replaced
or cleared by the time it returns. The second ownership check is
essential even with a single caller at entry.

This is the local Strand build based on [0.9.2](../runtime-0.9.2/README.md).
[Validation](qualification.md) identifies the binaries and checks.
All primary .NET numbers use 10.0.16 Server GC on the ten-core M1 Pro.
Caffeine is 3.3.1 on Java 25 with its default executor unless marked
direct. Times are ns/op. Lower is better.

## What the design bought

- The [specialized engines](architecture.md#configuration-versus-contention)
  gave no consistent win over immutable configuration flags.
  A cache-wide lease hurt the first burst of concurrent writes.
  The chosen path can fall back on one stripe while another still
  handles the entire publication and eviction inline.
- A fresh reservation takes no journal space. Publication reserves
  room to roll back, and an immediate one-victim exchange can reuse
  the outgoing timer slot. A second caller can still join the exact
  pending load. [Same-instance measurements](handover.md) include the
  cost of entering and leaving contention.
- Variable deadlines stay exact. A renewing reader can combine
  some policy work after sustained pressure. A competing reader
  or a write batch can revoke that permission. See [admission costs](renewal-quality.md)
  when demand moves and then returns.
- [The isolated kernel](architecture.md#what-does-the-synchronous-protocol-cost)
  reached 119.7 ns/load with exclusive ownership, successful calls
  and immutable deadlines. It cannot accept the next writer safely.
  Removing the logical load scope alone saved 43.8 ns on an earlier
  build and lost cross-task recursion protection. The candidate
  keeps that protection. The two experiments cannot be added together.

## Fresh keys under capacity pressure

The [stream results](candidate-streams.csv) use three processes per
engine and workload in rotating order. See batch `FullOwnership`.
Each process fills a cache with 65,536 residents, then measures
524,288 fresh keys per round including the final cleanup, with
statistics enabled. We keep seven rounds after six .NET or twelve
JVM warmups and report the median of process medians. A weight of
two and budget of 131,072 yield the same effective capacity. The
fixed write deadline is one hour. These tests measure replacing
live residents. See [deadline waves](stalls.md) for actual expiry.

| Operation | Writers | 0.9.2 | Strand | Caffeine |
| --- | ---: | ---: | ---: | ---: |
| Size load | 1 | 201.79 | 192.92 | 120.77 |
| Size put | 1 | 119.98 | 126.97 | 113.54 |
| Weighted load | 1 | 215.73 | 193.72 | 134.01 |
| Weighted put | 1 | 131.16 | 123.91 | 119.51 |
| TTL load | 1 | 228.36 | 211.98 | 138.63 |
| Weighted TTL load | 1 | 237.81 | 208.31 | 143.02 |
| Weighted TTL put | 1 | 163.53 | 143.49 | 125.78 |
| Eviction listener load | 1 | 248.94 | 259.22 | 133.60 |
| Weighted TTL load + 7 recent | 1 | 66.56 | 59.94 | 64.95 |
| Weighted TTL load + 7 shared | 1 | 67.26 | 67.89 | 79.09 |
| Size load | 10 | 113.33 | 124.71 | 132.67 |
| Weighted load | 10 | 114.14 | 124.89 | 152.60 |
| Weighted put | 10 | 90.68 | 105.03 | 125.87 |
| Weighted TTL load | 10 | 140.10 | 138.72 | 196.61 |
| Weighted TTL put | 10 | 116.57 | 116.38 | 142.59 |
| Weighted TTL load + 7 recent | 10 | 33.70 | 36.05 | 66.42 |
| Weighted TTL put + 7 recent | 10 | 27.70 | 27.60 | 53.58 |
| Weighted TTL load + 7 shared | 10 | 36.08 | 33.28 | 70.28 |
| Weighted TTL put + 7 shared | 10 | 33.48 | 31.87 | 55.82 |

For one writer this removes **31% of the weighted TTL load gap**
and **53% of the put gap** to Caffeine in this batch. Load CPU fell
from 239.37 to 209.66 ns, and put CPU from 164.18 to 145.95 ns.
Allocation stayed near 73 B/load and 1.2 B/put. The remaining load
gap is 65.29 ns. Listener delivery still costs nearly twice as
much as Caffeine in the single-writer load test.

Mixed rows count the write and each read as one operation. Recent
lookups sample at most 32 keys per writer. Shared lookups sample
8,192 preheated keys. Median hit rates were at least 99.67% for all
three engines. A [changing weighted set](handover.md) still
shows a large single-writer gap, including 78.82 vs 35.45 ns on
Zipf. The difference in admission work is visible in the
[Java event counts](architecture.md#how-much-feedback-reaches-caffeine).

To reproduce, use [ScalingProbe](../../../tools/LoadingCache.ScalingProbe/README.md)
and the [.NET CPU counters](scaling-cpu.diff). For example, `g1c0`
uses `stream-get 65536 6 7 1 524288 0 weight-ttl`. Use `stream-put`
for `p`, use 12 warmups for Java, omit the feature for `x` and set
the feature to `weight`, `ttl` or `eviction` for `w`, `t` or `e`.
Use seven reads for `r` and `s`, appending `shared` for `s`.

### Check against identical reference builds

The initial ten-writer weighted put result was slower than 0.9.2
even though it beat Caffeine. The [longer control](candidate-stream-controls.csv)
rotates two copies of the identical 0.9.2 assembly and Strand.
Each cell uses three processes with eight warmups and nine measured
rounds of 1,048,576 fresh keys. The last column shows process CPU
per operation in the same order as the three elapsed columns.

| Operation | Ref | Twin | Strand | CPU ns/op |
| --- | ---: | ---: | ---: | ---: |
| 10 weighted puts | 92.54 | 94.40 | 105.14 | 215 / 210 / 230 |
| 10 weighted loads | 113.30 | 116.21 | 124.61 | 372 / 376 / 423 |
| 10 size loads | 115.43 | 120.54 | 123.53 | 418 / 423 / 449 |
| 10 weighted TTL puts | 124.64 | 123.92 | 124.97 | 290 / 279 / 289 |
| 10 weighted TTL loads | 137.31 | 131.57 | 129.32 | 445 / 407 / 400 |
| 1 listener load | 253.66 | 250.82 | 264.09 | 283 / 282 / 307 |
| 1 size put | 121.23 | 122.37 | 130.16 | 123 / 125 / 132 |

All three weighted put processes (97.62–105.84) ran slower than
all six references (91.44–95.67). Elapsed time increased 12.5%
relative to the midpoint of the two medians. The concurrent
weighted load also used more CPU. The weighted TTL workload did
not reproduce these losses. Keep them separate when deciding
whether to deploy to a service that never expires its entries.

### Fresh variable deadlines

The stock scaling driver has no variable expiry case. Apply the
[driver patch](variable-stream.diff) to the C# and Kotlin sources
in separate copies and run the same protocol with `variable`.
The callbacks choose one hour on creation and update. The
[48 process records](candidate-variable-streams.csv) use the same
round counts as FullOwnership. Here `jd` uses `caffeine-direct`,
`j` uses `caffeine` and `v` selects variable expiry. Every measured
round verified 524,288 evictions, 65,536 final residents and
the expected loader count. Each entry is elapsed / CPU ns per op.

| Operation | Ref | Strand | Caffeine | Caffeine direct |
| --- | ---: | ---: | ---: | ---: |
| 1 load | 259.95 / 262.70 | 275.46 / 277.07 | 143.55 / 301.78 | 263.30 / 310.84 |
| 1 put | 229.24 / 232.05 | 200.95 / 202.51 | 118.86 / 173.93 | 207.48 / 234.62 |
| 10 load | 151.41 / 381.20 | 133.48 / 368.23 | 152.32 / 578.72 | 132.39 / 376.88 |
| 10 put | 140.36 / 287.31 | 136.17 / 302.21 | 131.11 / 288.84 | 126.86 / 249.47 |

The single-writer case allocated 232 → 74.72 B/load and
160 → 2.73 B/put. Loading still took **6% longer** than Ref.
The default Caffeine writer finished much earlier than Strand,
using more process CPU on loads. Direct execution changes batching
and the overlap between publication and victim selection.
It is a diagnostic control. The default remains the comparison.

## Secondary runtime checks

The [stream data](candidate-streams.csv) include EightQ (.NET 8.0.34
Server GC) and WorkQ (.NET 10.0.16 Workstation GC). Use [Renew8
and RenewW](candidate-renewal-cost.csv) for the final two rows.
These check elapsed time against 0.9.2 on the respective runtimes,
with three processes per arm. The main .NET 10 Server GC comparison
above remains the primary target.

| Workload | .NET 8 Server | .NET 10 Workstation |
| --- | ---: | ---: |
| Size load, 1 | 249.87 → 243.27 | 233.33 → 227.48 |
| Weighted TTL load, 1 | 302.76 → 269.36 | 285.27 → 257.46 |
| Weighted TTL put, 1 | 217.19 → 189.24 | 165.28 → 145.89 |
| Weighted TTL load, 10 | 147.64 → 146.76 | 192.94 → 188.52 |
| Weighted TTL put, 10 | 137.69 → 140.61 | 127.43 → 127.83 |
| Weighted TTL load + 7 shared, 10 | 32.76 → 31.65 | 43.09 → 47.22 |
| Read and renew, 1 | 104.99 → 84.62 | 99.33 → 70.44 |
| Put and renew, 1 | 120.92 → 94.89 | 102.74 → 94.17 |

Workstation CPU rose from 158.73 to 187.17 ns/op on the shared
ten-writer stream and from 248.77 to 284.40 ns/op on pure puts.
The smaller .NET 8 driver has no CPU column for these streams.
[Simultaneous expiry](stalls.md#secondary-checks-with-the-same-synchronized-cohorts)
also shows a ten-writer TTL tail regression on both checks.
