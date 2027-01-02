# Paired checks against 0.9.2

All runs used a ten-core Apple M1 Pro, macOS arm64, .NET 10.0.16
Server GC and Caffeine 3.3.1 on JDK 25.0.5.1. Ref and Twin are the
same v0.9.2 library in separate processes. The local build GuardF
adds [recovery after a write burst](README.md) and independent
[async registrations](registration.md). No public configuration changed.

The optimized benchmark binary (`dcbf9fa70d73`) preceded a formatter
change of one blank line in EngineMutations.cs. The isolated rebuild
(`feddcae91465`) and the Release solution build (`3cabe1759374`) have
different file hashes. Compared all 2,030 method bodies, including
exception regions, and the type, field, method and reference signatures.
They matched across all three. Hash prefixes here refer to SHA-256.

## Writers at a fixed level of concurrency

Use the [stream protocol](../runtime-0.9.2/method.md) with statistics
on, 65,536 residents and 1,048,576 new keys per round. Elapsed time
includes final cleanup. Each addition and each lookup counts as an
operation. Discard eight .NET and twenty JVM warmups per process.
Take the median of nine rounds and then of three process medians.
Rotate the four arms one position after each workload and pass.
The [120 process records](streams.csv) include assembly, driver and
raw output hashes. Times are ns/op. Lower is faster.

| Workload | Writers | Ref | GuardF | Twin | Caffeine |
| --- | ---: | ---: | ---: | ---: | ---: |
| Size load | 1 | 225.27 | 211.90 | 211.64 | 132.14 |
| Weighted TTL load | 1 | 243.73 | 242.48 | 249.32 | 139.68 |
| Weighted TTL put | 1 | 161.06 | 162.51 | 161.14 | 127.91 |
| Weighted TTL put | 2 | 122.92 | 122.75 | 121.29 | 138.98 |
| Size put | 10 | 106.22 | 103.77 | 105.32 | 116.78 |
| Weighted TTL put | 10 | 126.89 | 121.72 | 123.44 | 142.76 |
| Weighted TTL load | 10 | 132.21 | 131.08 | 126.94 | 157.66 |
| Weighted TTL put + 7 shared reads | 10 | 32.50 | 32.24 | 32.24 | 54.49 |
| Weighted load + 7 shared reads | 10 | 25.68 | 24.63 | 24.11 | 29.04 |
| Weighted TTL load + 7 recent reads | 10 | 34.14 | 35.46 | 34.76 | 64.91 |

All six ten-writer workloads finished sooner than Caffeine. Loading
with seven recent reads cost 2–4% more elapsed time and 2–4% more CPU
than the two controls. Across the 27 measured windows the fractions
of recent reads missed were 0.115%, 0.112%, 0.116% and 0.147% in table
order. All four medians on the shared traces were 100% hits.

The isolated single-writer weighted TTL load still took 1.74× the
Caffeine time. It allocated 73.66 bytes compared with 73.81 and
74.13 bytes on 0.9.2. The [executor control](../runtime-0.9.2/README.md#how-much-of-a-synchronous-load-runs-on-the-caller)
shows why this gap depends on which thread does maintenance.

In the CSV, `g` and `p` select load and put. The number gives the
worker count. `x`, `w` and `c` select size, weight, and weight with
TTL. The suffix `0`, `s` or `r` selects zero reads, seven shared reads
or seven recent reads. `j` is Caffeine. CPU, GC pause and allocation
are process totals divided by operations. `full` means journal pressure
events in a round.

## Weighted request streams

Replay 1,048,576 lookups in 16 blocks with a put on each miss. Both
[.NET](../weighted-0.9/WeightedReplay.cs) and
[Java](../weighted-0.9/WeightedReplay.java) use a weight budget of
131,072. For TTL, advance the clock by one second per block and expire
four seconds after insertion. Include the first cleanup in elapsed time.
No round needed another pass. Use the same warmups, measured rounds and
processes as above. Each cell shows ns/request and hit percentage.
The [72 records](traffic.csv) identify the input and driver hashes.

| Trace | Workers | Ref | GuardF | Twin | Caffeine |
| --- | ---: | ---: | ---: | ---: | ---: |
| Zipf | 1 | 60.92 / 89.86 | 62.60 / 89.87 | 65.30 / 89.87 | 28.52 / 88.94 |
| Promote | 1 | 70.28 / 86.02 | 67.50 / 86.01 | 68.96 / 86.02 | 45.16 / 84.44 |
| Zipf + TTL | 1 | 86.28 / 85.26 | 84.00 / 85.26 | 94.54 / 85.26 | 34.86 / 85.26 |
| Phase changes + TTL | 1 | 84.88 / 87.51 | 83.25 / 87.51 | 88.53 / 87.51 | 35.68 / 87.51 |
| Zipf + TTL | 10 | 53.32 / 85.26 | 54.78 / 85.26 | 52.69 / 85.26 | 38.63 / 85.26 |
| Phase changes + TTL | 10 | 49.83 / 87.51 | 46.96 / 87.51 | 48.36 / 87.51 | 33.70 / 87.51 |

All four TTL comparisons have equal hit rates at this precision.
The single-worker TTL gap remains substantial at 2.33–2.41×.
The uniform write streams above do not predict this result. Here most
requests hit an existing key and whole cohorts expire between blocks.

## Admission and return traffic

Use [PublicShift](../reuse-0.9.1/PublicShift.cs) in `cost` mode
with the [original seed lists](../runtime-0.9.2/method.md). The three
sizes use 28, 18 and 14 seeds. Add a second group of 28 at 1,024
(`1024f`), starting at 966,019 and stepping by 1,427. The
[admission table](admission.csv) covers 16 trace and weight combinations
for each group. The four builds, including the archived 0.9.1 control,
agreed on requested weight for 1,408 inputs each. Every run settled
within its limit with loaded weight minus evicted weight equal to the
resident snapshot. The `use` and `peak` columns are fractions of the
weight budget sampled during the run. They include pending evictions.

One result stood out. In the second group, wide weights on a cycle of
1,152 keys gave 14.58% misses against 13.36% and 13.07% on the controls.
That is 10.3% more misses relative to the control mean. In the first
group the direction reversed. The cycle ignores the request seed.
Every cache gets a fresh frequency sketch seed and its own background
work schedule.

We repeated the full small-cache comparison in nine groups of 28 new
caches per cell. Continue the second seed sequence at offset 56.
Rotate the three builds one position per group. Each entry below gives
the mean miss percentage followed by the fraction of requested weight
that had to be loaded, also in percent.

| Trace | Weights | Ref | GuardF | Twin |
| --- | --- | ---: | ---: | ---: |
| Cyclic | Wide | 14.74 / 21.63 | 14.21 / 21.68 | 14.45 / 21.54 |
| Two passes | Mixed | 24.21 / 26.07 | 24.14 / 25.99 | 24.24 / 26.13 |
| Two passes | Wide | 30.29 / 36.64 | 30.42 / 36.74 | 30.37 / 36.46 |

The initial increase did not repeat. Across [all 16 cells](replication.csv)
the largest relative increases over the control mean were 0.89% in
miss rate and 0.97% in loaded weight fraction. Over the final eight
of twelve blocks, the largest relative miss increase was 1.59%. Minima and maxima in
that file refer to the nine group means.
