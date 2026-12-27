# Does delaying protected hits help other cache configurations?

[Shared workloads](server-shared.md) · [Probe controls](server-controls.md)

Broader read batching reduced elapsed time in all 27 pairs on the fixed
hot set. With one writer, where neither arm dropped observations, the
benefit was 34–43%. Avoiding per-hit queue traffic mattered even
when the queue had room. Ten writers gained 8–19% while also dropping
fewer observations. On the .NET 10 TTL stream, the fraction of dropped
observations fell from 87.17% to 0.95%. All 54 processes retained a
100% median hit rate. These results use a disposable build. The
candidate retains the original eligibility checks because all 18
ten-writer pairs lost hits when the hot set moved.

## Policy read transport

For a large unweighted cache, a [protected entry](../../../src/LoadingCache/ProtectedReadWindow.cs)
can accumulate up to 63 reads before spilling into the bounded read
buffer. The owner replays these counts into the policy. Eligibility
depends on [cold-start behavior](../../../src/LoadingCache/CacheEngine.cs)
even after the cache is warm. Fixed expiration and weights disable the
optimization. The [recent-key control](server-controls.md#weighted-recent-key-reads)
changed the separate window for new entries.

Build the net8.0 library in Release for the control. For the test,
replace only the `_observeProtected` assignment
in [BeginChanges](../../../src/LoadingCache/WindowTinyLfuEnginePolicy.cs).

```csharp
_observeProtected = _policy.ProtectedMaximum >= ProtectedReadWindow.MinimumProtectedSize;
```

All existing checks on the identity, queue and generation of each
entry remain in place. Use the same source tree for both builds.
The candidate and the two rebuilds each have a distinct digest. Run
the [shared driver](server-shared.md#reproduction)
for three pairs in alternating order. Each writer performs one fresh
operation and seven reads of established keys. Times in the table are
ns/op. The last column divides dropped read observations by the
7,340,032 lookup attempts for each arm. A drop concerns policy feedback.
The lookup can still return the correct value and count as a hit.
See the [54 process medians](server-protected.csv).

| .NET | Workload    | Writers | Unchanged | With protected hits | Change | Drops per lookup, % |
| ---- | ----------- | ------: | --------: | ------------------: | -----: | ------------------: |
| 10   | TTL put     |       1 |    108.64 |               61.66 | -43.2% |         0.00 → 0.00 |
| 10   | TTI put     |       1 |    117.86 |               68.38 | -42.0% |         0.00 → 0.00 |
| 10   | Weight put  |       1 |     93.04 |               56.25 | -39.5% |         0.00 → 0.00 |
| 10   | Weight load |       1 |    102.42 |               67.22 | -34.4% |         0.00 → 0.00 |
| 10   | Weight load |      10 |     35.75 |               33.04 |  -7.6% |       90.21 → 16.54 |
| 10   | TTL load    |      10 |     45.03 |               36.52 | -18.9% |        87.17 → 0.95 |
| 10   | TTI load    |      10 |     46.59 |               39.15 | -16.0% |        85.07 → 0.79 |
| 8    | Weight put  |       1 |    101.90 |               63.04 | -38.1% |         0.00 → 0.00 |
| 8    | Weight load |      10 |     40.86 |               35.59 | -12.9% |       90.45 → 15.45 |

## When the hot keys move

The shared set starts warm and stays fixed. To test admission as
popularity changes, replay the original [switch and promote inputs](traces.csv)
on ten concurrent callers. The two scenarios separate turnover from
a shift away from established keys and back. Measure hit rate here.
The order of requests within each block can change, and every miss
adds a write, so avoid cross-engine timing comparisons.

| Trace   | Policy |   0.7 |   0.8 | Unchanged build | With protected hits | Caffeine | Drops, unchanged → test |
| ------- | ------ | ----: | ----: | --------------: | ------------------: | -------: | ----------------------: |
| switch  | Weight | 35.20 | 35.19 |           34.97 |               34.44 |    42.38 |        167,689 → 72,834 |
| switch  | TTL    | 58.60 | 58.94 |           59.02 |               54.91 |    44.81 |       370,500 → 291,916 |
| switch  | TTI    | 58.62 | 58.98 |           59.02 |               54.92 |    46.03 |       368,142 → 277,841 |
| promote | Weight | 75.97 | 74.70 |           75.38 |               72.78 |    84.34 |       606,287 → 419,018 |
| promote | TTL    | 77.25 | 74.34 |           73.57 |               73.25 |    75.44 |       554,101 → 420,647 |
| promote | TTI    | 74.49 | 73.50 |           73.59 |               73.09 |    73.93 |       552,856 → 408,213 |

All 18 ten-writer pairs lost hits with broader batching. On `switch`,
TTL lost 4.12 percentage points and TTI lost 4.10. The weighted
`promote` trace lost 2.60 points. These are differences between
medians before rounding. Fewer dropped events did not guarantee
better admission. The order and timing of policy updates merit a
separate check before changing eligibility.

The [one-writer control](server-shift-single.csv) uses the same C#
driver with `Workers = 1` and just the two rebuilds. Over 36 processes
the largest difference between medians was 0.25 percentage points,
on weighted `switch`. For TTL and TTI all four median differences were
below 0.14 points. Concurrency changes the trade-off in this replay.

The candidate already trails Caffeine on weighted `switch` and
`promote` by 7.19 and 9.65 percentage points. With TTL and TTI it
leads on `switch`. Keep the existing eligibility rules and evaluate
future changes on both traffic patterns.

## Reproduction

Use the [C# driver](ShiftControl.cs) in a Release net10.0 console
project with implicit usings, the selected library and `DOTNET_gcServer=1`.
Compile the [Java driver](ShiftControl.java) against the Caffeine jar
and use its default executor. Generate the [text inputs](server-method.md#running-the-matrix)
and pass the path to `switch.txt` or `promote.txt` followed by
`weight`, `ttl` or `tti`. For each of the 16 blocks of 65,536 requests, the
ten callers meet at a barrier and take disjoint, contiguous slices.
Assign IDs in order of first occurrence before slicing, matching
the original drivers and checksums. All workers reuse one object per
key. On a miss, insert that key. Concurrent inserts for the same key
can reach the policy as replacements. Validate every value identity,
checksum, final capacity, weight and both hit and miss counters. Weight
is two and the one-hour deadlines never expire.

The [90 ten-writer process summaries](server-shift.csv) contain
medians over seven fresh caches after four warmups. Each table cell
uses three processes. Hit rates are percentages. Drops count read events
per 1,048,576 requests. Use the matched builds to evaluate the
single change. The 0.7, 0.8 and Caffeine columns identify the same
library binaries as the main matrix.

During driver validation, the checksum caught a preliminary JVM run
using the input IDs directly. Both drivers now number keys by first
occurrence. All 90 ten-writer and 36 single-writer processes in the
exports use this mapping and match the original checksums.
