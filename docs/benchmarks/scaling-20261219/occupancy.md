# Occupancy during the request stream

The [cross-runtime traces](tables.md) check the public bound after a final cleanup. This independent diagnostic samples the number of mappings every 257 requests, before any optional periodic cleanup. Changes to the driver, JIT, scheduling and the extra count operations can affect occupancy. These samples cannot recover the peak of a previous timing run.

Each engine starts empty with unit sizes, a capacity of 1,024 and statistics enabled. There are 524,288 requests per replay. The same [input digests](traces.py), key order and checksums as the timed series are required. Every miss inserts a value. A hit must return that exact object. The cumulative request counters and final capacity are checked. The 2,040 count samples use LoadingCache EstimatedCount, MemoryCache Count and asMap().size() for the Java caches. These observations can race background maintenance.

Each cell combines three fresh processes, six initial replays and five measured replays per process. Hit rate, mean count and percentage above the limit pool all 15 measured replays. The p95 column shows the median of the 15 within-replay count percentiles. The sample maximum and final range include all measured replays. The [raw observations](occupancy.csv.gz) retain replay-level sums, counts and percentiles, including warmups.

Native uses each library’s usual scheduler. Direct runs Caffeine maintenance on the calling thread. Periodic adds a public cleanup every 256 requests. These interventions change scheduling and the opportunity for admission. They provide sensitivity checks only.

| Trace | Engine | Maintenance | Hits % | Mean count | p95 | Sample max | Above limit % | After cleanup |
| --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| uniform | Candidate | native | 24.945 | 1,023.2 | 1024 | 1156 | 0.10 | 1024 |
| uniform | MemoryCache | native | 24.942 | 1,022.0 | 1024 | 1024 | 0.00 | 977–1024 |
| uniform | Caffeine | native | 59.932 | 2,456.8 | 2842 | 3720 | 99.80 | 1024 |
| uniform | Guava | native | 24.936 | 1,023.1 | 1024 | 1024 | 0.00 | 1024 |
| uniform | Caffeine | direct | 24.941 | 1,023.1 | 1024 | 1024 | 0.00 | 1024 |
| uniform | Candidate | periodic | 25.251 | 1,034.2 | 1114 | 1216 | 40.11 | 1024 |
| uniform | Caffeine | periodic | 27.126 | 1,112.6 | 1198 | 1231 | 99.64 | 1024 |
| zipf | Candidate | native | 87.946 | 1,022.4 | 1027 | 1267 | 96.03 | 1024 |
| zipf | MemoryCache | native | 87.042 | 1,019.0 | 1024 | 1024 | 0.00 | 999–1024 |
| zipf | Caffeine | native | 87.841 | 1,064.8 | 1093 | 1953 | 98.87 | 1024 |
| zipf | Guava | native | 84.839 | 1,020.8 | 1024 | 1024 | 0.00 | 1024 |
| zipf | Caffeine | direct | 88.031 | 1,020.8 | 1024 | 1024 | 0.00 | 1024 |
| phase | Candidate | native | 99.805 | 767.2 | 1024 | 1024 | 0.00 | 1024 |
| phase | MemoryCache | native | 99.805 | 767.2 | 1024 | 1024 | 0.00 | 1024 |
| phase | Caffeine | native | 99.805 | 767.2 | 1024 | 1024 | 0.00 | 1024 |
| phase | Guava | native | 99.805 | 760.3 | 1010 | 1010 | 0.00 | 1010 |
| phase | Caffeine | direct | 99.805 | 767.2 | 1024 | 1024 | 0.00 | 1024 |
| hotset-scan | Candidate | native | 74.702 | 1,018.1 | 1024 | 1266 | 4.12 | 1024 |
| hotset-scan | MemoryCache | native | 74.871 | 996.3 | 1024 | 1024 | 0.00 | 1024 |
| hotset-scan | Caffeine | native | 74.596 | 1,791.6 | 2806 | 4870 | 83.66 | 1024 |
| hotset-scan | Guava | native | 68.750 | 1,017.5 | 1024 | 1024 | 0.00 | 1024 |
| hotset-scan | Caffeine | direct | 74.902 | 1,017.5 | 1024 | 1024 | 0.00 | 1024 |
| cycle | Candidate | native | 85.043 | 1,026.6 | 1034 | 1152 | 56.57 | 1024 |
| cycle | MemoryCache | native | 87.390 | 1,018.4 | 1024 | 1024 | 0.00 | 973–1024 |
| cycle | Caffeine | native | 86.706 | 1,060.1 | 1120 | 1152 | 96.22 | 1024 |
| cycle | Guava | native | 0.000 | 1,023.2 | 1024 | 1024 | 0.00 | 1024 |
| cycle | Caffeine | direct | 78.034 | 1,023.2 | 1024 | 1024 | 0.00 | 1024 |

With a uniform request over 4,096 keys, the fraction of keys resident explains much of the hit-rate difference. Native Caffeine spends time with more than 1,024 mappings. Running maintenance inline brings both its observed count and hit rate close to the other caches. LoadingCache can also temporarily exceed its limit. Policy comparisons require the occupancy and backend-call data in addition to elapsed time. The traces do not establish an equal-memory ranking.

## Disjoint replacements

In the preceding campaign the first MemoryCache process with four writers and statistics off terminated at the resident count check in [MemoryCacheProbe](../../../tools/LoadingCache.MemoryCacheProbe/Program.cs). The previous 23 samples in that process had validated. The failed process contributes no timing data. The 19 remaining multi-writer MemoryCache jobs were withdrawn before continuing the LoadingCache pairs. The final campaign preselected 70 processes, comprising all LoadingCache pairs and both single-writer MemoryCache settings.

An independent untimed control uses the same assembly version (11.0.1 on .NET 10.0.16), 512 preloaded keys, disjoint per-worker partitions, changed references, four batches of 32,768 writes per worker, a barrier and a final join. It checks count, the exact missing keys and the final reference for each present key. Each setting uses 48 fresh cache instances in one process. The unbounded variants remove only SizeLimit. The [control log](replacements.jsonl.gz) records every round.

| Workers | Statistics | Size limit | Rounds below 512 | Minimum count | Missing keys total | Unexpected references |
| ---: | --- | ---: | ---: | ---: | ---: | ---: |
| 4 | off | 1024 | 0 | 512 | 0 | 0 |
| 4 | off | none | 0 | 512 | 0 | 0 |
| 4 | on | 1024 | 0 | 512 | 0 | 0 |
| 4 | on | none | 0 | 512 | 0 | 0 |
| 10 | off | 1024 | 0 | 512 | 0 | 0 |
| 10 | off | none | 0 | 512 | 0 | 0 |
| 10 | on | 1024 | 0 | 512 | 0 | 0 |
| 10 | on | none | 0 | 512 | 0 | 0 |

This diagnostic checks whether the workload preserves the required population on this machine. It cannot establish the internal cause of a missing mapping or a general reliability ranking.
