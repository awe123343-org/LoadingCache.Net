# ADR-0020 — Reconcile the policy with the latest entry state

Implemented for the experimental 0.6.0 line, 21 December 2026. Extends the
key stripes of [ADR 0019](0019-independent-key-writes.md) to timed, weighted
and observed caches. It replaces the rule in that ADR that kept them on the
coordinated writer. No API change.

## Context

ADR 0019 let independent keys change concurrently only in plain size-bounded
caches. Adding a TTL, a weight or a removal listener moved every write back
behind one monitor and a FIFO of events. That FIFO existed because an event
carried its own weight and deadline, so events had to be applied in order.

Order is not needed if the event carries no state. The policy only has to
end up agreeing with the entry as it is now.

## Decision

A journal slot holds an entry reference and nothing else. When the policy
owner replays it, it reads the entry and makes the policy match:

- A retired, detached or evicted entry leaves the policy and the timer wheel.
- Otherwise the node takes the entry's latest weight and deadline, and is
  admitted if it has no node.

Replaying one entry twice is harmless, and several changes to one entry
collapse into the last. Weight and deadline are published before the journal
slot, so the final slot always sees the final state.

The policy owner also owns the timer wheel. A writer touches it only while
it holds the policy gate on an inline stripe. For each
due node the owner takes the key's stripe, checks the exact entry and its
current deadline, then removes or reschedules it. Freshness on lookup never
depended on the wheel, so a deferred schedule cannot serve an expired value.

### One clock sample per pass

A pass samples the clock once and uses that value for every deadline. By then
the writes it follows are visible to readers. If a custom clock throws, the pass
keeps the previous sample and still applies the changes, because dropping them
would leave entries that no policy could evict. The next pass advances the wheel.
Lookups and `CleanUp` read the same clock and report the failure.

Removal sets `Retired` and then clears `PolicyDetached`. Replay reads them in
the opposite order, so an entry removed during replay cannot look live.

### Eviction happens once

A refresh of an entry can be queued behind the change that evicts it.
Reading the latest state would then admit the victim again. Each entry
records that it was evicted, and that mark is final. The stress suite found
this case and a deterministic test now covers it.

### Batches

The owner selects the victims of a whole pass, then removes them from the
directory. A value heavier than the maximum requests a drain at once. No
writer waits for the policy while holding a stripe.

### Listeners

The thread that runs a pass captures its evictions and calls the eviction
listener after it has released every lock. Every operation that can run a pass
opens a scope for this, and so does the timer. The scope is reused per thread.
The listener therefore follows the evicting thread, as in Caffeine, not the
inserting one. Tying it to the inserting thread would make every writer wait
for its own policy turn. Removal notifications move to their dispatcher in
chunks of at most 64.

### Per-entry expiry

An edit covered by an existing visit can update the live deadline
under the entry monitor. The visit can move the entry later if it
still has time left. A shortening that needs an earlier visit follows
the key owner and journal. [ADR 0024](0024-weighted-admission-and-renewal.md)
describes the coverage check.

### Private loads

A synchronous load with no second caller installs and claims its start under
one stripe lock. Its permit returns before any waiter is signalled.

A second caller turns that load into a shared flight. The weigher and the
expiry callback have run by then or run once later, never twice for one value.

### Advancing the wheel

An advance visits only occupied buckets, using the mask that already finds the
next deadline. It used to queue every elapsed bucket, empty ones included.

In 0.9.5 an opportunistic pass that detaches a due visit and cannot
acquire both owners puts it back at the current tick. The original
deadline stays on the visit so a racing editor can rely on the same
bound. A striped capacity victim gives up its timer at selection.
The policy owner can reuse that slot before it retires the exact
mapping under the victim's stripe.

### Oversized values

A value heavier than the maximum leaves before its writer returns. An empty
journal does not prove that, because another owner may have captured the change
and still be replaying it. The writer therefore keeps its own position and
waits for the gate until the policy has passed it. It reads the maximum after
recording, and lowering the maximum drains again afterwards.

### Revived entries

An entry that expires under a refresh leaves the policy but stays in the
directory. If a longer duration revives it and the refresh fails or times out,
it is admitted again.

### Recursion across threads

A synchronous loader publishes its chain in an `AsyncLocal`, so waiting for its
own key through `Task.Run` fails instead of blocking forever. A draft of this
version tracked the thread only. It saved 72 bytes and about 45 ns per load,
which does not justify a deadlock. Restoring the caller's `ExecutionContext`
avoids a second allocation on exit.

The context also flows to eviction listeners. They used to run with the flow
suppressed, so a listener that waited for `Task.Run` could join the load that
was running it and never return.

### Listeners before a private load

A private load is marked as started when it is installed, so nobody else can
start it. Listeners for entries that the lookup removed run before its loader.
One of them may load the same key. If any are waiting, the lookup installs a
shared flight instead, which the listener can start.

## What stays coordinated

| Configuration          | Reason                                                    |
| ---------------------- | --------------------------------------------------------- |
| Bulk loader            | Reserves several keys and orders extras against mutations |
| Weak keys or values    | Collection changes identity outside any write             |
| Owned values           | Exact lifetime accounting                                 |
| Prompt variable expiry | Arms a timer from the next wheel deadline                 |

[ADR 0023](0023-fixed-expiration.md) extends independent mutations to
prompt fixed expiry. A confirmed earlier alarm can cover new entries
before the policy owner replays them.

## Alternatives rejected by measurement

- Handing drains to the thread pool. Wake-up cost exceeded the drain.
- Blocking full writers until space appears. Throughput fell under contention.
- Spinning before handing over the drain. No gain beyond noise.
- Prefetching entries during replay. No gain.
- A custom stripe lock. No gain over `Monitor`.
- A dedicated policy thread. It removed almost all owner changes between
  threads, about 1,600 down to 25 per run, and throughput did not change.
- Journals two and four times longer for small caches. No consistent gain, and
  twice or four times the overshoot.
- Merging the timer and weight objects into the entry. Adding one more object
  of that size to every entry cost 0–4% in timed and weighted scenarios, so
  removing one should save about as little. Tested at 1,024 entries only.

## Remaining bottleneck

With ten writers the policy pass occupies 80–90% of elapsed time, at roughly
300–500 ns per change. Writers waiting in `EnterUnderPressure` are waiting for
that pass. Two structural changes were tried in scratch builds:

| Experiment                          | Ten-worker loads with 7 reads | Decision |
| ----------------------------------- | ----------------------------- | -------- |
| Dedicated policy thread             | No change                     | Rejected |
| Four independent caches by key hash | 55 to 43 ns, Caffeine 24–27   | Rejected |

Four caches bound what splitting the policy could give. One writer became about
20% slower, and small caches lost up to one point of hit rate. Splitting would
also weaken the global size, weight and eviction order for a partial gain.

Garbage collection explains more. Workstation collection took about 40% of
that workload. Server collection, without any code change, brought it to 33 ns.
Every survivor must be marked and moved while the policy owner and all writers
are stopped. See the [measurements](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/benchmarks/parity-20261221/README.md#garbage-collection).

## Consequences

Between drains a weighted cache can hold up to one journal of unapplied
weights, as the coordinated path already could. Evicted entries are reported
in batches. One writer that only inserts, on a custom clock, is about 25% slower
than on the shared writer it used before. Policy work follows a system-clock timer, independent of an
injected `TimeProvider`. See [resource bounds](../resource-model.md),
[tests](../../tests/LoadingCache.Tests/StripedPolicyStateTests.cs) and
[measurements](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/benchmarks/parity-20261221/README.md).
