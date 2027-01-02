# When a waiting caller actually resumes

An elapsed time per registration misses two costs. Other callers may
still be joining after a fast registration, and a completed promise
may have thousands of continuations waiting for workers.

[ResultDelivery](ResultDelivery.cs) attaches real async observers to
ten-minute TTL entries in an async loading cache with statistics enabled.
The owner for each key starts first and waits on a separate gate.
Ten dedicated threads each attach 512 callers. All observers must be
registered before cancellation or backend release. This is a stampede
with a controlled release boundary. It does not model independent
response times. The backend returns a specific object per key.

Run `512 10 64 shared deliver 0 16` for the shared-source case with
64 keys. `free` has no cancellation, `worker` uses a source per producer
and `distinct` a source per caller. `cancel` cancels even-numbered
sources before releasing all owners, including the owners whose waiters
all canceled. Check the exact token or result, a single backend load
per key, cache state, delivery to every caller and the owner's result.
Production code must never run a caller's continuation under the
completion monitor. Cancellation belongs to the caller.

## End-to-end distribution

[Process records](delivery.csv) cover 90 .NET 10 Server GC processes,
three per cell, each keeping ten rounds after six warmups. Each round
records times from just before each join to resumption of that caller.
`join` ends when the call hands back its task. `total` ends when the
observer gets the result or catches cancellation. `signal` starts at
the first cancellation or first owner release for the corresponding
group. `ready` starts there too unless the pool is blocked. With a
blocked pool it starts when workers are allowed to resume. The
threshold counts in the file apply to `ready`.

The table reports medians across processes of median round p99.9s in
**ms**. Ref and Twin are independent runs of 0.9.2. Spring includes
the [registration changes](registration.md). The two last columns
isolate the time still owed once the caller is eligible to resume.

| Keys and source | Response | Total Ref / Twin | Total Spring | Ready Ref / Twin | Ready Spring |
| --- | --- | ---: | ---: | ---: | ---: |
| 1, free | Result | 2.69 / 2.72 | 2.71 | 1.74 / 1.74 | 1.69 |
| 1, shared | Result | 5.82 / 5.95 | 5.79 | 1.61 / 1.68 | 1.67 |
| 64, shared | Result | 9.00 / 12.53 | 3.90 | 0.57 / 0.61 | 0.54 |
| 64, worker | Result | 1.41 / 1.51 | 1.40 | 0.60 / 0.63 | 0.61 |
| 64, distinct | Result | 1.71 / 1.58 | 1.65 | 0.72 / 0.69 | 0.72 |
| 1, shared | Canceled | 15.67 / 15.69 | 15.36 | 12.18 / 11.84 | 11.05 |
| 64, worker | Canceled | 6.99 / 7.10 | 6.95 | 6.11 / 6.32 | 6.16 |
| 64, worker | Result after half cancel | 7.21 / 7.28 | 7.15 | 6.11 / 6.20 | 6.10 |
| 64, distinct | Canceled | 6.95 / 6.80 | 6.94 | 6.30 / 6.09 | 6.31 |
| 64, distinct | Result after half cancel | 7.49 / 7.27 | 7.37 | 5.81 / 5.72 | 5.83 |

The shared source with 64 keys has a clear improvement through actual
delivery. Joining a single key still takes about 4 ms as a group.
With one shared cancellation the median call to cancel the source took
0.17 ms on Spring, but the last observers took many milliseconds to
resume. Even the successful callers in a partial storm feel this delay.
Changing only the registration monitor cannot address the whole cost.

## ThreadPool starvation

In two additional cells within the same matrix, limit the standalone
process to ten pool workers and occupy all ten behind a gate. Post
a sentinel, cancellation if requested and all backend results. Hold
the pool for a requested 25 ms after posting. The actual median hold
was **35 ms**. Verify no cache observer completes during the hold.
The production library makes no pool changes.

| Keys and source | Response | Total Ref / Twin | Total Spring | After release Ref / Twin | After release Spring |
| --- | --- | ---: | ---: | ---: | ---: |
| 1, shared | Result | 42.36 / 42.87 | 43.03 | 2.81 / 3.40 | 2.78 |
| 64, distinct | Canceled | 43.90 / 43.72 | 44.86 | 6.81 / 7.17 | 6.97 |
| 64, distinct | Result | 45.29 / 45.14 | 46.37 | 7.71 / 8.51 | 7.94 |

Across 64 keys under starvation, Spring took longer end to end than
either repeat of Ref. The slowest registration group also took longer
before any source was signaled. The sentinel waited 35.8 ms in the
cancellation case. Preserving asynchronous delivery leaves a dependency
on pool availability.

## What the token source costs

Append `tasks` to the arguments above to remove the cache and use one
asynchronous TaskCompletionSource per owner with Task.WaitAsync per
cancellable caller. The producer and observer code is shared. The
control has no cache commit boundary. It can deliver cancellation on
the signaling thread. The `inline` column counts observers on that
thread and `beforeOpen` counts observers before a blocked pool opens.

Results are median total p99.9 in ms, with one cancellation source
for all callers. Use the same aggregation as above for [10](delivery-10.csv)
and [8](delivery-8.csv). [Smaller groups](delivery-small.csv) use
64 joins per producer and keep 16 of 24 rounds after warmup.

| .NET | Callers | Keys | Outcome | Ref | Spring | Tasks |
| --- | ---: | ---: | --- | ---: | ---: | ---: |
| 10 | 640 | 1 | Result | 2.78 | 2.71 | 0.59 |
| 10 | 5,120 | 1 | Result | 5.49 | 5.42 | 3.11 |
| 10 | 5,120 | 64 | Result | 9.34 | 3.45 | 4.46 |
| 10 | 5,120 | 1 | Canceled | 15.68 | 15.86 | 36.56 |
| 8 | 5,120 | 1 | Result | 5.76 | 5.89 | 3.29 |
| 8 | 5,120 | 64 | Result | 10.92 | 3.96 | 4.69 |
| 8 | 5,120 | 1 | Canceled | 50.59 | 50.42 | 307.43 |

The control can make a single-key result cheaper. In the 5,120-caller
cancellation case all 51,200 measured observers per process ran on
the canceling thread with Tasks. None did with the cache. The blocked
pool control confirms how this affects an application that cancels
many calls while holding resources needed by continuations.

One [routing experiment](delivery-source.csv) maps a token to the
same group within a flight. Across 5,120 callers this lowered total
p99.9 for one result from 5.75 to 2.95 ms but raised it from 3.65
to 16.92 ms for 64 keys. TokenBatch allowed overlapping registrations
to reuse a fresh observation. TokenPair divided them between two
groups. TokenNew issued an independent promise. None solved both
cases. A successful registration must still work if the same source
was reset between calls.

Serializing just the registration on a [separate monitor](delivery-lane.csv)
has a cost too. LaneHome shares it within a flight for repeat joins.
LaneSource uses a shared table indexed by token. LaneRepeat uses that
table only on repeat joins. LaneMerge combines it with routing by token.
The 64-key case with a shared token took 2,203–2,450 CPU ns per caller
in two identical controls and 3,076 with LaneMerge, with a total p99.9
of 3.78 ms against 3.54–3.58 ms. A global monitor table could also
delay unrelated caches. Keep the registration scope local to the flight.

We also tried [measuring overlap on each flight](delivery-overlap.csv).
MapDense and MapLate start routing by token with three or four concurrent
registrations. MapPair splits a hot token across two groups. MapHot uses
the token only during overlapping joins. MapLate cut total p99.9 from
5.80–5.87 to 2.87 ms on a single shared source and a single key. The
same source with eight keys took 7.50 ms against 4.00–4.36. Distinct
sources on one key took 3.59 ms against 2.87–3.06. The overlap count
alone cannot identify the resource on which callers are contending.

## Repeated joins from the same thread

The [local registration comparison](delivery-registration.csv)
rotates four processes per build with eight warmups and ten measured
rounds. For a single source on a single flight, contended registrations
can touch the same cancellation list thousands of times. Sharing the
delivery list too can make other workloads wait.

NearToken takes a short lock on this flight's group table only if
the first waiter's token matches, the thread recently joined this
table and the selected group has a possible match. Each group still
owns its own list. Unregister must succeed before a task can be
reused, even for equal tokens. No cancellation or result callback
acquires the additional lock. The thread remembers an integer hash
of a private object and never calls the caller's hash function.
See `RepeatedJoinsRespectTheTokenLifetimeAcrossAllGroups`.

Median round p99.9 from request start through continuation in ms,
followed by median process CPU in ns per caller. All rows have
5,120 waiting callers on .NET 10 Server GC with a shared token.

| Keys and outcome | PineBegin | FirstGate | NearToken |
| --- | ---: | ---: | ---: |
| One result | 5.95 / 4,043 | 3.12 / 4,743 | 3.55 / 4,328 |
| One cancellation | 15.79 / 13,099 | 14.09 / 13,586 | 13.82 / 13,663 |
| Eight results | 4.03 / 2,389 | 4.77 / 2,226 | 4.17 / 2,512 |
| 64 results | 3.60 / 2,621 | 4.19 / 2,139 | 3.67 / 2,435 |

This is a targeted trade. End-to-end time for one shared token on
one key fell by 40% with 7% more CPU. The delay from the ready
signal through continuation was almost unchanged at 1.59 vs 1.63 ms.
Eight and 64 keys show no consistent elapsed win. A full comparison
also needs independent sources and a constrained ThreadPool.

## Frozen candidate

The final [Server GC .NET 10](candidate-delivery-10.csv) and
[Server GC .NET 8](candidate-delivery-8.csv) series include 5,045,760
and 3,744,000 measured callers respectively. Both use three fresh
processes per arm and eight warmups per process, with 12 measured
rounds on .NET 10 and 10 on .NET 8. Use [the same driver](ResultDelivery.cs)
with 20 and 18 rounds. Each row is one process. The table takes
the median of its three process medians. Total p99.9 includes joining,
waiting for every caller to register and returning to user code.
Ready p99.9 starts at the signal, or at pool release if gated.
Counts above 1 and 10 ms refer to this latter interval.

| .NET 10, 5,120 callers | Total p99.9 ms, Ref → Strand | Ready p99.9 ms | CPU ns/caller |
| --- | ---: | ---: | ---: |
| One key, shared source | 5.99 → 3.53 | 1.74 → 1.69 | 4,527 → 4,686 |
| Eight keys, shared | 4.44 → 3.99 | 0.57 → 0.62 | 2,438 → 2,533 |
| 64 keys, shared | 12.28 → 4.74 | 0.60 → 0.56 | 2,786 → 2,326 |
| One key, one source per worker | 2.40 → 2.38 | 1.80 → 1.70 | 4,284 → 3,583 |
| One key, independent sources | 3.06 → 2.98 | 2.28 → 2.17 | 5,411 → 5,215 |
| One key, cancel all | 15.46 → 14.10 | 11.89 → 11.89 | 13,835 → 13,537 |
| 64 keys, cancel all | 20.32 → 16.24 | 11.86 → 11.79 | 15,712 → 13,860 |

One key and a shared source is where serializing repeated token
registrations helps. The group finished registering in 1.88 ms
versus 4.20. At 64 keys PineBegin already took 3.58 ms end to end,
faster than Strand's 4.74. The improvement over 0.9.2 there comes
from the earlier changes. After a shared cancellation on one key,
32,213 callers in Strand and 31,722 in Ref needed more than 10 ms
to resume out of 184,320 each. Faster joins leave this cost intact.

On .NET 8, one key and a shared source went from 5.59 to 3.75 ms
total with about 10% more CPU. Cancellation took 52.61 and 48.42 ms
respectively. With a blocked pool and 64 keys the gain was less than
1 ms (42.36 to 41.68 ms). Delay after release rose from 1.66 to
1.92 ms and CPU went from 6,307 to 9,104 ns/caller. On .NET 10 this
case cost 6,421 to 7,714 ns/caller, with lower delay after release
(1.47 to 1.03 ms). The actual hold was about 35 ms. None of the
gated observers returned before release. Treat starvation and large
cancellation storms as remaining latency risks.

### One hot key among 64

The [skewed trial](candidate-delivery-skew.csv) changes only the
index in ResultDelivery to `keys[(i & 7) != 0 ? 0 : (i >> 3) % width]`.
Run `512 10 64 shared deliver 0 16` and the corresponding `cancel`
case. Retain ten rounds after six warmups on .NET 10 Server GC in
each of three processes. Of 5,120 callers, 4,490 join one key. The
others spread across 63 keys. Every round ran 64 loaders. The
comparison here is with PineBegin, before the repeated join change.

With delivery, median round p99.9 fell from 5.55 to 4.05 ms while
CPU increased from 3,804 to 4,477 ns/caller. Time from signal to
continuation was 1.36 vs 1.38 ms. With cancellation, p99.9 fell
from 17.68 to 14.75 ms at 14,969 vs 14,125 CPU ns/caller. Resuming
from the cancellation signal still took 12.15 ms at p99.9.
