# What limited fresh writes and loads

The 0.5.0 candidate keeps one structural writer. It changes when a writer
must hand work to a maintenance worker. This decision applies to a load
publishing its value as well as an explicit insertion. The user loader
runs outside the critical section.

## Where writers waited

On the [development build](../methodology.md) we captured six .NET 10
EventPipe traces on the same Apple M1 Pro. One run per case used the
sampled-thread-time profile and CLR provider keywords `0x4001` at level 5.
The fresh-key probes ran six warmups and 37 streams of 262,144 keys with
capacity 65,536. The mixed traces used 46 runs of 524,288 requests with
capacity 1,024 and statistics enabled. Totals include startup, warmup,
priming and cleanup. None of the traces reported lost events or unmatched
contention start and stop records.

| Case | Monitor contentions | Sum of waiting time (ms) | Session time (ms) |
| --- | ---: | ---: | ---: |
| Fresh sync load, one worker | 225 | 49 | 5,466 |
| Fresh sync load, ten workers | 73,252 | 36,328 | 6,828 |
| Fresh put, one worker | 220 | 39 | 3,840 |
| Fresh put, ten workers | 23,316 | 16,649 | 4,215 |
| Zipf, one worker | 14,447 | 102 | 8,594 |
| Uniform, one worker | 127 | 6 | 7,193 |

At ten workers, stacks containing `CompleteSuccess` account for 54,927
contentions and 27,393 ms in the load trace. `PutCore` accounts for 23,101
in the put trace and 14,373 in the single-worker Zipf trace. Even a
single caller could end up competing with maintenance. Several optimized
stacks no longer identify the precise site. Waits on different threads
overlap. The totals cannot be interpreted as CPU time, elapsed overhead
or speedup available by deleting one lock. Tracing itself changes timing.
[Aggregates and stack categories](contention.jsonl.gz) are separate from
the uninstrumented [candidate timings](../final.md).

The directory, capacity policy, active load registry and epoch changes
share a gate. A new miss has to install a visible placeholder before its
callback and check that identity again after the callback. A joiner can
start work while the installer is paused. A successful publication at
capacity also needs a victim. Splitting capacity across independent
shards would change victim selection and require cross-shard coordination
for bulk reservations, quotas and clear. We kept these contracts.

## Which changes earned their cost

These disposable .NET 10 builds use the same stream input as the earlier
comparison. Each cell is the median of two process medians, in elapsed ns
per operation including cleanup. They test mechanisms. Two processes
cannot resolve small differences. No diagnostic build is packaged.

| Change from the development build | Load, 1 | Load, 10 | Put, 1 | Put, 10 |
| --- | ---: | ---: | ---: | ---: |
| Unmodified | 243.8 | 377.0 | 118.1 | 161.5 |
| Prepare objects outside the gate | 253.9 | 531.3 | 135.7 | 159.0 |
| Shorten synchronous commit | 241.6 | 346.7 | — | — |
| Start with a volatile flag and scan the registry for gauges | 244.6 | 382.3 | — | — |
| Combine all three | 246.9 | 410.8 | — | — |
| Drop the window head without recording a miss or comparing frequencies | 192.5 | 330.6 | 102.9 | 133.2 |

Early preparation allocates speculative work on retries. The short commit
replaced an exact directory check with a retirement check and skipped the
entry monitor for eligible sync loads. Its single-worker result hardly
moved. Scanning active loads would turn an O(1) gauge into O(active loads).
The last row removes adaptive policy work and changes admission. That
invalidates its use as an implementation alternative. The [earlier logical
chain experiment](../diagnostics.md#single-flight-start-and-logical-recursion-checks)
also rules out dropping recursion checks to save allocation.
[Raw stream controls](writer-controls.jsonl.gz) include every warmup.

One much larger cost had an inexpensive fix. A single read waiting in
the buffer used to prevent inline admission. The writer would enqueue a
write, release the gate and request a worker that needed the same gate.
Now an eligible writer consumes a short read batch and checks admission
again. Reading the full 256-event budget, scheduling a drain or reaching
a sample transition keeps the write on the FIFO. No new queue, global
counter on reads or lock was added. See [ADR 0013](../../../adr/0013-bounded-write-maintenance.md).

## Why change the adaptive controller

With more reads reaching the policy, a recurring failure became visible.
At capacity 65,536 the window starts at 656. A first contraction of 4,096
can take it to one even when the window just served most hits. Keeping
a fixed minimum helped recent keys, but lost 4.76 percentage points on
an alternating workload. Always probing upward first cost up to 5.35
points on a cycle. Requiring a majority of hits in the window missed
sparser reuse. The final rule compares the share of positive-weight
window hits with the fraction of capacity the window would use after
expansion. It can reverse a contraction to one. It does not impose a
new floor. At this capacity the comparison is against 4,752 of 65,536
slots, or 7.25%. The rule needs one extra counter per policy.
See [ADR 0002](../../../adr/0002-adaptive-policy.md).

The [controlled replays](working-sets.jsonl.gz) deliver every reference to
the policy, so a difference here cannot be explained by dropped reads.
Each configuration has two cache populations of unique keys for priming
and five periods of 10 × capacity measured requests. We used capacities
513, 1,024, 4,096 and 65,536, and seeds 7,219 and 20,261,219. Each
variant processed 85,402,800 measured references across 96 inputs. Each
table cell averages the eight hit percentages for a workload, including
compulsory misses. Each request that missed inserted its key.

| Workload | Before | Fixed minimum | Grow first | Candidate |
| --- | ---: | ---: | ---: | ---: |
| One recent read per insert | 43.054 | 50.000 | 50.000 | 50.000 |
| Three recent reads per insert | 66.212 | 75.000 | 75.000 | 75.000 |
| Seven recent reads per insert | 80.796 | 87.499 | 87.499 | 87.499 |
| One recent read per four inserts | 16.954 | 20.000 | 20.000 | 20.000 |
| Larger recent region | 77.029 | 77.029 | 86.292 | 86.292 |
| Hot set and scan | 86.997 | 86.997 | 86.997 | 86.997 |
| Fixed key and scan | 66.665 | 66.665 | 66.665 | 66.665 |
| Cycle | 88.579 | 88.579 | 84.265 | 88.579 |
| Uniform | 23.587 | 23.587 | 23.537 | 23.587 |
| Change from recent keys to a hot set | 73.102 | 81.650 | 82.159 | 82.159 |
| Alternate recent keys and a hot set | 80.197 | 81.102 | 86.720 | 86.720 |
| Nearly full working set and scan | 69.201 | 69.201 | 65.854 | 69.201 |

The recent region is half the initial window, except for the larger
region which is four times that window. The scan interleaves unique
inserts. Across these 96 inputs the candidate improved 56 and tied 40
compared with the initial algorithm. It improved the larger recent region
on all eight inputs compared with the intermediate majority rule. The
other 88 inputs tied that rule exactly.

## What changes when policy work is deferred

We also ran through the engine's read and write transport with fixed
keys and scheduled drains. [Phase records](changes.jsonl.gz) include
the input checksum, hits, window sizes, buffer counters and assembly
identities. Each period covers ten requests per unit of capacity, with
two capacity lengths of unique keys for priming. The 645 comparisons
cover 568,364,740 measured requests per implementation. Some configurations
overlap across groups. The counts describe tests, not a distribution of
production traffic.

| Inputs | Capacities | Periods | Gain >0.5 pp | Loss >0.5 pp | Worst to best change, pp |
| ---: | --- | ---: | ---: | ---: | ---: |
| 40 | 65,536 | 5 | 2 | 0 | −0.05 to +10.12 |
| 120 | 1,024 / 16,384 / 32,768 | 5 | 11 | 3 | −3.06 to +10.40 |
| 80 | 4,096 / 32,768 | 5 | 44 | 0 | −0.02 to +26.57 |
| 189 | 513 through 8,192, seven sizes | 14 | 53 | 4 | −1.11 to +3.77 |
| 216 | 1,024 / 4,096 / 16,384 | 12 | 96 | 4 | −1.57 to +18.48 |

Changes are hit-rate differences from the majority rule. The first two
groups include scans, repeated reads, gaps and two moving regions.
The third varies the fraction of recent accesses and the size of the
hot set. The fourth adds a third seed and extends the horizon. The last
varies the moving region from 4% to 60% of capacity and tests four
schedules, including a permanent shift to a hot set of 90% of capacity.

The largest five-period loss was at 1,024 entries with two moving regions
and seed 20,261,219. After the first expansion the window shrank from
75 to 11. Recovery took several periods. Over the last five of fourteen
periods all 189 differences were within 0.12 percentage points. That
convergence applies to the tested schedules only. Changes in locality
can keep the difference alive.

Reversing any contraction that would remove half the discretionary
window helped some alternating traces. Applying the check to every
contraction helped others. Both cost more than 0.5 points on 24 of the
216 variable-width runs, compared with four for the selected rule. Once
a hot set replaced recent traffic, those checks could retain too large a
window. We kept the narrower intervention.

## What else we tried after fixing Clear

[Restricted prototypes](alternatives.jsonl.gz) exercised specific
synchronization choices. They exclude unrelated paths and cannot
establish correctness. Each fresh stream used the 65,536-entry
configuration above, with distinct keys, cleanup and five measured
samples. The interleaved prototypes used 131,072 insertions and seven
reads per insertion, with four measured samples. The comparisons below
are diagnostic, with one to three processes per configuration.

- Using 64 pending-key stripes ahead of centralized publication cost
  411–439 ns per fresh load at ten workers. A second lookup and a
  transfer between tables still left retirement on the central gate.
- Partitioning the directory into 64 segments with local or shared
  write queues took 297–305 ns per fresh load at ten workers. One worker
  took 309–322 ns. Ten-worker puts took 187–202 ns. Across the four
  segmented mixed controls the read transport dropped 84.5–97.9% of
  observations. Preserving bulk reservations, a global eviction policy
  and atomic clear would add coordination to these restricted models.
- Transferring activation to a per-entry monitor moved the ten-worker
  stream from 307 to 300 ns. A short mixed run moved from 160 to 137 ns.
  The existing gate with the final code also reached 133 ns on that
  workload. An extra atomic gauge and a second lock protocol would
  complicate disposal and invariant checks without a clear advantage.
- On a single-writer capacity cycle, removing retirement synchronization
  in isolation took 119 ns. Omitting eviction counters took 115 ns and
  removing the resident fast path and mutation checks took 117 ns. The
  control took 124 ns. Dropping all three and also suppressing policy
  observations reached 95 ns at the expense of correctness and policy
  fidelity. We retained the checks.

## Should fewer writers compete for the gate?

After profiling the candidate we isolated three alternatives to a
contended monitor acquisition. Each tried the structural gate first.
On failure a second monitor or a one-permit semaphore let one waiter at
a time enter the original monitor. The third control yielded the thread
once before waiting. Reservation, activation and publication used the
same ownership rules throughout.

These [32 processes](writer-progress.jsonl.gz) ran on .NET 10 with
ten workers, statistics enabled and 262,144 additions at capacity 65,536.
Every measured sample checked all loads, lookups and evictions and the
final size. Each cell shows **elapsed / process CPU** in ns per operation,
including cleanup. It is the median of two process medians, each with
four warmups and five timed streams. A mixed addition includes seven
recent-key lookups, counting as eight operations.

| Contended acquisition | Load | Load with reads | Put | Put with reads |
| --- | ---: | ---: | ---: | ---: |
| Candidate | 343 / 813 | 149 / 413 | 161 / 285 | 70 / 168 |
| Second monitor | 569 / 1,373 | 131 / 368 | 153 / 265 | 77 / 182 |
| Semaphore | 431 / 1,056 | 206 / 516 | 169 / 295 | 168 / 456 |
| Yield once | 550 / 1,697 | 258 / 867 | 191 / 364 | 153 / 362 |

Worker timestamps also show why average throughput alone is insufficient.
For pure puts, the first worker finished at 22% of foreground time in
the candidate. Yielding moved that to 75% and cut the median longest
interval between progress marks from 17.1 to 7.9 ms. The p99 interval
for pure loads with a second monitor rose from 4.61 to 5.28 ms even
though its mixed load p99 fell from 15.02 to 13.67 ms. Each interval
spans up to 256 additions on a worker, including lookups on mixed runs.
These are scheduling diagnostics, not single-operation latencies.

No alternative improved progress and cost across the workloads. Extra
queuing made plain loads substantially more expensive. It left the
reservation, start claim and publication on the same monitor. The candidate keeps the single
monitor and provides no FIFO fairness guarantee for competing writers.

The remaining performance problem is the number of ordered transfers
per admission under concurrent use. A replacement would need to let
independent keys reserve and commit in parallel while preserving a
single clear point, exact global load limits and one eviction policy.
The sustained mixed stream with its hit rate and observation counts is
the strongest test of that design. A queue that wins only by accumulating
additional mappings must also report the extra occupancy.

See [candidate measurements](../final.md) for unmodified public operations,
monitor profiles and capacity under the two Caffeine executors.
