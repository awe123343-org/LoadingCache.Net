# Caffeine count sensitivity

An earlier round produced two clusters for Caffeine. All five Caffeine processes in the final [manual count matrix](tables.md#manual-caches-with-count-observations) were in the slower group, at 7.458–7.467 ns/count. These additional runs check how sensitive the ranking is to the driver. All use the same Caffeine 3.3.1 jar, 4,096 prefilled boxed keys, maximum size 4,096 and statistics off. Both drivers call `estimatedSize()` 64 times per clock check. They accumulate the result, run for at least 320 ms per sample, call `cleanUp()` and validate the sum and resident count. Costs include cleanup.

The general [Kotlin driver](../../../benchmarks/jvm/src/main/kotlin/baseline/ScalingProbe.kt) can run count-only and mixed cases. The dedicated Java method has only the count loop and sample checks. The drivers alternate order between pairs. Every process has seven warmups and five measured samples. The [sample file](jvm-count.csv.gz) includes both.

| Pair | General ns/count | Regular level 4 | Dedicated ns/count | Regular level 4 |
| ---: | ---: | --- | ---: | --- |
| 1 | 7.480 | no | 1.616 | yes |
| 2 | 1.639 | yes | 1.731 | yes |
| 3 | 7.800 | no | 1.748 | yes |
| 4 | 1.636 | yes | 1.734 | yes |
| 5 | 1.637 | yes | 1.687 | yes |
| 6 | 1.638 | yes | 1.671 | yes |

Regular level 4 records a non-OSR level 4 `nmethod` for the outer method in the HotSpot compilation log, enabled with `-XX:+UnlockDiagnosticVMOptions -XX:+LogCompilation`. OSR denotes on-stack replacement. Both slow general runs lacked this ordinary level 4 version. All four faster general runs had it. The logs also contain OSR compilations. A correlation across these six processes cannot isolate a single cause.

This diagnostic changes the driver and enables compilation logging. Its results stay outside the primary matrix. Either the dedicated loop or the faster group of general runs is enough to overturn a count-only win based on the slower median. Use the larger [mixed lookup and count](tables.md) workload for an application that polls counts while serving hits.
