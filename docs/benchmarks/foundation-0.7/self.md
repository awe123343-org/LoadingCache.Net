# Self-regression checks

[Performance gate](../../v1-performance-gates.md) and
[comparison driver](../../../tools/LoadingCache.ScenarioProbe/self_compare.py).
Results use the [frozen assemblies](method.md). Each profile gets
three reverse-paired rounds. Each round compares 0.6.0 and the candidate,
then two identical copies of the candidate, or the reverse order.
A/A estimates same-version variation for this profile. It is not a
confidence interval. Do not pool the collectors, profiles or runtimes.

The resident case takes five 350 ms measurements over 1,024 preboxed
keys. Other cases use five measurements of 786,432 mixed operations,
524,288 puts or 327,680 completed async load cycles. Durations include
cleanup. CPU is process-wide. The paired change is candidate divided by
reference minus one in each round. Positive means slower or more CPU.
The range gives the three-round extremes in percent. A/A is the
largest absolute same-version change. The final column gives median
process allocation in bytes per lookup or cycle, reference → candidate.

## Notification build

The [192 process medians](self-r07g.csv) cover the final library including
the change to the number of statistics counters. No profile repeatedly
exceeded the 10% regression threshold. Elapsed time for resident reads
rose in all four profiles. Size churn took 16–17% less time on .NET 10
and 2–4% more on .NET 8, with about 7 B per put on both.

Two .NET 8 CPU comparisons remain **inconclusive**. One statistics-off
churn pair rose 15.2% and one statistics-on resident pair rose 12.5%.
Both exceeded their largest A/A differences. Neither repeated across
the three pairs. Retain both results and the original threshold.

| .NET | Stats | Profile              |   Wall |          Range |  A/A |    CPU |          Range |  A/A |        B/unit |
| ---: | ----- | -------------------- | -----: | -------------: | ---: | -----: | -------------: | ---: | ------------: |
|    8 | off   | resident             |  +6.4% |   +6.2 to +7.9 | 0.7% |  +7.8% |   +5.4 to +8.1 | 1.5% |     0.0 → 0.0 |
|    8 | off   | mixed                |  +2.9% |   +1.9 to +4.2 | 1.1% |  +2.8% |   +1.7 to +3.7 | 1.1% |   11.3 → 11.3 |
|    8 | off   | size-churn           |  +4.3% |   -0.7 to +5.7 | 1.8% |  +6.8% |  -0.8 to +15.2 | 3.1% |    94.1 → 6.8 |
|    8 | off   | async-completed-miss |  -0.2% |   -1.0 to +0.8 | 2.8% |  +0.7% |   -0.9 to +0.8 | 4.9% | 568.0 → 528.0 |
|    8 | on    | resident             |  +2.9% |   +2.6 to +5.0 | 1.1% |  +5.2% |  +1.3 to +12.5 | 4.5% |     0.0 → 0.0 |
|    8 | on    | mixed                |  +2.3% |   +0.5 to +3.6 | 0.4% |  +2.3% |   +0.3 to +3.7 | 2.5% |   11.3 → 11.3 |
|    8 | on    | size-churn           |  +2.3% |   -0.5 to +2.9 | 3.0% |  -0.1% |   -0.2 to +1.7 | 5.7% |    94.2 → 6.9 |
|    8 | on    | async-completed-miss |  +0.3% |   +0.3 to +1.3 | 1.3% |  -0.7% |   -0.9 to +1.8 | 1.9% | 568.0 → 528.0 |
|   10 | off   | resident             |  +3.7% |   +3.5 to +4.3 | 1.0% |  +4.2% |   +4.0 to +4.6 | 1.7% |     0.0 → 0.0 |
|   10 | off   | mixed                |  +6.0% |   +4.4 to +7.9 | 5.3% |  +6.0% |   +3.5 to +8.0 | 6.4% |   11.3 → 11.3 |
|   10 | off   | size-churn           | -15.9% | -17.0 to -13.5 | 2.7% |  -6.8% |  -14.2 to -6.3 | 5.8% |    94.2 → 6.9 |
|   10 | off   | async-completed-miss |  -2.5% |   -2.8 to -1.5 | 1.2% |  -2.0% |   -2.8 to -0.6 | 2.6% | 568.0 → 528.0 |
|   10 | on    | resident             |  +5.0% |   +2.9 to +5.1 | 1.7% |  +4.8% |   +0.1 to +6.1 | 1.5% |     0.0 → 0.0 |
|   10 | on    | mixed                |  +3.6% |   +3.2 to +3.8 | 2.6% |  +3.6% |   +3.0 to +3.8 | 2.7% |   11.3 → 11.3 |
|   10 | on    | size-churn           | -17.3% | -21.5 to -17.1 | 1.6% | -14.6% | -15.0 to -10.8 | 9.4% |    93.9 → 6.9 |
|   10 | on    | async-completed-miss |  -1.7% |   -2.1 to -1.5 | 2.4% |  -2.5% |   -2.7 to -1.7 | 2.9% | 568.0 → 528.0 |

## Guarded turnover

The [192 process medians](self-r07f.csv) cover all 16 profiles
on .NET 8.0.34 and 10.0.16. No individual pair exceeded a 10%
increase in elapsed time or CPU per operation. Both metrics reached
+8.6% in the .NET 10 mixed profile with statistics off. A/A for
that profile reached 1.8%. The cost of the additional read-side checks
is visible even though it falls within the project budget.

On size churn the allocation reduction held on both runtimes. Elapsed
time improved on .NET 10 and worsened on .NET 8. Resident lookups
allocated zero bytes at the reported precision but took longer in all
four profiles. The earlier inconclusive pairs remain recorded below.

| .NET | Stats | Profile              |   Wall |          Range |  A/A |   CPU |         Range |  A/A |        B/unit |
| ---: | ----- | -------------------- | -----: | -------------: | ---: | ----: | ------------: | ---: | ------------: |
|    8 | off   | resident             |  +6.6% |   +5.7 to +7.6 | 0.8% | +4.7% |  +1.1 to +5.8 | 2.9% |     0.0 → 0.0 |
|    8 | off   | mixed                |  +3.6% |   +2.6 to +5.9 | 0.8% | +4.3% |  +3.5 to +6.0 | 0.8% |   11.3 → 11.3 |
|    8 | off   | size-churn           |  +5.1% |   +1.9 to +5.2 | 2.4% | +7.8% |  +1.5 to +8.0 | 5.6% |    93.5 → 6.9 |
|    8 | off   | async-completed-miss |  +0.5% |   -0.4 to +1.5 | 0.9% | -0.2% |  -0.9 to +0.9 | 0.4% | 568.0 → 528.0 |
|    8 | on    | resident             |  +4.7% |   +4.5 to +5.3 | 0.4% | +4.5% |  +3.0 to +5.6 | 2.3% |     0.0 → 0.0 |
|    8 | on    | mixed                |  +2.6% |   +0.5 to +3.4 | 0.5% | +1.6% |  -2.3 to +3.6 | 0.7% |   11.3 → 11.3 |
|    8 | on    | size-churn           |  +3.9% |   +2.6 to +4.6 | 0.7% | +2.0% |  +1.2 to +6.8 | 2.2% |    93.9 → 6.8 |
|    8 | on    | async-completed-miss |  -0.2% |   -2.0 to +0.0 | 0.6% | -0.5% |  -2.8 to +0.7 | 0.7% | 568.0 → 528.0 |
|   10 | off   | resident             |  +3.9% |   +1.8 to +4.0 | 0.3% | +3.2% |  +0.9 to +4.2 | 0.8% |     0.0 → 0.0 |
|   10 | off   | mixed                |  +6.6% |   +4.1 to +8.6 | 1.8% | +6.6% |  +4.1 to +8.6 | 1.8% |   11.3 → 11.3 |
|   10 | off   | size-churn           | -13.6% | -17.2 to -11.9 | 4.0% | -6.2% | -16.0 to -1.1 | 8.7% |    93.1 → 6.8 |
|   10 | off   | async-completed-miss |  -1.7% |   -5.3 to +0.1 | 1.5% | -1.5% |  -4.2 to -0.2 | 1.2% | 568.0 → 528.0 |
|   10 | on    | resident             |  +4.6% |   +2.4 to +5.0 | 0.2% | +4.4% |  +4.0 to +4.5 | 0.7% |     0.0 → 0.0 |
|   10 | on    | mixed                |  +3.9% |   +2.0 to +4.7 | 0.6% | +3.9% |  +1.5 to +4.7 | 0.6% |   11.3 → 11.3 |
|   10 | on    | size-churn           | -13.7% | -13.9 to -11.8 | 1.9% | -7.2% |  -8.8 to -5.5 | 7.4% |    93.7 → 6.9 |
|   10 | on    | async-completed-miss |  -1.3% |   -3.1 to +0.0 | 0.3% | -0.7% |  -2.0 to -0.3 | 0.8% | 568.0 → 528.0 |

## Protected observations

[All 192 process medians](self-r07d.csv). On this build no profile
repeated a regression above 10% beyond A/A on all three rounds. Two
profiles had individual increases above 10%. On .NET 8, statistics-off
resident CPU reached +11.2%. On .NET 10, statistics-off mixed traffic
reached +10.4% wall and +12.4% CPU. Both profiles are **inconclusive**
at that threshold. The slower resident and mixed results remain relevant
even below the threshold.

| .NET | Stats | Profile              |   Wall |          Range |  A/A |    CPU |         Range |   A/A |        B/unit |
| ---: | ----- | -------------------- | -----: | -------------: | ---: | -----: | ------------: | ----: | ------------: |
|    8 | off   | resident             |  +6.2% |   +6.0 to +8.3 | 0.6% |  +7.6% | +5.0 to +11.2 |  3.0% |     0.0 → 0.0 |
|    8 | off   | mixed                |  +2.4% |   +2.3 to +3.2 | 2.5% |  +1.8% |  +1.6 to +5.5 |  2.7% |   11.3 → 11.3 |
|    8 | off   | size-churn           |  +4.3% |   +3.9 to +5.9 | 0.7% |  +2.4% |  -6.6 to +8.2 |  2.5% |    93.9 → 7.7 |
|    8 | off   | async-completed-miss |  +0.8% |   -0.1 to +6.5 | 2.3% |   0.0% |  -0.5 to +3.0 |  3.2% | 568.0 → 528.0 |
|    8 | on    | resident             |  +5.1% |   +4.3 to +5.2 | 1.1% |  +2.2% |  +1.3 to +7.9 |  2.7% |     0.0 → 0.0 |
|    8 | on    | mixed                |  +4.0% |   +1.6 to +4.4 | 1.9% |  +3.4% |  +1.3 to +4.1 |  1.9% |   11.3 → 11.3 |
|    8 | on    | size-churn           |  +4.1% |   +3.7 to +4.1 | 1.2% |  +0.9% |  -0.6 to +3.4 |  4.9% |    94.0 → 7.6 |
|    8 | on    | async-completed-miss |  +0.1% |   -2.7 to +0.4 | 3.3% |  -0.2% |  -3.1 to +0.4 |  3.2% | 568.0 → 528.0 |
|   10 | off   | resident             |  +3.3% |   +1.3 to +3.7 | 0.4% |  +4.5% |  +2.5 to +5.3 |  0.9% |     0.0 → 0.0 |
|   10 | off   | mixed                |  +5.7% |  +5.4 to +10.4 | 1.3% |  +5.7% | +5.4 to +12.4 |  2.3% |   11.3 → 11.3 |
|   10 | off   | size-churn           | -12.6% |  -12.9 to -6.6 | 2.1% |  -7.5% |  -8.2 to +3.0 | 12.0% |    93.7 → 7.9 |
|   10 | off   | async-completed-miss |  -2.9% |   -3.1 to -1.0 | 0.8% |  -1.2% |  -2.5 to -0.9 |  2.5% | 568.0 → 528.0 |
|   10 | on    | resident             |  +4.4% |   +2.5 to +4.9 | 1.0% |  +4.8% |  +4.7 to +4.9 |  0.4% |     0.0 → 0.0 |
|   10 | on    | mixed                |  +4.3% |   +2.5 to +4.4 | 0.5% |  +4.3% |  +1.9 to +4.4 |  0.6% |   11.3 → 11.3 |
|   10 | on    | size-churn           | -11.3% | -11.8 to -10.3 | 2.1% | -11.7% | -17.0 to -7.0 | 18.7% |    93.6 → 7.7 |
|   10 | on    | async-completed-miss |  -1.8% |   -3.3 to +0.9 | 2.9% |  -2.4% |  -2.9 to -0.7 |  3.5% | 568.0 → 528.0 |

The allocation reduction in size churn is consistent across runtimes.
Wall time increased on .NET 8 and fell on .NET 10. The spread between
identical .NET 10 churn processes was large for CPU, especially with
statistics. A CPU saving of a particular magnitude is unproven.

## Earlier builds

- [Initial](self-initial.csv). A duplicated directory probe coincided with
  a 12–13% wall regression in .NET 10 mixed traffic without statistics.
  The [code size control](diagnostics.md#the-cost-of-a-read-below-capacity)
  led to a single lookup before choosing the read protocol.
- [Second](self-final.csv). The label predates the spare limit and
  protected reads. It includes a noisy .NET 8 size churn CPU result with
  two rounds above 10%. See the [isolation runs](diagnostics.md#cost-on-the-two-consumer-runtimes).
- [Bounded spares](self-bounded.csv). .NET 8 size churn without statistics
  cost 7.3% more wall time. CPU ranged from −1.8% to +14.4% with
  maximum A/A of 13.2%. On .NET 10 resident reads with statistics cost
  8.9% more wall time and 8.6% more process CPU.

Each file refers to a different implementation. Earlier adverse observations
remain part of the evidence. No single comparison certifies a release.

## Reproduction

Build the solution in Release. Set `baseline` and `candidate` to separate
copies of the assemblies. Use a new output file for each build.

```bash
uv run --no-project python tools/LoadingCache.ScenarioProbe/self_compare.py \
    --reference "$baseline" --candidate "$candidate" --output "$out/self.jsonl"
```
