# Why these changes survived

[Results](README.md) · [Protocol](method.md) · [ADR 0024](../../adr/0024-weighted-admission-and-renewal.md)

These are isolated development comparisons on .NET 10 Server GC.
Z9 includes the layout, read replay, turnover and expiry changes.
RC9 adds the bounded replacement of protected entries. See the
[final runs](time.csv) for the primary comparison.
The shorter stream experiments used
524,288 additions, six warmups and seven measured rounds per process.

## Admission before throughput

The [earlier experiment](../churn-0.8/server-controls.md) showed why
a hot-read shortcut needed a quality check. Testing window size in
weight units alone provides no guarantee about the number of mappings.
A heavy write can displace all recently counted entries at once.

- On the constant-weight switch trace, early sampling on turnover helped
  ten workers (35.02% to 58.71%) but hurt one (33.73% to 31.71%).
  A window reduced to one unit could not hold any two-unit key. Keeping
  a whole positive mapping let a later sample observe a new hot set.
- A transfer that could never finish kept flushing the recent buffer.
  With two-unit keys an odd quota can leave one unit. Resume only when
  work was cut short by a budget. In two processes this moved a put
  plus seven recent reads from 59.31 to 35.10 ns/op, a load from
  70.07 to 47.63 and a load with TTL from 86.80 to 62.03.
- On separate one-process screens, protecting the window's share of
  hits during contraction moved the one-writer burst trace from 34.38%
  to 37.98%. Limiting the first expansion moved the ten-writer hot-set
  scan from 71.47% to 71.79% at a cost of about two points on switch.
  See [all final traces](quality.csv) for the resulting trade.
- Adding dedicated weight fields pushed the plain fresh load from
  184 to 192 B. Sharing the ownership slot and keeping separate narrow
  published and applied weights kept it at 184 B. Wide values and runs
  of zero weights have their own [memory cost](footprint.csv).

## Where ten weighted writers wait

EventPipe used `dotnet-trace collect --profile dotnet-sampled-thread-time
--providers Microsoft-Windows-DotNETRuntime:0x4001:5` with the same
full load stream, including warmups. Match contention on each thread
to its start stack. Each row is one profiled process. No dropped or
unmatched events were reported. Wait times are additive across threads.

| Engine                                               | All monitor wait | Full journal waits | Time in EnterUnderPressure |     p50 |      p99 |
| ---------------------------------------------------- | ---------------: | -----------------: | -------------------------: | ------: | -------: |
| 0.7                                                  |          27.94 s |             12,059 |                    24.98 s | 1.49 ms |  8.78 ms |
| 0.8                                                  |          26.57 s |              6,477 |                    23.71 s | 2.36 ms | 20.99 ms |
| Intermediate with compact weights and bounded replay |          26.39 s |              5,820 |                    23.42 s | 2.32 ms | 21.05 ms |

The 89% share identifies where writers queue. It cannot establish
what caused the 0.7 to 0.8 change. In a separately instrumented run,
1,171 drain passes applied 524,227 journal records. Per change, capture
took 2.57 ns, policy replay 80.66 ns and victim retirement 30.28 ns.
The comparable size-only figures were 2.26, 82.77 and 28.83 ns.
These figures include instrumentation and exclude inline admissions.

Three attempts to reduce waiting failed to improve the whole workload.
Each comparison used two processes per variant.

| Experiment                                                    | Result                                                                                                             | Decision                     |
| ------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------ | ---------------------------- |
| Wake queued publishers earlier                                | Weighted put 88.49 to 161.09 ns. Continuous weighted load p99.9 rose from 55.80 to 179.38 µs.                      | Avoid waking all contenders. |
| Give blocked writers priority over opportunistic drains       | Weighted load 123.10 to 183.24 ns. Shared load 27.83 to 35.02 ns/op.                                               | Keep helping under pressure. |
| Lend unused slots until retirement with the same journal size | Weighted load 123.10 to 121.49 ns. In the continuous probe the median of process peaks grew from 66,564 to 67,016. | Keep the existing bound.     |

## Fresh loads and variable deadlines

No monitor wait was recorded for the profiled 0.8 single-writer streams.
Managed stack samples often landed at transitions in miss handling,
publication and retirement. Those counts depend on runtime sampling
points and do not measure time spent acquiring uncontended locks.
Allocation samples included `ExecutionContext` and its one-element
`AsyncLocal` map.

- A diagnostic build without logical recursion detection took 197.70
  versus 225.78 ns and saved 72 B on a fresh load across two processes.
  It loses cross-thread deadlock protection. The candidate retains it.
- In one screening process, pool maintenance lowered one-writer weighted
  load from 221.07 to 174.02 ns, but raised ten-writer load from
  121.63 to 150.28. In the separate continuous run it raised CPU per
  one-writer load from 336 to 598 ns. Inline batching raised p99.9 from
  1.00 to 18.15 µs. Neither became a default or a new option.
- On variable expiry, bypassing key ownership for explicit setters
  improved the resident-only test (22.00 versus 39.14 ns at 65,536),
  but regressed the create, shorten and expire cycle from 370.27 to
  402.47 ns across two processes. Keep explicit setters on the key.
  A covered callback renewal can still commit under entry ownership.
  The full update cycle includes a create and a stale read that removes
  the entry. A resident-only improvement cannot stand in for that result.

## What runs on the caller

Three processes per executor on the full single-writer streams. The
[process table](comparisons.csv) keeps the direct executor separate from
the primary comparison. Final cleanup is timed in each case.

| Fresh key, ns/addition |     Z9 | Caffeine | Caffeine direct |
| ---------------------- | -----: | -------: | --------------: |
| Size load              | 216.02 |   119.46 |          220.80 |
| Weighted load          | 224.98 |   131.72 |          225.27 |
| Listener load          | 244.59 |   129.15 |          222.70 |
| Weighted put           | 136.51 |   118.45 |          181.75 |

Moving Caffeine's maintenance onto the caller changes the size-load
result by 101 ns and the weighted-load result by 94 ns. This includes
changes in scheduling, batching and eviction order. The experiment
cannot assign that difference to one lock or account for CPU on the
other cores.

The JVM shared weighted load at one worker varied from 38.18 to
80.14 ns/op across the three references, one spot check and two extra
runs. Z9 ranged from 50.37 to 51.60 across five processes.
At ten workers the corresponding ranges were 27.75–31.03 and
27.44–28.84. Keep the original references for the headline comparison.
A small lead on the median is inconclusive.

## Which phase loses hits

Build M predates the zero-run, locality and fixed cleanup changes.
Run the two unequal-weight traces without expiry on one worker. Save
cumulative hit counts and physical occupancy at the end of each block.
Strict mode calls cleanup after every request. Both JVM controls use a
direct executor. Each row is one process with two warmups and three
measured repetitions. The three phases of promote span six, six and
four blocks. The last reuses the first phase's keys.

| Promote, hit %  | Initial | Disjoint | Return | Overall |
| --------------- | ------: | -------: | -----: | ------: |
| 0.8             |   87.50 |    48.81 |  75.25 |   69.93 |
| M               |   87.50 |    52.17 |  81.75 |   72.81 |
| RC9             |   87.50 |    84.17 |  82.67 |   85.04 |
| Caffeine        |   87.50 |    86.77 |  78.80 |   85.00 |
| Caffeine direct |   87.50 |    67.73 |  44.06 |   69.23 |
| 0.8 strict      |   87.50 |    43.31 |  83.16 |   69.85 |
| M strict        |   87.50 |    47.13 |  88.04 |   72.50 |
| RC9 strict      |   87.50 |    83.64 |  82.57 |   84.82 |
| Caffeine strict |   87.50 |    67.88 |  44.10 |   69.30 |

M loses ground when a second hot set arrives. More of
the original set survives until it returns. Under strict replay M
dropped zero observations and the gap on the disjoint phase
persisted. Caffeine's first-phase peak was 49,135 mappings in all
modes. Its peak sampled across all blocks was 69,485 by default and
67,807 in strict mode. Delivery order matters. These sample points do
not bound the true maximum or isolate the effect of overshoot.

To separate the effect of protected space from the sketch, change one
rule at a time in Z9. In one cold diagnostic run, cutting the share of
main reserved for protected from 80% to 50% moved promote from 73.15%
to 73.07%. Always admitting the candidate gave 77.29%, or 83.54% with
the smaller protected share. Both unconditional variants cut cycle from
79.28% to 5.81%. Discard both.

Repeated promotions can signal that protected still holds the previous
set. [RC9](../../adr/0024-weighted-admission-and-renewal.md#recognise-a-change-of-working-set)
also requires positive window reuse and limits how long the policy can
displace protected residents. In a preliminary version, sampling by
observations improved the mixed return trace by 14.76 percentage points
but cost 6.37 on a brief pulse and 5.54 on paired scan requests with
rare heavy entries. Starting the clock at the first eviction and
sampling by evictions kept 12.54 points on mixed return and restored
both controls. These are paired medians over the three development seeds.

The [policy-only replay](shifts.csv) holds the key sequence and sketch
seed fixed. At the larger size with five new seeds, 82 of 315 cases
gained more than one hit percentage point and ten lost more than one.
Mixed return, rotation and a moving range gained 12.20, 11.09 and
16.86 points respectively. Mixed burst lost on all five seeds
(median 1.40 points). Short bursts can end before the replacement
interval. The worst individual loss was 3.24 points on a unit-weight
working set larger than the limit. The median there was unchanged.

For a negative control, disable protected replacement in RC9. The
disjoint-set regression then recorded 19,685 hits in a 32,768-request
phase, below its 70% floor. Both the size and weight eviction tests
displaced zero of the expected 256 entries. These three cases and
the six controls passed with replacement enabled.

The [diagnostics](controls.csv) include a second control with weight one
in place of zero. With the direct executor, switch changed from 32,011
to 168 ns/request and promote from 7,862 to 127. A JVM stack snapshot
during each of direct switch and strict promote caught
`BoundedLocalCache.evictFromMain` at line 787, where the disassembly
advances past zero-weight victims. Two snapshots do not estimate the
time spent there. Replacing zeros also changes capacity pressure and
the hit rate. Keep the original weights and the default executor in the
primary comparison.

## Charging for zero weights and recent hits

On one worker with mixed weights and active TTL, switch exposed two
costs hidden by constant two-unit values.

- M allocated a record on a positive node to jump over zeros. Moving
  the link to the endpoints of a zero run (`Span`) cut 99.91 to
  93.08 B/request and 200.68 to 186.71 ns/request. Pairing the end
  of a growing all-zero deque would still allocate a record on every
  node, raising retained memory from 136.24 to 192.24 B/entry.
  Waiting until the run closes (`Closed`) avoided that cost. On switch
  it retained the allocation gain at 93.11 B/request.
- In one instrumented M round there were 435,584 prefix checks,
  403,131 steps and 3,977 recent-buffer flushes for 3,246 counted
  recent hits out of 607,931 policy hits. Requiring a previously
  observed window-tail hit (`Tail`) cut the combined implementation
  (`ClosedTail`) from 189.92 to 181.96 ns/request versus Closed,
  with 58.07% and 58.06% hits. See [short stream checks](pairs.csv).
  Disabling early turnover sampling instead lost about 20 points on
  the same switch without expiration. Keep turnover feedback.

## Paying for expiration during admission

The active TTL test exposed work left after one cleanup. The
[settlement and latency controls](controls.csv) time extra passes
with the clock held fixed. `left` counts physical entries removed after
the first cleanup. Every returned value still had to pass its exact
age check.

- A single 128-candidate sweep in M could precede up to 1,024 captured
  publications. On ten-worker promote, 17,361 expired entries remained
  after the first cleanup in the budget control. One credit per
  publication (`Charge`) left 16,921 and two (`Charge2`) left 15,771.
  Always allowing 1,024 (`Carry`) left 8,097, but a lone change could
  then do eight times the usual work.
- Granting half a ring per contributing journal (`ByStripe`) left
  12,074 versus 17,524 on promote in a separate comparison and zero
  versus 2,242 on switch. Hits rose by 1.49 and 1.39 points. The
  single-journal floor stayed at 128. Removing the change left 896
  expired entries in both of the gated 256-publication burst tests.
- The extra work can lengthen an individual drain. On switch the
  per-request p99.9 fell from 69 to 56 µs but p99.99 rose from 2.97
  to 3.08 ms. On promote with a listener these changed from 48 to
  29 µs and 1.90 to 1.99 ms. Both tails matter. See `end` and
  `end-tail` for comparisons of Z9 with 0.8.
