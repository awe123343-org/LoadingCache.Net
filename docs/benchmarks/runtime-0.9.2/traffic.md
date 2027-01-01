# HTTP traffic with an origin

The [resident service budget](../../v1-service-profile.md) measures a hot cache.
This additional experiment puts the loader, waiter and expiration paths
under load. Run it on an idle machine, with the client, Kestrel service
and Kestrel origin in separate processes on loopback. All use Server GC.

Build the probe against the older assembly version. Supply both Release
libraries and an empty output path. Keep the same probe bits for every arm.

```sh
dotnet build tools/LoadingCache.ServiceProbe -c Release -f net10.0 -p:AssemblyVersion=0.9.1.0
uv run --no-project python tools/LoadingCache.ServiceProbe/traffic.py \
    --framework net10.0 --reference "$previous" --candidate "$current" \
    --paced --output "$output"
```

The optional `--smoke` runs four short trials without identical controls.
Use `--probe-build` to point to a separate Release directory. Repeat the
build and command with `net8.0` for .NET 8.

- Offer 2,000 requests/s with up to 256 pending and a 5 s timeout.
  Each group of 64 targets one cold key four times in a row, eight more
  cold keys and 52 lookups in a 256-key hot set. The cold range wraps.
  The response includes a key and 512 to 2,048 characters of payload.
  The origin delays each actual fetch by 4 ms before serialising JSON.
- The service limits the cache to 1,024 entries and 2,304 units of
  512 characters. It permits 64 active loads and 64 pending keys.
  One profile uses a four-second TTL. The other returns four seconds
  on creation, replacement and read through the variable expiry callback.
- Warm up for 10 s and measure 30 s. Each of four rounds per profile
  compares the reference and candidate plus two more copies of the
  candidate (A/A), alternating order. The summary gives all paired
  changes, including variation between the identical builds.
- Validate the payload and each request outcome. Reconcile misses with
  loads and joins, successful loads with origin requests, and occupancy
  with the limits after cleanup. Check for weight evictions, TTL removals,
  failed loads, unfinished work and maintenance errors.
- `--paced` spins the client between arrivals. The alternative uses the
  resident client's timer. Both retain dispatch delay in HTTP latency.
  Keep their results separate. Record the overlap of each lookup with
  its own origin request, including waiters. Compute shares of elapsed
  time over the slowest 1% of requests, pairing the phases by request
  index. The lookup residual includes scheduling after completion.
  The HTTP remainder includes both endpoints and time in transit.
  Neither remainder measures cache CPU.
- Server CPU, allocation and GC include the final drain and disposal.
  Timings include Kestrel and JSON. This is a controlled reproduction
  of service behaviour. Results on deployed production hosts remain
  unmeasured.

`run.py --diagnostic-pacing timer` and `run.py --diagnostic-pacing spin`
also record per-request dispatch offsets for the resident service.
Both emit diagnostic results only. Run `run.py` without either flag
for the original 5% gate.

## Results

All 64 processes completed their 60,000 measured requests for a total
of 3.84 million. The client, cache service and origin ran as separate
processes on the same host. This exercises real HTTP, JSON and expiry.
The traffic mix, payload distribution and backend delay are synthetic.

Each level is the median across four processes. The change column uses
the median of the four paired changes, and A/A gives the largest absolute
difference between identical candidates. A smaller change may be noise.
CPU and allocation cover the service process. The origin call count is
per 60,000 measured requests. HTTP latency includes client dispatch delay.

| .NET |   Expiry |       Metric |  0.9.1 |  0.9.2 | Change |    A/A |
| ---- | -------: | -----------: | -----: | -----: | -----: | -----: |
| 10   |    Fixed |   CPU µs/req | 222.27 | 227.47 |  +1.8% |   6.5% |
| 10   |    Fixed |    Bytes/req |  1,818 |  1,783 |  −1.9% |   0.2% |
| 10   |    Fixed | Origin calls | 10,234 | 10,234 |   0.0% |   0.0% |
| 10   |    Fixed |       p99 ms |   5.42 |   5.37 |  −0.8% |   4.9% |
| 10   |    Fixed |     p99.9 ms |   5.88 |   8.77 | +49.4% | 111.1% |
| 10   | Variable |   CPU µs/req | 216.22 | 220.31 |  +2.0% |   0.6% |
| 10   | Variable |    Bytes/req |  1,646 |  1,594 |  −3.1% |   0.4% |
| 10   | Variable | Origin calls |  8,442 |  8,442 |   0.0% |   0.0% |
| 10   | Variable |       p99 ms |   5.34 |   5.27 |  −2.0% |   3.9% |
| 10   | Variable |     p99.9 ms |   7.94 |   6.89 | −10.9% |  33.7% |
| 8    |    Fixed |   CPU µs/req | 601.10 | 588.92 |  −0.9% |   5.2% |
| 8    |    Fixed |    Bytes/req |  1,832 |  1,793 |  −2.1% |   0.5% |
| 8    |    Fixed | Origin calls | 10,234 | 10,234 |   0.0% |   0.0% |
| 8    |    Fixed |       p99 ms |   5.40 |   5.37 |  +0.4% |   2.9% |
| 8    |    Fixed |     p99.9 ms |   8.63 |   7.85 | −14.5% |  12.2% |
| 8    | Variable |   CPU µs/req | 566.57 | 557.53 |  −1.1% |   4.3% |
| 8    | Variable |    Bytes/req |  1,656 |  1,606 |  −3.0% |   0.4% |
| 8    | Variable | Origin calls |  8,442 |  8,442 |   0.0% |   0.0% |
| 8    | Variable |       p99 ms |   5.17 |   5.35 |  +3.6% |   4.3% |
| 8    | Variable |     p99.9 ms |   6.82 |   7.54 | +10.3% |  39.0% |

Every matched pair allocated fewer bytes per request. Server CPU
rose in three of the four .NET 10 variable-expiry pairs. All four
HTTP p99 changes were within their corresponding A/A ranges.
With fixed TTL on .NET 10, p99.9 rose 49%, but identical candidates
differed by up to 111% on that measure. On .NET 8, one fixed TTL
process made five additional origin calls.

### Where a request waits

Each pair is **0.9.1 / 0.9.2**. Immediate lookups finish without
suspending. For suspended lookups, subtract the overlap with the
corresponding fetch from each observation before computing the residual.
This includes scheduling, publication and observing the value.
Joins count callers sharing in-flight work, per process.

| .NET |   Expiry | Immediate p99 µs | Residual p99 µs | Fetch p99 ms |         Joins |
| ---- | -------: | ---------------: | --------------: | -----------: | ------------: |
| 10   |    Fixed |      0.83 / 0.98 |   30.58 / 32.12 |  5.42 / 5.31 | 2,814 / 2,814 |
| 10   | Variable |      1.17 / 1.12 |   29.19 / 33.81 |  5.29 / 5.22 | 2,814 / 2,814 |
| 8    |    Fixed |      1.08 / 1.00 |   34.06 / 33.90 |  5.36 / 5.44 | 2,814 / 2,814 |
| 8    | Variable |      1.33 / 1.19 |   34.00 / 34.19 |  5.25 / 5.37 | 2,814 / 2,814 |

On .NET 10 with variable expiry, the residual p99 rose in all four
pairs (+10.5% to +22.6% against 6.5% maximum A/A). Its median
increased by 4.6 µs. The fetch still took over 5 ms at p99.

For the slowest 1% of requests on 0.9.2, attribute the time spent in
each phase within each individual request. The columns give the median
shares across processes. The HTTP column includes transport and handling
outside the lookup.

| .NET |   Expiry | Client dispatch |  HTTP | Origin overlap | Residual |
| ---- | -------: | --------------: | ----: | -------------: | -------: |
| 10   |    Fixed |            1.7% | 19.3% |          79.1% |     0.3% |
| 10   | Variable |            1.9% | 10.8% |          87.2% |     0.2% |
| 8    |    Fixed |            1.9% | 13.0% |          85.1% |     0.2% |
| 8    | Variable |            0.6% | 13.2% |          85.9% |     0.2% |

See .NET 10 [processes](release/mixed.csv) and [pairs](release/mixed-pairs.csv),
.NET 8 [processes](release/mixed8.csv) and [pairs](release/mixed8-pairs.csv)
and the separate [resident service gate](release.md#resident-http-service).
