# 0.7.0 candidate on the M1 Pro

The biggest reductions came from counting recent reads during
admission and reclaiming short-lived entries on Workstation GC.
Ten writers inserting fresh keys are competitive with Caffeine on
this host. A single writer loading fresh keys still takes almost twice
as long. Ten writers reading a common hot set pay more per operation
even with the same number of hits. The [design](../../adr/0021-admission-and-entry-lifetime.md)
keeps single-flight, logical recursion protection and one adaptive policy.

These tables use the [notification build](method.md#scope-of-the-final-check).
Each number is the median of three process medians with statistics on.
The reference columns reuse the [first campaign](medians.csv) on this
host. Those processes were interleaved with an earlier 0.7 build.
Small differences across campaigns are inconclusive. Use the
[paired self comparison](self.md) to assess regressions against 0.6.0.
See [qualification](qualification.md) for the scope of local checks.

## Single writer, capacity 1,024

.NET 10 Workstation GC and Caffeine 3.3.1 with its default executor.
Time is ns per complete cycle. One churn cycle does one put.
An expiry cycle also advances a test clock and performs lookups.
The last column gives process allocation in bytes per .NET cycle.

| Workload          |       0.6 → 0.7 | Caffeine | B/cycle, 0.6 → 0.7 |
| ----------------- | --------------: | -------: | -----------------: |
| Size churn        | 155.13 → 126.32 |    69.69 |       92.93 → 6.49 |
| Weight churn      | 231.24 → 175.32 |   107.51 |      233.72 → 8.78 |
| Eviction listener | 192.33 → 147.27 |    74.27 |       93.22 → 6.54 |
| TTL               | 352.69 → 280.30 |   156.01 |    256.00 → 256.00 |
| TTI               | 388.26 → 319.94 |   181.41 |    256.00 → 256.00 |
| Variable update   | 664.83 → 513.82 |   235.53 |    536.04 → 256.01 |

The synchronous listener saw 775,159 → 758,105 callbacks per million
puts, against 682,219 for Caffeine. The driver checks the size-churn
and listener cases for missing removals and notifications every round.
The [fixed-work control](README.md#capacity-1024-and-one-writer)
uses identical eviction counts on an earlier build. The time saved
per put here includes differences in how often a key is replaced.
Renewing a variable deadline saves an allocation. Fixed expiry still
allocates a timed entry on every new mapping.

## Capacity 65,536

Each stream adds 1,048,576 distinct keys and settles all evictions.
Units are ns/op through final cleanup. A mixed stream counts one
addition and seven lookups as eight operations. Each .NET column
shows 0.6 → 0.7. Allocation is for Workstation GC only.

| Stream          | Writers |     Workstation |          Server | Caffeine |           B/op |
| --------------- | ------: | --------------: | --------------: | -------: | -------------: |
| Put             |       1 | 174.10 → 135.18 | 140.02 → 130.83 |   103.18 | 126.21 → 14.43 |
| Load            |       1 | 285.88 → 243.48 | 220.59 → 215.63 |   125.70 | 238.21 → 86.52 |
| Load + 7 recent |       1 |   76.26 → 53.96 |   44.03 → 43.70 |    40.65 |   28.15 → 9.21 |
| Put             |      10 | 140.94 → 111.08 |   94.92 → 88.93 |   117.19 | 125.97 → 15.06 |
| Load            |      10 | 227.11 → 191.09 | 132.20 → 121.31 |   132.49 | 238.13 → 87.05 |
| Load + 7 recent |      10 |   77.80 → 45.54 |   29.97 → 25.17 |    23.62 |  29.48 → 11.17 |
| Put + 7 shared  |      10 |   41.20 → 37.63 |   31.62 → 30.58 |    21.80 |   15.60 → 1.67 |
| Load + 7 shared |      10 |   54.63 → 47.00 |   38.53 → 37.07 |    24.46 |  29.62 → 10.74 |

Ten-writer loads with recent reads hit 99.95% on Workstation, 99.94%
on Server and 99.91% on Caffeine. Both shared streams hit 100% on
all engines. Repeated observations of established keys can share a
policy update when one writer owns the policy. The [paired experiment](followup.md#shared-set)
shows why this helped much more with one writer than with ten.

For fresh ten-writer loads the candidate allocated 87 B/op on
Workstation and 198 on Server. The corresponding GC pause counters
were about 48 and 10 ns/op. Reducing allocation and reducing elapsed
time can favor different collectors. The application selects its GC.
The ten-writer Server GC load range of 121–136 ns/op overlaps the JVM
range of 132–164. These runs do not establish a consistent lead.

## Using the evidence

- [66 process records](listener/processes.csv) and their
  [ranges](listener/medians.csv) cover the six small-cache cases and
  eight streams. [Asynchronous removal](notifications.md) has its own
  comparison under sustained writes and bounded queue pressure.
- The prior guarded build has [51 records](candidate-processes.csv)
  and [ranges](candidate-medians.csv), plus [six more records](checked-processes.csv)
  and [ranges](checked-medians.csv) with the stronger accounting checks.
  Its size churn and synchronous listener medians were 125.27 and
  148.95 ns/cycle with those checks.
- [Policy quality](policy.md) measures changes in hit rate at equal
  capacity, including workloads that lost hits. The paired self runs
  found slower resident reads on both runtimes and slower size churn
  on .NET 8 despite lower allocation.
- For the remaining gaps start with the [expiry controls](diagnostics.md#timer-storage-at-capacity),
  [policy coverage](diagnostics.md#cpu-occupancy-and-policy-coverage)
  and [contention measurements](diagnostics.md#waiting-for-journal-capacity).
  Check CPU, occupancy, hit rate and callback counts alongside wall time.
  The [resident HTTP comparison](service.md) could not resolve 5%.
