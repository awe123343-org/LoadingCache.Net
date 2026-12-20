# Matched .NET process pairs

Each row has three rounds of four fresh processes. The [protocol](../methodology.md) defines the work per cycle and the timing boundaries. Costs are process medians in ns per cycle. For each round, change is 100 × (candidate / reference − 1) and the A/A change is 100 × (right / left − 1). Both A/A labels run the candidate. Negative numbers mean lower cost. The [per-process values](paired.csv) also give allocation and sample counts.

## Wall time

| .NET | Workload | Stats | Reference | Candidate | Change by round (%) | A/A by round (%) |
| --- | --- | --- | ---: | ---: | --- | --- |
| 8 | async-completed-miss | off | 644.29 | 347.17 | -46.9 / -46.7 / -45.6 | -0.7 / +2.2 / +0.7 |
| 8 | async-completed-miss | on | 657.70 | 367.87 | -46.3 / -43.8 / -44.8 | +3.5 / -1.7 / -0.1 |
| 8 | mixed | off | 81.39 | 44.58 | -45.7 / -45.2 / -45.3 | +0.2 / +2.9 / +0.7 |
| 8 | mixed | on | 84.52 | 46.57 | -50.7 / -44.6 / -44.7 | +1.9 / +2.1 / -2.1 |
| 8 | resident | off | 26.25 | 20.01 | -19.0 / -23.9 / -31.8 | +1.0 / +0.1 / +0.4 |
| 8 | resident | on | 34.53 | 23.70 | -30.4 / -31.8 / -31.8 | +0.0 / +0.2 / -0.1 |
| 8 | size-churn | off | 606.99 | 131.19 | -77.2 / -78.4 / -81.3 | +0.3 / -0.4 / +0.0 |
| 8 | size-churn | on | 600.73 | 135.79 | -81.0 / -76.5 / -77.5 | +1.8 / -1.5 / +0.0 |
| 10 | async-completed-miss | off | 557.00 | 280.67 | -53.8 / -51.5 / -48.7 | +0.8 / -1.4 / +0.5 |
| 10 | async-completed-miss | on | 574.20 | 285.52 | -52.4 / -50.0 / -50.4 | +0.3 / +0.2 / +0.1 |
| 10 | mixed | off | 71.49 | 34.54 | -51.9 / -51.7 / -51.4 | +0.9 / -0.8 / -0.1 |
| 10 | mixed | on | 74.18 | 36.36 | -49.9 / -50.7 / -51.3 | -0.6 / +1.8 / +1.1 |
| 10 | resident | off | 24.04 | 12.48 | -45.9 / -47.7 / -48.2 | -1.1 / +0.1 / +0.3 |
| 10 | resident | on | 30.91 | 16.46 | -44.8 / -47.1 / -46.9 | +0.0 / +0.8 / -5.5 |
| 10 | size-churn | off | 568.97 | 117.48 | -81.0 / -80.6 / -77.6 | -4.3 / -1.7 / +1.6 |
| 10 | size-churn | on | 581.43 | 119.59 | -80.6 / -79.3 / -79.4 | +5.1 / +6.0 / -0.0 |

## Process CPU

| .NET | Workload | Stats | Reference | Candidate | Change by round (%) | A/A by round (%) |
| --- | --- | --- | ---: | ---: | --- | --- |
| 8 | async-completed-miss | off | 1914.25 | 422.31 | -78.6 / -78.1 / -77.6 | -1.6 / +3.0 / +0.7 |
| 8 | async-completed-miss | on | 1949.53 | 446.75 | -78.1 / -76.8 / -77.5 | +4.6 / -1.5 / +0.9 |
| 8 | mixed | off | 244.00 | 57.85 | -76.2 / -76.0 / -76.7 | +2.5 / +0.4 / -5.7 |
| 8 | mixed | on | 249.09 | 59.08 | -77.9 / -76.0 / -76.4 | +2.5 / +0.3 / +0.7 |
| 8 | resident | off | 103.81 | 34.27 | -65.1 / -67.4 / -70.1 | +0.5 / -2.8 / -0.2 |
| 8 | resident | on | 130.71 | 40.67 | -66.0 / -68.9 / -69.8 | +0.0 / -3.3 / +2.1 |
| 8 | size-churn | off | 2334.26 | 163.94 | -91.9 / -93.0 / -94.3 | +2.1 / -2.7 / -0.1 |
| 8 | size-churn | on | 2376.29 | 166.35 | -93.9 / -92.6 / -93.1 | +1.3 / +0.1 / -0.8 |
| 10 | async-completed-miss | off | 1621.35 | 302.63 | -82.5 / -81.7 / -80.8 | -1.5 / -2.4 / -0.1 |
| 10 | async-completed-miss | on | 1660.28 | 313.90 | -82.2 / -81.0 / -81.1 | +0.1 / -0.2 / +1.2 |
| 10 | mixed | off | 208.74 | 43.15 | -77.7 / -81.6 / -79.0 | -8.3 / +8.8 / +5.4 |
| 10 | mixed | on | 216.01 | 42.58 | -80.6 / -80.3 / -80.5 | +1.3 / +7.9 / -1.0 |
| 10 | resident | off | 72.60 | 17.70 | -75.3 / -75.4 / -75.8 | -1.1 / -0.5 / +0.6 |
| 10 | resident | on | 93.16 | 23.14 | -74.8 / -75.2 / -75.4 | +0.1 / +0.5 / -5.5 |
| 10 | size-churn | off | 1942.10 | 132.03 | -93.2 / -93.7 / -92.3 | -2.0 / -0.6 / +5.0 |
| 10 | size-churn | on | 2020.52 | 131.63 | -93.7 / -93.5 / -93.4 | +27.9 / +5.1 / -1.0 |

## Managed allocation

Bytes per cycle include the driver. The resident row is shown to four decimal places.

| .NET | Workload | Stats | Reference | Candidate |
| --- | --- | --- | ---: | ---: |
| 8 | async-completed-miss | off | 794.1 | 592.0 |
| 8 | async-completed-miss | on | 794.1 | 592.0 |
| 8 | mixed | off | 44.2 | 14.5 |
| 8 | mixed | on | 44.2 | 14.5 |
| 8 | resident | off | 0.0000 | 0.0000 |
| 8 | resident | on | 0.0000 | 0.0000 |
| 8 | size-churn | off | 347.0 | 118.6 |
| 8 | size-churn | on | 347.4 | 118.2 |
| 10 | async-completed-miss | off | 794.2 | 592.0 |
| 10 | async-completed-miss | on | 794.1 | 592.0 |
| 10 | mixed | off | 44.2 | 14.5 |
| 10 | mixed | on | 44.2 | 14.5 |
| 10 | resident | off | 0.0000 | 0.0000 |
| 10 | resident | on | 0.0000 | 0.0000 |
| 10 | size-churn | off | 346.1 | 118.6 |
| 10 | size-churn | on | 345.2 | 118.7 |
