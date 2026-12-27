# Workstation GC regression check

[Primary Server GC results](README.md) · [Full matrix](server-matrix.csv)

This first pass used Workstation GC as the default and repeated seven
ten-writer cases on Server GC. Use the full Server GC matrix to assess
service workloads. The measurements below remain useful for consumers
running on Workstation GC.

[86e62d4](https://github.com/awe123343-org/LoadingCache.Net/commit/86e62d43d4bf787ff2fa107f723c2d2a2525e4c6)
keeps hot-key counts across write batches, changes the directory layout
and reuses fixed-expiry entries with their timers. See [ADR 0022](../../adr/0022-directory-and-read-replay.md)
for the ownership rules. The reference is the published 0.7.0 package.

The biggest improvements came with ten writers sharing hot data and
with fixed deadlines under Workstation GC. Ten writers inserting new
keys finished ahead of Caffeine on this host. A single writer loading
new keys still took about twice as long. On Server GC, TTL puts and puts
followed by recent reads both took about 6% longer than on 0.7.

The tables compare .NET 10 Workstation GC with Caffeine 3.3.1 using its
default executor. The last column shows separate .NET Server GC runs
where available. Values are medians of independent process medians.
Negative changes mean lower elapsed time. See the [method](method.md),
[process records](processes.csv),
[regression checks](checks.md) and [local verification](qualification.md).

## Mixed traffic at 65,536 entries

One addition and seven lookups count as eight operations. All times
are ns/op through cleanup. Each .NET cell uses five processes, each
Caffeine cell three. The shared stream reads from the same 8,192 hot
keys. The recent stream looks back at most 32 keys per writer.

| Workload        | Writers |   0.7 |   0.8 | Change | Caffeine | .NET B/unit, 0.7 → 0.8 | Server, 0.7 → 0.8 |
| --------------- | ------: | ----: | ----: | -----: | -------: | ---------------------: | ----------------: |
| Load + 7 shared |      10 | 48.02 | 38.80 | -19.2% |    26.75 |           10.69 → 9.10 |     38.65 → 28.87 |
| Put + 7 shared  |      10 | 37.89 | 23.42 | -38.2% |    21.87 |            1.70 → 0.08 |     31.05 → 22.90 |
| Load + 7 shared |       1 | 59.23 | 52.11 | -12.0% |    55.57 |           10.66 → 9.02 |                   |
| Put + 7 shared  |       1 | 44.91 | 37.65 | -16.2% |    40.81 |            1.63 → 0.02 |                   |
| Load + 7 shared |       2 | 48.08 | 35.28 | -26.6% |    33.05 |           10.42 → 9.05 |                   |
| Put + 7 shared  |       2 | 35.78 | 23.88 | -33.2% |    23.52 |            1.45 → 0.05 |                   |
| Load + 7 recent |      10 | 47.01 | 39.19 | -16.6% |    23.68 |           11.17 → 9.93 |     25.44 → 22.16 |
| Put + 7 recent  |      10 | 23.58 | 25.29 |  +7.2% |    18.54 |            2.11 → 0.86 |     17.81 → 18.89 |
| Load + 7 recent |       1 | 54.65 | 53.86 |  -1.4% |    40.92 |            9.20 → 9.04 |                   |
| Put + 7 recent  |       1 | 36.54 | 36.57 |  +0.1% |    30.52 |            0.20 → 0.04 |                   |

All shared lookups hit. On ten writers, the Workstation put ranges
overlap at 20.96–25.02 ns/op for the candidate and 21.85–22.30 for
Caffeine. Shared loads still cost 38.80 against 26.75. Switching GC
changed the gap substantially. For recent loads the Workstation pause
counter alone was 11.6 ns/op, down from 14.5.

The [observation audit](coverage.csv) counted 319,950,685 hits applied
and 3,010,723 dropped across 88 rounds including warmups. All 322,961,408
hits were accounted for. Combining counts took 13,397,121 policy
updates. In measured rounds with ten writers, 98.1% of shared load hits
and 98.3% of shared put hits reached live policy nodes. The earlier
[0.7 control](locality.csv) retained only 12–20% after buffer drops even when workers
overlapped on fewer keys.

### Recent-key trade-off

The ten-writer put medians rose 7.2% on Workstation and 6.1% on
Server. Paired time changes ranged from −9.3% to +22.0% on Workstation
and +0.1% to +10.6% on Server. Keep these costs visible. A separate
[instrumented run](pressure.csv) measured lower process CPU and fewer
full journals, with different wall times.

| GC          | CPU ns/op, 0.7 → 0.8 | Full encounters per 1,048,576 puts | Wall ns/op, 0.7 → 0.8 |
| ----------- | -------------------: | ---------------------------------: | --------------------: |
| Workstation |        71.05 → 59.25 |                          536 → 316 |         24.81 → 23.41 |
| Server      |        60.56 → 51.67 |                          439 → 174 |         17.17 → 17.02 |

In the same control, reducing the candidate from 64 to 16 owners cost
73.47 ns of Workstation CPU per operation at 23.31 ns elapsed. Limiting
protected slots to inline writes cost 59.09 ns CPU at 23.76 ns elapsed.
Neither result justifies reversing the change.

[EventPipe](contention.csv) showed that cumulative monitor wait across
workers fell from 20.37 to 13.63 seconds for shared Server loads and
only from 14.61 to 14.32 for recent Workstation puts. Waiting for a
full journal to drain still accounts for most of the time blocked.

## Capacity churn at 65,536 entries

Three processes per cell, ns per addition. Each run settles one eviction
per addition. The listener receives every eviction. TTL and TTI are
one hour, so this measures the cost of maintaining deadlines during
capacity eviction.

| Workload       | Writers |    0.7 |    0.8 | Change | Caffeine | .NET B/unit, 0.7 → 0.8 | Server, 0.7 → 0.8 |
| -------------- | ------: | -----: | -----: | -----: | -------: | ---------------------: | ----------------: |
| Load           |       1 | 245.75 | 244.51 |  -0.5% |   119.54 |          86.39 → 72.10 |                   |
| Put            |       1 | 132.88 | 124.10 |  -6.6% |   109.41 |           14.43 → 0.10 |                   |
| Load           |      10 | 197.00 | 165.68 | -15.9% |   130.65 |          87.07 → 72.74 |   129.38 → 118.22 |
| Put            |      10 | 105.47 |  91.40 | -13.3% |   114.82 |           14.75 → 1.32 |     87.73 → 89.90 |
| Put + TTL      |       1 | 256.32 | 172.17 | -32.8% |   111.31 |          269.72 → 0.26 |                   |
| Put + TTI      |       1 | 257.50 | 172.88 | -32.9% |   116.53 |          269.86 → 0.26 |                   |
| Put + TTL      |      10 | 202.90 | 142.43 | -29.8% |   124.16 |          268.94 → 5.29 |   132.85 → 141.13 |
| Put + TTI      |      10 | 207.80 | 140.96 | -32.2% |   130.35 |          268.66 → 5.44 |                   |
| Put + listener |       1 | 168.92 | 157.49 |  -6.8% |   108.42 |           14.34 → 0.10 |                   |
| Put + listener |      10 | 127.02 |  99.01 | -22.0% |   112.12 |           14.83 → 1.90 |                   |
| Put + weight   |       1 | 145.68 | 141.79 |  -2.7% |   116.96 |           15.09 → 0.11 |                   |
| Put + weight   |      10 | 127.98 | 103.63 | -19.0% |   125.03 |           16.82 → 1.74 |                   |
| Load + TTL     |       1 | 369.88 | 311.06 | -15.9% |   140.23 |         341.85 → 72.27 |                   |
| Load + TTL     |      10 | 281.29 | 219.43 | -22.0% |   162.80 |         342.14 → 73.94 |                   |

Workstation GC pauses on ten-writer TTL puts fell from 67.7 to 7.6
ns/put. The directory no longer allocates collision links, and eligible
timed victims can now return both the entry and its timer to the same
stripe. [Reusing either alone](../foundation-0.7/diagnostics.md#timer-storage-at-capacity)
left significant allocation.

Server GC keeps fresh identities. Its ten-writer TTL put took 138.3–141.8
ns against 130.0–135.9 on 0.7. Allocation fell from 269.22 to 256.02 B/put.
Server puts without deadlines also rose 2.5% in this campaign. In a
[separate CPU control](server.csv), the candidate encountered a full
journal 510 times per TTL sample against 235 on 0.7. Keeping only 16
owners brought elapsed time from 138.44 down to 132.59 ns/put but
raised process CPU from 325.60 to 348.97 ns/put. The wider setting
keeps better concurrency on shared reads at the cost of less space
per journal.

[Shorter TTL load streams](checks.md#working-set-and-capacity) also
changed the comparison. The 1,048,576-addition improvement does not
generalize to every run length. With disjoint keys, a
[long-lived cache](checks.md#keeping-the-cache-versus-keeping-the-keys)
improved 17% when keys were created on demand. Rebuilding the cache
each round while retaining every key cost 18% more time.

A fresh load still flows the key across tasks to detect recursive waits.
The single-writer Workstation run allocates about 72 B/load and spends
about 37 ns/load in pauses. A single-writer put needs 0.10 B/put in the
same stream. Comparing these two timings includes loader invocation,
timekeeping, reservation, publication and recursion protection.

## Feature cycles at 1,024 entries

Three processes per cell, ns per complete cycle. The churn cases use
repeated keys. Expiry cycles write one key and read at three controlled
times. The last read misses. Bulk cycles clear and load 16 keys.

| Workload             |     0.7 |     0.8 | Change | Caffeine | .NET B/unit, 0.7 → 0.8 |
| -------------------- | ------: | ------: | -----: | -------: | ---------------------: |
| size-churn           |  124.54 |  123.68 |  -0.7% |    75.77 |            6.58 → 0.45 |
| eviction-listener    |  146.49 |  145.28 |  -0.8% |    72.29 |            6.57 → 0.45 |
| weight-churn         |  170.83 |  173.10 |  +1.3% |   104.50 |            8.72 → 0.29 |
| ttl                  |  275.31 |  276.54 |  +0.4% |   145.95 |        256.00 → 256.00 |
| tti                  |  317.41 |  313.17 |  -1.3% |   174.03 |        256.00 → 256.00 |
| variable             |  516.45 |  501.43 |  -2.9% |   244.86 |        256.01 → 256.01 |
| refresh-auto         | 3749.23 | 3807.04 |  +1.5% |  7902.77 |        807.91 → 815.98 |
| bulk-sync            | 1868.06 | 1922.64 |  +2.9% |  3094.08 |      4936.03 → 4911.97 |
| bulk-async           | 1922.44 | 1991.34 |  +3.6% |  5366.06 |      5087.99 → 5064.01 |
| async-completed-miss |  317.12 |  323.42 |  +2.0% |   285.33 |        528.08 → 536.04 |

Per million puts, the listener saw 758,022 callbacks on 0.7,
757,834 on the candidate and 730,858 on Caffeine. The smaller churn
cases save allocation but show little throughput change. These TTL
and TTI cycles expire entries after a read, so they bypass the spare
list used for untouched capacity victims.

The two bulk workloads regressed 2.9% and 3.6% against 0.7 despite
saving 24 bytes per batch. Completed async misses and automatic refresh
allocate about eight additional bytes per cycle. A shared flight now
has room for a resident task during refresh. This keeps the common
entry compact while preserving task identity across refresh and bulk
publication.
