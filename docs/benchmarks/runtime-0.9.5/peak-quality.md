# Preserving live entries and identifying a change of demand

## Synchronized expiration

The [two expiration drivers](expiration.md#charge-the-work-of-preserving-the-next-cohort)
start four cohorts one second apart. Each of 16 one-second advances
expires 16,384 entries as 16,384 new keys arrive. Every live key
would fit at a limit of 65,536. Count a still-valid key missing at
the end as a capacity loss. Returning an expired or incorrect value
fails validation. A capacity loss can be legal.

The [72 processes](peak-cohorts.csv) use six warmups followed by eight
measured rounds each. The times below are medians of three process
medians, wall ns/call including barriers and cleanup, and call tails
in µs. The final column is the mean number of live keys missing at
the end of a round. Each triplet is **0.9.2 / Peak / Caffeine** with
statistics on and .NET 10 Server GC. Fixed TTL and variable deadlines
are both four seconds. Each entry weighs two units.

| Profile | Writers | Elapsed ns | p99.9 µs | p99.99 µs | Missing |
| --- | ---: | ---: | ---: | ---: | ---: |
| TTL load | 1 | 343 / 346 / 263 | 12.8 / 1.7 / 1.4 | 37.7 / 3.4 / 6.8 | 0 / 0 / 2,236 |
| TTL put | 1 | 246 / 268 / 171 | 11.8 / 1.6 / 1.0 | 29.4 / 3.5 / 3.4 | 0 / 0 / 4,562 |
| Variable load | 1 | 400 / 415 / 244 | 16.7 / 1.9 / 1.2 | 22.4 / 3.5 / 4.9 | 0 / 0 / 939 |
| Variable put | 1 | 317 / 308 / 189 | 14.4 / 1.6 / 1.5 | 17.5 / 2.2 / 4.3 | 0 / 0 / 2,372 |
| TTL load | 10 | 283 / 279 / 319 | 212 / 173 / 7 | 3,291 / 3,376 / 2,757 | 2,166 / 0 / 3,695 |
| TTL put | 10 | 248 / 242 / 249 | 157 / 113 / 44 | 3,114 / 3,212 / 2,192 | 1,210 / 0 / 1,618 |
| Variable load | 10 | 313 / 334 / 302 | 338 / 294 / 5 | 3,224 / 4,118 / 2,702 | 25,840 / 0 / 4,047 |
| Variable put | 10 | 259 / 283 / 251 | 304 / 149 / 42 | 2,868 / 3,655 / 2,544 | 32,255 / 0 / 1,258 |

Peak retained all 65,536 live keys at the end of **192 of 192**
measured rounds. In the same experiment 0.9.2 lost a total of
1,475,295 live keys across 93 affected rounds. Caffeine lost 497,434
across 141 affected rounds. The variable ten-writer load on 0.9.2
lost up to 41,409 in a single round. Resident counts alone can mask
this when old entries remain until a later cleanup.

Peak retires expired entries in bounded groups before a capacity
decision. An owner handling many edits can process several groups.
This trades time for resident quality. At one writer, TTL put took
9.2% longer even as p99.9 fell. At ten writers, variable load p99.99
rose 28% and variable put p99.99 rose 27%. Counts over 1 ms rose from
3,310 to 3,552 and from 3,012 to 3,297 respectively, each out of
6,291,456 measured operations. See [expiration budgets](expiration.md#charge-the-work-of-preserving-the-next-cohort)
for the change that preserves those entries and its limits under
contention. The zero-loss result only applies to these traces.

### Secondary checks

Use the same clock steps, concurrency, sample counts and aggregation
on [.NET 8 Server](peak-waves-net8.csv) and [.NET 10 Workstation](peak-waves-workstation.csv).
Each pair is **0.9.2 → Peak**. All 96 retained rounds on each runtime
also ended with all 65,536 live keys on Peak.

| Runtime | Profile | Writers | ns/call | p99.9 µs | p99.99 µs |
| --- | --- | ---: | ---: | ---: | ---: |
| 8 Server | TTL load | 1 | 410 → 404 | 15.2 → 1.8 | 38.1 → 4.2 |
| 8 Server | Variable load | 1 | 536 → 498 | 24.2 → 2.6 | 30.1 → 8.0 |
| 8 Server | TTL load | 10 | 340 → 364 | 276 → 656 | 3,661 → 4,144 |
| 8 Server | Variable put | 10 | 289 → 335 | 351 → 286 | 3,122 → 4,417 |
| 10 Workstation | TTL load | 1 | 588 → 598 | 12.5 → 2.2 | 34.6 → 12.0 |
| 10 Workstation | Variable load | 1 | 672 → 687 | 15.9 → 2.4 | 25.8 → 9.5 |
| 10 Workstation | TTL load | 10 | 603 → 623 | 393 → 533 | 9,076 → 9,824 |
| 10 Workstation | Variable put | 10 | 464 → 505 | 310 → 329 | 6,784 → 8,809 |

The ten-writer TTL p99.9 regression on .NET 8 spans the three
processes. Every 0.9.2 process was below 430 µs and every Peak
process above 529 µs. Neither single-writer improvements nor the
.NET 10 Server result predict this tail.

## Admission with repeated and changing keys

The [weighted comparisons](peak-quality.csv) span 48 cells. The
[input records](peak-score-inputs.csv) cover the two 0.9.2 processes
Ref and Twin and the selected build. Across the two repetitions each
cell uses 56 inputs at 1,024, 36 at 8,192 or 28 at 32,768 entries.
Compare percentages within each cell to the midpoint of the controls,
then give each cell equal weight. Across the 1,920 inputs per build,
the mean cell change is +0.046 percentage points of misses and +0.006
points of requested weight loaded. The largest whole-trace miss increase
is 0.75 points on a looping scan with a wide weight distribution at
1,024. The cyclic trace at 8,192 increases final-window misses from
8.59 / 8.46% to 9.67%.

The [separate 16,384-entry revisit test](peak-revisit.csv) measures
24 inputs per cell. Weighted switching improves from 55.01 / 51.78%
misses to 44.50%. On variable expiry a moving set goes from
58.67 / 58.60% to 48.07%. A full variable switch regresses from
53.13 / 52.67% to 55.98% overall even though its final window
improves from 16.61 / 18.68% to 14.40%. The overall miss rate and
the cost at the end of a transition answer different questions.

In a [separate 576-input TTL shrink check](peak-cut-retest.csv),
one uniform-weight workload falls from 3.36 / 3.00% misses to 0.24%.
The [reader handover test](read-learning.md#integrated-results-on-peak)
shows the cost of protecting a group on just one pass.

## Expiration followed by demand

[ExpirationPressure](renewal-quality.md#pressure-after-actual-expiry)
checks expiry at the boundary and then stops the clock for the next
workload. Use 8,192 entries, four weight profiles and twelve demand
patterns per clock. Run 16 seeds in two processes per cell, 2,304
inputs per build. See the [measurements](peak-pressure.csv) and
[process receipts](peak-pressure-inputs.csv). A positive change means
Peak missed more than the midpoint of two independent 0.9.2 runs.
Changes are in percentage points.

| Clock | Median miss change | Largest increase | Largest control spread | Median change in requested weight reloaded |
| --- | ---: | ---: | ---: | ---: |
| Variable | −0.009 | +0.561 | 1.214 | −0.017 |
| Fixed write | −0.029 | +0.831 | 3.259 | −0.022 |
| Fixed access | −0.018 | +0.725 | 2.512 | −0.053 |

Of 144 cells, 27 improved and four regressed by more than half a
point. The largest miss increase was on size-bounded fixed write
expiry when the old set was abandoned, from 24.37 / 24.22% to
25.13%. The largest control spread is across the whole clock group.
It cannot bound noise on any specific trace.

## Switching and coming back

[TrainingLengths](TrainingLengths.cs) first establishes a resident
set. [The three .NET runs](peak-moves.csv) match the previously
captured [Caffeine input groups](admission-java.csv) on all 138
combinations of trace, configuration, seeds, process and pass counts.
The comparison reuses [the Java replay](admission-signals.md#what-caffeine-keeps),
including its occupancy caveat. No deadlines expire in this test.
`both` means weighted TTL, `var-weight` weighted variable expiry and
`var` size with variable expiry. Switch uses 16,384 residents,
Move 8,192 and Back 65,536. These groups use different numbers of
[training passes](renewal-quality.md#the-number-of-training-passes-matters).
The [longer traces](renewal-quality.md#two-moves-and-a-return-to-old-keys)
change which keys return.

Each cell shows **overall miss % / final 2N miss %** after training,
with equal weight per training length. Ref and Twin are 0.9.2.
Direct runs Caffeine maintenance on the caller.

| Test group, profile and trace | Ref | Twin | Peak | Caffeine | Direct |
| --- | ---: | ---: | ---: | ---: | ---: |
| Switch both switch | 57.39 / 38.99 | 57.01 / 38.74 | 40.24 / 12.24 | 53.31 / 50.03 | 47.03 / 24.66 |
| Switch both return | 34.85 / 18.55 | 34.85 / 18.09 | 34.53 / 17.78 | 25.11 / 5.03 | 30.39 / 7.64 |
| Switch var-weight switch | 70.07 / 53.42 | 70.34 / 53.61 | 48.98 / 14.68 | 57.50 / 54.37 | 47.02 / 24.63 |
| Switch var-weight return | 35.17 / 18.78 | 34.64 / 17.70 | 34.05 / 16.23 | 23.33 / 2.91 | 30.39 / 7.64 |
| Move both small | 22.16 / 1.47 | 21.34 / 1.14 | 13.85 / 0.02 | 19.90 / 12.38 | 8.23 / 0.00 |
| Move both move8 | 43.71 / 21.20 | 44.44 / 21.14 | 32.47 / 8.70 | 42.63 / 38.94 | 51.85 / 16.42 |
| Move both recover8 | 42.49 / 14.74 | 42.11 / 14.36 | 33.04 / 21.02 | 36.21 / 33.03 | 51.97 / 79.39 |
| Move both switch8 | 41.00 / 12.19 | 40.46 / 12.01 | 27.49 / 11.41 | 35.77 / 33.20 | 25.11 / 0.19 |
| Move var-weight small | 29.13 / 0.23 | 29.57 / 0.22 | 15.56 / 0.00 | 18.29 / 11.66 | 8.23 / 0.00 |
| Move var-weight move8 | 53.68 / 24.48 | 56.06 / 25.48 | 34.49 / 10.50 | 38.83 / 34.26 | 51.86 / 16.47 |
| Move var-weight recover8 | 51.06 / 15.79 | 52.65 / 16.45 | 37.73 / 26.51 | 33.67 / 29.96 | 51.95 / 79.33 |
| Move var-weight switch8 | 48.56 / 10.35 | 49.18 / 9.96 | 30.68 / 12.23 | 32.36 / 29.65 | 25.07 / 0.17 |
| Back var switch | 58.39 / 32.99 | 57.14 / 30.80 | 52.24 / 17.17 | 57.96 / 51.18 | 79.43 / 59.44 |
| Back var return | 31.72 / 5.58 | 31.26 / 5.05 | 32.70 / 5.77 | 31.96 / 6.50 | 26.18 / 0.02 |

Peak reduced the whole-trace miss rate in 36 of 46 cells split by
training length. A full switch after **five** weighted variable
passes still went from 35.46 / 36.46% to 45.83%, even though the
mean across lengths improved by 21 points. On `recover8` after
16 weighted variable passes, final misses rose from 12.64 / 12.90%
to 26.83%. The new working set displaced old keys which the caller
then wanted back. Short training and returns are real risks.
The [alternative credit rules](admission-signals.md#which-observations-should-count-twice)
show why giving up old keys sooner also has a cost.

## Would earlier journal release or grouped retirement help?

The ten-writer deadline wave charges the worker that holds the policy
lock for finding due entries, retiring them and admitting new keys.
We tested two structural changes in isolated builds. The reference
here is Peak. All controls keep the key and entry checks on retirement.

- Slice4 and Slice12 cap each stripe's captured prefix at four or
  twelve records when the helper owns the policy lock. The expiration
  allowance per active stripe during assistance uses the same cap.
  A shorter prefix lets the helper return room sooner. Ordinary
  drains, small rings and listener delivery keep the original path.
- Gather collects due references while visiting fixed TTL blocks or a
  wheel slice. It partitions those references by stripe, tries the key
  lock once per group and revalidates each entry under its monitor.
  A busy stripe defers the group. This control adds scratch arrays
  and changes visit order. It covers disjoint fresh keys with no
  callbacks into the cache. We did not qualify it for general use.

Each row uses three processes per arm and seven measured rounds
after five warmups. [Server GC 10](peak-queue-net10.csv) and
[Server GC 8](peak-queue-net8.csv) ran the same 16 clock steps.
Cells give **Peak / Slice4 / Slice12 / Gather**. Lost is the largest
number of missing live keys in any measured round.

| .NET | Profile | Elapsed ns | CPU ns | p99.9 µs | p99.99 µs | Lost |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| 10 | TTL load | 281 / 287 / 279 / 293 | 660 / 660 / 652 / 675 | 202 / 191 / 162 / 218 | 3,452 / 3,539 / 3,463 / 3,621 | 0 / 0 / 0 / 0 |
| 10 | Variable put | 295 / 299 / 291 / 296 | 595 / 596 / 588 / 595 | 163 / 280 / 163 / 178 | 3,739 / 3,837 / 3,686 / 3,829 | 0 / 1 / 0 / 0 |
| 8 | TTL load | 310 / 371 / 325 / 347 | 715 / 841 / 728 / 814 | 277 / 295 / 277 / 385 | 3,787 / 4,439 / 3,931 / 4,298 | 0 / 16 / 0 / 0 |
| 8 | Variable put | 376 / 370 / 345 / 338 | 738 / 785 / 693 / 674 | 581 / 433 / 469 / 265 | 4,755 / 4,517 / 4,551 / 4,424 | 0 / 0 / 0 / 0 |

Slice4 lost live entries. Slice12 lowered the .NET 10 TTL p99.9,
but p99.99 and p99.999 went up. Gather helped .NET 8 variable put
and cost time on TTL load on both runtimes. None were integrated.

### Checking the .NET 8 variance

Peak TTL load p99.9 varied from 656 µs in the secondary check to
277 µs above. A [balanced comparison](peak-waves-net8-controls.csv)
used all six orders of Ref, Twin and Peak and rotated workload order.
Ref and Twin both run 0.9.2. Each of the 36 processes retained eight
of 14 rounds. Triplets are in that order. The last column sums
calls over 1 ms out of 12,582,912 calls per build and workload.

| Workload | ns/call | p99.9 µs | p99.99 µs | p99.999 µs | Over 1 ms |
| --- | ---: | ---: | ---: | ---: | ---: |
| TTL load | 326 / 346 / 378 | 290 / 305 / 714 | 3,690 / 3,631 / 4,486 | 4,876 / 5,112 / 5,524 | 6,525 / 6,670 / 9,059 |
| Variable put | 301 / 293 / 323 | 395 / 361 / 238 | 3,161 / 3,149 / 4,282 | 4,256 / 4,149 / 5,477 | 7,807 / 7,187 / 7,526 |

For TTL load the Peak p99.9 exceeded the control midpoint in four
of six blocks. For **both** workloads its p99.99 exceeded that
midpoint in all six blocks. The median paired increase was 23% on
TTL load and 36% on variable put. The controls lost live entries in
46 of 48 TTL rounds and every variable round. Peak lost none in either
workload. Protecting the live set at a synchronized deadline has a
measurable tail cost even with the same reads, arrivals and CPU count.

## Who does the deadline work?

The [32 diagnostic processes](peak-wave-costs.csv) instrument the same
ten-writer cohort test in both engines. Run four alternating pairs on
each runtime. Discard six warmups and use eight measured rounds.
Snapshot counters after filling and after cleanup, outside measurement.
All four final count queries must agree. Check the accepted change count
against the replay count and recompute every round's eviction balance.

Within the policy lock, time `AdvanceExpirationForChangesLocked`,
then journal replay through the policy's end of batch, then victim
retirement. Charge all three to the number of additions, including
those that ran inline. Elapsed also includes capture, releasing
journal space, gaps between batches, thread coordination and cleanup.
These medians of process medians are diagnostic. The timers change
scheduling. Compare across columns within this table. Use the
uninstrumented runs above for performance.

| .NET | Workload | Elapsed ns | Expiration ns | Admission ns | Capacity retirement ns | Expired per round |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| 10 | TTL load | 289 / 311 | 149 / 168 | 96 / 98 | 5.0 / 0.4 | 245,109 / 262,144 |
| 10 | Variable put | 263 / 339 | 88 / 193 | 112 / 107 | 28.9 / 0.4 | 133,216 / 262,144 |
| 8 | TTL load | 326 / 351 | 159 / 186 | 111 / 110 | 5.4 / 0.3 | 245,589 / 262,144 |
| 8 | Variable put | 299 / 375 | 96 / 217 | 129 / 119 | 35.2 / 0.3 | 121,888 / 262,144 |

The balances change substantially. For example, on .NET 10 the
variable cache had about 129,096 capacity evictions per round on
0.9.2 and zero on Peak. An expired mapping needs a clock and identity
check and removal from policy. A capacity victim has already left
policy and can share a key-lock acquisition with other victims.
Cheaper capacity retirement does not repay the new expiration time.

Wrap each `TryEnterForCapacity` attempt with a timestamp, outside the
key lock. Count attempts exceeding 1 ms and separately count calls
over 1 ms. A call can make multiple attempts, so these are event
counts, not a partition of the calls. Wait times from different
workers can overlap. Each pair below is **0.9.2 / Peak** per round.

| .NET | Workload | Batches over 250 µs | Capacity waits over 1 ms | Calls over 1 ms |
| --- | --- | ---: | ---: | ---: |
| 10 | TTL load | 7 / 75 | 120 / 163 | 124 / 167 |
| 10 | Variable put | 10 / 97 | 118 / 154 | 129 / 162 |
| 8 | TTL load | 16 / 95 | 126 / 170 | 131 / 176 |
| 8 | Variable put | 14 / 137 | 133 / 162 | 141 / 176 |

Long waits happen much more often than a single batch running for
a millisecond. The latter has a median count of zero in all eight
cells. A deadline cohort puts more work on the owner and a full
journal can leave other writers waiting across several passes.
The [earlier wake-up controls](expiration.md#when-capacity-becomes-available)
show the cost of making blocked producers active too early.

### Collapse the expiration bookkeeping?

We tested a narrower removal on the selected build in isolation.
For a ready, attached entry without a flight, notification or
value owner, the batch owner already holds the key and entry locks.
Keep the deadline claim, duration recheck and exact-identity splice.
Skip the redundant membership check and the second timer unlink,
and sum expired removals once per buffered pass. All other cases
retain the original route. This experimental path is `BillDue`.

[Four pairs per cell](peak-batch-expiry.csv) alternate order.
Each process keeps eight rounds following six warmups. Changes
below are medians of **paired percentage differences**, with a
positive change indicating more time or more slow calls. The
last column compares the total counts over all eight rounds of
each paired process. All 256 measured rounds retained the expected
65,536 live keys.

| .NET | Workload | Elapsed | CPU | p99.9 | p99.99 | p99.999 | Calls over 1 ms |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 10 | TTL load | −0.8% | +2.8% | +1.2% | −3.3% | −1.8% | −0.1% |
| 10 | Variable put | −1.8% | −0.4% | −9.7% | −3.0% | −0.9% | +1.7% |
| 8 | TTL load | −5.2% | −0.2% | −24.6% | −7.2% | −3.7% | −0.3% |
| 8 | Variable put | −7.7% | −3.3% | −20.2% | −9.7% | −4.5% | −8.0% |

[Another 32 processes](peak-batch-costs.csv) charged the stages
inside the policy gate. On .NET 8 with variable expiry, the median
expiration time fell from 209 to 178 ns/op. That was also the only
case where all four uninstrumented pairs reduced CPU, elapsed time
and p99.999. On .NET 10 this stage changed from 162 to 160 ns/op
for variable put and from 153 to 140 for TTL load. Median waits for
capacity longer than 1 ms changed from 139 to 143 and 145 to 144
per round respectively.

We kept Peak's shared removal protocol. The primary runtime still
has the long stalls, and the shorter path duplicates ownership and
counter handling across two retirement implementations.
