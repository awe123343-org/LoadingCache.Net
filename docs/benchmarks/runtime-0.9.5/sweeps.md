# Can a broad sweep stop training early?

Keep the full [0.9.2 sample](../../adr/0014-cas-read-transport.md).
How quickly the cache accepts a new hot set tells only half the story.
The old set might come back.

SweepE allowed the existing read backoff after one population of
observations once the number of protected demotions reached the number
of residents outside protected. The original time, rate, wake and write
rules still applied. We rejected this version.

On .NET 10 Server GC, one caller reading and alternating 10 and 20 second
deadlines on 65,536 entries took 83.7 ns versus 98.9 and 94.9 ns on two
copies of 0.9.2. Process CPU fell from 297 and 288 to 161 ns per request.
The median number of dropped offers rose from 393,127 and 407,978 to
795,228 in 1,048,576 successful lookups. This is the system-clock
[renewal test](../runtime-0.9.2/README.md#renewing-live-entries) with
process CPU and dropped events counted over the same interval through
cleanup. Take the median of rounds 9–17 and then of three processes.

## Where the extra misses went

The weighted cache below holds one population of N = 65,536 entries
with weights 1–4, a weight budget of 2.5N, a count limit of 2N and a
one-hour TTL. Populate it and read a shuffled permutation 16 times.
Next, make 2N requests to a disjoint set of 7N/8 keys. During the
last 4N requests either keep this set or return to the old keys.
Every miss loads the requested key. Results are percentages of the
last 6N requests, including the 2N transition. Ref and Twin are 0.9.2.

| Final working set | Ref | SweepE | Twin | Change in loaded weight vs mean control |
| --- | ---: | ---: | ---: | ---: |
| Keep new keys (`switch`) | 77.80 | 28.45 | 78.65 | −63.6% |
| Return to ¾ of the old keys (`recover`) | 32.70 | 35.55 | 32.64 | +8.8% |
| Return to all old keys (`broad`) | 33.59 | 42.66 | 33.06 | +28.0% |

For the last row, misses during the return alone rose from 4.13% and
2.45% to 28.88%. Dropping observations weakens the evidence for the
previous set. A permanent switch rewards that choice. A temporary
change in traffic penalizes it. No expiry deadline elapsed here.

We then kept replay active and sampled roughly one in four repeat
observations after the same demotion threshold. First observations
still passed through. On the first two groups of five `broad` seeds,
the two sampling sequences raised the fraction of misses to 41.64%
and 43.15% from 33.06% and 33.02% on the controls. Loaded weight rose
by 26% and 31%. Both sequences improved permanent switches.

## Did expiration leave room for batching?

Another experiment counted up to seven repeated hits in the entry's
existing locality stamp before offering it to the ring again. It
required a previous observation, an actual fixed expiration, resident
weight below the protected segment's maximum and fewer than three
quarters of the allowed entries. It stopped on eviction or renewed
pressure. All three arms had identical hit rates on the single-worker
[weighted TTL replays](../runtime-0.9.2/README.md#changing-working-sets).

| Trace | 0.9.2 ns/op | Batched ns/op | Duplicate 0.9.2 ns/op | Hit rate |
| --- | ---: | ---: | ---: | ---: |
| Zipf | 95.19 | 99.56 | 93.41 | 85.26% |
| Phase | 99.24 | 88.07 | 95.85 | 87.51% |

Each cell uses seven process medians, nine measured rounds per
process after eight warmups. The Zipf median dropped-event count fell
from 346,863 and 339,508 to 128,000 per 1,048,576 requests. Fewer
offers explained much of this change. Since only one trace became
faster, the runtime retains the original observation format.

## Reproduction

Compile [BurstShift.cs](BurstShift.cs) like [Recovery.cs](README.md).
Use a new process per profile and revision with Server GC on .NET 10.
The example shows the weighted TTL runs. For size or variable expiry,
substitute `size` or `var` for `both`.

```sh
dotnet BurstShift.dll 65536 5 372273 both stable,late,move,skew,return,switch,uniform
dotnet BurstShift.dll 65536 5 152509 both broad,rescue,recover
```

Add 501,491 to the starting seed for each of two further runs, rotating
build order. Each row of [working-sets.csv](working-sets.csv) sums five
seeds in one process. Use the same seeds for every build. The program
combines both input generators. The second group adds three cases to
the original seven. The other controls in the CSV change the last
training pass (`late`), train a narrower set (`return`), or replace the
disjoint pressure phase with a one-pass scan (`rescue`). Cache-internal
sketch seeds vary. The figures describe this machine and workload.
