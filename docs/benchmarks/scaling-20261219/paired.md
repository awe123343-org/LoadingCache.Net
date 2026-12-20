# Matched .NET process pairs

Each row has three rounds of four fresh processes. The [protocol](methodology.md) defines the work per cycle and the timing boundaries. Costs are process medians in ns per cycle. For each round, change is 100 × (candidate / reference − 1) and the A/A change is 100 × (right / left − 1). Both A/A labels run the candidate. Negative numbers mean lower cost. The [per-process values](paired.csv) also give allocation and sample counts.

## Wall time

| .NET | Workload | Stats | Reference | Candidate | Change by round (%) | A/A by round (%) |
| --- | --- | --- | ---: | ---: | --- | --- |
| 8 | async-completed-miss | off | 652.97 | 549.74 | -14.4 / -15.7 / -18.2 | +0.4 / +3.3 / -1.8 |
| 8 | async-completed-miss | on | 659.38 | 564.30 | -16.4 / -11.7 / -14.4 | +3.0 / +2.3 / -1.9 |
| 8 | mixed | off | 81.68 | 55.82 | -30.4 / -31.7 / -34.1 | +6.2 / -0.6 / +3.0 |
| 8 | mixed | on | 84.42 | 57.44 | -32.4 / -32.7 / -31.8 | +0.3 / +5.7 / -0.6 |
| 8 | resident | off | 24.57 | 20.85 | -15.1 / -13.9 / -15.4 | +0.8 / +0.2 / +2.6 |
| 8 | resident | on | 34.05 | 24.37 | -27.9 / -28.8 / -28.4 | +0.2 / +0.4 / -0.6 |
| 8 | size-churn | off | 580.26 | 243.01 | -61.5 / -58.0 / -55.9 | +0.5 / -0.9 / -1.0 |
| 8 | size-churn | on | 660.58 | 251.21 | -58.8 / -62.1 / -61.8 | -0.7 / +0.4 / +0.8 |
| 10 | async-completed-miss | off | 559.38 | 456.43 | -18.8 / -17.3 / -19.1 | -1.3 / +1.1 / -0.1 |
| 10 | async-completed-miss | on | 580.04 | 474.48 | -12.3 / -18.2 / -19.5 | +6.6 / +0.4 / -1.1 |
| 10 | mixed | off | 72.15 | 47.68 | -33.0 / -41.9 / -33.9 | -0.1 / +0.4 / +0.1 |
| 10 | mixed | on | 74.05 | 50.46 | -31.9 / -40.6 / -31.8 | +2.3 / +0.5 / +2.8 |
| 10 | resident | off | 24.50 | 14.38 | -41.3 / -41.3 / -46.3 | -0.1 / +0.4 / +0.1 |
| 10 | resident | on | 31.72 | 18.15 | -42.3 / -45.7 / -42.5 | +0.4 / +0.6 / +1.7 |
| 10 | size-churn | off | 564.73 | 219.97 | -62.7 / -59.9 / -61.7 | -1.6 / -1.3 / +0.7 |
| 10 | size-churn | on | 584.30 | 228.45 | -63.3 / -60.5 / -60.9 | +1.1 / +0.1 / -0.6 |

## Process CPU

| .NET | Workload | Stats | Reference | Candidate | Change by round (%) | A/A by round (%) |
| --- | --- | --- | ---: | ---: | --- | --- |
| 8 | async-completed-miss | off | 1956.83 | 1695.61 | -15.6 / -13.3 / -15.8 | +4.9 / +0.3 / -0.8 |
| 8 | async-completed-miss | on | 1980.73 | 1710.24 | -16.4 / -5.8 / -13.7 | +2.9 / +0.2 / +1.2 |
| 8 | mixed | off | 246.11 | 71.77 | -70.2 / -70.8 / -72.2 | +10.8 / -0.0 / -0.6 |
| 8 | mixed | on | 254.47 | 72.90 | -71.4 / -71.2 / -71.2 | +2.6 / +7.0 / -0.3 |
| 8 | resident | off | 97.67 | 34.61 | -63.6 / -65.1 / -64.6 | -2.1 / -3.5 / -6.8 |
| 8 | resident | on | 124.28 | 41.84 | -67.4 / -66.3 / -65.8 | +1.0 / -1.5 / -0.4 |
| 8 | size-churn | off | 2278.41 | 249.49 | -90.3 / -89.0 / -87.9 | -3.1 / -1.4 / +1.0 |
| 8 | size-churn | on | 2748.59 | 258.68 | -89.3 / -90.7 / -90.4 | +2.2 / +3.2 / +1.9 |
| 10 | async-completed-miss | off | 1623.32 | 1316.59 | -19.3 / -17.9 / -19.0 | -1.6 / +0.8 / -0.2 |
| 10 | async-completed-miss | on | 1686.63 | 1370.70 | -13.8 / -18.7 / -19.4 | +6.5 / -0.2 / -1.4 |
| 10 | mixed | off | 209.39 | 53.74 | -74.2 / -69.1 / -74.7 | -1.6 / -0.4 / +0.4 |
| 10 | mixed | on | 216.16 | 56.16 | -74.0 / -73.2 / -74.3 | +1.5 / +1.9 / +3.2 |
| 10 | resident | off | 73.93 | 20.75 | -71.9 / -71.9 / -75.1 | -0.6 / +0.7 / -0.6 |
| 10 | resident | on | 95.66 | 25.71 | -72.4 / -74.0 / -73.1 | -1.0 / +0.1 / +1.8 |
| 10 | size-churn | off | 1979.15 | 226.29 | -88.5 / -88.8 / -88.7 | -1.4 / -2.5 / +0.4 |
| 10 | size-churn | on | 2024.17 | 234.70 | -88.0 / -88.2 / -88.4 | -0.8 / -0.9 / -0.3 |

## Managed allocation

Bytes per cycle include the driver. The resident row is shown to four decimal places.

| .NET | Workload | Stats | Reference | Candidate |
| --- | --- | --- | ---: | ---: |
| 8 | async-completed-miss | off | 794.1 | 777.2 |
| 8 | async-completed-miss | on | 794.2 | 777.2 |
| 8 | mixed | off | 44.2 | 35.4 |
| 8 | mixed | on | 44.2 | 35.4 |
| 8 | resident | off | 0.0000 | 0.0000 |
| 8 | resident | on | 0.0000 | 0.0000 |
| 8 | size-churn | off | 346.8 | 276.7 |
| 8 | size-churn | on | 346.6 | 276.2 |
| 10 | async-completed-miss | off | 794.1 | 777.1 |
| 10 | async-completed-miss | on | 794.1 | 777.1 |
| 10 | mixed | off | 44.2 | 35.4 |
| 10 | mixed | on | 44.2 | 35.4 |
| 10 | resident | off | 0.0000 | 0.0000 |
| 10 | resident | on | 0.0000 | 0.0000 |
| 10 | size-churn | off | 345.5 | 275.7 |
| 10 | size-churn | on | 345.3 | 276.9 |
