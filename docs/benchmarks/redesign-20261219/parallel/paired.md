# P against the original checkout

The reference is `67ae5c7` and the candidate is [P](../parallel.md). Each row has three rounds of four fresh processes. The [protocol](../methodology.md) defines the work per cycle and the timing boundaries. Costs are process medians in ns per cycle. For each round, change is 100 × (candidate / reference − 1) and the A/A change is 100 × (right / left − 1). Both A/A labels run the candidate. Negative numbers mean lower cost. The [per-process values](paired.csv) also give allocation and sample counts.

## Wall time

| .NET | Workload | Stats | Reference | Candidate | Change by round (%) | A/A by round (%) |
| --- | --- | --- | ---: | ---: | --- | --- |
| 8 | async-completed-miss | off | 648.45 | 368.68 | -43.3 / -42.6 / -43.7 | +0.5 / +0.3 / -0.6 |
| 8 | async-completed-miss | on | 672.30 | 386.46 | -41.1 / -41.6 / -44.9 | +0.4 / -0.1 / -1.5 |
| 8 | mixed | off | 81.06 | 45.93 | -45.1 / -43.3 / -43.1 | +1.2 / -0.4 / +2.5 |
| 8 | mixed | on | 84.29 | 48.23 | -42.7 / -43.1 / -42.9 | +1.5 / -0.8 / -0.0 |
| 8 | resident | off | 25.53 | 20.69 | -17.9 / -21.1 / -17.8 | +0.6 / +0.7 / -5.3 |
| 8 | resident | on | 34.74 | 24.23 | -30.5 / -28.6 / -30.7 | -0.1 / +0.3 / -1.0 |
| 8 | size-churn | off | 615.48 | 136.95 | -79.3 / -76.2 / -77.9 | +1.6 / -0.1 / +1.9 |
| 8 | size-churn | on | 613.79 | 144.32 | -76.5 / -77.7 / -75.6 | -0.8 / +0.3 / +1.6 |
| 10 | async-completed-miss | off | 558.74 | 296.67 | -46.5 / -47.3 / -47.3 | +0.2 / +0.6 / +1.4 |
| 10 | async-completed-miss | on | 605.50 | 311.46 | -49.3 / -48.6 / -46.4 | -0.6 / -1.5 / -4.6 |
| 10 | mixed | off | 72.14 | 35.83 | -49.4 / -51.2 / -51.6 | +0.6 / +0.9 / +4.4 |
| 10 | mixed | on | 74.15 | 37.97 | -49.1 / -48.5 / -48.8 | -0.7 / +0.4 / +4.0 |
| 10 | resident | off | 24.37 | 14.85 | -38.8 / -38.9 / -39.1 | +0.5 / -0.1 / +1.6 |
| 10 | resident | on | 31.27 | 17.44 | -42.9 / -44.2 / -44.6 | +0.2 / +0.1 / -0.6 |
| 10 | size-churn | off | 570.56 | 120.85 | -78.8 / -78.7 / -79.2 | -1.9 / +2.0 / +1.2 |
| 10 | size-churn | on | 591.91 | 124.75 | -79.6 / -78.9 / -79.1 | +1.2 / +0.8 / -0.2 |

## Process CPU

| .NET | Workload | Stats | Reference | Candidate | Change by round (%) | A/A by round (%) |
| --- | --- | --- | ---: | ---: | --- | --- |
| 8 | async-completed-miss | off | 1929.42 | 446.92 | -77.1 / -76.3 / -77.0 | +0.3 / +0.2 / -0.5 |
| 8 | async-completed-miss | on | 1991.41 | 469.60 | -76.0 / -76.4 / -77.4 | -0.3 / +0.3 / -1.7 |
| 8 | mixed | off | 241.25 | 59.64 | -76.0 / -75.4 / -74.8 | -0.2 / -3.5 / +3.7 |
| 8 | mixed | on | 250.86 | 62.04 | -75.3 / -75.3 / -75.6 | +4.3 / +1.6 / -2.2 |
| 8 | resident | off | 99.28 | 35.56 | -64.2 / -65.2 / -64.2 | -0.1 / -1.4 / +2.8 |
| 8 | resident | on | 123.18 | 40.54 | -69.2 / -64.7 / -67.1 | -1.3 / -1.4 / -3.9 |
| 8 | size-churn | off | 2485.56 | 171.17 | -93.1 / -92.3 / -93.2 | -0.5 / -1.0 / +3.2 |
| 8 | size-churn | on | 2414.35 | 180.55 | -92.8 / -93.3 / -92.0 | +0.8 / +2.3 / +2.7 |
| 10 | async-completed-miss | off | 1612.45 | 319.57 | -79.8 / -80.4 / -80.6 | +3.9 / +0.0 / +0.6 |
| 10 | async-completed-miss | on | 1756.73 | 335.33 | -81.2 / -80.9 / -80.1 | -1.0 / -1.4 / -4.9 |
| 10 | mixed | off | 209.89 | 43.61 | -77.3 / -79.4 / -79.7 | +5.9 / +1.4 / +9.5 |
| 10 | mixed | on | 216.35 | 45.15 | -79.6 / -78.9 / -79.1 | +1.7 / +0.6 / +7.9 |
| 10 | resident | off | 73.69 | 20.93 | -71.4 / -71.3 / -71.7 | -1.0 / -0.1 / +2.9 |
| 10 | resident | on | 94.18 | 24.60 | -74.0 / -73.8 / -74.1 | -0.1 / +0.5 / -1.2 |
| 10 | size-churn | off | 1969.26 | 133.86 | -93.1 / -93.1 / -93.5 | -0.5 / +1.5 / +2.8 |
| 10 | size-churn | on | 2080.75 | 141.25 | -93.1 / -93.2 / -93.2 | -6.3 / +1.3 / +3.4 |

## Managed allocation

Bytes per cycle include the driver. The resident row is shown to four decimal places.

| .NET | Workload | Stats | Reference | Candidate |
| --- | --- | --- | ---: | ---: |
| 8 | async-completed-miss | off | 794.1 | 600.0 |
| 8 | async-completed-miss | on | 794.1 | 600.0 |
| 8 | mixed | off | 44.2 | 14.5 |
| 8 | mixed | on | 44.2 | 14.5 |
| 8 | resident | off | 0.0000 | 0.0000 |
| 8 | resident | on | 0.0000 | 0.0000 |
| 8 | size-churn | off | 346.8 | 118.4 |
| 8 | size-churn | on | 345.7 | 118.6 |
| 10 | async-completed-miss | off | 794.1 | 600.0 |
| 10 | async-completed-miss | on | 794.2 | 600.0 |
| 10 | mixed | off | 44.2 | 14.5 |
| 10 | mixed | on | 44.2 | 14.5 |
| 10 | resident | off | 0.0000 | 0.0000 |
| 10 | resident | on | 0.0000 | 0.0000 |
| 10 | size-churn | off | 345.3 | 118.6 |
| 10 | size-churn | on | 345.1 | 118.5 |
