"""Recompute the process and case medians from the retained samples."""

import csv
import gzip
import json
from collections import defaultdict
from itertools import product
from math import isclose, isfinite
from pathlib import Path
from statistics import mean, median

ROOT = Path(__file__).parent


def require(ok, context):
    if not ok:
        raise ValueError(context)


def identity(row):
    return row["series"], row["case"], row["engine"], row["process"]


def cycle_sum(start, count, size):
    cycles, tail = divmod(count, size)
    k = start % size
    first = min(size - k, tail)
    rest = tail - first
    return (cycles * size * (size + 1) + first * (2 * k + first + 1) + rest * (rest + 1)) // 2


def check_hit(row, key, count):
    series, case, _, _ = key
    size = 512 if case.startswith("half") else 1024
    if case.startswith(("16384-", "65536-")):
        size = int(case.split("-")[0])
    if series == "diag":
        workers = int(case.split("-")[1])
    else:
        workers = 10 if case.endswith("10") else 4 if case == "cycle4" else 1
    counts = list(map(int, row["workerOperations"].split("|")))
    require(len(counts) == workers and min(counts) > 0 and sum(counts) == count, key)
    checksum = (
        count
        if case.startswith("hot")
        else sum(cycle_sum(17 * i, n, size) for i, n in enumerate(counts))
    )
    require(int(row["checksum"]) == checksum and int(row["residents"]) == size, key)
    require(int(row["misses"]) == 0, key)
    if case.startswith("stats") or case.endswith("-on"):
        require(int(row["hits"]) == count, key)
    wall, cleanup = float(row["wallSeconds"]), float(row["cleanupSeconds"])
    require(wall >= 0.35 * 0.99 and cleanup >= 0, key)
    require(isclose(float(row["fg"]), wall * 1e9 / count), key)
    require(isclose(float(row["cost"]), (wall + cleanup) * 1e9 / count), key)


def check(row, signatures):
    key = identity(row)
    series, case = key[:2]
    cost = float(row["cost"])
    count = int(row["operations"])
    require(isfinite(cost) and cost > 0 and count > 0, key)
    if series in ("hit", "diag", "repeat", "net"):
        check_hit(row, key, count)
    if series in ("resident", "extra-resident"):
        size = int(case.split("-")[1]) if case.startswith("observed-") else 4096
        if case in ("copy", "count", "dict", "count-4096"):
            expected = count * size
        else:
            expected = cycle_sum(0, count, size)
            if case.startswith("observed-"):
                require(count % 256 == 0, key)
                expected += count // 256 * size
        require(int(row["checksum"]) == expected, key)
        if series == "extra-resident":
            require(
                case
                in {
                    "count-4096",
                    "observed-1024",
                    "observed-4096",
                    "observed-32768",
                    "observed-131072",
                },
                key,
            )
            counting = case == "count-4096"
            require(count % (64 if counting else 4096) == 0, key)
            require(int(row["hits"]) == (0 if counting else count), key)
            require(int(row["misses"]) == int(row["backend"]) == 0, key)
            require(int(row["residents"]) == size, key)
            wall, cleanup = float(row["wallSeconds"]), float(row["cleanupSeconds"])
            require(wall >= 0.32 * 0.99 and cleanup >= 0, key)
            require(isclose(float(row["fg"]), wall * 1e9 / count), key)
            require(isclose(cost, (wall + cleanup) * 1e9 / count), key)
    if series.endswith("nested"):
        sizes, state = case.split("-")
        parents, fanout = map(int, sizes.split("x"))
        children = parents * fanout
        total = parents + children
        hits = children if state == "warm" else 0
        expected = children * (parents + 1) // 2 + parents * children * (fanout + 1) // 2
        require(state in ("warm", "cold"), key)
        require(count == parents and int(row["residents"]) == total, key)
        require(int(row["hits"]) == hits and int(row["misses"]) == total - hits, key)
        require(int(row["backend"]) == (1 if hits else 1 + fanout), key)
        require(int(row["checksum"]) == expected, key)
    if series.endswith("trace"):
        hits = int(row["hits"])
        misses = int(row["misses"])
        require(
            0 <= hits <= count and hits + misses == count and misses == int(row["backend"]), key
        )
        require(isclose(float(row["hitPct"]), 100 * hits / count), key)
        require(0 <= int(row["residents"]) <= 1024, key)
        sig = count, row["checksum"], row["inputHash"]
        require(len(sig[-1]) == 64 and signatures.setdefault(case, sig) == sig, key)
    if series == "diag" and row["fullPct"]:
        total = sum(float(row[k]) for k in ("acceptedPct", "fullPct", "failedPct"))
        require(isclose(total, 100), key)
    if series == "control":
        accepted = case.startswith("accepted")
        counters = "-on-" in case
        require(count == 524288 and int(row["checksum"]) == 268173312, key)
        require(float(row["acceptedPct"]) == (100 if accepted else 0), key)
        require(float(row["fullPct"]) == (0 if accepted else 100), key)
        cleanup = float(row["cleanupNs"])
        combined = float(row["withCleanupNs"])
        require(cleanup > 0 and isclose(float(row["cost"]) + cleanup, combined), key)
        require(combined <= float(row["wholeNs"]), key)
        if counters:
            require(int(row["recordedEnqueued"]) == (count if accepted else 0), key)
            require(int(row["recordedDequeued"]) == (count if accepted else 64), key)
        else:
            require(not row["recordedEnqueued"] and not row["recordedDequeued"], key)


def verify():
    groups = defaultdict(list)
    signatures = {}
    with gzip.open(ROOT / "samples.csv.gz", "rt", newline="") as src:
        for row in csv.DictReader(src):
            check(row, signatures)
            groups[identity(row)].append(row)

    by_case = defaultdict(list)
    cases = defaultdict(set)
    ids = defaultdict(set)
    measured = warmups = 0
    with (ROOT / "processes.csv").open(newline="") as src:
        for process in csv.DictReader(src):
            key = identity(process)
            members = groups.pop(key)
            warm = int(process["warmups"])
            runs = int(process["measured"])
            require(runs > 0 and len(members) == warm + runs, key)
            if key[0] in ("hit", "diag", "repeat", "net", "resident", "extra-resident"):
                require((warm, runs) == (7, 5), key)
            for number, member in enumerate(members, 1):
                require(int(member["sample"]) == number, key)
                require(int(member["warmup"]) == int(number <= warm), key)
                require(member["unit"] == process["unit"], key)
            for field in process:
                if field in (
                    "series",
                    "case",
                    "engine",
                    "process",
                    "unit",
                    "startUTC",
                    "warmups",
                    "measured",
                ):
                    continue
                values = [m[field] for m in members[warm:]]
                if field == "inputHash" or not process[field]:
                    require(all(v == process[field] for v in values), (key, field))
                else:
                    require(
                        isclose(median(map(float, values)), float(process[field])), (key, field)
                    )
            by_case[key[:3]].append(float(process["cost"]))
            cases[key[:2]].add(key[2])
            ids[key[:3]].add(int(key[3]))
            measured += runs
            warmups += warm
    require(not groups and by_case, "orphan samples or empty input")

    pair = {"67ae5c7", "candidate"}
    engines = {
        "net": pair | {"MemoryCache"},
        "features": pair | {"Caffeine"},
        "repeat": {"candidate", "same-copy"},
        "extra-nested": {"candidate", "Caffeine", "Guava-1"},
        "extra-resident": pair | {"MemoryCache", "Caffeine", "Guava-1"},
        "extra-trace": {"candidate", "MemoryCache", "Caffeine", "Guava-4"},
    }
    sizes = dict(
        nested=5,
        hit=18,
        resident=13,
        diag=4,
        control=8,
        trace=7,
        features=7,
        writes=3,
        net=8,
        repeat=2,
    )
    sizes.update({"extra-nested": 4, "extra-trace": 5, "extra-resident": 5})
    for series, n in sizes.items():
        require(sum(group == series for group, _ in cases) == n, series)
    for (series, case), backends in cases.items():
        expected = engines.get(series, pair)
        if series == "hit":
            guava = "Guava-4" if case.startswith("half") else "Guava-1"
            expected = pair | {"MemoryCache", "Caffeine", guava}
        require(series in sizes and backends == expected, (series, case, backends))

    print("series,case,engine,processes,median,minimum,maximum")
    for key, costs in by_case.items():
        expected = {"extra-nested": 6, "extra-trace": 4}.get(key[0], 5)
        require(len(costs) == expected and ids[key] == set(range(1, expected + 1)), key)
        print(*key, len(costs), median(costs), min(costs), max(costs), sep=",")
    require(sum(map(len, by_case.values())) == 1372, "incomplete comparison plan")
    print(f"Verified {measured} measured samples and {warmups} warmups.")
    return signatures


def shift_checksum(n):
    cycles, tail = divmod(n, 128)
    return cycles * 128 * 129 // 2 + sum(1 + (i * 67 % 128) for i in range(tail))


def check_shift(row, key):
    _, case, _, process = key
    j, i = int(process) - 1, int(row["sample"]) - 1
    n = 196608 + (i * 1351 + j * 6767) % 65536
    offset = 128 * (1 + (i + j) % 5)
    m = int(case)
    require(int(row["firstReads"]) == n and int(row["offset"]) == offset, key)
    require(int(row["operations"]) == n + m, key)
    require(int(row["checksum"]) == shift_checksum(n) + shift_checksum(m) + offset * m, key)
    require(0 <= int(row["replacements"]) <= 2048, key)
    require(0 <= int(row["dropped"]) <= n + m + int(row["replacements"]), key)
    require(all(0 <= int(row[k]) <= 128 for k in ("old", "second", "idle")), key)


def verify_controls():
    by_process = defaultdict(list)
    signatures = {}
    with gzip.open(ROOT / "controls.csv.gz", "rt", newline="") as src:
        for row in csv.DictReader(src):
            key = identity(row)
            series, case, engine, _ = key
            n = int(row["operations"])
            by_process[key].append(row)
            if series == "shift":
                check_shift(row, key)
            elif series == "quality":
                hits, misses = int(row["hits"]), int(row["misses"])
                require(0 <= hits <= n and hits + misses == n == 262144, key)
                require(int(row["backend"]) == misses and int(row["resident"]) <= 1024, key)
                sig = row["digest"], row["checksum"]
                require(len(sig[0]) == 64 and signatures.setdefault(case, sig) == sig, key)
                require(case != "scan" or hits == 0, key)
            elif series == "sharing":
                require(
                    n == 100 and int(row["backend"]) == (100 if engine == "MemoryCache" else 1), key
                )
            elif series == "service":
                require(n == {"resident": 1000000, "mixed": 524288, "fan-in": 200000}[case], key)
                p50, p95, p99 = (float(row[k]) for k in ("p50", "p95", "p99"))
                require(0 <= p50 <= p95 <= p99 and isfinite(p99), key)
                require(float(row["throughput"]) > 0, key)
            elif series == "replace":
                workers = int(case.split("-")[1])
                require(n == 131072 * workers, key)
                require(int(row["resident"]) == 512, key)
                checksum = 512 * 511
                for worker in range(workers):
                    partition = len(range(worker, 512, workers))
                    turns, extra = divmod(131072, partition)
                    checksum += extra if turns % 2 == 0 else partition - extra
                require(int(row["checksum"]) == checksum, key)
                require(0 < float(row["foreground"]) <= float(row["cost"]), key)
            elif series == "batch":
                require(n == 4096 * int(case.split("w")[1]), key)
                require(isclose(float(row["cost"]), float(row["batchCost"]) / n), key)
            else:
                raise ValueError(key)

    pair = ("67ae5c7", "candidate")
    three = (*pair, "MemoryCache")
    plans = [
        ("quality", "zipf hotset-scan phase cycle uniform scan".split(), pair, 6, 1, 3),
        ("shift", "0 256 512 1024 4096 8192 32768 131072".split(), pair, 6, 3, 18),
        ("sharing", ["100-waiters"], three, 6, 1, 3),
        ("service", ["resident", "mixed", "fan-in"], pair, 6, 0, 1),
        ("replace", ["changed-1-on", "changed-1-off"], three, 5, 3, 5),
        ("replace", [f"changed-{w}-{s}" for w in (4, 10) for s in ("on", "off")], pair, 5, 3, 5),
        ("batch", [f"changed-w{w}" for w in (1, 4, 10)], ("Caffeine",), 5, 0, 5),
    ]
    count = 0
    for series, cases, engines, repeats, warmups, measured in plans:
        for case in cases:
            for engine in engines:
                costs = []
                for i in range(1, repeats + 1):
                    key = series, case, engine, str(i)
                    rows = by_process.pop(key)
                    count += len(rows)
                    warm = len(rows) - measured
                    require(warm >= warmups if series == "replace" else warm == warmups, key)
                    for j, row in enumerate(rows):
                        require(
                            int(row["sample"]) == j + 1 and int(row["warmup"]) == (j < warm), key
                        )
                    data = rows[warm:]
                    if series == "quality":
                        costs.append(
                            mean(100 * int(r["hits"]) / int(r["operations"]) for r in data)
                        )
                    elif series == "shift":
                        costs.append(mean(int(r["second"]) for r in data))
                    elif series == "sharing":
                        costs.append(median(int(r["backend"]) for r in data))
                    else:
                        metric = "throughput" if series == "service" else "cost"
                        costs.append(median(float(r[metric]) for r in data))
                reduce = mean if series in ("quality", "shift") else median
                print(series, case, engine, repeats, reduce(costs), min(costs), max(costs), sep=",")
    require(not by_process, "unexpected control samples")
    print(f"Verified {count} additional records including warmups.")


def check_pairs(filename):
    profiles = {"resident": 7, "mixed": 21, "size-churn": 6, "async-completed-miss": 9}
    expected = set(
        product(
            ("8", "10"),
            ("off", "on"),
            profiles,
            ("1", "2", "3"),
            ("reference", "candidate", "left", "right"),
        )
    )
    with (ROOT / filename).open(newline="") as src:
        for row in csv.DictReader(src):
            key = tuple(row[k] for k in ("runtime", "stats", "case", "round", "label"))
            require(key in expected, key)
            expected.remove(key)
            version = {"8": ".NET 8.0.34", "10": ".NET 10.0.16"}[row["runtime"]]
            require(row["runtimeName"] == version, key)
            require(int(row["warmupCount"]) == profiles[row["case"]], key)
            require(int(row["sampleCount"]) == 5, key)
            for metric in ("wallNs", "cpuNs", "bytes"):
                value = float(row[metric])
                require(isfinite(value) and (value >= 0 if metric == "bytes" else value > 0), key)
    require(not expected, "missing matched processes")
    print(f"Verified 192 process records in {filename}.")


def verify_pairs():
    check_pairs("paired.csv")
    check_pairs("interrupted-pairs.csv")


def check_revisit(row):
    key = identity(row)
    i = int(row["sample"]) - 1
    p = int(row["process"]) - 1
    first = 2621440 + (i * 1351 + p * 6767) % 65536
    offset = 128 * (1 + (i + p) % 5)
    shift = int(row["shift"])
    require(first == int(row["first"]) and offset == int(row["offset"]), key)
    wide = {"Known": 16384, "Quiet": 0, "Broad": first}[row["case"]]
    cycles, extra = divmod(wide, 1024)
    total = cycles * 1024 * 1025 // 2 + sum(1 + i * 67 % 1024 for i in range(extra))
    total += shift_checksum(first - wide) + shift_checksum(shift) + offset * shift
    require(total == int(row["checksum"]), key)
    replacements = int(row["replacements"])
    require(0 <= replacements <= 2048, key)
    require(0 <= int(row["dropped"]) <= first + shift + replacements, key)
    require(all(0 <= int(row[k]) <= 128 for k in ("firstKept", "nextKept", "idleKept")), key)


def check_extra(row, signatures):
    key = identity(row)
    series, case = key[:2]
    if series == "revisit":
        check_revisit(row)
        return
    n = int(row["operations"])
    if series == "ablation":
        if case in signatures:
            check(dict(row, series="trace"), signatures)
        elif case.startswith("diag"):
            check(dict(row, series="diag", case=f"diagnostics-{case[4:]}-on"), signatures)
        else:
            check(dict(row, series="hit"), signatures)
        return
    if series != "retention":
        require(0 < float(row["cost"]) < float("inf"), key)
    require(0 <= float(row["bytes"]) < float("inf"), key)
    if series == "keyCheck":
        require(n > 0 and int(row["misses"]) == 0 and int(row["residents"]) == 8192, key)
        require(int(row["checksum"]) == cycle_sum(0, n, 8192), key)
        elapsed = float(row["wallSeconds"]) + float(row["cleanupSeconds"])
        require(elapsed >= 0.25 * 0.99 and isclose(float(row["cost"]), elapsed * 1e9 / n), key)
    elif series == "value":
        require(n == 262144 and int(row["checksum"]) == n * (42 + 42 + 255) // 2, key)
    elif series == "reuse":
        require(n == 65536 and int(row["filledBuckets"]) >= n, key)
        require(int(row["emptyBuckets"]) > 0 and int(row["beforeBuckets"]) > 0, key)
        require(isclose(float(row["fg"]) + float(row["clearNs"]), float(row["cost"])), key)
    else:
        require(n == 65536 and int(row["checksum"]) == n * (n + 1) // 2, key)
        require(float(row["filled"]) > 0 and float(row["clearNs"]) > 0, key)
        require(all(isfinite(float(row[k])) for k in ("hit", "clear", "disposed")), key)


def verify_additional(signatures):
    groups = defaultdict(list)
    with gzip.open(ROOT / "additional.csv.gz", "rt", newline="") as src:
        for row in csv.DictReader(src):
            check_extra(row, signatures)
            groups[(*identity(row), row["runtime"], row["shift"])].append(row)
    pair = ("67ae5c7", "candidate")
    both = ("8", "10")
    schedules = [
        ("retention", ("size", "weight", "ttl", "stats"), pair, both, 3, 1, 5),
        ("reuse", ("reuse",), pair, both, 5, 36, 9),
        ("value", ("sync", "async"), pair, both, 5, 6, 5),
        (
            "keyCheck",
            ("random-box", "box-copy", "int", "step", "text", "text-copy", "long", "guids"),
            (*pair, "MemoryCache"),
            ("10",),
            3,
            6,
            5,
        ),
        (
            "ablation",
            ("cycle1", "cycle10", "diag1", "diag10", "write1", "access1"),
            (*pair, "immediate"),
            ("10",),
            3,
            7,
            5,
        ),
        (
            "ablation",
            ("cycle", "uniform", "zipf", "hotset-scan", "phase", "burst", "tail"),
            (*pair, "immediate"),
            ("10",),
            3,
            3,
            5,
        ),
        ("revisit", ("Known", "Quiet", "Broad"), pair, ("10",), 3, 3, 8),
    ]
    count = 0
    for series, cases, images, runtimes, repeats, warm, measured in schedules:
        shifts = ("0", "256", "512", "1024", "4096", "8192", "32768", "131072")
        for case, image, rep, runtime, shift in product(
            cases, images, range(1, repeats + 1), runtimes, shifts if series == "revisit" else ("",)
        ):
            key = series, case, image, str(rep), runtime, shift
            rows = groups.pop(key)
            w = len(rows) - measured
            require(w >= warm if case in signatures else w == warm, key)
            for i, row in enumerate(rows):
                require(int(row["warmup"]) == (i < w) and int(row["sample"]) == i + 1, key)
            count += len(rows)
    require(not groups, "unexpected additional controls")
    print(f"Verified {count} additional samples including warmups.")


def verify_occupancy(signatures):
    expected = set()
    cases = ("uniform", "zipf", "phase", "hotset-scan", "cycle")
    for case in cases:
        modes = [(e, "native") for e in ("loadingcache", "memorycache", "caffeine", "guava")]
        modes.append(("caffeine", "direct"))
        if case == "uniform":
            modes.extend((e, "periodic") for e in ("loadingcache", "caffeine"))
        for (engine, mode), process, sample in product(modes, range(1, 4), range(11)):
            expected.add((case, engine, mode, process, sample))
    with gzip.open(ROOT / "occupancy.csv.gz", "rt", newline="") as src:
        for row in csv.DictReader(src):
            case, engine, mode = (row[k] for k in ("case", "engine", "mode"))
            sample = int(row["sample"])
            key = case, engine, mode, int(row["process"]), sample
            require(key in expected, key)
            expected.remove(key)
            require(int(row["warmup"]) == (sample < 6), key)
            hits, misses = int(row["hits"]), int(row["misses"])
            require(0 <= hits <= hits + misses == 524288, key)
            require((hits + misses, row["checksum"], row["inputHash"]) == signatures[case], key)
            n, over = int(row["observations"]), int(row["over"])
            require(0 <= over <= n == 524288 // 257, key)
            p50, p95, peak = (int(row[k]) for k in ("p50", "p95", "peak"))
            require(0 <= p50 <= p95 <= peak <= 524288, key)
            require((over > 0) == (peak > 1024), key)
            require(over * 1025 <= int(row["sumCounts"]) <= (n - over) * 1024 + over * peak, key)
            require(0 < int(row["before"]) <= 524288 and 0 < int(row["after"]) <= 1024, key)
    require(not expected, "missing occupancy samples")
    print("Verified 891 occupancy replays including warmups.")


def verify_replacements():
    expected = set(product((4, 10), (True, False), (True, False), range(48)))
    failures = 0
    with gzip.open(ROOT / "replacements.jsonl.gz", "rt") as src:
        for line in src:
            row = json.loads(line)
            key = row["workers"], row["stats"], row["sizeLimit"], row["run"]
            require(key in expected, key)
            expected.remove(key)
            missing, wrong = row["missing"], row["wrong"]
            keys = missing + wrong
            require(len(keys) == len(set(keys)) and all(0 <= k < 512 for k in keys), key)
            require(row["count"] + len(missing) == 512, key)
            failures += int(bool(keys))
    require(not expected, "missing replacement rounds")
    print(f"Verified 384 replacement diagnostics, {failures} with missing or unexpected values.")


def fixed_counts():
    """Check complete ScalingProbe records, including both checksum contributions."""
    protocol = (ROOT / "methodology.md").read_text()
    scenarios = [(case, 4096) for case in ("dict-ttl", "dict-tti", "dict-both")]
    scenarios.extend(("observed-ttl", size) for size in (1024, 4096, 16384, 65536))
    images = {"reference": "Reference LoadingCache.dll", "candidate": "Candidate LoadingCache.dll"}
    jobs = defaultdict(list)
    labels = set()
    previous = ""
    with gzip.open(ROOT / "fixed-count.jsonl.gz", "rt") as src:
        for line in src:
            record = json.loads(line)
            data = record["result"]
            case, size = data["scenario"], data["size"]
            runtime = {".NET 8.0.34": 8, ".NET 10.0.16": 10}[data["runtime"]]
            name, pair = record["image"], record["pair"]
            key = runtime, case, size, pair, name
            require(record["startUTC"] > previous, key)
            previous = record["startUTC"]
            require(key not in labels and (case, size) in scenarios and 1 <= pair <= 5, key)
            labels.add(key)
            for field, title in (
                ("cache", images[name]),
                ("probe", f"ScalingProbe, .NET {runtime}"),
            ):
                digest = data[field + "Sha256"].lower()
                require(len(digest) == 64 and f"| {title} | `{digest}` |" in protocol, key)
            require(data["architecture"] == "Arm64" and data["serverGc"] is False, key)
            require(data["arguments"] == [case, str(size), "7", "5", "320"], key)
            require(data["warmups"] == 7 and data["runs"] == 5 and len(data["samples"]) == 12, key)
            costs, allocations = [], []
            for index, sample in enumerate(data["samples"]):
                require(sample["Warmup"] == (index < 7), key)
                ops = sample["Operations"]
                require(ops > 0 and ops % (4096 if case == "observed-ttl" else 64) == 0, key)
                expected = ops * size
                if case == "observed-ttl":
                    loops, tail = divmod(ops, size)
                    expected = (
                        loops * size * (size + 1) // 2 + tail * (tail + 1) // 2 + ops // 256 * size
                    )
                require(sample["Checksum"] == expected and sample["AllocatedBytes"] >= 0, key)
                elapsed = sample["InclusiveMs"]
                require(isfinite(elapsed) and elapsed >= sample["ForegroundMs"] >= 319.99, key)
                if index >= 7:
                    costs.append(elapsed * 1e6 / ops)
                    allocations.append(sample["AllocatedBytes"] / ops)
            require(isclose(record["median"], median(costs)), key)
            jobs[runtime, case, size].append((pair, name, median(costs), median(allocations)))

    rows = []
    for runtime, (case, size) in product((8, 10), scenarios):
        group = jobs[runtime, case, size]
        order = [(i, name) for i in range(1, 6) for name in (images if i % 2 else reversed(images))]
        require([(r[0], r[1]) for r in group] == order, (runtime, case, size))
        times = [[r[2] for r in group if r[1] == name] for name in images]
        ratio = median(times[0]) / median(times[1])
        cells = [str(runtime), case, f"{size:,}"]
        cells.extend(f"{median(x):,.2f} [{min(x):,.2f}–{max(x):,.2f}]" for x in times)
        cells.append(f"{ratio:,.2f}×")
        cells.extend(f"{median(r[3] for r in group if r[1] == name):,.2f}" for name in images)
        rows.append("| " + " | ".join(cells) + " |")
    return rows


def verify_fixed_counts():
    report = (ROOT / "fixed-count.md").read_text()
    for row in fixed_counts():
        require(row in report, row)
    print("Verified 1,680 fixed-expiry samples across 140 processes.")


def repeated_expiry():
    protocol = (ROOT / "methodology.md").read_text()
    builds = {"base": "Reference", "finalD": "Candidate"}
    settings = [("write", "off"), ("both", "on")]
    versions = {8: ".NET 8.0.34", 10: ".NET 10.0.16"}
    results = defaultdict(list)
    with gzip.open(ROOT / "refill.jsonl.gz", "rt") as src:
        jobs = list(map(json.loads, src))
    require(len(jobs) == 40, "refill process count")
    for pos, record in enumerate(jobs):
        iteration, cell = divmod(pos, 8)
        runtime_id, remainder = divmod(cell, 4)
        setting, side = divmod(remainder, 2)
        runtime = list(versions)[runtime_id]
        mode, stats = settings[setting]
        name = list(builds)[side ^ ((iteration + runtime_id + setting) % 2)]
        key = iteration, runtime, mode, stats, name
        require(record["position"] == pos, key)
        require(
            (record["i"], int(record["t"]), record["mode"], record["stats"], record["name"]) == key,
            key,
        )
        data = record["result"]
        digest = data["cache"].lower()
        require(f"| {builds[name]} LoadingCache.dll | `{digest}` |" in protocol, key)
        require(data["runtime"] == versions[runtime] and data["n"] == 65536, key)
        require(data["mode"] == mode and data["statistics"] == stats, key)
        samples = data["samples"]
        require(data["warmups"] == 32 and data["runs"] == 9 and len(samples) == 41, key)
        values = []
        for i, s in enumerate(samples):
            require(s["pass"] == i and s["warmup"] == (i < 32), key)
            require(s["filled"] >= 65536 and s["empty"] >= 1, key)
            fill, clear = s["fillNs"] / 65536, s["clearNs"] / 65536
            allocation = (s["fillAllocated"] + s["clearAllocated"]) / 65536
            costs = (fill, clear, fill + clear, allocation)
            require(
                all(
                    isfinite(v) and v > 0 and isclose(v, s[k])
                    for v, k in zip(costs, ("fill", "clear", "total", "alloc"))
                ),
                key,
            )
            if i >= 32:
                values.append(costs)
        results[runtime, mode, name].append(tuple(map(median, zip(*values))))
    for runtime, (mode, stats) in product(versions, settings):
        for name, label in builds.items():
            samples = results[runtime, mode, name]
            require(len(samples) == 5, (runtime, mode, name))
            cells = [str(runtime), "TTL" if mode == "write" else "TTL+TTI", stats, label]
            cells.extend(f"{median(x):.2f} [{min(x):.2f}–{max(x):.2f}]" for x in zip(*samples))
            yield "| " + " | ".join(cells) + " |"


def verify_refill():
    report = (ROOT / "refill.md").read_text()
    for row in repeated_expiry():
        require(row in report, row)
    print("Verified 1,640 fill and clear cycles across 40 processes.")


def verify_frameworks():
    with gzip.open(ROOT / "bdn.json.gz", "rt") as src:
        benchmarks = json.load(src)["Benchmarks"]
    report = (ROOT / "bdn.md").read_text()
    methods = (
        "Dictionary",
        "LockedLru",
        "MemoryCache",
        "BitFaster",
        "Manual",
        "AsyncLoading",
        "AsyncLoadingCancelable",
    )
    left = set(product((64, 10000), ("True", "False"), methods))
    for record in benchmarks:
        params = dict(field.split("=") for field in record["Parameters"].split("&"))
        size, flag, name = int(params["Capacity"]), params["Statistics"], record["Method"]
        left.remove((size, flag, name))
        times = [
            m["Nanoseconds"] / m["Operations"]
            for m in record["Measurements"]
            if m["IterationMode"] == "Workload" and m["IterationStage"] == "Result"
        ]
        stats = record["Statistics"]
        require(len(times) == stats["N"] == 3 and min(times) > 0, name)
        require(
            isclose(mean(times), stats["Mean"]) and isclose(median(times), stats["Median"]), name
        )
        alloc = record["Memory"]["BytesAllocatedPerOperation"]
        row = [
            f"{size:,}",
            "on" if flag == "True" else "off",
            name,
            f"{mean(times):.2f}",
            f"{median(times):.2f}",
            f"{min(times):.2f}–{max(times):.2f}",
            f"{alloc:,.2f}",
        ]
        require("| " + " | ".join(row) + " |" in report, row)
    require(not left, left)

    with gzip.open(ROOT / "jmh.json.gz", "rt") as src:
        runs = json.load(src)
    report = (ROOT / "jmh.md").read_text()
    for workers, run in zip((1, 4, 10), runs, strict=True):
        require(
            run["params"]
            == dict(
                capacity="1024",
                statistics="off",
                valueMode="changed",
                writesPerWorker="4096",
                workers=str(workers),
            ),
            workers,
        )
        require(
            run["warmupIterations"] == run["measurementIterations"] == run["forks"] == 5, workers
        )
        metric = run["primaryMetric"]
        forks = metric["rawData"]
        require(metric["scoreUnit"] == "ns/op" and len(forks) == 5, workers)
        require(all(len(fork) == 5 and min(fork) > 0 for fork in forks), workers)
        score = mean(v for fork in forks for v in fork)
        require(isclose(score, metric["score"]), workers)
        n = 4096 * workers
        row = [
            str(workers),
            f"{n:,}",
            f"{score:,.0f}",
            f"{score / n:.2f}",
            f"{median(map(median, forks)) / n:.2f}",
        ]
        require("| " + " | ".join(row) + " |" in report, row)
    print("Verified 28 BenchmarkDotNet cases and 15 JMH forks.")


def verify_jvm_counts():
    groups = defaultdict(list)
    with gzip.open(ROOT / "jvm-count.csv.gz", "rt", newline="") as src:
        for row in csv.DictReader(src):
            key = row["driver"], int(row["process"])
            sample = len(groups[key]) + 1
            require(int(row["sample"]) == sample and int(row["warmup"]) == (sample <= 7), key)
            count = int(row["operations"])
            require(count > 0 and count % 64 == 0, key)
            require(int(row["residents"]) == 4096 and int(row["checksum"]) == count * 4096, key)
            total = int(row["inclusiveNs"])
            require(total >= int(row["foregroundNs"]) >= 320_000_000, key)
            flag = int(row["normalLevel4"])
            require(flag in (0, 1), key)
            groups[key].append((total / count, flag))
    require(set(groups) == set(product(("general", "simple"), range(1, 7))), "JVM diagnostics")
    report = (ROOT / "jvm-count.md").read_text()
    for run in range(1, 7):
        cells = [str(run)]
        for driver in ("general", "simple"):
            samples = groups[driver, run]
            require(len(samples) == 12 and len({flag for _, flag in samples}) == 1, (driver, run))
            cells.append(f"{median(value for value, _ in samples[7:]):.3f}")
            cells.append("yes" if samples[0][1] else "no")
        require("| " + " | ".join(cells) + " |" in report, cells)
    print("Verified 144 Caffeine count samples and 12 process medians.")


def verify_service(root=ROOT):
    arms = {}
    with (root / "service.csv").open(newline="") as src:
        for row in csv.DictReader(src):
            key = int(row["runtime"]), row["label"]
            require(key not in arms, key)
            arms[key] = row
            rejected = int(row["Rejected"])
            completed = int(row["Completed"])
            if root == ROOT:
                require(rejected == (41 if key == (10, "aa-0-b") else 0), key)
                require(int(row["warmCompleted"]) == 20000, key)
            require(0 <= rejected < 60000 and int(row["Offered"]) == 60000, key)
            require(completed == int(row["serverMeasured"]) == 60000 - rejected, key)
            require(0 < int(row["warmCompleted"]) <= int(row["warmOffered"]) == 20000, key)
            require(row["valid"] == str(rejected == 0 and int(row["warmCompleted"]) == 20000), key)
            require(all(int(row[k]) == 0 for k in ("Timeout", "Failed", "loads")), key)
            cpu = float(row["cpuSecondsPerRequest"])
            require(cpu > 0 and isclose(cpu * completed, float(row["cpuSeconds"])), key)
            require(0 < float(row["p99Microseconds"]) < float("inf"), key)
            require(len(row["rawSha256"]) == 64, key)

    def compare(t, first, second, control):
        a, b = arms.pop((t, first)), arms.pop((t, second))
        require(
            a["backend"] == "control" and b["backend"] == ("control" if control else "cache"), first
        )
        for field in ("expiry", "statistics"):
            require(a[field] == b[field], first)
        if a["valid"] != "True" or b["valid"] != "True":
            return None
        cpu = float(b["cpuSecondsPerRequest"]) / float(a["cpuSecondsPerRequest"]) - 1
        tail = float(b["p99Microseconds"]) / float(a["p99Microseconds"]) - 1
        return max(abs(cpu), abs(tail)) if control else max(cpu, tail)

    for t in (8, 10):
        aa = [compare(t, f"aa-{n}-a", f"aa-{n}-b", True) for n in range(3)]
        ab = []
        for expiry, stats, n in product(("ttl", "tti"), (0, 1), range(3)):
            name = f"{expiry}-stats{stats}-{n}"
            ref = arms[t, name + "-control"]
            require(ref["expiry"] == expiry and ref["statistics"] == str(bool(stats)), name)
            ab.append(compare(t, name + "-control", name + "-cache", False))
        precise = all(value is not None and value <= 0.05 for value in aa)
        passed = all(value is not None and value <= 0.05 for value in ab)
        status = "inconclusive" if not precise else "passed" if passed else "budget-not-met"
        largest = max((value for value in aa if value is not None), default=None)
        gap = f"{largest:.2%}" if largest is not None else "unavailable"
        print(f".NET {t} resident HTTP {status}, largest valid A/A change {gap}.")
    require(not arms, "unexpected HTTP arms")

    phases = {
        ("fan-in", "fan-in"): (1, 64, "completed"),
        ("expiry-refresh", "stale"): (1, 1, "completed"),
        ("expiry-refresh", "fan-in"): (1, 64, "completed"),
        ("burst", "burst-admitted"): (72, 8, "timeout"),
        ("burst", "burst-excess"): (72, 24, "rejected"),
        ("burst", "permit-check"): (72, 8, "rejected"),
        ("burst", "recovery"): (72, 64, "completed"),
        ("normal", "warmup"): (6400, 400, "completed"),
        ("normal", "normal"): (6400, 6000, "completed"),
    }
    expected = set(product((8, 10), range(1, 7), phases))
    with (root / "loading.csv").open(newline="") as src:
        for row in csv.DictReader(src):
            i = int(row["run"])
            key = int(row["runtime"]), i, (row["case"], row["phase"])
            require(key in expected, key)
            expected.remove(key)
            require(row["statistics"] == ("on" if i in (2, 3, 6) else "off"), key)
            calls, offered, outcome = phases[key[-1]]
            require(int(row["caseBackend"]) == calls and int(row["offered"]) == offered, key)
            for name in ("completed", "rejected", "timeout", "failed"):
                require(int(row[name]) == (offered if name == outcome else 0), key)
            if row["case"] != "normal":
                require(int(row["peak"]) == (8 if row["case"] == "burst" else 1), key)
            if row["phase"] == "normal":
                require(0 < float(row["allOutcomeP99Milliseconds"]) <= 250, key)
    require(not expected, "missing HTTP loading phases")
    print("Verified 60 HTTP arms and 108 loading phase summaries.")


if __name__ == "__main__":
    trace_signatures = verify()
    verify_controls()
    verify_pairs()
    verify_additional(trace_signatures)
    verify_occupancy(trace_signatures)
    verify_replacements()
    verify_jvm_counts()
    verify_fixed_counts()
    verify_refill()
    verify_frameworks()
    verify_service()
