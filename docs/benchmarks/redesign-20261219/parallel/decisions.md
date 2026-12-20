# Choosing the writer protocol

The [0.5.0 measurements](../parallel.md) use build P. The experiments
here explain the decision. All use disposable copies apart from the
identified controls. Times are elapsed ns per operation on .NET 10
arm64, including cleanup. We use process medians, then the median across
processes. A probe can reject a design or reveal a cost. It cannot
establish correctness.

## Where concurrent writers need to wait

A directory update must serialize with a competing installation of an
equal key. Policy updates must agree about capacity and the identities
of victims. Holding a single monitor for both operations prevented a
loader completing on one key while another writer updated an unrelated
key. Changing only the [order of waiters](../final.md#what-still-serializes)
left this coupling intact.

[ADR 0019](../../../adr/0019-independent-key-writes.md) describes the new
ownership and ordering rules. All stripes compete for one capacity.
Contended writers record the identity already used by the directory.
The backlog is bounded even with an indefinitely slow consumer.

### Handing off a batch

[Development runs](development.jsonl.gz) at 65,536 entries used ten
workers, 262,144 fresh keys and two processes per operation. Each
process discarded four warmups and retained five measurements.

| Trial | Space and ownership | Load | Put |
| --- | --- | ---: | ---: |
| VictimM | 256 slots, incremental release | 287.8 | 210.2 |
| FullN | 2,048 slots, incremental release | 276.2 | 219.7 |
| BoundN | 1,024 slots, hint while another writer helps | 245.7 | 175.4 |
| TurnN | 2,048 slots, release each stripe after replay | 311.5 | 236.7 |
| WideN | Two ranges of 1,024 slots, capture all before replay | 226.6 | 150.0 |

The largest improvement needed a change to when producers can reuse
space. P grants a new range as each stripe is captured. The consumer
keeps its own cursor and clears references as it goes. This preserves
the unprocessed suffix if replay stops before the end. The configured
maximum sets the total storage budget at construction.

Keeping a timer armed while its callback waits for the monitor also
mattered. In a later two-process comparison moving disarm inside the
monitor changed load cost from 238.9 to 213.5 ns (AdaptO to LatchO).
Disabling the timer reached 195.3 ns. It left a short final batch
dependent on other calls. Retrying with another timer cost 201.0 ns
on loads and 161.8 ns on puts, versus 150.3 on puts for LatchO. P
uses the latched callback to keep one outstanding obligation.

### Avoiding an unconditional queue

A single writer with always-buffered changes (EagerP) measured 228.8
ns/load and 180.5 ns/put. Trying policy once per unbuffered stripe
(LocalP) measured 217.3 and 134.9. These are one-process signals.
A single-owner startup (RacesO) also kept uncontended insertion cheap
but would have to coordinate the first conflicting writer with the
old owner. P assigns ownership by key from the first operation.

The `soloP` control ran three processes per image with five warmups
and seven measurements. The predecessor KeysP used 138.7 ns per put
against 126.2 for I. Omitting the victim stripe in a one-writer diagnostic
took 137.2. Removing both the policy and victim acquisitions took 136.5.
A build that forced all these responsibilities back under the structural
monitor took 124.6. None of the bypasses can safely implement concurrent
writes. Removing a lock in isolation did not recover I's performance.

### Full journals on the selected architecture

The [pressure experiments](pressure.jsonl.gz) replayed P alongside
four changes. Two processes per cell, ten workers, capacity 65,536,
four warmups, five measurements. The pure streams have 262,144
additions. The mixed streams have 131,072 additions and seven reads
after each addition. Work and checks match the [main runs](../parallel.md).
These extra P controls stay separate from the qualification tables.

| Change | Load | Put | Load + reads | Put + reads |
| --- | ---: | ---: | ---: | ---: |
| P | 225.65 | 145.02 | 61.28 | 42.36 |
| One next consumer until capacity is granted | 314.83 | 216.03 | 75.12 | 58.13 |
| Retry and yield before waiting | 224.59 | 144.04 | 68.39 | 48.37 |
| Schedule the normal maintenance worker at the help threshold | 294.46 | 176.58 | 79.16 | 52.83 |
| Re-enable inline work whenever a stripe empties | 238.89 | 171.64 | 68.39 | 51.09 |

The first change introduced a second monitor ahead of the policy
monitor. It let other waiting producers resume as soon as the consumer
captured their pending range. This increased contention. Retrying up to
32 times did little for pure writes and cost throughput with reads.
Scheduling displaced producer help and increased full-journal events.
Rechecking for an empty journal on each mutation also lost throughput.
None justified another synchronization protocol.

## Policy quality

There are three distinct checks.

1. The [simulator](simulation.jsonl.gz) compared six capacities, two
   seeds and six inputs. For each of 72 cases the first four policy
   results matched the original, including the two 98-point window
   histories. This checks the generic model.
2. The [controlled replay](replay.jsonl.gz) used the runtime policy
   adapter with an exact identity map, fixed seeds and prescribed
   maintenance. Each pair saw the same input checksum at every interval.
   A full run checked that all queued reads and writes drained and that
   every selected victim was the current identity. This isolates
   admission and sampling from the thread scheduler.
3. [Live traces](../parallel.md#trace-and-policy-checks) include real
   producers, asynchronous maintenance, lossy read transport and actual
   directory occupancy. Their observations can differ across schedules.

At 65,536 entries two seeds ran five intervals of 655,360 requests per
input. Mean hit rates across seeds for ordinary FIFO publication and
inline unit admission were 87.50% and 87.50% on a stream, 90.64% and
90.09% on a cycle, 76.15% and 76.02% on a cycle 12.5% larger than
capacity, and 82.17% and 82.17% through a shift. The largest absolute change among ten
inputs was 0.56 percentage points or less.

At capacity 1,024 three seeds ran 51 intervals of 10,240 requests
starting empty. On the cyclic input, ordinary and unit publication
achieved 77.27% and 77.96%. Draining after every 32 requests
that did not already trigger maintenance eliminated read drops in this
control. Rates moved to 79.37% and
79.29%. Production does not insert those extra drains.
