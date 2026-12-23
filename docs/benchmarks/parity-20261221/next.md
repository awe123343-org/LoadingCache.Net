# Work left for 0.7.0

What 0.6.0 leaves open, and what has already been tried. The numbers come from
[the comparison](README.md) and the reasons from
[ADR 0020](../../adr/0020-latest-state-policy.md).

## Gaps

Nanoseconds, lower is better. Ratios are to Caffeine.

| Workload | 0.6.0 | Caffeine | Ratio | What is known |
| --- | ---: | ---: | ---: | --- |
| Eviction listener, 1 writer | 204–205 | 71–73 | 2.8 | About 55 ns above the same churn without a listener. Not broken down |
| Size-bounded churn, 1 writer | 149–151 | 74–75 | 2.0 | 20% slower than 0.5.0 on a custom clock, faster on the default one |
| Fresh load, 1 thread | 316 | 154–160 | 2.0 | 45 ns detects recursion across threads. Server collection saves about 50 |
| Weighted insertion, 1 writer | 245 | 125 | 2.0 | Not broken down |
| Load with 7 reads, 10 threads | 55 | 27 | 2.0 | 33 with Server collection. The rest waits for the policy pass |
| Automatic refresh | 2524 | 1402 | 1.8 | Mostly waking a thread-pool worker. Explicit refresh is faster than Caffeine |
| Fixed TTL, 1 writer | 393–400 | 232–236 | 1.7 | Empty timer buckets are already skipped |
| Put, 1 thread | 206 | 144–150 | 1.4 | 170 with Server collection |
| Traces | 36–109 | 33–49 | 1.1–2.5 | Statistics on. The Caffeine column is an earlier run |

The first two rows and TTL use the longer warm-up. The others use the main tables.

The [5% budget for the resident HTTP service](qualification.md#resident-http-requests)
is also undecided. The probe's client refused requests even without a cache, so fix
that before measuring again.

## Rejected experiments

| Experiment | Result |
| --- | --- |
| Dedicated policy thread | 1,600 owner changes fell to 25 and throughput did not move |
| Four independent caches, the bound for splitting the policy | 55 to 43 ns with ten workers. One writer 20% slower, up to one point of hit rate lost in small caches |
| One object fewer per timed or weighted entry | 0–4%, estimated by adding one |
| Drains on the thread pool | Waking a worker cost more than the drain |
| Blocking or spinning when a journal is full | Lower throughput, or no gain |
| Longer journals, prefetching, a custom stripe lock | No consistent gain |
| Thread-only recursion tracking | Saved 45 ns and 72 bytes, but `Task.Run` recursion could deadlock |

The experimental builds were scratch copies and are not kept. Repeating one means
writing it again.

## Known callback hangs

Both are misuse that also hangs 0.5.0. They are documented in
[the semantics](../../semantics.md) and not fixed, because each fix has a cost.

| Callback | Hangs when it | A fix would |
| --- | --- | --- |
| Eviction listener, asynchronous cache | Blocks on `TryGetTask` for the key whose load is running it | Complete the load before its listeners have run |
| Weigher or `ExpireAfterCreate` | Loads the key it is called for | Extend recursion tracking over both callbacks on every load |

## Before starting again

- Fix the collector settings first and report both. They move ten-worker
  results more than any change tried here.
- Warm the JVM for at least 20 samples. Five understate the gap.
- Break down the eviction listener and single-writer churn before designing
  anything. They have the largest unexplained ratios.
- The ten-writer limit is one policy pass at 300–500 ns per change. A new design
  has to make that pass cheaper. Moving or splitting it was not enough.

## Evidence

[Warm-up samples](warmup.csv) are complete. The other tables here kept only
their summaries. [Qualification](qualification.md) covers stability, services and
native builds.
