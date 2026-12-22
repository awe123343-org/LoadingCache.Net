# 0.6.0 compared with Caffeine

Measured on 21 and 22 December 2026 on one Intel i7-13700, pinned to its
performance cores, Ubuntu 24.04. .NET 10.0.16 against Caffeine 3.3.1 on
JDK 25.0.5. The CPU governor was `powersave`. Lower is better throughout.
These are microbenchmarks on one machine and do not qualify a service.
Layout alone moves the hit numbers by about 10%.

**Caffeine is still faster at most single-writer insertion.** The gap is
smaller than in 0.5.0. Hits, removal listeners, explicit refresh and bulk loads
are faster here.

## Fresh keys in a full cache

Nanoseconds per operation. "7 reads" adds seven recent lookups per new key.

| Workload                       |  0.5.0 |  0.6.0 | Caffeine |
| ------------------------------ | -----: | -----: | -------: |
| Load, 1 thread | 336 | 316 | 154–160 |
| Load, 10 threads | 326 | 262 | 194–276 |
| Put, 1 thread | 198 | 206 | 144–150 |
| Put, 10 threads | 280 | 192–215 | 197–256 |
| Load with 7 reads, 1 thread    |     83 |     83 |       58 |
| Load with 7 reads, 10 threads  |     73 |     55 |       27 |
| Put with 7 reads, 1 thread     |     57 |     54 |       35 |
| Put with 7 reads, 10 threads   |     47 |     38 |       24 |

A load allocates 239 bytes, down from 271, and a put 127, down from 159.
Garbage collection accounts for roughly 40–70 ns of a single-writer
insertion. The JVM's compressed references give it smaller objects.

The load rows and the synchronous miss include the cost of detecting recursion
across threads. TTL, TTI, mixed per-entry expiry and TTL cleanup include the
timer change. Other rows predate the final fixes. Spot checks of
weighted insertion, per-entry expiry and ten-writer puts matched them.

The [design note](../../adr/0020-latest-state-policy.md#remaining-bottleneck)
explains the limit with ten writers. [Work left for 0.7.0](next.md) lists the
gaps, the rejected experiments and the questions still open.

## Garbage collection

The other tables use the .NET default for console programs, Workstation
collection. The JVM ran G1 with a heap of about 2 GB and rarely collected.
Changing only the .NET collector settings gives, in nanoseconds per operation:

| Workload                      | Workstation | Server  | 256 MB gen0 | Caffeine |
| ----------------------------- | ----------: | ------: | ----------: | -------: |
| Load, 1 thread                |         317 |     265 |         256 |  149–156 |
| Load, 10 threads              |         255 |     186 |         164 |  176–252 |
| Put, 1 thread                 |         213 |     170 |         155 |  141–149 |
| Put, 10 threads               |         191 |     160 |         141 |  191–283 |
| Load with 7 reads, 10 threads |          54 |      33 |          35 |    24–27 |
| Put with 7 reads, 10 threads  |          36 |      28 |           – |       24 |

Collection pauses took 21–41% of the Workstation runs. With 256 MB there
were almost none inside the timed part, except 12% for the seven-read load. That defers the work rather than removing it. G1 stayed within
about 20% when its young generation was cut to 32 MB, so the difference is the
cost of each collection as well as the number. A library cannot choose the
collector. Measure your service with the settings it will run with.

### Independent runs on an Apple M1 Pro

These were run by a reviewer, not with the setup above. Both cover sustained
mixed work with ten workers. Their raw output is not in this repository.

| Run | Workstation | Server | Caffeine | Ratio to Caffeine |
| --- | ---: | ---: | ---: | --- |
| First | – | – | – | 2.82 |
| With collector settings | 86.4 | 36.8 | 26.5 | 3.26, or 1.39 with Server |

Both machines show the same thing. The collector setting explains most of this
gap, and Caffeine still leads after it is changed.

## Features, one writer

Nanoseconds per cycle of each `ScenarioProbe` scenario, the lower of two
processes. All three engines ran the same number of cycles: 100,000 for
per-entry expiry, cleanup, refresh and bulk loads, and 1,000,000 for the rest.

| Scenario | 0.5.0 | 0.6.0 | Caffeine |
| --- | ---: | ---: | ---: |
| Weighted insertion | 577 | 245 | 125 |
| Weight replacement | 908 | 256 | 162 |
| Fixed TTL | 1073 | 393 | 189 |
| Fixed TTI | 1464 | 428 | 334 |
| Per-entry expiry, mixed | 1864 | 608 | 395 |
| Per-entry expiry, writes | 698 | 346 | 241 |
| TTL cleanup | 9205 | 4887 | 5247 |
| Removal listener | 363 | 171 | 265 |
| Eviction listener | 374 | 210 | 86 |
| Explicit refresh | 1803 | 1780 | 2631 |
| Automatic refresh | 2579 | 2524 | 1402 |
| Synchronous miss | 282 | 301 | 260 |
| Completed asynchronous miss | 391 | 393 | 419 |
| Synchronous bulk load | 2027 | 1961 | 5629 |
| Asynchronous bulk load | 2102 | 2047 | 8568 |
| Mixed | 35 | 32 | 80 |
| Size-bounded churn | 123 | 148 | 90 |

Every scenario runs on a manual clock. In 0.5.0 a custom clock kept a cache on
the shared writer, which was cheaper for one thread that only inserts. That is
why size-bounded churn is slower. In the default-clock stream driver, a single
writer filling a 1,024-entry cache varied from 174 to 255 ns between runs,
against 319 in 0.5.0 and 141 for Caffeine. Automatic refresh mostly measures
how long the .NET thread pool takes to wake a worker. Changes under 5% are
within noise.

### After a longer warm-up

The table above times samples 6 to 10 of a process. Caffeine is still getting
faster then, so the table understates some gaps. Medians of samples 21 to 40,
for each of two processes:

| Scenario | 0.6.0 | Caffeine |
| --- | ---: | ---: |
| Eviction listener | 205, 204 | 73, 71 |
| Size-bounded churn | 149, 151 | 74, 75 |
| Weighted insertion | 243, 232 | 121, 233 |
| Fixed TTL | 400, 393 | 236, 232 |

0.6.0 settles after the first sample, so just-in-time compilation does not
explain the gap. Other programs were running. The second weighted Caffeine
process slowed down half way for that or another reason. [All 640 samples](warmup.csv).

## Features, several writers

Nanoseconds per operation with some of the features that left the shared writer.
There is no matching Caffeine driver for this table.

| Feature          | Writers | 0.5.0 | 0.6.0 |
| ---------------- | ------: | ----: | ----: |
| Weight           |       1 |   508 |   220 |
| Weight           |      10 |   490 |   338 |
| TTL              |       1 |   495 |   267 |
| TTL              |      10 |  1316 |   347 |
| TTI              |       1 |   520 |   267 |
| TTI              |      10 |   593 |   468 |
| Removal listener |       1 |   533 |   308 |
| Removal listener |      10 |   427 |   297 |

## Hits

| Workload                        | 0.5.0 | 0.6.0 | Caffeine |
| ------------------------------- | ----: | ----: | -------: |
| One key, 1 thread               |  10.9 |  10.9 |     15.1 |
| 1,024 keys, 1 thread            |  11.2 |  11.2 |     18.7 |
| 1,024 keys, 10 threads          |  1.41 |  1.38 |     2.92 |
| 10 threads with statistics      |  2.49 |  2.24 |     1.84 |
| TTL, 1 thread                   |  34.3 |  34.8 |     44.5 |
| TTL and TTI, 10 threads         |  3.99 |  3.94 |     3.64 |

## Traces

One thread, capacity 1,024, with statistics. .NET numbers are medians of 40
passes per process. The Caffeine column comes from an earlier run of the same
traces with five passes, and its default executor lets it exceed capacity
while it runs.

| Trace        | 0.5.0 | 0.6.0 | Caffeine |
| ------------ | ----: | ----: | -------: |
| Zipf         |    84 |    76 |    41–49 |
| Hot set scan |   118 |   109 |       43 |
| Cycle        |    87 |    67 |       36 |
| Phase        |    37 |    36 |       33 |

Trace timings vary by up to 25% between processes. Hit rates match 0.5.0.

## Reproduce

Build the probes in Release and run each configuration in its own process.
Pin both engines to the same cores.

```sh
dotnet build LoadingCache.slnx -c Release
dotnet tools/LoadingCache.HitProbe/bin/Release/net10.0/LoadingCache.HitProbe.dll \
  --key-mode preboxed --capacity 1024 --residents 1024 --pattern cycle \
  --workers 10 --statistics off --warmups 5 --runs 5 --duration-ms 300 --output hit.json
```

See the [scenario](../../../tools/LoadingCache.ScenarioProbe),
[scaling](../../../tools/LoadingCache.ScalingProbe/README.md) and
[trace](../../../tools/LoadingCache.MemoryCacheProbe) probes and the
[JVM drivers](../../../benchmarks/jvm/README.md).
