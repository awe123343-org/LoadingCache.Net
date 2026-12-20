"""Recompute costs, workload invariants and control identities from the public records."""

import csv
import gzip
import io
import json
import math
import runpy
from collections import Counter, defaultdict
from itertools import product
from pathlib import Path
from statistics import median

ROOT = Path(__file__).resolve().parent
CANDIDATE = ROOT / "candidate"
PARALLEL = ROOT / "parallel"
CURRENT = "dcd77a95fc305f874fe9cb9368303ff148d3ed1044f2e03a5701e4493e86fa25"
TOOLS = ROOT.parents[2] / "tools"
OLD = ROOT.parent / "scaling-20261219"
PAIRS = runpy.run_path(str(TOOLS / "LoadingCache.ScenarioProbe/self_compare.py"))
SCALE = runpy.run_path(str(TOOLS / "LoadingCache.ScalingProbe/compare.py"))
HIT = runpy.run_path(str(TOOLS / "LoadingCache.HitProbe/compare.py"))
BASE = "09dfa1b026360085952efde1bcdf6280b1f2a9924e3298eecbb156091a6c6533"
CORE = "007089a220cb5c2c274bd937962af84fd28424d144938436d8e5fa969c8d076d"
AFTER_CLEAR = "325d01b430209a23310b202a24813ff88593b116dea35c212c9e3c4a5138e690"
RELEASE = "a853d320548a5c8163c3a931ef60dee9eda1c7b6fab696ec612d62e28487097e"
MIXED_DRIVER = "9070a854da68e1c746ef32c7d61fe6e96f1f40f64c0cfb7ddf2f6091a4533a0b"
JARS = {
    "caffeine": "1f916d052a3f8c0c10951f343f043f176ff2d3c2f9e380e15f0be673c5e67c48",
    "guava": "97b79ec3f2c0a6313a0c2df51ce1abdf8907e6531803467b81efcaaf99b35161",
}
ENGINES = {
    "base": "67ae5c7",
    "finalE": "0.5",
    "finalH": "After Clear",
    "finalI": "0.5.0",
    "finalP": "P",
    "mc": "MemoryCache",
    "caffeine": "Caffeine",
    "g1": "Guava-1",
    "guava": "Guava-4",
}
RUNTIMES = {8: ".NET 8.0.34", 10: ".NET 10.0.16", 25: "25.0.5.1+2-LTS"}


def require(ok, detail):
    if not ok:
        raise ValueError(detail)


def records(name, folder=ROOT):
    with gzip.open(folder / (name + ".jsonl.gz"), "rt", encoding="utf8") as f:
        yield from map(json.loads, f)


def check_pairs(folder=ROOT, core=CORE):
    rows = list(records("pairs", folder))
    drivers = {}
    with (folder / "paired.csv").open() as f:
        for expected, row, summary in zip(
            PAIRS["plan"](False), rows, csv.DictReader(f), strict=True
        ):
            for key, val in expected.items():
                require(row[key] == val and summary[key] == str(val), expected)
            result = row["result"]
            driver = result.get("harnessAssemblySha256") or result["harnessSha256"]
            image = BASE if row["label"] == "reference" else core
            key = row["runtime"], row["case"] == "resident", image
            require(drivers.setdefault(key, driver.lower()) == driver.lower(), key)
            values = PAIRS["check"](expected, result, False, driver.lower(), image)
            require(
                not row["smoke"] and summary["runtimeName"] == RUNTIMES[row["runtime"]], expected
            )
            require(len(result["samples"]) == int(summary["warmupCount"]) + 5, expected)
            for key, value in values.items():
                require(value == row["medians"][key] == float(summary[key]), expected)
    require(len(drivers) == 8, "missing paired drivers")
    return len(rows)


def trace_signatures():
    with (OLD / "processes.csv").open() as f:
        return {
            r["case"]: (int(r["operations"]), int(r["checksum"]), r["inputHash"])
            for r in csv.DictReader(f)
            if r["series"] == "trace" and r["engine"] == "67ae5c7"
        }


def check_image(r):
    data = r["result"]
    engine = r["name"]
    runtime = r["t"]
    if runtime == 25:
        jar = "guava" if engine == "g1" else engine
        if "jars" in data:
            require(JARS[jar] in data["jars"].values(), r["test"])
        else:
            require(data[jar + "JarSha256"].lower() == JARS[jar], r["test"])
            require(data["runtime"] == RUNTIMES[25], r["test"])
        return
    meta = data.get("metadata", data)
    require(meta["runtime"] == RUNTIMES[runtime] and not meta["serverGc"], r["test"])
    if engine == "mc":
        require(data["backend"] == "memorycache", r["test"])
        return
    if "assemblies" in meta:
        hashes = {x["name"]: x["sha256"] for x in meta["assemblies"]}
        core, driver = hashes["LoadingCache"], hashes["LoadingCache.MemoryCacheProbe"]
    else:
        core = data.get("cacheSha256") or data["cacheAssemblySha256"]
        driver = (
            data.get("probeSha256") or data.get("harnessSha256") or data["harnessAssemblySha256"]
        )
    require(
        core.lower()
        == {
            "base": BASE,
            "finalE": CORE,
            "finalH": AFTER_CLEAR,
            "finalI": RELEASE,
            "finalP": CURRENT,
        }[engine],
        (engine, r["test"]),
    )
    if r["series"] == "large-diagnostic":
        require(
            driver == "1C93C7ACDEF56A45CCF886948EF29172F9DC8F5C3599F2FF0E0D63CEBE72AC25", r["test"]
        )
    elif r["series"] != "stream":
        require(driver.lower() == r["driverSha"], (engine, r["test"], "driver"))


def check_read(r, z):
    data = r["result"]
    p = r["parameters"]
    size = p["size"]
    n = z["operations"]
    workers = z["workersOperations"]
    require(n == sum(workers) and len(workers) == p["w"] and min(workers) > 0, r["test"])
    spec = {"residents": size, "pattern": p["pattern"]}
    total = sum(HIT["expected_sum"](i, c, spec) for i, c in enumerate(workers))
    require(z["checksum"] == total and z["misses"] == 0 and z["boundsPassed"], r["test"])
    require(data["capacity"] == p["cap"] and data["expiration"] == p["x"], r["test"])
    require(data["pattern"] == p["pattern"] and data["workers"] == p["w"], r["test"])
    require(z["residentCount"] == data["residents"] == size and not data.get("failure"), r["test"])
    if r["name"] == "g1":
        require(data["concurrencyLevel"] == 1, "Guava occupancy")
    if r["name"] != "mc":
        require(z["weightedSize"] == size, r["test"])
    if p["stats"] == "on":
        require(z["hitsDelta"] == n and z["missesDelta"] == 0, r["test"])
    t = z["wallSeconds"]
    require(t >= 0.99 * p["ms"] / 1000 and z["cleanupSeconds"] >= 0, r["test"])
    row = dict(
        cost=(t + z["cleanupSeconds"]) * 1e9 / n,
        fg=t * 1e9 / n,
        operations=n,
        residents=size,
        checksum=total,
    )
    if "managedAllocatedBytes" in z:
        row["bytes"] = z["managedAllocatedBytes"] / n
        if z["processCpuTicks"] is not None:
            row["cpuNs"] = z["processCpuTicks"] * 100 / n
    if "workerAllocatedBytes" in z and z["workerAllocatedBytes"] is not None:
        row["workerBytes"] = z["workerAllocatedBytes"] / n
    if p["diag"]:
        d = z["diagnostics"]
        for field, col in [
            ("reserved", "acceptedPct"),
            ("consumed", "consumedPct"),
            ("droppedFull", "fullPct"),
            ("droppedFailed", "failedPct"),
        ]:
            if d["after"][field] is not None:
                row[col] = 100 * (d["after"][field] - d["before"][field]) / n
        if p["stats"] == "on":
            require(
                math.isclose(sum(row[k] for k in ("acceptedPct", "fullPct", "failedPct")), 100),
                r["test"],
            )
    return row


def check_write(r, s):
    _, workers, cap, width, mode, stats, target, _, _ = r["parameters"]
    batch = workers * width * 8
    n = math.ceil(target / batch) * batch
    require(s["totalOperations"] == n and s["checksum"] == (batch - 1) * n // 2, r["test"])
    require(
        s["capacity"] == cap and s["workers"] == workers and s["operationsPerWorker"] == width,
        r["test"],
    )
    require(
        s["valueMode"] == mode == "changed" and not s["statistics"] and stats == "off", r["test"]
    )
    require(s["publicBoundsHold"] and not s["backlogAfterDrain"], r["test"])
    require(s["finalEstimatedCount"] == s["finalWeightedSize"] <= cap, r["test"])
    require(math.isclose(s["timedSeconds"], s["writeSeconds"] + s["drainSeconds"]), r["test"])
    return dict(
        cost=s["timedSeconds"] * 1e9 / n,
        fg=s["writeSeconds"] * 1e9 / n,
        operations=n,
        checksum=s["checksum"],
        bytes=s["wholeProcessAllocatedBytes"] / n,
        residents=s["finalEstimatedCount"],
        contentionPerM=s["lockContentionDelta"] * 1e6 / n,
    )


def check_feature(r, s):
    case, cycles, _, _, _, cap, stats = r["parameters"]
    opts = r["result"]["options"]
    require(opts["statistics"] and stats == "on" and opts["capacity"] == cap, case)
    require(opts["cycles"] == cycles and opts["scenario"] == case, case)
    require(s["validated"] and s["finalCount"] == s["finalWeight"] <= cap, case)
    require(s["maintenanceBacklog"] == 0 and s["checksum"] > 0, case)
    calls = cycles if case.endswith("miss") or case.startswith("bulk") else 0
    require(s["backendCalls"] + s["bulkCalls"] == calls and s["operations"] == cycles + calls, case)
    return dict(
        cost=s["seconds"] * 1e9 / cycles,
        bytes=s["allocatedBytes"] / cycles,
        cpuNs=s["processCpuTicks"] * 100 / cycles,
        operations=s["operations"],
        backend=calls,
        hits=s["hits"],
        misses=s["misses"],
        checksum=s["checksum"],
        residents=s["finalCount"],
    )


def check_trace(r, s, signatures):
    t = s["result"]
    stats = t["statisticsBeforeValidation"]
    n = t["requests"]
    require((n, t["checksum"], t["canonicalTraceSha256"]) == signatures[r["test"]], r["test"])
    require(t["hits"] + t["misses"] == n and t["backendCalls"] == t["misses"], r["test"])
    require(t["hits"] == stats["hits"] and t["misses"] == stats["misses"], r["test"])
    require(
        t["validated"] and t["finalCount"] <= 1024 and not stats["maintenanceFaults"], r["test"]
    )
    return dict(
        cost=t["seconds"] * 1e9 / n,
        operations=n,
        hits=t["hits"],
        misses=t["misses"],
        hitPct=t["hits"] * 100 / n,
        checksum=t["checksum"],
        residents=t["finalCount"],
        bytes=t["deltas"]["processAllocatedBytes"] / n,
        backend=t["backendCalls"],
        policyDropsPerHit=stats["droppedReadEvents"] / t["hits"],
    )


def check_scale(r):
    data, series = r["result"], r["series"]
    if series == "stream":
        w, test, cap, ops, warm, runs = r["parameters"]
        require(cap == 65536 and ops == 262144 and (warm, runs) == (4, 5), r["test"])
        args = [test, cap, warm, runs, w, ops]
    else:
        args = r["parameters"][1]
    args = list(map(str, args))
    # The JVM stream CSV is mapped to the same checked timing/count fields.
    SCALE["costs"](dict(arguments=args, samples=data["samples"]) if r["t"] == 25 else data, args)
    results = []
    for sample in data["samples"]:
        count = sample["Operations"]
        factor = 1 if series.endswith("nested") else 1e6 / count
        row = dict(
            cost=sample["InclusiveMs"] * factor,
            fg=sample["ForegroundMs"] * factor,
            operations=count,
            checksum=sample["Checksum"],
        )
        if sample.get("AllocatedBytes") is not None:
            row["bytes"] = sample["AllocatedBytes"] / count
        if series.endswith("nested"):
            children = count * int(args[4])
            hits = children if args[5] == "warm" else 0
            require(sample["Hits"] == hits and sample["Misses"] == count + children - hits, args)
            row.update(
                hits=hits,
                misses=sample["Misses"],
                residents=count + children,
                childrenMs=sample["ChildrenMs"],
            )
        if sample.get("BackendCalls") is not None:
            row["backend"] = sample["BackendCalls"]
        results.append(row)
    return results


def costs(r, signatures):
    check_image(r)
    series = r["series"]
    raw = r["result"]["samples"]
    if series in ("hit", "net", "diag", "large", "large-diagnostic"):
        points = [check_read(r, s) for s in raw]
        unit = "ns/op"
    elif series == "control":
        data = r["result"]
        require(data["path"] == "accepted" and data["readStripeCapacity"] == 64, r["test"])
        require(data["readStripeCount"] == 1 and data["chunksPerSample"] == 8192, r["test"])
        points = []
        unit = "ns/hit"
        for s in raw:
            n = s["operations"]
            require(n == 524288 and s["checksum"] == 268173312 and s["validated"], r["test"])
            require(
                s["acceptedFraction"] == 1 and not s["misses"] and not s["finalQueued"], r["test"]
            )
            require(s["before"]["queued"] == 0 and s["after"]["queued"] == 64, r["test"])
            if data["statistics"]:
                require(s["after"]["enqueued"] - s["before"]["enqueued"] == n, r["test"])
                require(s["final"]["dequeued"] - s["before"]["dequeued"] == n, r["test"])
            factor = 1e9 / n / data["stopwatchFrequency"]
            combined = s["readTicks"] + s["cleanupTicks"]
            require(0 < combined <= s["wholeWallTicks"], r["test"])
            points.append(
                dict(
                    cost=s["readTicks"] * factor,
                    withCleanupNs=combined * factor,
                    operations=n,
                    checksum=s["checksum"],
                    acceptedPct=100,
                )
            )
    elif series.endswith("writes"):
        points = [check_write(r, s) for s in raw]
        unit = "ns/write"
    elif series == "features":
        points = [check_feature(r, s) for s in raw]
        unit = "ns/cycle"
    elif series == "trace":
        points = [check_trace(r, s, signatures) for s in raw]
        unit = "ns/request"
    else:
        points = check_scale(r)
        unit = (
            "ms/batch"
            if series.endswith("nested")
            else "ns/cycle"
            if series == "materialization"
            else "ns/op"
        )

    flags = [s.get("warmup", s.get("Warmup")) for s in raw]
    warm = sum(flags)
    require(flags == sorted(flags, reverse=True) and warm > 0, r["test"])
    require(len(flags) - warm >= 5, r["test"])
    for point, sample in zip(points, raw, strict=True):
        require(math.isfinite(point["cost"]) and point["cost"] > 0, r["test"])
        require(math.isclose(point["cost"], sample.get("incl", sample.get("ns"))), r["test"])
    row = dict(
        series=series,
        case=r["test"],
        engine=ENGINES[r["name"]],
        runtime=r["t"],
        process=r["i"] + 1,
        unit=unit,
        warmups=warm,
        measured=len(points) - warm,
        startUTC=r["start"],
    )
    row.update({k: median(p[k] for p in points[warm:]) for k in points[0]})
    return row


def summarize():
    signatures = trace_signatures()
    rows = []
    scaling = {}
    for record in records("measurements"):
        rows.append(costs(record, signatures))
        if record["t"] != 25 and record["series"] in ("stream", "materialization"):
            key = record["name"], record["t"]
            probe = record["result"]["probeSha256"].lower()
            require(scaling.setdefault(key, probe) == probe, key)
    require(len(scaling) == 4, "missing stream controls")
    counts = Counter(r["series"] for r in rows)
    require(
        counts
        == {
            "control": 20,
            "features": 35,
            "trace": 35,
            "writes": 15,
            "nested": 25,
            "extra-nested": 24,
            "hit": 90,
            "net": 40,
            "diag": 12,
            "large": 50,
            "stream": 96,
            "large-writes": 24,
            "materialization": 48,
            "resident": 16,
            "large-diagnostic": 4,
        },
        counts,
    )
    groups = defaultdict(list)
    for r in rows:
        groups[r["series"], r["case"], r["runtime"], r["engine"]].append(r["process"])
    for key, ids in groups.items():
        expected = {
            "extra-nested": 6,
            "diag": 3,
            "stream": 4,
            "large-writes": 4,
            "materialization": 3,
            "resident": 4,
            "large-diagnostic": 1,
        }.get(key[0], 5)
        require(sorted(ids) == list(range(1, expected + 1)), key)
    return rows


def render(rows):
    dest = io.StringIO()
    keys = list(dict.fromkeys(k for row in rows for k in row))
    w = csv.DictWriter(dest, fieldnames=keys, lineterminator="\n")
    w.writeheader()
    for row in rows:
        w.writerow({k: f"{v:.12g}" if isinstance(v, float) else v for k, v in row.items()})
    return dest.getvalue()


def check_simulation(folder):
    n = 100000
    workloads = ("phase-changing", "hotset-scan", "cycle", "uniform", "zipf", "scan")
    simulations = set(product((1, 2, 8, 64, 128, 1024), (20260912, 20261219), workloads))
    for item in records("simulation", folder):
        a, b = item["base"], item["candidate"]
        key = b["capacity"], b["seed"], b["workload"]
        simulations.remove(key)
        require(a["results"][:4] == b["results"][:4], key)
        for result in b["results"][:4]:
            require(result["Hits"] + result["Misses"] == n, key)
        for record in b["results"][2:4]:
            require(len(record["WindowMaximumHistory"]) == 98, key)
    require(not simulations, simulations)


def check_quality():
    check_simulation(ROOT)
    check_occupancy(ROOT)
    transitions = set(product(range(6), range(21), (0, 256, 512, 1024, 4096, 8192, 32768, 131072)))
    check = runpy.run_path(str(OLD / "verify.py"))["check_shift"]
    for data in records("transition"):
        result = data["result"]
        require(result["cacheSha256"].lower() == CORE, data["i"])
        for s in result["samples"]:
            transitions.remove((data["i"], s["Round"], s["Shift"]))
            require(s["Warmup"] == (s["Round"] < 3), s)
            row = dict(
                firstReads=s["First"],
                offset=s["Offset"],
                sample=s["Round"] + 1,
                operations=s["First"] + s["Shift"],
                checksum=s["Checksum"],
                replacements=s["Replacements"],
                dropped=s["Dropped"],
                old=s["FirstKept"],
                second=s["NextKept"],
                idle=s["IdleKept"],
            )
            check(row, ("shift", s["Shift"], "0.5", data["i"] + 1))
    require(not transitions, "missing locality measurements")


def check_occupancy(folder):
    signatures = trace_signatures()
    cases = [(c, "native") for c in ("zipf", "uniform", "hotset-scan", "cycle", "phase")]
    occupancy = set(product(cases + [("uniform", "periodic")], range(1, 4), range(11)))
    with (folder / "occupancy.csv").open() as src:
        for r in csv.DictReader(src):
            case = r["case"]
            occupancy.remove(((case, r["mode"]), int(r["process"]), int(r["sample"])))
            require(int(r["warmup"]) == (int(r["sample"]) < 6), case)
            n, total, digest = signatures[case]
            require(int(r["hits"]) + int(r["misses"]) == n and int(r["checksum"]) == total, case)
            require(r["inputHash"] == digest and int(r["observations"]) == n // 257, case)
            require(0 <= int(r["over"]) <= n // 257, case)
            require(0 < int(r["after"]) <= 1024 and int(r["peak"]) <= 1280, case)
    require(not occupancy, "missing occupancy runs")


def check_memory(folder=ROOT, core=CORE):
    expected = set(product((8, 10), ("size", "weight", "ttl", "stats"), range(2)))
    for entry in records("heap", folder):
        t, mode = entry["t"], entry["test"]
        expected.remove((t, mode, entry["i"]))
        r = entry["result"]
        require(r["cache"].lower() == core and r["runtime"] == RUNTIMES[t], mode)
        require(r["mode"] == mode and r["n"] == 65536 and len(r["samples"]) == 6, mode)
        for i, s in enumerate(r["samples"]):
            require(s["warmup"] == (i == 0) and s["checksum"] == 65536 * 65537 // 2, mode)
            for field in ("filled", "hit", "clear", "disposed"):
                require(s[field + "B"] == (s[field] - s["empty"]) / r["n"], mode)
    require(not expected, expected)


def latency_summary():
    expected = set(
        product((8, 10), ("interleaved", "partitioned"), ("base", "finalE"), range(1, 7))
    )
    rows = []
    for entry in records("latency"):
        job = entry["job"]
        r = entry["result"]
        t, layout, engine = job["t"], job["layout"], job["build"]
        expected.remove((t, layout, engine, job["pair"]))
        require(r["dll"] == (BASE if engine == "base" else CORE), job)
        require(r["runtime"] == RUNTIMES[t] and r["loads"] == 0, job)
        require(r["capacity"] == 1024 and r["concurrency"] == 4 and r["operations"] == 1000000, job)
        require(
            len(r["times"]) == 38
            and min(r["times"]) > 0
            and r["separate"] == (layout == "partitioned"),
            job,
        )
        require([s["round"] for s in r["records"]] == [1, 34, 35, 36, 37, 38], job)
        for sample in r["records"]:
            hist = sorted((int(k), v) for k, v in sample["histogram"].items())
            require(sum(v for _, v in hist) == 1000000 and min(v for _, v in hist) > 0, job)

            def quantile(target):
                seen = 0
                for duration, n in hist:
                    seen += n
                    if seen >= target:
                        return duration * 1e9 / r["frequency"]
                raise ValueError(target)

            rows.append(
                dict(
                    **job,
                    iteration=sample["round"],
                    p50=quantile(500000),
                    p95=quantile(950000),
                    p99=quantile(990000),
                    p999=quantile(999000),
                )
            )
    require(not expected, expected)
    return rows


def check_diagnostics():
    versions = ("finalE", "NoEC", "StartOnly", "BothBounds")
    expected = set(product(versions, range(4), (1, 10)))
    images = {"finalE": CORE}
    for item in records("attribution"):
        tag, t, i, workers, *args = item["key"]
        expected.remove((tag, i, workers))
        r = item["result"]
        require(args == ["stream-get", 65536, 262144, 4, 5] and t == 10, tag)
        require(r["runtime"] == RUNTIMES[10] and not r["serverGc"], tag)
        image = r["cacheSha256"].lower()
        require(images.setdefault(tag, image) == image, tag)
        costs = SCALE["costs"](r, ["stream-get", "65536", "4", "5", str(workers), "262144"])
        require(len(costs) == 5, tag)
        for s in r["samples"]:
            require(math.isclose(s["ns"], s["InclusiveMs"] * 1e6 / s["Operations"]), tag)
            require(math.isclose(s["bytes"], s["AllocatedBytes"] / s["Operations"]), tag)
    require(not expected and len(set(images.values())) == 4, "missing attribution controls")

    expected = set(
        product(("Caffeine", "0.5", "direct"), (1, 10), ("get", "put"), range(1, 4), range(9))
    )
    with (ROOT / "stream-occupancy.csv").open() as f:
        for r in csv.DictReader(f):
            key = r["engine"], int(r["workers"]), r["op"], int(r["process"]), int(r["round"])
            expected.remove(key)
            require(int(r["calls"]) == (262144 if key[2] == "get" else 0), key)
            require(int(r["checksum"]) == 262144 * 262143 // 2, key)
            require(int(r["n"]) == 262144 // 257 and 0 <= int(r["over"]) <= int(r["n"]), key)
            require(0 < int(r["minimum"]) <= float(r["mean"]) <= int(r["peak"]), key)
            require((int(r["peak"]) > 65536) == (int(r["over"]) > 0), key)
            require(int(r["final"]) == 65536 and int(r["atJoin"]) > 0 and float(r["ns"]) > 0, key)
            require(int(r["contentions"]) >= 0 if key[0] == "0.5" else not r["contentions"], key)
    require(not expected, "missing stream occupancy samples")


def check_writer_controls():
    names = ("finalE", "FifoBound", "Prebuilt", "ColdCommit", "Registry", "Combined")
    expected = set(product(names, range(2), (1, 10), ("stream-get",)))
    expected.update(product(names[:3], range(2), (1, 10), ("stream-put",)))
    images = {"finalE": CORE}
    for r in records("writer-controls", CANDIDATE):
        tag, t, i, w, test, *args = r["key"]
        expected.remove((tag, i, w, test))
        data = r["result"]
        require(t == 10 and args == [65536, 262144, 4, 5], r["key"])
        require(data["runtime"] == RUNTIMES[10] and not data["serverGc"], tag)
        sha = data["cacheSha256"].lower()
        require(images.setdefault(tag, sha) == sha, tag)
        values = SCALE["costs"](data, [test, "65536", "4", "5", str(w), "262144"])
        require(len(values) == 5, tag)
        for s in data["samples"]:
            require(math.isclose(s["ns"], s["InclusiveMs"] * 1e6 / s["Operations"]), tag)
    require(not expected and len(set(images.values())) == 6, "missing writer controls")
    traces = {"get1", "get10", "put1", "put10", "zipf", "uniform"}
    for r in records("contention", CANDIDATE):
        traces.remove(r["scenario"])
        require(
            not any(r[k] for k in ("missed", "EventsLost", "overlap", "stale", "orphan")),
            r["scenario"],
        )
        require(sum(s["count"] for s in r["sites"]) == r["count"], r["scenario"])
        require(math.isclose(sum(s["ms"] for s in r["sites"]), r["ms"]), r["scenario"])
    require(not traces, traces)


def check_working_sets():
    mixes = (
        "recent-1",
        "recent-3",
        "recent-7",
        "recent-sparse",
        "recent-long",
        "hot-scan",
        "fixed",
        "cycle",
        "uniform",
        "shift",
        "alternating",
        "full-working-set",
    )
    reference = {}
    tags = ("before", "floor", "positive", "majority", "candidate")
    expected = set(product(tags, mixes, (513, 1024, 4096, 65536), (7219, 20261219)))
    for r in records("working-sets", CANDIDATE):
        tag, cap = r["tag"], r["cap"]
        key = (r["mix"], cap, r["seed"])
        expected.remove((tag, *key))
        require(cap == r["high"] and r["span"] == 10 * cap and len(r["samples"]) == 5, key)
        for i, s in enumerate(r["samples"]):
            signature = s["checksum"], s["wanted"]
            require(reference.setdefault((key, i), signature) == signature, key)
            require(s["hits"] + s["misses"] == r["span"] and 1 <= s["after"] <= cap, key)
            require(0 <= s["retained"] <= min(s["wanted"], s["hits"]), key)
            require(s["before"] == (r["samples"][i - 1]["after"] if i else (cap + 99) // 100), key)
    require(not expected, "missing working sets")


def check_alternatives():
    # These are diagnostic timings. Some prototypes deliberately remove
    # required behavior and must never count as release measurements.
    studies = {
        "stripeBound": (12, 4, 5),
        "segmentedH": (12, 3, 5),
        "entryOnlyI": (8, 4, 5),
        "segMixH": (8, 3, 4),
        "entryMixedI": (6, 3, 4),
        "costChurnH": (14, 6, 5),
    }
    images = {}
    counts = Counter()
    seen = set()
    for r in records("alternatives", CANDIDATE):
        study = r["study"]
        counts[study] += 1
        _, warm, measured = studies[study]
        key = (study, r["name"], r["test"], r["workers"], r["process"])
        require(key not in seen, key)
        seen.add(key)
        require(images.setdefault(r["name"], r["image"]) == r["image"] != RELEASE, key)
        costs = r["elapsedNsPerOp"]
        require(r["warmups"] == warm and len(costs) == warm + measured, key)
        require(all(0 < x < math.inf for x in costs), key)
        if r["test"] in ("get", "put"):
            require(
                len(r["droppedPct"]) == len(costs) and all(0 <= x <= 100 for x in r["droppedPct"]),
                key,
            )
    require(counts == {k: v[0] for k, v in studies.items()}, "pilot totals")


def check_adaptation():
    seeds = (7219, 20261219)
    tests = {
        "gateQ": ((65536,), seeds, 20, 5),
        "smallQ": ((1024, 16384, 32768), seeds, 20, 5),
        "relief": ((4096, 32768), seeds, 20, 5),
        "horizonQ": ((513, 1024, 1536, 2048, 3072, 4096, 8192), seeds + (104729,), 9, 14),
        "width": ((1024, 4096, 16384), seeds, 36, 12),
    }
    images = {
        "majority": AFTER_CLEAR,
        "candidate": RELEASE,
        "half": "1d5ab65061728d6b4aa2d486b857c9042b42978f9d71625755d98d06564599fd",
        "any": "2d42d8806245f51df4b7e4df5da5d46c3725b915c27c794ea3e5674a51ba9907",
    }
    groups = defaultdict(set)
    for r in records("changes", CANDIDATE):
        name = r["group"]
        cap, span = r["cap"], r["span"]
        key = (r["mix"], cap, r["seed"])
        periods = tests[name][3]
        require(key not in groups[name] and span == 10 * cap and r["w"] == (cap + 99) // 100, key)
        groups[name].add(key)
        require(len(r["checksums"]) == periods, key)
        for tag, image in images.items():
            if name in ("gateQ", "smallQ") and tag in ("half", "any"):
                continue
            run = r[tag]
            require(run["hash"] == image and run["high"] == cap, key)
            require(len(run["hits"]) == periods and len(run["window"]) == periods + 1, key)
            require(all(0 <= hits <= span for hits in run["hits"]), key)
            require(run["window"][0] == r["w"] and all(1 <= w <= cap for w in run["window"]), key)
            require(
                0 <= run["dropped"] <= run["dropped"] + run["enqueued"] <= sum(run["hits"]), key
            )
    for name, (sizes, inputs, count, _) in tests.items():
        mixes = {key[0] for key in groups[name]}
        require(len(mixes) == count and groups[name] == set(product(mixes, sizes, inputs)), name)


def check_concurrent_cases(folder=CANDIDATE, core=RELEASE):
    suites = set(product((8, 10), ("foreground", "churn", "hist", "global")))
    flags = (False, True)
    for run in records("checks", folder):
        meta, cases, kind = run["config"], run["cases"], run["suite"]
        t = int(meta["version"].split(".")[0])
        suites.remove((t, kind))
        require(".NET " + meta["version"] == RUNTIMES[t] and meta["sha"] == core, kind)
        if kind == "foreground":
            expected = set(
                product(
                    ("manual", "loading", "async", "async-loading", "task"),
                    ("none", "write", "access"),
                    map(str, flags),
                    range(5),
                )
            )
            for r in cases:
                expected.remove((r["mode"], r["expiry"], r["stats"], int(r["round"])))
                require(r["sha256"] == core and r["version"] == meta["version"], kind)
                require(
                    int(r["hits"]) == 262144
                    and int(r["checksum"]) == 262144 * 1025 // 2
                    and int(r["bytes"]) == 0,
                    kind,
                )
        elif kind == "churn":
            expected = set(product((1, 10), flags, flags, (1, 31, 1024, 65536), range(3)))
            for i, r in enumerate(cases):
                start, stage = r["initial"], i % 3
                expected.remove((r["workers"], r["useAsync"], r["collisions"], start, stage))
                cap = (start, max(1, start // 4), start)[stage]
                n = (stage + 1) * (131072 if start == 65536 else 24576)
                require(r["cap"] == cap and r["inserted"] == n and r["Evictions"] == n - cap, kind)
                require(0 < r["loads"] <= min(n, r["misses"]) and r["hits"] >= 0, kind)
        else:
            expected = set(product(("Int32", "String", "Wide"), flags, flags, flags))
            require(
                (meta["workers"], meta["ops"], meta["keys"], meta["rounds"]) == (4, 2, 3, 2048),
                kind,
            )
            for r in cases:
                expected.remove((r["type"], r["asyncMode"], r["timed"], r["collision"]))
                require(0 < r["overlap"] <= 2048 and r["pairs"] >= r["overlap"], kind)
                require(r["perKey"] == 6144 and sum(r["histogram"]) == 16384, kind)
                require((r["viewCount"] > 0) == r["asyncMode"], kind)
                if kind == "global":
                    require(r["histogram"][4] >= 2048, kind)
        require(not expected, kind)
    require(not suites, "missing validation runs")


def checked_stream(r, image, driver, warm):
    tag, t, _, workers, cap, adds, op, reads = r["key"]
    samples = r["samples"]
    require(len(samples) == warm + 5, tag)
    for i, s in enumerate(samples):
        require(s["sample"] == i and s["warmup"] == (i < warm), tag)
        require(
            s["hash"] == image and s["runtime"] == RUNTIMES[t].removeprefix(".NET ").split("+")[0],
            tag,
        )
        require(s["driver"] == driver, tag)
        require(
            (s["workers"], s["capacity"], s["adds"], s["get"], s["reads"])
            == (workers, cap, adds, op == "get", reads),
            tag,
        )
        require(
            s["operations"] == adds * (1 + reads) and s["checksum"] == adds * (adds - 1) // 2, tag
        )
        require(
            s["hits"] + s["misses"] == adds * reads and s["calls"] == (adds if op == "get" else 0),
            tag,
        )
        require(s["evictions"] == adds and s["weight"] == cap, tag)
        require(0 < s["fg"] <= s["ticks"] and s["frequency"] > 0, tag)
        require(math.isclose(s["ns"], 1e9 * s["ticks"] / s["frequency"] / s["operations"]), tag)
        require(math.isclose(s["pct"], 100 * s["hits"] / max(1, adds * reads)), tag)
        if t == 10:
            require(math.isclose(s["dropPct"], 100 * s["dropped"] / max(1, s["hits"])), tag)
    return samples


def check_writer_progress():
    images = {
        "finalI": RELEASE,
        "QueueI": "cede8c3736db3af992b007a6ad7381713545c0bed7c9295a8d244af853a9f785",
        "YieldI": "0e8b3d1faa715f05be560833f44acd7d54be0098b34827f62cfdcbe2a46e8b15",
        "ParkI": "3ca55d33087165287bf0558e89542ba5ffe974a685d0f73894780274be650aad",
    }
    driver = "674a64b5afb154f0fee11a113d2d5a69d6b9989aa997c00dacf4ff377f8520c3"
    expected = set(
        product(images, (10,), range(2), (10,), (65536,), (262144,), ("get", "put"), (0, 7))
    )
    for r in records("writer-progress", CANDIDATE):
        key = tuple(r["key"])
        expected.remove(key)
        for s in checked_stream(r, images[key[0]], driver, 4):
            spans = s["progress"]
            require(len(spans) == 10 and s["groups"] == 1030 and s["cpu"] > 0, key)
            require(
                all(
                    0 <= x["first"] < x["last"] <= s["fg"]
                    and 0 < x["worst"] <= x["last"] - x["first"]
                    for x in spans
                ),
                key,
            )
            require(0 < s["p50"] <= s["p99"] <= s["max"] == max(x["worst"] for x in spans), key)
    require(not expected, "missing writer progress records")


def interleaved(folder=CANDIDATE):
    images = {
        "finalE": CORE,
        "finalH": AFTER_CLEAR,
        "finalI": RELEASE,
        "caffeine": JARS["caffeine"],
        "direct": JARS["caffeine"],
    }
    counts = {131072: 4, 1048576: 3}
    expected = set(product(images, (1, 10), ("get", "put"), range(4), (131072,)))
    expected.update(
        product(("finalE", "finalI", "caffeine"), (1, 10), ("get",), range(3), (1048576,))
    )
    if folder == PARALLEL:
        images = {"finalP": CURRENT}
        expected = set(product(images, (1, 10), ("get", "put"), range(4), (131072,)))
        expected.update(product(images, (1, 10), ("get",), range(3), (1048576,)))
    drivers = {10: MIXED_DRIVER}
    result = []
    for r in records("interleaved", folder):
        tag, t, process, workers, cap, adds, op, reads = r["key"]
        expected.remove((tag, workers, op, process, adds))
        require(cap == 65536 and reads == 7 and t == (10 if tag.startswith("final") else 25), tag)
        warm = counts[adds]
        driver = drivers.setdefault(t, r["samples"][0]["driver"])
        samples = checked_stream(r, images[tag], driver, warm)
        fields = ["ns", "pct"] + (["dropPct", "contention", "allocated"] if t == 10 else [])
        row = dict(engine=tag, runtime=t, workers=workers, adds=adds, op=op, process=process + 1)
        row.update({k: median(s[k] for s in samples[warm:]) for k in fields})
        result.append(row)
    require(not expected, "missing interleaved controls")
    return result


def candidate_rows(folder=CANDIDATE, image="finalI"):
    signatures = trace_signatures()
    rows = []
    expected = set(
        product(
            ("stream",),
            ("stream-get-w1", "stream-get-w10", "stream-put-w1", "stream-put-w10"),
            (8, 10),
            range(4),
        )
    )
    expected.update(
        product(
            ("large-writes",),
            ("large-65536-w1", "large-65536-w10", "large-262144-w10"),
            (10,),
            range(4),
        )
    )
    expected.update(
        product(
            ("features",),
            ("size-churn", "mixed", "sync-miss", "async-completed-miss", "bulk-sync", "bulk-async"),
            (10,),
            range(5),
        )
    )
    expected.update(
        product(
            ("trace",),
            ("zipf", "hotset-scan", "phase", "uniform", "cycle", "burst", "tail"),
            (10,),
            range(5),
        )
    )
    if folder == CANDIDATE:
        before = set(
            product(
                ("stream",),
                ("stream-get-w1", "stream-get-w10", "stream-put-w1", "stream-put-w10"),
                (10,),
                range(3),
            )
        )
        before.update(product(("features",), ("size-churn", "mixed"), (10,), range(3)))
        before.update(product(("trace",), ("zipf", "cycle", "uniform"), (10,), range(3)))
        for r in records("before", CANDIDATE):
            require(r["name"] == "finalH", r["test"])
            before.remove((r["series"], r["test"], r["t"], r["i"]))
            rows.append(costs(r, signatures))
        require(not before, "missing post-Clear controls")
    for r in records("measurements", folder):
        require(r["name"] == image, r["test"])
        if folder == PARALLEL and r["series"] == "stream":
            drivers = {
                8: "37baa1c5dcb10f1dcecb926e7d4d9c25e7a8545ee4e748561996aced32b58a4d",
                10: "33fe8fd2b92d04d819111d2a7aff8875ce6f078ef815068577ccd67b7153ff7c",
            }
            require(r["result"]["probeSha256"].lower() == drivers[r["t"]], r["test"])
        expected.remove((r["series"], r["test"], r["t"], r["i"]))
        rows.append(costs(r, signatures))
    require(not expected, "missing final runs")
    return rows


def check_direct():
    traces = trace_signatures()
    expected = set(product(("size-churn", "uniform", "cycle", "zipf", "hotset-scan"), range(3)))
    for r in records("direct", CANDIDATE):
        case, i = r["key"]
        expected.remove((case, i))
        require(
            r["hash"]["caffeine"] == JARS["caffeine"] and r["jdk"].startswith("openjdk 25.0.5.1 "),
            case,
        )
        require(
            r["hash"]["driver"]
            == "a747ab3e3be145d3278c870d9b70d6a7bb7eaa50a1dcafbc40a56ffd38b96c7a",
            case,
        )
        result = r["result"]
        samples = result["samples"]
        require(len(samples) >= 8, case)
        for j, s in enumerate(samples):
            ops = s["operations"]
            require(s["warmup"] == (j < len(samples) - 5) and ops == 524288, case)
            if case == "size-churn":
                require(result["cacheSha256"] == JARS["caffeine"] and len(samples) == 11, case)
                require(s["validated"] and s["name"] == case and s["index"] == j, case)
                require(s["finalCount"] == s["maximum"] == s["finalWeight"] == 1024, case)
                require(s["hits"] == s["misses"] == s["backendCalls"] == 0, case)
                elapsed = s["seconds"] * 1e9
            else:
                require((ops, s["checksum"], result["inputSha256"]) == traces[case], case)
                require(s["residents"] == 1024 and s["hits"] + s["misses"] == ops, case)
                require(
                    s["backendCalls"] == s["misses"]
                    and math.isclose(100 * s["hits"] / ops, s["hit"]),
                    case,
                )
                # Trace latency ends before cleanup on both runtimes.
                elapsed = s["foregroundNs"]
                require(0 < elapsed <= s["inclusiveNs"], case)
            require(elapsed > 0 and math.isclose(s["incl"], elapsed / ops), case)
    require(not expected, "missing direct controls")


def check_boundaries(folder=CANDIDATE):
    current = folder == PARALLEL
    images = (
        {"finalP": CURRENT}
        if current
        else {"caffeine": JARS["caffeine"], "direct": JARS["caffeine"], "finalI": RELEASE}
    )
    expected = set(product(images, range(3)))
    harness = {}
    for r in records("bounds", folder):
        tag, i = r["key"]
        expected.remove((tag, i))
        engine = tag if tag.startswith("final") else "caffeine"
        require(r["image"] == images[tag], tag)
        require(harness.setdefault(engine, r["harness"]) == r["harness"], tag)
        require(len(r["samples"]) == 11, tag)
        for j, s in enumerate(r["samples"]):
            require(s["i"] == j and s["warmup"] == (j < 6), tag)
            require(len(s["counts"]) == 524288 // 257, tag)
            require(0 < min(s["counts"]) <= max(s["counts"]) <= 4096, tag)
            if current:
                require(max(s["counts"]) <= 1280 and s["after"] == 1024, tag)
            require(
                0 < s["after"] <= 1024 and 0 < s["join"] <= 4096 and 0 < s["evictions"] <= 524288,
                tag,
            )
    require(not expected, "missing capacity controls")

    expected = set(product((AFTER_CLEAR, RELEASE), ("get10", "mix10", "pmix10")))
    if current:
        expected = set(product((CURRENT,), ("get10", "put10", "mix10", "pmix10")))
    for r in records("ownership", folder):
        key = r["image"], r["case"]
        expected.remove(key)
        require(r["span"] > 0 and r["ms"] > 0 and r["count"] > 0, key)
        require(not any(r[k] for k in ("overlap", "stale", "orphan", "EventsLost", "missed")), key)
        for kind in ("sites", "monitors"):
            require(sum(x["count"] for x in r[kind]) == r["count"], key)
            require(math.isclose(sum(x["ms"] for x in r[kind]), r["ms"]), key)
    require(not expected, "missing ownership traces")


def check_control_tails(folder=CANDIDATE):
    with (folder / "service.csv").open() as stream:
        arms = {
            (int(r["runtime"]), r["label"]): r
            for r in csv.DictReader(stream)
            if r["label"].startswith("aa-")
        }
    require(len(arms) == 12, "A/A control count")
    with (folder / "control-tails.csv").open() as stream:
        for row in csv.DictReader(stream):
            key = int(row["runtime"]), row["label"]
            arm = arms.pop(key)
            counts = [int(row[f"s{i}"]) for i in range(30)]
            require(arm["rawSha256"] == row["rawSha256"] and arm["backend"] == "control", key)
            require(0 < float(row["p50_us"]) <= float(row["p99_us"]), key)
            require(math.isclose(float(row["p99_us"]), float(arm["p99Microseconds"])), key)
            require(min(counts) >= 0 and sum(counts) == int(arm["Completed"]) // 100 == 600, key)
            require(sum(sorted(counts)[-3:]) == int(row["topThree"]), key)
            require(1 <= int(row["longestRun"]) <= sum(counts), key)
    require(not arms, "missing A/A tail records")


def check_pressure_trials():
    # These disposable images vary a single part of the writer protocol.
    # Never include them in release timing or in the paired gate.
    plans = {
        "capNpure": ("VictimM FullN BoundN WideN TurnN", (10,), 2),
        "timersOpure": ("AdaptO LatchO NoTimerO RetryO", (10,), 2),
        "directPpure": ("EagerP InlineP RacesO LocalP", (1, 10), 1),
        "soloP": (
            "KeysP SoloVictimP SoloGateP SoloBothP SoloFrontP SoloLockP finalI RacesO",
            (1,),
            3,
        ),
    }
    expected = set()
    for key, (names, workers, runs) in plans.items():
        cases = ["stream-put"] if key == "soloP" else ["stream-get", "stream-put"]
        expected.update(product([key], names.split(), range(runs), workers, cases))
    images = {"finalI": RELEASE}
    for row in records("development", PARALLEL):
        label, result = row["experiment"], row["result"]
        name, t, process, workers, case, cap, adds, warm, runs = row["key"]
        expected.remove((label, name, process, workers, case))
        require((cap, adds, t) == (65536, 262144, 10) and result["runtime"] == RUNTIMES[t], name)
        require((warm, runs) == ((5, 7) if label == "soloP" else (4, 5)), label)
        image = result["cacheSha256"].lower()
        require(images.setdefault(name, image) == image and image != CURRENT, name)
        require(
            result["probeSha256"].lower()
            == "104e9327305257c1682fba9ccfd23995bf9260a7e8fc876d7e64acfaadaf644d",
            name,
        )
        SCALE["costs"](result, list(map(str, (case, cap, warm, runs, workers, adds))))
    require(not expected and len(set(images.values())) == len(images), "development runs")

    # Compare the same identities in pure and interleaved pressure tests.
    variants = ("finalP", "RelayQ", "HelpQ", "BackgroundQ", "ReopenQ")
    expected = set(product(variants, range(2), ("get", "put"), (0, 7)))
    images = {"finalP": CURRENT}
    for row in records("pressure", PARALLEL):
        tag, t, i, workers, *args = row["key"]
        require((t, workers) == (10, 10), tag)
        if "result" in row:
            result = row["result"]
            case, cap, adds, warm, runs = args
            expected.remove((tag, i, case.removeprefix("stream-"), 0))
            require((cap, adds, warm, runs) == (65536, 262144, 4, 5), tag)
            require(result["runtime"] == RUNTIMES[t], tag)
            image = result["cacheSha256"].lower()
            require(images.setdefault(tag, image) == image, tag)
            require(
                result["probeSha256"].lower()
                == "33fe8fd2b92d04d819111d2a7aff8875ce6f078ef815068577ccd67b7153ff7c",
                tag,
            )
            SCALE["costs"](result, list(map(str, (case, cap, warm, runs, workers, adds))))
        else:
            cap, adds, op, reads = args
            expected.remove((tag, i, op, reads))
            require((cap, adds, reads) == (65536, 131072, 7), tag)
            checked_stream(row, images[tag], MIXED_DRIVER, 4)
    require(not expected and len(set(images.values())) == len(variants), "pressure trials")


def check_cost():
    controls = (
        ("finalP", 10, "one"),
        ("finalP", 10, "isolated"),
        ("finalP", 1, "one"),
        ("finalI", 10, "one"),
    )
    expected = set(product(controls, ("get", "put"), (0, 7)))
    for row in records("cost", PARALLEL):
        name, workers, sharing, counters, op, reads, adds, warm, runs = row["key"]
        expected.remove(((name, workers, sharing), op, reads))
        require((adds, warm, runs, counters) == (262144, 4, 5, "counters"), name)
        require(len(row["samples"]) == warm + runs, name)
        for i, s in enumerate(row["samples"]):
            require(s["hash"] == (CURRENT if name == "finalP" else RELEASE), name)
            require(s["runtime"] == "10.0.16" and s["record"] and not s["server"], name)
            require(
                s["driver"] == "ac6babd3760db1a4b6471f65b32d4afb91fa48b7a6124d4d2b3c326fec31feee",
                name,
            )
            require(s["sample"] == i and s["warmup"] == (i < warm), name)
            require(s["isolated"] == (sharing == "isolated") and s["workers"] == workers, name)
            require((s["adds"], s["reads"], s["get"]) == (adds, reads, op == "get"), name)
            require(
                s["operations"] == adds * (1 + reads) and s["checksum"] == adds * (adds - 1) // 2,
                name,
            )
            require(s["hits"] + s["misses"] == adds * reads and s["evictions"] == adds, name)
            require(
                s["capacity"] == s["weight"] == 65536
                and s["calls"] == (adds if op == "get" else 0),
                name,
            )
            require(0 < s["fg"] <= s["ticks"] and s["gcMs"] >= 0 and s["cpu"] > 0, name)
            require(0 < s["p50"] <= s["p99"] <= s["max"] and len(s["progress"]) == workers, name)
            require(all(0 <= p["first"] < p["last"] <= s["fg"] for p in s["progress"]), name)
            require(max(p["worst"] for p in s["progress"]) == s["max"], name)
            require(s["groups"] == (1024 if workers == 1 else 1030), name)
    require(not expected, "missing contention controls")


def check_policy_replay():
    mixes = "stream edge alternating full-working-set shift cycle cyc8 uniform hot dual".split()
    expected = set(
        product((1024,), (7219, 20261219, 419), ("cyc8",), (0, 32), ("reference", "empty"))
    )
    expected.update(product((65536,), (7219, 20261219), mixes, (0,), ("fifo", "unit")))
    checksums = {}
    for r in records("replay", PARALLEL):
        key = r["cap"], r["seed"], r["mix"], r["cadence"]
        expected.remove((*key, r["mode"]))
        cap = r["cap"]
        require(r["hash"] == CURRENT and r["high"] == cap and r["span"] == cap * 10, key)
        require(len(r["samples"]) == (51 if cap == 1024 else 5), key)
        current = [s["checksum"] for s in r["samples"]]
        require(checksums.setdefault(key, current) == current, key)
        for s in r["samples"]:
            require(s["hits"] + s["misses"] == r["span"], key)
            require(0 <= s["retained"] <= s["wanted"] <= r["span"], key)
            require(0 < s["before"] <= cap and 0 < s["after"] <= cap, key)
    require(not expected, "missing policy controls")


def check_loading_controls():
    with (PARALLEL / "controls.json").open() as stream:
        results = json.load(stream)
    require([s["runtime"] for s in results] == [8, 10], "missing runtime controls")
    for s in results:
        require(
            len(s["rejected"]) == len(set(s["rejected"])) == 23
            and s["rejected"] == results[0]["rejected"],
            "admission mutations",
        )
        expected = {"backend-error": 0, "wrong-value": 0, "stuck-backend": -6}
        for c in s["controls"]:
            fault = c["fault"]
            require(c["exitCode"] == expected.pop(fault) and len(c["rawSha256"]) == 64, fault)
            require(
                c["all800OutcomesRetained"]
                and c["cleanupDrained"]
                and c["validatorRejectedWithoutFaultFlag"],
                fault,
            )
        require(not expected, "missing fault control")


def check_stability():
    from statistics import linear_regression, mean

    with (PARALLEL / "soak.csv").open() as stream:
        fixtures = list(csv.DictReader(stream))
    archived = {(r["runtime"], r["workload"], r["statistics"]): r for r in fixtures}
    require(len(archived) == len(fixtures) == 12, "soak records")
    expected = {8, 10}
    for row in records("stability", PARALLEL):
        t = row["t"]
        expected.remove(t)
        require(row["formal"] and row["status"] == "passed" and row["core"] == CURRENT, t)
        require(
            row["manifests"]["source"]
            == "b50bdefa4c18236af795dfc78a2fcbe86737836db437c712b1739cc1f94ad801",
            t,
        )
        steps = {"runtime-info", "runtime-list", "soak"}
        if t == 10:
            steps.add("endurance")
        require(
            set(row["commands"]) == steps and row["commands"]["soak"]["elapsedSeconds"] >= 1800, t
        )
        require(all(c["exitCode"] == 0 for c in row["commands"].values()), t)
        cases = set(product(("access-only", "mixed", "features"), (False, True)))
        for case in row["soaks"]:
            s, w, end = case["start"], case["work"], case["end"]
            workload = s.get("Scenario", "features")
            cases.remove((workload, s["statistics"]))
            proof = archived.pop((s["Runtime"], workload, str(s["statistics"])))
            require(proof["rawSha256"] == case["fileSha"] and proof["result"] == end["Event"], t)
            require(
                int(proof["operations"]) == w["Operations"]
                and float(proof["seconds"]) == w["ElapsedSeconds"],
                t,
            )
            require(s["CoreModule"] == "7dc29c56-5ebf-45a3-80e5-ab7362beac02", t)
            require(
                s["Runtime"] == row["expectedRuntime"] == RUNTIMES[t] and s["seconds"] == 1800, t
            )
            require(
                w["Operations"] > 0
                and w["Event"] == "workload-complete"
                and end["Event"] == "passed",
                t,
            )
            require(end["ElapsedSeconds"] >= w["ElapsedSeconds"] >= 1800, t)
        require(not cases, "missing fixture")
        if t == 8:
            continue
        data = row["endurance"]
        start, end = data["start"], data["terminal"]
        require(
            start["formal"]
            and start["Runtime"] == RUNTIMES[10]
            and start["CacheAssemblySha256"].lower() == CURRENT,
            t,
        )
        require(row["commands"]["endurance"]["elapsedSeconds"] >= 28800, t)
        require(
            (
                start["Profile"],
                start["Seed"],
                start["Capacity"],
                start["Workers"],
                start["BatchOperations"],
            )
            == ("v1-endurance-1", 20260916, 256, 8, 64),
            t,
        )
        require(
            (start["seconds"], start["warmupCycles"], start["cycleSeconds"]) == (28800, 4, 300), t
        )
        require(end["formal"] and end["Event"] == "passed" and end["ElapsedSeconds"] >= 28800, t)
        require(data["maxPeak"] <= 4 and data["maxQueue"] <= 64, t)
        samples = data["retention"]
        require(len(data["cycles"]) == end["Cycles"] == len(samples), t)
        total = old = elapsed = 0
        for i, (cycle, sample) in enumerate(zip(data["cycles"], samples)):
            require(
                i == cycle["cycle"] == sample["cycle"]
                and cycle["Operations"] == sample["Operations"] > total,
                i,
            )
            require(elapsed < cycle["ElapsedSeconds"] <= sample["ElapsedSeconds"], i)
            require(
                sample["Event"] == "retention"
                and sample["PostDisposeManagedBytes"] > 0
                and sample["Clears"] > 0
                and sample["Rejections"] >= 0,
                i,
            )
            require(not (old and sample["OldTargetsAlive"]), "surviving roots")
            total, old, elapsed = (
                sample["Operations"],
                sample["OldTargetsAlive"],
                sample["ElapsedSeconds"],
            )
        samples = samples[4:]
        require(end["Operations"] == total and end["RetentionSamples"] == len(samples) >= 60, t)
        windows = [samples[i : i + 5] for i in range(0, len(samples) - 4, 5)]
        retained = [median(x["PostDisposeManagedBytes"] for x in window) for window in windows]
        times = [mean(x["ElapsedSeconds"] for x in window) for window in windows]
        growth = max(retained) - retained[0]
        slope = linear_regression(times, retained).slope * 3600
        require(
            retained[0] == end["baseline"]
            and growth == end["maximumWindowGrowth"] <= max(16 * 1024**2, retained[0] * 0.25),
            t,
        )
        # The log samples the monotonic clock again after storing each internal timestamp.
        require(
            math.isclose(slope, end["slopeBytesPerHour"], abs_tol=1)
            and max(slope, end["slopeBytesPerHour"]) <= 1024**2,
            t,
        )
        print(
            f"Verified 12 soaks and {total:,} endurance operations with {len(windows)} full retention windows."
        )
    require(not expected and not archived, "missing soak runtime")


def verify_parallel():
    check_stability()
    check_control_tails(PARALLEL)
    check_loading_controls()
    check_simulation(PARALLEL)
    check_occupancy(PARALLEL)
    check_concurrent_cases(PARALLEL, CURRENT)
    check_memory(PARALLEL, CURRENT)
    check_boundaries(PARALLEL)
    check_pressure_trials()
    check_cost()
    check_policy_replay()
    require(check_pairs(PARALLEL, CURRENT) == 192, "independent writer pairs")
    for name, rows in (
        ("processes", candidate_rows(PARALLEL, "finalP")),
        ("interleaved", interleaved(PARALLEL)),
    ):
        require(render(rows) == (PARALLEL / (name + ".csv")).read_text(), name)
        print(f"Verified {len(rows)} rows in parallel/{name}.csv.")


def verify_candidate():
    check_direct()
    check_boundaries()
    check_writer_controls()
    check_simulation(CANDIDATE)
    check_occupancy(CANDIDATE)
    check_working_sets()
    check_adaptation()
    check_alternatives()
    check_concurrent_cases()
    check_writer_progress()
    check_control_tails()
    require(check_pairs(CANDIDATE, RELEASE) == 192, "candidate pairs")
    for filename, rows in (("processes", candidate_rows()), ("interleaved", interleaved())):
        require(render(rows) == (CANDIDATE / (filename + ".csv")).read_text(), filename)
        print(f"Verified {len(rows)} rows in candidate/{filename}.csv.")


def verify():
    rows = summarize()
    require(render(rows) == (ROOT / "processes.csv").read_text(), "process summaries changed")
    require(sum(row["measured"] for row in rows) == 2816, "measured sample count")
    require(check_pairs() == 192, "paired trials")
    check_memory()
    check_quality()
    require(len(latency_summary()) == 288, "latency histograms")
    check_diagnostics()
    print(
        f"Verified {len(rows)} comparison processes, paired controls, memory, traces and diagnostics."
    )


if __name__ == "__main__":
    verify()
    verify_candidate()
    verify_parallel()
    service = runpy.run_path(str(OLD / "verify.py"))["verify_service"]
    service(ROOT)
    service(CANDIDATE)
    service(PARALLEL)
