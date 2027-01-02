# How much policy work can a renewing reader combine?

[The ownership experiments](architecture.md#giving-an-uncontended-reader-policy-ownership)
made one reader responsible for most of its own feedback. A ring can
drop a different subset of a sweep on every pass. A faster reader
can train every key with the same frequency. That can leave a very
different eviction policy when writes resume. We counted misses after
the switch and tested a return to old keys as well.

## When old keys rarely lose a comparison

At capacity, a sweep can cause the adaptive window to shrink to one
slot. An incoming key then has very little time to receive a second
hit in that window. Repeated misses raise its sketch count, but the
old set can repeatedly beat it. Those failed comparisons never become
probation promotions. This makes a change in demand hard to see by
counting promotions alone.

We tried counting a challenge when a unit-weight candidate has a
frequency above one and fails to beat the victim. A sketch collision
can produce this too. Require current window reuse, a substantial
protected population and little evidence of demand for the old set.
Spend at most one eviction interval on replacing protected entries
before re-evaluating. The weight-sensitive comparisons remain separate.

The [policy trials](admission-signals.csv) used .NET 10 Server GC.
PineBegin and TwinPine load the same binary and use the queue. Tidal
requires one population of net challenges. A hit in the window or
protected cancels four challenges. Channel halves the threshold and
accepts a positive promotion balance in place of a window hit at one
slot. It loses too many hot entries when demand returns.

| Miss percentage including the switch | PineBegin | Repeat | Tidal | Channel |
| --- | ---: | ---: | ---: | ---: |
| AfterCrest, switch for 2N and come back | 35.22 | 35.36 | 35.46 | 44.65 |
| AfterCrest, keep the replacement set | 68.60 | 71.25 | 66.34 | 46.24 |
| AfterScan, keep a set of N/2 | 17.09 | 15.54 | 18.92 | 13.22 |
| AfterScan, keep a set of 7N/8 | 37.37 | 38.49 | 30.14 | 21.73 |
| AfterScan, alternate every N requests | 37.91 | 37.66 | 38.52 | 39.98 |

The first two workloads share the same prefix for each seed. A
cache cannot tell whether the next request will lead back to the
original set. Ignoring the first adaptation altogether (BeforeUse,
Focus) also hurt short returns. Relaxing the window reuse requirement
alone (Shore) increased misses on two passes over 4N keys from
65.21% to 67.72% in WindowEvidence. Ferry treated a one-slot window
as sufficient evidence for probation turnover without a challenge
counter. Its miss rate on this trace reached 70.07%.

The AdmissionW and ReversalW controls distinguish hits on protected
keys from hits within the window. Wick only charges hits on protected
keys. Torch charges one challenge for a window hit and four for a
protected hit. Ignoring window hits entirely rewards a scan that
requests each key twice.

## Deadline edits can skip every turn

Using the low two bits of the deadline revision spreads a sweep
across calls. Three explicit duration edits between reads can also
make a key miss its assigned turn indefinitely. The caller still
sees a correct deadline. The lost recency is visible in a snapshot.
`InterveningDeadlineEditsCannotHideAllRenewalsOfOneKey` reproduced
this with 128 reads both below capacity and at capacity. Count
actual observations to bound the delay. If another sampler already
selected this hit, skip the second selection.

[Renewal measurements](renewal-sampling.csv) use the system clock
at 65,536 entries with 1,048,576 requests per round. Report median
elapsed and process CPU ns/op across three process medians after
eight warmups and nine measured rounds. Every variant checks live
entries and early expirations.

| Strategy | Read + alternate duration | Put + renew |
| --- | ---: | ---: |
| PineBegin, queue | 100.63 / 300.01 | 104.93 / 315.28 |
| Tidal, deadline revision | 76.77 / 80.16 | 88.53 / 91.16 |
| KeyPace, also cap deferral at three hits | 77.21 / 79.13 | 87.02 / 90.32 |
| PerEntry, count hits alone | 72.36 / 73.84 | 84.85 / 86.06 |
| PaidFour, count hits and credit all | 70.72 / 73.94 | 88.25 / 92.02 |

A cap uses three positive values of the existing observation stamp.
Zero means unseen and the locality epochs start at four. Recent and
protected observations use negative values and a different protocol.
A conflicting writer or a full ring can still lose an observation.
No stamp grants permission to change a value, deadline or owner.

## Selection

The [holdouts](renewal-holdouts.csv) combine the two decisions.
CounterWatch uses PerEntry with the Torch challenge weights. KeyWatch
also uses the revision. CounterFull credits every deferred hit.
All three limit deferral and replay a hit already selected by the
headroom sampler without sampling it again. Tests cover both an edited
deadline through the public policy and the first selected observation
under the policy gate.

| Miss percentage | PineBegin | Repeat | KeyWatch | CounterWatch | CounterFull |
| --- | ---: | ---: | ---: | ---: | ---: |
| AdmissionBack, switch then return | 36.91 | 36.69 | 36.30 | 36.66 | 36.55 |
| AdmissionBack, switch and stay | 65.81 | 66.83 | 54.65 | 56.56 | 50.11 |
| AdmissionBack, uniform | 12.57 | 12.57 | 12.58 | 12.72 | 14.14 |
| AdmissionWatch, keep N/2 | 15.44 | 16.20 | 16.09 | 16.28 | 15.40 |
| AdmissionWatch, keep 7N/8 | 35.55 | 38.43 | 28.65 | 27.92 | 25.12 |
| AdmissionWatch, two moves | 45.30 | 45.09 | 41.35 | 40.00 | 42.29 |
| AdmissionWatch, alternate after N requests | 36.79 | 37.07 | 39.27 | 38.54 | 40.16 |
| AdmissionWatch, two scans | 32.33 | 32.32 | 31.96 | 31.91 | 31.74 |

Keep CounterWatch. It removes the policy dependency on a hard deadline
revision and improves sustained switches. Charging every hit cost
1.57 percentage points on the uniform trace. Giving a single repeat
credit still loses hits on alternating bursts and on a second change
of demand (55.87% against 54.02% and 53.99%). These are real costs of
learning different frequencies. A reduction in dropped offers alone
does not establish better admission.

## Reproduction

Run [TrainingLengths](TrainingLengths.cs) in a separate Release
net10.0 console project, with implicit usings, nullable enabled
and a reference to the library. Enable Server GC. For example,
`16384 4 324753 var broad,switch,return,uniform 5,11,14,20,26,32`
reproduces the AfterCrest input for process zero.
`32768 3 187120 var small,large,move8,bursty,switch8,change-again,two-scans,rare 3,11,15,21,31 long`
reproduces AfterScan. The last argument changes the pressure phase
from 2N to 8N. The final phase always has 4N requests. The initial
passes are hits and are excluded from both numerator and denominator.

Each row combines all listed training lengths for one trace in one
process. Add 3,109 per seed to the recorded first seed. The second
process starts 731,837 higher. Use a fresh cache for each length,
trace and seed. The library independently seeds its policy. Timing
also affects which read events reach maintenance. The controls
measure that variation. The combined driver preserves the early
short and long probe sequences. Raw hashes identify the original
outputs with their original driver builds.

## Returning after training on the integrated candidate

Use [ReturnAfterTraining](ReturnAfterTraining.cs) with
`16384 12 var,weight scan,switch,local,narrow,wide,moving,return`.
Use the same project settings as above. The [process records](candidate-after-training.csv)
are from the original 0.9.2 probe, reproduced here with formatting.
Each of two processes per build ran the same twelve seeds. Ref and
Twin are separate 0.9.2 runs. Each test verifies all 16N training
hits, observed misses, values, final backlog and maintenance status.
The table shows **miss percentages** for the next 6N requests,
then for the final 2N alone. The training hits never enter the
denominator.

| Expiry or weight, trace | Ref | Twin | Strand |
| --- | ---: | ---: | ---: |
| Variable, moving | 57.94 / 71.95 | 58.39 / 72.38 | 47.45 / 47.02 |
| Variable, return | 23.05 / 4.85 | 22.32 / 3.87 | 17.47 / 0.37 |
| Variable, switch | 53.90 / 20.46 | 57.02 / 24.91 | 55.98 / 14.40 |
| Weighted, moving | 27.91 / 24.90 | 27.79 / 24.88 | 27.77 / 24.89 |
| Weighted, switch | 56.49 / 35.05 | 45.62 / 23.23 | 44.31 / 22.73 |

On the moving variable set, Strand initially missed **more** requests
(29.38% for the first N versus 26.70% and 28.05%). Later adaptation
more than recovered those misses. The switch trace showed wide
variation even between two runs of the same binary. A claim of
consistent improvement on every switch would be unwarranted.

## Public weighted traces on Strand

Repeat the [0.9.2 inputs](../runtime-0.9.2/method.md) with
[PublicShift](../reuse-0.9.1/PublicShift.cs) in `cost` mode. The
[process results](candidate-admission.csv) report mean percentages
across seeds. `missPct` includes the cold fill. `loadedPct` measures
loaded weight divided by requested weight. `use` and `peak` are
fractions of the weight budget during the trace. All traces checked
loaded minus evicted weight against the final resident weight and
finished within budget.

QualityQ covers 48 combinations of weight distribution, trace and
capacity (1,024, 8,192 and 32,768). Two processes per build used
the same 28, 18 and 14 seeds respectively. The median change from
the mean of Ref and Twin was +0.014 percentage points for misses
and +0.015 points for loaded weight. The largest increase in both
metrics occurred on mixed `twoPass` at 8,192.

QualityHold keeps that capacity and all 16 traces and distributions.
The six processes per build use 18 different seeds each, starting
at 966,019 and advancing by 1,427 for each of 108 seeds. Combined,
the two experiments checked 10,944 trace executions. Each cell below
gives **miss % / loaded weight %**.

| Trace and seeds | Ref | Twin | Strand |
| --- | ---: | ---: | ---: |
| Mixed twoPass, original | 25.72 / 27.67 | 25.70 / 27.62 | 26.46 / 28.46 |
| Mixed twoPass, new | 25.80 / 27.78 | 25.61 / 27.56 | 25.82 / 27.81 |
| Wide loopScan, original | 39.65 / 42.98 | 39.90 / 43.06 | 40.23 / 43.11 |
| Wide loopScan, new | 39.90 / 42.87 | 39.82 / 42.98 | 40.22 / 43.08 |

The 0.747-point increase in mixed twoPass shrank to 0.116 points,
inside the 0.185-point separation between identical binaries.
Wide loopScan still costs 0.360 points against the two controls
on the new inputs. The two runs agree on the direction. Aggregate
miss rates hide the cost of replacing a frequently reused set.

## Short switches and sustained pressure

The [integrated traces](candidate-switches.csv) use
[TrainingLengths](TrainingLengths.cs) as above. Ref and Twin are
0.9.2. Every trained access must hit, and each run verifies values,
request counts, final capacity and maintenance. All percentages
below combine the **pressure and final phases**, excluding training.
Only the unit-weight policy accumulates a history of lost comparisons.
A sufficiently popular new set can then compete with protected
entries, but only when the window also showed reuse. A protected hit
pays down this history faster than a window hit.

| Batch | N | Training passes | Pressure | Seeds per process | First seed |
| --- | ---: | --- | ---: | ---: | ---: |
| TrainQ | 65,536 | 3, 7, 11, 16, 19, 24, 31 | 2N | 3 | 601834 |
| SteadyQ | 32,768 | 4, 9, 14, 20, 30 | 8N | 4 | 879231 |
| OtherQ | 16,384 | 5, 12, 16, 27 | 2N | 3 | 634178 |
| ChurnQ | 8,192 | 7, 16, 29 | 8N | 3 | 224198 |

Each build ran twice per batch. Each process used the same seeds as
its counterparts. Weighted cases use weights 1 to 4 with a budget
of 2.5N and a separate 2N count limit.

| Unit weight, variable expiry | Ref | Twin | Strand |
| --- | ---: | ---: | ---: |
| TrainQ, switch to 7N/8 and stay | 65.94 | 65.87 | 51.95 |
| TrainQ, return to the original 3N/4 | 30.95 | 30.89 | 31.97 |
| TrainQ, uniform | 12.57 | 12.55 | 12.71 |
| SteadyQ, switch to 7N/8 and stay | 37.89 | 36.19 | 26.08 |
| SteadyQ, return to the original N | 50.66 | 50.49 | 44.58 |
| SteadyQ, switch to N/2 | 15.71 | 15.34 | 16.12 |
| SteadyQ, switch to 2N | 79.37 | 77.69 | 70.35 |
| SteadyQ, two moves | 45.25 | 45.57 | 41.45 |

Returning after a short absence can cost more misses. The
`return` and `recover8` traces also differ in which original keys
are popular. The two rows cannot isolate the effect of time alone.

### The number of training passes matters

We repeated the two short pressure traces on new seeds and split
the [results by training length](candidate-training-length.csv).
BackQ uses the TrainQ capacity with 3, 16 and 19 passes, starting
at seed 2,605,120. SwitchQ uses the OtherQ capacity and lengths
with weighted TTL (`both`) and weighted variable (`var-weight`),
starting at 2,509,109. Each build ran in three processes with
six and eight seeds per process, respectively. Use the increments
above. Columns give **miss % over 6N / miss % in the last 2N**.
The longer read training runs are excluded from both.

| Profile, trace, training passes | Ref | Twin | Strand |
| --- | ---: | ---: | ---: |
| Variable, return, 3 | 35.11 / 4.74 | 34.12 / 4.41 | 35.65 / 9.19 |
| Variable, return, 16 | 29.26 / 4.82 | 30.75 / 6.35 | 32.31 / 4.34 |
| Variable, switch, 19 | 73.86 / 52.06 | 75.04 / 53.17 | 55.63 / 16.46 |
| Weighted TTL, switch, 12 | 41.95 / 20.53 | 34.61 / 13.34 | 49.04 / 27.31 |
| Weighted TTL, switch, 16 | 73.25 / 53.68 | 69.25 / 49.18 | 67.75 / 48.36 |
| Weighted variable, switch, 5 | 32.00 / 10.41 | 37.90 / 13.83 | 50.79 / 20.91 |
| Weighted variable, switch, 12 | 79.42 / 61.44 | 79.21 / 61.33 | 66.62 / 32.27 |

Across all four training lengths, weighted variable switches cost
69.27 / 70.65 / 69.29%. This near tie hides **15.84 points more**
misses after five passes and **12.70 points fewer** after twelve,
relative to the mean of both controls. With five passes the policy
transport dropped 30–38% of training hits on the two controls and
less than 0.3% on Strand. Buffered drops alone cannot count the
frequency evidence stored for a resident.

The weighted TTL switch also lost ground after 12 passes in both
OtherQ and SwitchQ. It does not use the variable renewal shortcut.
The first question for either case is how strongly the old set is
protected at the boundary.

## Pressure after actual expiry

[ExpirationPressure.cs](ExpirationPressure.cs) checks expiration first,
then stops the clock so subsequent misses measure residency. The
[results](candidate-pressure.csv) combine three clocks, four weight
profiles and twelve traces at N = 8,192. The size profile charges a
single slot. The others cap both entry count and total weight and
include constant, skewed (0 to 34) and mixed (0 to 8) charges.
Each engine runs two processes per clock with eight seeds each.
Every process checked the expiration count, values and final bounds.
All three arms requested the same weight on each trace.

For example, run the probe on .NET 10 with Server GC and arguments
`8192 8 82388 unit,skew,size,mixed broad,short,scan,rotate,drain,spaced,return,grow,abandon,shrink,coldscan,coldbroad var`.
Repeat with seed 599617 and clocks `ttl` and `tti`. Seeds within a
process increase by 757. Rates divide misses or reloaded weight by
requests or requested weight after training. Each cell compares the
mean of its two processes with the midpoint of Ref and Twin.

| Clock | Cells | Median change in miss percentage points | Largest increase | Largest Ref/Twin spread |
| --- | ---: | ---: | ---: | ---: |
| Variable | 48 | −0.054 | +0.386 | 6.145 |
| Fixed write | 48 | −0.001 | +2.365 | 7.414 |
| Fixed access | 48 | −0.008 | +0.946 | 5.145 |

In four of 144 cells the miss rate increased by over half a point.
Only the constant-weight TTL shrink exceeded one point. Cutting the
budget to a quarter gave 6.25% and 13.59% misses on identical binaries
and 12.29% on Strand. There is too much variation here to attribute
that increase to the implementation. Among the 132 other cells
without a resize, the largest increase was on TTI with skewed
weights and a broad hot set (22.19 / 22.72 / 23.40%). These results
do not rule out the larger transfer losses at specific training
lengths above.

## Two moves and a return to old keys

[MoveQ](candidate-moves.csv) repeats the four ChurnQ traces below
at N = 8,192, with 30 independent seeds for each training length
and build. Use `8192 10 3747587 both,var-weight small,move8,recover8,switch8 7,16,29 long`.
Increment the first seed by 731,837 for each of three processes.
Each pass reads the same random permutation of all N residents.
ChurnQ, with the original seeds, stays in the file for comparison.
MoveQ weights all three training lengths equally. The table gives
**miss % over 12N requests / miss % over just the final 2N**.

| Demand | Ref | Twin | Strand |
| --- | ---: | ---: | ---: |
| Weighted TTL, new set of N/2 | 20.07 / 1.01 | 22.34 / 1.80 | 21.19 / 2.36 |
| Weighted TTL, two moves | 43.98 / 21.56 | 43.68 / 20.95 | 43.52 / 20.69 |
| Weighted TTL, stay on the new set | 39.86 / 11.55 | 41.56 / 11.80 | 40.63 / 12.07 |
| Weighted TTL, return to the old set | 41.84 / 14.65 | 42.90 / 14.88 | 42.33 / 14.29 |
| Weighted variable, new set of N/2 | 29.22 / 0.26 | 29.50 / 0.25 | 25.52 / 0.06 |
| Weighted variable, two moves | 56.03 / 25.71 | 55.41 / 25.49 | 50.01 / 19.10 |
| Weighted variable, stay on the new set | 48.89 / 9.93 | 49.75 / 9.72 | 43.49 / 5.73 |
| Weighted variable, return to the old set | 51.91 / 16.20 | 52.16 / 16.24 | 50.31 / 21.91 |

For weighted variable expiry, 16 training passes expose the cost
of turning back. During the first 8N requests to the new set the
three miss rates were 74.11 / 73.92 / 64.37%. Quiet lookups at
the boundary still found 38.45 / 37.42 / 7.54% of the sampled old
keys. During the following 4N requests to the original set, misses
rose to 19.89 / 20.00 / 35.02%. Even the last 2N cost 13.04 /
12.78 / 25.29%. Had the workload stayed on the new set, the last
2N would instead have cost 12.44 / 12.31 / 1.43% on the paired
switch trace. The earlier arrivals alone do not tell the policy
which of these two futures to expect.
