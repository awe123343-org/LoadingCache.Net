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
