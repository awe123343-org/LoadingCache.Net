# Matched .NET process pairs

Each row has three rounds of four fresh processes. The [protocol](methodology.md) defines the work per cycle and the timing boundaries. Costs are process medians in ns per cycle. For each round, change is 100 × (candidate / reference − 1) and the A/A change is 100 × (right / left − 1). Both A/A labels run the candidate. Negative numbers mean lower cost. The [per-process values](paired.csv) also give allocation and sample counts.

## Wall time

| .NET | Workload | Stats | Reference | Candidate | Change by round (%) | A/A by round (%) |
| --- | --- | --- | ---: | ---: | --- | --- |
| 8 | async-completed-miss | off | 647.06 | 301.26 | -54.7 / -54.8 / -52.3 | -4.0 / +0.9 / -1.6 |
| 8 | async-completed-miss | on | 651.87 | 307.11 | -52.8 / -52.3 / -54.9 | +0.2 / +1.8 / +2.0 |
| 8 | mixed | off | 81.45 | 44.04 | -45.9 / -45.7 / -45.8 | -0.3 / +0.6 / +4.7 |
| 8 | mixed | on | 84.24 | 46.65 | -44.9 / -44.7 / -44.0 | -1.4 / -0.1 / +0.4 |
| 8 | resident | off | 25.12 | 19.99 | -18.2 / -22.8 / -19.4 | +1.0 / -0.1 / -0.8 |
| 8 | resident | on | 33.79 | 23.29 | -32.0 / -30.8 / -32.2 | -0.2 / +0.8 / -0.3 |
| 8 | size-churn | off | 599.23 | 127.31 | -78.0 / -79.1 / -78.0 | -0.3 / -1.5 / -0.2 |
| 8 | size-churn | on | 582.85 | 134.51 | -78.1 / -76.9 / -75.7 | -1.6 / +0.2 / -0.2 |
| 10 | async-completed-miss | off | 559.36 | 234.52 | -59.0 / -57.2 / -60.9 | -0.7 / +0.9 / -0.9 |
| 10 | async-completed-miss | on | 583.96 | 248.55 | -58.2 / -57.4 / -56.3 | -1.9 / -4.0 / +0.9 |
| 10 | mixed | off | 71.40 | 34.20 | -52.6 / -53.0 / -50.6 | +5.8 / -0.2 / +0.3 |
| 10 | mixed | on | 73.37 | 36.62 | -50.8 / -49.7 / -49.2 | -0.1 / +0.4 / +0.5 |
| 10 | resident | off | 24.39 | 12.66 | -48.6 / -47.3 / -47.8 | +0.8 / -2.0 / +0.2 |
| 10 | resident | on | 30.79 | 16.82 | -45.2 / -45.5 / -44.9 | -0.2 / +0.8 / +0.3 |
| 10 | size-churn | off | 565.19 | 114.16 | -79.8 / -79.9 / -79.4 | -0.7 / +4.6 / -0.3 |
| 10 | size-churn | on | 579.55 | 120.69 | -78.9 / -78.0 / -79.6 | +0.5 / -0.4 / +0.9 |

## Process CPU

| .NET | Workload | Stats | Reference | Candidate | Change by round (%) | A/A by round (%) |
| --- | --- | --- | ---: | ---: | --- | --- |
| 8 | async-completed-miss | off | 1953.24 | 368.80 | -81.7 / -81.7 / -80.9 | -1.5 / +1.6 / -1.9 |
| 8 | async-completed-miss | on | 1944.83 | 372.44 | -80.8 / -80.5 / -81.9 | -0.1 / +1.6 / +2.3 |
| 8 | mixed | off | 242.35 | 56.56 | -76.5 / -76.7 / -77.0 | -1.5 / +0.3 / +9.7 |
| 8 | mixed | on | 248.38 | 59.63 | -76.2 / -76.1 / -76.0 | -1.9 / +1.3 / +1.3 |
| 8 | resident | off | 98.09 | 33.74 | -65.6 / -64.0 / -66.3 | -2.9 / +0.7 / -2.0 |
| 8 | resident | on | 120.96 | 39.65 | -66.5 / -67.2 / -67.4 | +1.2 / -2.0 / +1.6 |
| 8 | size-churn | off | 2336.81 | 133.31 | -94.0 / -94.5 / -94.1 | -0.2 / -5.4 / -0.3 |
| 8 | size-churn | on | 2211.01 | 142.53 | -94.0 / -93.6 / -93.1 | -1.3 / +2.1 / +0.2 |
| 10 | async-completed-miss | off | 1625.62 | 251.59 | -84.7 / -84.2 / -85.0 | -1.6 / +2.5 / -0.1 |
| 10 | async-completed-miss | on | 1701.15 | 267.27 | -84.6 / -84.3 / -83.3 | -2.4 / -4.0 / +3.5 |
| 10 | mixed | off | 208.12 | 42.06 | -80.0 / -81.1 / -79.7 | +4.2 / +5.9 / -6.5 |
| 10 | mixed | on | 213.37 | 43.47 | -80.1 / -78.5 / -79.8 | +4.8 / +1.9 / +3.0 |
| 10 | resident | off | 73.47 | 17.86 | -76.0 / -75.3 / -75.7 | -1.0 / -1.0 / +1.0 |
| 10 | resident | on | 93.14 | 23.62 | -74.9 / -74.7 / -74.3 | -0.5 / +0.3 / +8.5 |
| 10 | size-churn | off | 1962.92 | 118.85 | -93.9 / -93.3 / -93.9 | -1.6 / +4.0 / +14.3 |
| 10 | size-churn | on | 2018.27 | 125.97 | -93.8 / -93.4 / -94.1 | +3.8 / +4.6 / +2.0 |

## Managed allocation

Bytes per cycle include the driver. The resident row is shown to four decimal places.

| .NET | Workload | Stats | Reference | Candidate |
| --- | --- | --- | ---: | ---: |
| 8 | async-completed-miss | off | 794.1 | 568.0 |
| 8 | async-completed-miss | on | 794.2 | 568.0 |
| 8 | mixed | off | 44.2 | 14.5 |
| 8 | mixed | on | 44.2 | 14.5 |
| 8 | resident | off | 0.0000 | 0.0000 |
| 8 | resident | on | 0.0000 | 0.0000 |
| 8 | size-churn | off | 345.1 | 119.5 |
| 8 | size-churn | on | 345.5 | 118.8 |
| 10 | async-completed-miss | off | 794.1 | 568.0 |
| 10 | async-completed-miss | on | 794.0 | 568.0 |
| 10 | mixed | off | 44.2 | 14.5 |
| 10 | mixed | on | 44.2 | 14.5 |
| 10 | resident | off | 0.0000 | 0.0000 |
| 10 | resident | on | 0.0000 | 0.0000 |
| 10 | size-churn | off | 345.1 | 119.0 |
| 10 | size-churn | on | 346.9 | 119.1 |
