# Asynchronous removal delivery

The first 8-hour run passed the project gate. Rechecking its raw log
found **two inconsistent observations out of 11,904**. Both were
intermediate snapshots of the asynchronous loading cache after the
workers had stopped and the probe had observed an empty dispatcher.

- In generation 38 the external callback count was 11 lower than
  the dispatcher's delivery count sampled immediately afterwards.
- In generation 76 the dispatcher reported four queued notifications.

The 96 end-of-generation clears had neither discrepancy. Over the
whole run, the four caches delivered 26,229,845,899 notifications and
dropped 682,916,789 at capacity. None failed or were rejected by the
scheduler. The [two records](unsettled.csv) include the raw log digest.
They cannot identify the exact scheduling interleaving.

## A reproducible empty snapshot

The 0.6.0 code dequeued up to 64 events from capture, unlocked, then
copied the events to a second bounded queue. Meanwhile a snapshot could
see both queues empty. It also sampled dispatch and capture separately,
so a transfer between the two samples could go unobserved.

The [handoff control](controls/NotificationHandoff.cs) uses reflection
to hold the existing delivery monitor. It leaves the library binary
untouched. On the same thread, lock the inbox, invalidate a single
resident key and confirm one pending removal. Release the inbox.
The old worker can now dequeue the notification but cannot deliver
it. The observer can re-enter the monitor to call `CleanUp` and sample
`NotificationStatistics`. Release delivery and wait for the callback.

The [nine observations](listener/handoff.csv) use the same probe for
all three libraries within each of .NET 8, 10 and 11 on macOS arm64.
The published DLL came from the public [0.6.0 package](https://www.nuget.org/packages/LoadingCache.Net/0.6.0).
Its bytes matched the release archive.

| Library            | Queued before release | Handler running | Delivered before → after | Dropped |
| ------------------ | --------------------: | --------------- | -----------------------: | ------: |
| 0.6.0 published    |                     0 | No              |                    0 → 1 |       0 |
| Guarded build      |                     0 | No              |                    0 → 1 |       0 |
| Notification build |                     1 | No              |                    0 → 1 |       0 |

The transfer gap alone can cause a false drain with no concurrent
mutation. On 0.6.0 a caller cannot infer callback completion from
an empty snapshot, even after stopping producers. This control shows
an accounting error. Each callback eventually ran once.

## Ownership

A producer enqueues the captured key, value, cause and weight directly
in the dispatcher inbox. The worker takes the delivery lock and swaps
its empty queue for the inbox under the inbox lock. It takes only the
delivery lock between calls. The exchange transfers the queue itself,
so no third buffer can hide an accepted notification. The two queues
each hold up to the configured capacity. Snapshots, rejection and
shutdown follow the same lock order. Callbacks execute outside both.
The default scheduler posts directly to the ThreadPool. A scheduler
that could call back inline still requires a separate work item.

The [dispatcher tests](../../../tests/LoadingCache.Tests/NotificationDispatcherTests.cs)
pause a callback with pending items on both sides of an exchange.
They verify FIFO, full-queue losses and shutdown. The
[integration tests](../../../tests/LoadingCache.Tests/ListenerIntegrationTests.cs)
pause and reject scheduling, check the reported losses and then deliver
the next notification. Synchronous eviction remains on the operation
that owns the eviction. Its callbacks cannot be dropped at capacity.

## Cost of handing off a batch

A single producer and consumer lock made the common replacement
stream slower. Even with separate locks, a fast handler could keep
exchanging queues after just one notification. A short diagnostic run
counted roughly 147,000 singleton batches for 262,143 replacements.
Yielding the worker after a small batch hurt delivery with ten writers
and a 32-slot queue. A bounded processor pause avoids yielding the
worker. It occurs outside both locks after the first callback of a
small refill. It requires multiple processors and capacity for at
least eight events. A first batch never spins.

## Measurements

The [72 process records](listener/removal.csv) compare the guarded
and notification [builds](method.md) on the same host. Each row here
shows the median of six process medians per build. The last three
pairs reverse the engine order of the first three. Time and process
CPU are in ns per put. Allocation is process-wide in bytes per put.
Timing includes the final delivery or drop of every notification.

| Keys | Q per queue | Writers | Puts per burst |          Time |           CPU |    Allocation |       Delivered |
| ---: | ----------: | ------: | -------------: | ------------: | ------------: | ------------: | --------------: |
|    1 |   1,000,016 |       1 |     Continuous |  129.8 → 99.8 |     586 → 200 |   7.96 → 0.13 |     100% → 100% |
|  128 |          32 |       1 |     Continuous | 148.7 → 120.1 |     630 → 243 |  11.95 → 0.01 | 52.73% → 95.43% |
|  128 |       1,024 |       1 |     Continuous | 333.9 → 111.2 |   1,812 → 227 |  76.43 → 0.33 | 92.76% → 99.89% |
|  128 |          32 |      10 |     Continuous | 469.2 → 443.9 | 4,220 → 3,445 |  21.98 → 0.07 | 64.21% → 89.65% |
|  128 |       1,024 |      10 |     Continuous | 470.2 → 458.5 | 4,396 → 3,547 |  19.62 → 0.44 |   99.76% → 100% |
|  128 |          32 |       1 |             32 | 572.7 → 446.5 | 3,121 → 1,329 | 184.22 → 1.56 |     100% → 100% |

The single-key comparison has fixed work and disjoint ranges of process
medians, 119–143 and 90–104 ns/put. The [earlier same-host comparison](medians.csv)
measured 126.8 ns for 0.6.0 and 407.2 for Caffeine with its default
executor. Caffeine uses a different scheduling model. No bounded-queue
comparison against Caffeine is implied.

Under pressure the amount of work varies with the number of callbacks
delivered. For ten writers and Q = 32 the time ranges overlap at
458–483 and 430–487 ns/put. The gain is in delivery and CPU. Even
at Q = 1,024 delivery can fall short of 100% in an individual round.
With a single writer at that capacity, times varied from 163 to
567 ns/put before and 97 to 281 after. The ratio of those medians
is a poor predictor for one run.

## Endurance after the fix

All 11,904 observations on the notification build reconciled, including
5,952 with cause counters enabled. The observer sampled four caches at
2,880 progress points and 96 final clears. Both counters and queues
agreed after each drain. The separate smoke runs also reconciled all
480 observations.

Summing only the [formal run](qualification.md#stability-on-the-notification-build)
at each generation's last clear gives the following counts. Each queue
had a limit of 32. Across all modes, 1.38% of attempted notifications
were dropped due to a full inbox. No handler failed and there were no
scheduling or shutdown losses.

| Mode                 |      Delivered | Dropped full |
| -------------------- | -------------: | -----------: |
| Synchronous manual   |  7,446,586,416 |   68,945,611 |
| Synchronous loading  |  7,403,306,333 |  111,909,662 |
| Asynchronous manual  |  7,193,402,292 |  118,352,005 |
| Asynchronous loading |  7,209,580,545 |  109,900,344 |
| Total                | 29,252,875,586 |  409,107,622 |

## Reproduction

Use the [scenario arguments](method.md#reproduction) for
`removal-listener`. Alternate two values for the same key, set queue
capacity to 1,000,016 and time 1,000,000 puts through callback 999,999.
The clock includes cleanup. For bounded queues, run
[RemovalPressure](controls/README.md) on .NET 10 Workstation GC.
It counts actual deliveries, validates replacement payloads and requires
the sum of deliveries and full-queue drops to equal the number of puts.
Use 20 warmups and 15 measured rounds for a single key. The pressure
control warms up for five rounds and measures six, with 262,140 puts
per continuous round or 65,536 per burst-mode round. A burst ends
with a barrier and a wait for all prior outcomes. Per-process counts
are medians and can be fractional.

Run the supplemental check on the original output without editing the
profile or its acceptance criteria.

```bash
uv run --no-project --offline python docs/benchmarks/foundation-0.7/controls/notifications.py "$run/net10.0/endurance.log"
```

The check requires a complete log and all four cache modes. It
compares the callback counter with completed deliveries, checks queued
and running work and reconciles the removal causes with delivery and
drops in generations with statistics enabled. It exits nonzero on the
two original anomalies. Totals use only the final snapshot of each
generation.
