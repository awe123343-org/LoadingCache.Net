# JMH write batches

The [Caffeine benchmark](../../../benchmarks/jvm/src/main/kotlin/baseline/CaffeineWriteDrainBenchmark.kt)
uses JMH 1.37 with a single coordinator and one, four or ten persistent
worker threads. Each worker performs 4,096 writes. Capacity is 1,024,
statistics are disabled and the value mode is `changed`. Every invocation
includes the worker barriers and cleanup passes to establish stable
occupancy. Each iteration starts from an empty cache. The fixture
validates the capacity limit again at teardown.

On JDK 25 each worker configuration uses five forks with five 400 ms
warmups and five 400 ms measurements per fork. The [JMH export](jmh.json.gz)
omits the local path to the Java executable. The first two time columns
use the mean across the 25 iterations. Each iteration reports the mean
time per whole batch. The final column uses the median of the five fork
medians as in [the control table](controls.md#jmh-write-batches).
The [.NET harness](tables.md#writes-with-drain) has different worker
coordination, drain checks, iteration sizes and JIT behaviour. These
numbers are useful for scale, with no paired speedup assigned across
the two drivers.

```sh
benchmarks/jvm/build/install/jvm-benchmarks/bin/jvm-benchmarks caffeine-write \
  baseline.CaffeineWriteDrainBenchmark.putBatchAndQuiesce \
  -p workers=1,4,10 -p writesPerWorker=4096 -p capacity=1024 \
  -p statistics=off -p valueMode=changed -wi 5 -w 400ms -i 5 -r 400ms \
  -f 5 -rf json -rff writes.json
```

| Workers | Writes per batch | Mean ns/batch | Mean ns/write | Median ns/write |
| ---: | ---: | ---: | ---: | ---: |
| 1 | 4,096 | 403,506 | 98.51 | 98.10 |
| 4 | 16,384 | 2,202,234 | 134.41 | 125.15 |
| 10 | 40,960 | 7,414,557 | 181.02 | 182.58 |
