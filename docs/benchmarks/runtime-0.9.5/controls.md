# Where the writer waits

These are isolated .NET 10 Server GC experiments on a ten-core M1 Pro.
None of the variants below is enabled in the runtime.

## Waiting after space becomes available

Ten writers replaced keys in a full 65,536-entry weighted cache with TTL.
For the diagnostic run we used the keys, lanes and call counts from
[PacedWriters](../runtime-0.9.2/PacedWriters.cs) with no arrival delay.
Record the interval around each attempt to obtain space and the start
and end of each policy pass. Keep eight rounds of 327,680 additions
after four warmups, two processes each for put and load.

Of 1,461 waits, 1,444 spanned at least one complete pass, advanced
the stripe's released cursor by at least two and ended with enough
space. In those cases the time between the first complete pass ending
and the waiter returning accounted for 8.52 of the 8.76 aggregate
worker-seconds spent waiting across all 1,461 calls. A later producer
can claim space before the waiter runs. These intervals include
scheduling and GC and can overlap across workers. They do not measure
how much time an earlier notification would save.

## Notifying waiting writers

We tested that hypothesis on ten synchronous loaders. Keep the usual
path for shared loads. When the journal is full and a helper is active,
let one waiter mark the helper and fall through to normal backpressure.
Others wait on a common monitor for at most 5 ms, then recheck capacity.
Compare a pulse on helper exit with allowing another pulse after each
batch. A third variant requires more than one waiter before joining
the group.

Use [WriterControl](../weighted-0.9/WriterControl.cs) with weight and TTL.
Discard six warmups and retain eight rounds of 524,288 additions per
process. Pool the slowest 8,192 calls of each round across three
processes per variant. The percentile ranks refer to all 12,582,912
measured calls. The CPU column uses the median of process medians.

| Wake-up policy | p99.9 µs | p99.99 µs | CPU ns/load |
| --- | ---: | ---: | ---: |
| 0.9.2 | 3.13 | 2,224 | 644 |
| On helper exit | 382.75 | 754 | 1,230 |
| Also between batches | 109.71 | 443 | 769 |
| Multiple waiters only | 353.83 | 807 | 1,149 |
| Duplicate 0.9.2 | 4.96 | 2,627 | 633 |

The extra pulses reduced p99.99 by spreading delays across many more
requests. Even the cheapest variant used about 20% more CPU.

## Moving voluntary maintenance to the pool

We left the full-journal fallback intact and moved only the work a
writer volunteers for at one quarter of a journal to the maintenance
coordinator. In the first variant it could run up to 32 batches. The
second stopped after one. With ten loaders the p99.9 rose from 3.21
and 3.25 µs on 0.9.2 to 571 and 527 µs, respectively, across two
processes per arm with the same latency driver.

Separate throughput runs with six warmups and seven measured rounds
of 524,288 additions showed why two-worker results alone are misleading.
With two loaders, 32 batches reduced the median of two process medians
from 163 and 170 to 122 ns/load. With ten loaders, it increased from
131 and 128 to 226 ns/load. One batch still took 199 ns/load.

We also tried rotating the ends of the window and probation deques
directly when the new mapping, candidate and victim had equal weight.
For ten weighted TTL writers the median of three process medians was
122 ns/put for all three arms. Fresh loads took 138 ns against 132 and
130 ns for the controls. Keep one admission path.

The next experiment needs to reduce the amount of serialized work
each admission requires. More frequent wake-ups and an additional
thread running that same work both increased contention here.
