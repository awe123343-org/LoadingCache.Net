# Detecting a change in weighted demand

A fast reader can train a cache on the old keys faster than it can
replace them. A key that loses at the window boundary never reaches
probation. Counting only promotions from probation misses this case.
The first [integrated reader](renewal-quality.md) counted repeated
challenges for size limits. This test asks when a weighted cache should
use the same evidence.

## Training and replay

Use the [same demand generator](TrainingLengths.cs) as the
[original handover](renewal-quality.md#reproduction). Each key costs
one to four units. The weight budget is 2.5N and the count limit is
2N. Train on a full cache with no expiry during the run. Switch to a
new set of 7N/8 keys for 2N requests, then keep serving those keys for
4N more. The long test applies 8N of pressure before the last 4N.
`recover8` returns to the original N after those 8N requests.
`move8` changes the active keys a second time during that interval.
`two-scans` touches sequential keys in adjacent pairs.
`both` uses fixed TTL, `var-weight` uses a variable duration.

**Miss percentages exclude all training hits.** Average the equal-sized
runs within each row. Each training length has a fresh cache.
`last2MissPct` counts only the last 2N requests. `weightPerRequest`
is the weight actually loaded divided by requests including hits.
`trainDropPct` counts failed read-buffer offers. Other coalescing
can also reduce policy work. These tests verify keys and counts.
Scheduling can still change how many observations reach the policy.

For the [controls](admission-controls.csv) use
`16384 4 4348229 both,var-weight switch,return,broad,uniform 4,5,8,12,16,24,32`
or `8192 4 4859126 both,var-weight small,switch8,recover8,move8,bursty,twice,late-hit,two-scans 5,13,26 long`.
The [input records](admission-controls-inputs.csv) identify both
processes per build and their raw checksums. Add 3,109 within a process
and 731,837 between them. The range in each row spans process means.
Ref and Twin use identical 0.9.2 code. The new controls each change
one rule on Strand, the [integrated build](candidate.md).

| Workload | Ref / Twin | Strand | Queue weight | One credit | At most victim weight | Any positive weight |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Weighted TTL switch | 51.58 / 52.03 | 50.85 | 51.99 | 50.79 | 44.19 | 37.13 |
| Weighted variable switch | 64.79 / 65.79 | 61.17 | 64.99 | 49.50 | 51.83 | 45.07 |
| Weighted variable switch, five passes only | 34.64 / 31.56 | 43.70 | 27.42 | 27.13 | 38.53 | 43.38 |
| Weighted variable switch, 32 passes only | 88.17 / 87.65 | 83.37 | 88.13 | 79.74 | 63.97 | 50.42 |
| Weighted TTL switch8 | 36.07 / 33.54 | 36.18 | 35.39 | 31.05 | 26.12 | 24.14 |
| Weighted variable switch8 | 46.07 / 44.91 | 43.58 | 44.96 | 30.22 | 29.65 | 29.06 |
| Weighted variable recover8 | 47.71 / 47.54 | 47.07 | 46.25 | 39.50 | 36.03 | 34.44 |

`QueueWeightQ` sends weighted renewals back through the read queue.
`LowerCreditQ` credits one hit when the reader combines several.
Fixed TTL has no variable read callback. Differences among those
three controls on fixed TTL illustrate the variation between runs.
`SingleLossQ` counts a repeated challenge only when its positive
weight is at most the victim's. `PositiveLossQ` accepts a loss between
any two positive entries. Both require window reuse and subtract
protected demand. Heavy candidates still follow normal budget checks.

Counting those losses helped the sustained changes. It left the
five-pass regression in place. The number of observations a reader
credits and the decision to displace old keys need separate controls.

## What Caffeine keeps

[Replay results](admission-java.csv) use the .NET request order from
[SwitchQ and BackQ](candidate-training-length.csv) and
[MoveQ](candidate-moves.csv). All 138 process and workload combinations
match on capacity, training length, profile, trace, starting seed and
number of seeds across Ref, Twin, Strand, Caffeine 3.3.1 default and
Caffeine direct. No timing comparisons here. Each number is **overall
miss % / final 2N miss %** after training. These four rows use
weighted variable expiry.

| Training passes and change | Ref | Twin | Strand | Caffeine | Direct |
| --- | ---: | ---: | ---: | ---: | ---: |
| 5, switch | 32.00 / 10.41 | 37.90 / 13.83 | 50.79 / 20.91 | 45.41 / 40.30 | 47.51 / 25.07 |
| 12, switch | 79.42 / 61.44 | 79.21 / 61.33 | 66.62 / 32.27 | 57.68 / 55.14 | 47.05 / 24.96 |
| 16, switch8 | 56.59 / 12.44 | 56.57 / 12.31 | 44.93 / 1.43 | 33.87 / 32.04 | 24.96 / 0.16 |
| 16, recover8 | 56.04 / 13.04 | 55.95 / 12.78 | 54.58 / 25.29 | 35.33 / 33.87 | 51.89 / 79.55 |

The same 8N requests precede the last two outcomes. Caffeine direct
had displaced the entire sampled half of the old working set at the
turn in both cases. With the default executor more of those keys
survived. The weight budget can also lag. At the end of pressure
and before cleanup on weighted variable `switch8` across all three
training lengths, sampled excess averaged 10.08% with a maximum
of 34.25% for default, zero for direct. This is cumulative inserted
weight minus eviction weight above the configured limit, floored
at zero, measured at two boundaries. It does not capture the peak.
All runs reconcile count and weight after cleanup.

To reproduce, apply [training-keys.diff](training-keys.diff) to
[TrainingLengths.cs](TrainingLengths.cs), set `KEYS_OUT` to a fresh
file for each input and use the original arguments. The file stores
the resident permutation and every training, pressure and follow-up key.
Compile [DemandReplay.java](DemandReplay.java) with the same Caffeine
jar and pass that file as its only argument. Repeat with `-Dinline=true`.
The .NET cache also has a count safety limit of 2N. The Java driver
checks final occupancy against this value. No deadline came due in
these short traces. Input hashes and process receipts are in the CSV.

## The admission decision and the earlier hits

Use [fresh seeds and repeated processes](admission-triggers.csv)
with the [input receipts](admission-triggers-inputs.csv). Keep the
window reuse requirement in `BallotQ`. Count a weighted comparison
only when both entries have positive weight and total weight is over
the limit. A count limit on its own should not open protected to
displacement. `SingleMarkQ` also gives a combined renewal one sketch
increment on weighted caches. Strand and BallotQ give it two.
Deadlines and hit counters still see every operation.

| Test | Ref / Twin | Strand | BallotQ | SingleMarkQ |
| --- | ---: | ---: | ---: | ---: |
| Weighted TTL switch | 51.09 / 52.18 | 51.06 | 37.10 | 37.95 |
| Weighted variable switch | 64.20 / 65.18 | 61.28 | 45.06 | 40.02 |
| Weighted variable switch, 5 passes | 32.19 / 32.09 | 45.40 | 45.00 | 26.85 |
| Weighted variable switch, 8 passes | 64.48 / 67.37 | 49.22 | 45.67 | 29.88 |
| Weighted variable broad return, 8 passes | 35.36 / 36.14 | 38.66 | 38.09 | 43.19 |
| Weighted variable broad return, 12 passes | 33.06 / 33.03 | 33.59 | 33.57 | 38.14 |
| Weighted TTL switch8 | 41.71 / 42.30 | 42.64 | 28.46 | 26.44 |
| Weighted TTL recover8 | 41.15 / 42.47 | 41.93 | 32.29 | 31.85 |
| Weighted variable switch8 | 49.38 / 49.05 | 43.36 | 30.71 | 26.48 |
| Weighted variable recover8 | 51.39 / 53.15 | 50.12 | 37.43 | 33.40 |

The eight-pass switch and broad return share every request through
the first 2N of pressure. SingleMarkQ reduced the miss rate by
36.04 percentage points on the switch and increased it by 7.44 points
on the return relative to the midpoint of the controls. This led to
a separate test of which queue should receive the extra credit.

Two other controls replaced the window requirement for weighted losses.
`ThirdLossQ` required frequency above two. `EchoLossQ` kept up to 64
sampled hashes and required a repeated rejection in two distinct
slots. Both left the five-pass weighted variable switch at 46.9–47.3%
against 38.0–44.1% on their controls. The sample table adds storage
and clearing work without a consistent advantage.

The short runs use the first set of traces above. ActiveShortQ uses
5 seeds per process starting at 8,536,462 and 5, 12, 16, 27 passes.
BallotShortQ uses 8 seeds starting at 19,465,842 and all seven lengths.
The long runs add `ghost` and `change-again` to the second set, with
7, 16 and 29 passes. ActiveLongQ uses 4 seeds starting at 8,941,653.
BallotLongQ uses 6 starting at 21,438,495.

## Which observations should count twice?

Two [queue controls](admission-queues.csv) change only the
weighted credit on BallotQ. LateCreditQ gives the second credit
only in protected. ArrivalCreditQ gives it only outside protected.
[Process records](admission-queues-inputs.csv) cover two fresh groups
of seeds per build. RewardsShortQ uses 16,384 keys, 4, 5, 8, 12, 16
and 27 passes, 6 seeds per group from 33,476,311. RewardsLongQ uses
8,192 keys, 7, 16 and 29 passes, 5 seeds from 35,307,171. Both use
weighted variable expiry. Each row reports mean miss percentages.

| Trace | Ref / Twin | Strand | BallotQ | SingleMarkQ | LateCreditQ | ArrivalCreditQ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Switch, 8 passes | 64.10 / 51.93 | 53.77 | 48.01 | 29.29 | 29.82 | 46.51 |
| Broad return, 8 passes | 34.23 / 34.95 | 38.00 | 35.89 | 41.88 | 42.41 | 38.18 |
| Switch8 | 48.20 / 48.50 | 43.40 | 30.58 | 26.58 | 26.66 | 30.65 |
| Move8 | 54.64 / 54.80 | 49.55 | 34.46 | 31.66 | 32.06 | 34.01 |
| Recover8 | 51.49 / 49.41 | 50.42 | 37.59 | 33.86 | 33.76 | 38.26 |

Queue selection reproduces the same trade-off. In particular
LateCreditQ loses nearly eight points on the eight-pass return.
The two identical builds also disagree by over twelve points on the
eight-pass switch. Compare directions across input groups before
choosing a rule.

## What if only part of the previous set returns?

Apply [partial-shift.diff](partial-shift.diff) to
[TrainingLengths.cs](TrainingLengths.cs). Run `var-weight` at
N = 8,192, prepare with 5, 8, 12, 16 or 27 passes, then use 2N
requests on new keys followed by 4N requests on a set of 7N/8
keys. Map a quarter at a time back onto old keys. The request index
and the sum of requested weights match for each of 20 seeds
across every return fraction, training length and engine. The old
and new keys differ by N, preserving the low two bits that determine
weight. [Process results](admission-return-share.csv) include
sequence checksums and the last 2N miss percentage. The first
seed is 57,911,225. Use the same seed increments as above.

| Old share | Ref / Twin | Strand | BallotQ | SingleMarkQ | LateCreditQ | ArrivalCreditQ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 0% | 67.47 / 68.36 | 60.58 | 44.10 | 40.16 | 40.10 | 44.56 |
| 25% | 54.38 / 54.72 | 49.01 | 43.36 | 40.68 | 40.46 | 45.00 |
| 50% | 45.03 / 44.74 | 42.28 | 41.23 | 39.91 | 40.22 | 41.73 |
| 75% | 40.23 / 40.33 | 39.29 | 39.42 | 39.39 | 39.52 | 39.20 |
| 100% | 34.54 / 34.54 | 35.18 | 35.12 | 37.17 | 37.41 | 35.06 |

Retain the repeat credit in all queues. With eight passes and all
keys back, the controls recorded 33.99% and 34.14%, BallotQ 37.00%
and SingleMarkQ 44.50%. The extra cost of the last choice survived
the traffic change. Even across all five lengths, the final 2N
requests at full return missed 11.14% with SingleMarkQ compared
with 6.06% on BallotQ and 4.74% / 3.61% on the controls. Demand
through the first 2N cannot distinguish those futures. Actual
deployment results depend on how often a change lasts.

## Other admission costs

Check the same five arms against [weighted cost](admission-baseline.csv),
[revisits](admission-revisits.csv) and [actual expiration followed by
pressure](admission-pressure.csv). The [70 process records](admission-pressure-inputs.csv)
identify the inputs. Use the [same settings as on Strand](renewal-quality.md#pressure-after-actual-expiry).
The table compares BallotQ with the mean of Ref and Twin. Count
changes greater than 0.5 percentage points in either direction.

| Metric | Cases | Fewer misses or less weight | More | Largest increase, pp |
| --- | ---: | ---: | ---: | ---: |
| Miss rate on weighted traces | 48 | 0 | 4 | 0.92 |
| Reloaded weight on weighted traces | 48 | 1 | 1 | 0.70 |
| Miss rate on revisits | 14 | 3 | 1 | 1.67 |
| Last-window miss rate on revisits | 14 | 5 | 0 | 0.06 |
| Miss rate after expiry | 144 | 14 | 9 | 3.47 |
| Reloaded weight after expiry | 144 | 14 | 8 | 3.47 |

The largest increase followed a reduction of a constant-weight TTL
cache to one quarter of its original limit. The two BallotQ processes
reported 8.67% and 16.30% misses. The controls ranged from 6.63% to
12.15%. This needs more seeds before attributing the gap to the
policy change.
