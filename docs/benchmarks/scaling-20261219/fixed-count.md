# Dictionary counts under fixed expiration

A count on a dictionary view must exclude expired values even if cleanup
has yet to run. For the eligible all-ready case the candidate compares the
oldest possible write and access times with the current durations. A count
at a possible deadline still scans the entries. See the [ownership
rules](../../concurrency.md#authority-and-states) for the fallback cases.

The [protocol](methodology.md) gives the timing and checksum rules. Every
entry stays fresh in this workload. The [full records](fixed-count.jsonl.gz)
include 70 pairs of processes. Times include cleanup. Brackets span the five
process medians. Allocations are process-wide bytes per unit.

* `dict-ttl`, `dict-tti` and `dict-both` measure ns per count with a write
  deadline, an idle timeout, or both.
* `observed-ttl` measures ns per successful `Get`, including an extra
  dictionary count every 256 hits. Its speedup depends on the population
  and how often the caller asks for a count.

| .NET | Workload | Residents | Reference ns | Candidate ns | Speedup | Reference B | Candidate B |
| ---: | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 8 | dict-ttl | 4,096 | 125,608.59 [125,457.88–125,709.55] | 40.09 [40.05–41.36] | 3,132.83× | 32,848.03 | 0.00 |
| 8 | dict-tti | 4,096 | 125,814.97 [125,741.11–126,396.84] | 40.25 [40.24–40.32] | 3,126.19× | 32,848.03 | 0.00 |
| 8 | dict-both | 4,096 | 127,302.70 [127,156.85–129,473.29] | 40.66 [40.63–40.71] | 3,131.19× | 32,848.03 | 0.00 |
| 8 | observed-ttl | 1,024 | 176.08 [176.00–176.75] | 28.99 [28.93–29.24] | 6.07× | 32.31 | 0.00 |
| 8 | observed-ttl | 4,096 | 532.92 [529.07–533.52] | 34.38 [34.19–34.55] | 15.50× | 128.31 | 0.00 |
| 8 | observed-ttl | 16,384 | 2,063.93 [2,059.32–2,076.37] | 34.13 [33.54–34.22] | 60.46× | 512.96 | 0.00 |
| 8 | observed-ttl | 65,536 | 9,506.86 [9,353.95–9,510.24] | 35.54 [35.24–35.71] | 267.48× | 2,049.00 | 0.00 |
| 10 | dict-ttl | 4,096 | 123,166.06 [122,871.22–124,836.03] | 38.86 [38.84–38.88] | 3,169.11× | 32,848.02 | 0.00 |
| 10 | dict-tti | 4,096 | 121,947.00 [121,791.45–122,483.64] | 38.90 [38.88–39.55] | 3,135.01× | 32,848.02 | 0.00 |
| 10 | dict-both | 4,096 | 123,874.16 [123,632.37–126,087.57] | 39.29 [39.26–39.41] | 3,152.52× | 32,848.02 | 0.00 |
| 10 | observed-ttl | 1,024 | 169.81 [166.07–170.22] | 26.67 [26.19–26.81] | 6.37× | 32.31 | 0.00 |
| 10 | observed-ttl | 4,096 | 517.95 [517.10–523.02] | 31.57 [31.14–32.06] | 16.41× | 128.31 | 0.00 |
| 10 | observed-ttl | 16,384 | 2,183.99 [2,183.27–2,206.75] | 31.13 [29.70–31.28] | 70.16× | 513.62 | 0.00 |
| 10 | observed-ttl | 65,536 | 13,901.17 [13,839.07–13,925.83] | 34.02 [33.77–35.12] | 408.66× | 2,052.76 | 0.00 |
