# Repeated fills with fixed expiration

These [raw samples](refill.jsonl.gz) measure repeated use of the same cache
for 65,536 integer keys. Each process runs 32 warmup cycles and nine
measured cycles. Each cycle inserts all keys in ascending order, drains,
checks every value, clears, drains and confirms that every key is absent.
The fill and clear intervals include their respective drains. Quiet
lookups, bucket inspection and allocation snapshots are outside the
intervals. The drains check count, weight, backlog, faults and flights.
Each configured expiration duration is one hour.

The units are ns per inserted key and process-wide bytes per key.
Total cost is computed within each cycle before taking medians. Brackets
give the range of the five process medians. The reference and candidate
alternate order between rounds. See the [protocol](methodology.md)
for the host and build hashes and the [additional results](additional.md)
for the untimed cache and a different test with forced collections.

| .NET | Expiry | Stats | Build | Fill | Clear | Total | Bytes |
| ---: | --- | --- | --- | ---: | ---: | ---: | ---: |
| 8 | TTL | off | Reference | 923.06 [891.09–926.99] | 121.19 [119.13–122.05] | 1077.12 [1041.47–1097.21] | 592.17 [592.17–592.17] |
| 8 | TTL | off | Candidate | 568.98 [564.08–597.45] | 73.30 [72.29–74.09] | 653.44 [636.62–669.84] | 424.09 [424.08–424.09] |
| 8 | TTL+TTI | on | Reference | 923.67 [903.95–955.80] | 121.17 [114.88–124.78] | 1079.66 [1072.77–1097.01] | 592.17 [592.17–592.17] |
| 8 | TTL+TTI | on | Candidate | 566.20 [553.00–722.39] | 75.84 [75.23–77.75] | 643.50 [638.44–809.38] | 424.09 [424.09–424.09] |
| 10 | TTL | off | Reference | 694.66 [677.74–749.55] | 169.23 [105.77–233.08] | 922.17 [852.52–944.05] | 560.17 [560.16–560.23] |
| 10 | TTL | off | Candidate | 476.92 [467.21–483.50] | 50.39 [49.73–50.71] | 532.49 [525.78–577.20] | 424.09 [424.09–424.09] |
| 10 | TTL+TTI | on | Reference | 718.44 [696.71–764.54] | 141.78 [96.42–231.58] | 897.76 [856.25–970.21] | 560.19 [560.17–560.24] |
| 10 | TTL+TTI | on | Candidate | 493.57 [480.78–496.82] | 52.79 [52.63–53.56] | 549.91 [537.90–551.45] | 424.09 [424.09–424.09] |

## Sensitivity to warmup

An earlier build, SHA-256
`e8c4a70d0c0170739d4c6fed5c535f283e329ecc65e864959fe6122dce8fc220`,
had a short-run regression on .NET 8. In a separate 1,024-key study
with statistics on and no expiration, three processes per build with
768 warmups and 128 measurements gave 456 ns for the reference and
600 ns for that build. On .NET 10 the results were 411 and 269 ns.
With both deadlines the .NET 8 medians were 526 and 626 ns with wide
overlap, while .NET 10 measured 500 and 343 ns.

A separate longer series used 6,000 warmups and 786 measurements
in five processes per build. With no deadlines the .NET 8 medians
were 367 and 220 ns and .NET 10 measured 270 and 167 ns. With both
deadlines the results were 519 and 337 ns on .NET 8 and 381 and
273 ns on .NET 10. These screening results concern an earlier
revision and a smaller population. They illustrate the cost of
extrapolating long-running results to a short-lived application.
The cause of the phase change was not established.
