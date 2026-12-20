"""Run matched resident hits against two LoadingCache builds and three other caches."""

import argparse
import hashlib
import json
import math
import os
import shutil
import subprocess
import tempfile
from collections import defaultdict
from datetime import datetime, timezone
from pathlib import Path
from statistics import median

HERE = Path(__file__).resolve().parent
PROBE = HERE / "bin/Release/net10.0/LoadingCache.HitProbe.dll"
DIST = HERE.parents[1] / "benchmarks/jvm/build/install/jvm-benchmarks"
LAUNCHER = "jvm-benchmarks.bat" if os.name == "nt" else "jvm-benchmarks"
BACKENDS = ["reference", "candidate", "memorycache", "caffeine", "guava"]


def cases():
    def spec(workers, *, size=1024, capacity=None, stats=False, pattern="cycle", expiry="none"):
        return dict(
            workers=workers,
            capacity=capacity or size,
            residents=size,
            pattern=pattern,
            expiration=expiry,
            statistics="on" if stats else "off",
        )

    for w in (1, 4, 10):
        yield f"cycle{w}", spec(w)
    for w in (1, 10):
        yield f"stats{w}", spec(w, stats=True)
        yield f"hot{w}", spec(w, pattern="hot")
        yield f"half{w}", spec(w, size=512, capacity=1024)
        for size in (16384, 65536):
            yield f"{size}-w{w}", spec(w, size=size)
    for w in (1, 10):
        for expiry in ("write", "access", "both"):
            if w == 1 or expiry != "both":
                yield f"{expiry}{w}", spec(w, expiry=expiry)


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def require(condition, where):
    if not condition:
        raise ValueError(where)


def expected_sum(worker, count, spec):
    if spec["pattern"] == "hot":
        return count
    n = spec["residents"]
    cycles, tail = divmod(count, n)
    start = worker * 17 % n
    first = min(tail, n - start)
    rest = tail - first
    return (cycles * n * (n + 1) + first * (2 * start + first + 1) + rest * (rest + 1)) // 2


def check(data, name, spec, timing):
    warmups, runs, duration = timing
    java = name in ("caffeine", "guava")
    stats = spec["statistics"] == "on"
    expected = dict(spec, warmups=warmups, runs=runs)
    if java:
        expected["durationMillis"] = duration
        if name == "guava":
            expected["concurrencyLevel"] = 1 if spec["capacity"] == spec["residents"] else 4
    else:
        expected.update(
            statistics=stats,
            durationMilliseconds=duration,
            keyMode="preboxed",
            backend="memorycache" if name == "memorycache" else "loadingcache",
        )
    for key, value in expected.items():
        require(data[key] == value, (name, key, data[key], value))
    require(not data.get("failure") and len(data["samples"]) == warmups + runs, name)
    costs = []
    for i, row in enumerate(data["samples"]):
        where = name, spec, i
        n, counts = row["operations"], row["workersOperations"]
        require(row["sampleIndex"] == i and row["warmup"] == (i < warmups), where)
        require(len(counts) == spec["workers"] and min(counts) > 0 and sum(counts) == n, where)
        require(
            row["checksum"] == sum(expected_sum(j, c, spec) for j, c in enumerate(counts)), where
        )
        weight = None if name == "memorycache" and not stats else spec["residents"]
        require(row["residentCount"] == spec["residents"] and row["weightedSize"] == weight, where)
        require(
            row["boundsPassed"] and row["misses"] == 0 and not row.get("validationFailure"), where
        )
        if stats:
            require(row["hitsDelta"] == n and row["missesDelta"] == 0, where)
        wall, cleanup = row["wallSeconds"], row["cleanupSeconds"]
        require(
            wall * 1000 >= duration * 0.99 and cleanup >= 0 and math.isfinite(wall + cleanup), where
        )
        if i >= warmups:
            costs.append(1e9 * (wall + cleanup) / n)
    return median(costs)


def run(options, driver, output, name, spec, timing, hashes):
    warm, runs, ms = timing
    if name in ("caffeine", "guava"):
        command = [options.jvm / "bin" / LAUNCHER, name + "-hit"]
        if name == "guava":
            level = 1 if spec["capacity"] == spec["residents"] else 4
            command.extend(["--concurrency-level", str(level)])
    else:
        backend = "memorycache" if name == "memorycache" else "loadingcache"
        command = [options.dotnet, driver, "--backend", backend, "--key-mode", "preboxed"]
    for key, value in spec.items():
        command.extend(["--" + key, str(value)])
    command.extend(
        ["--warmups", str(warm), "--runs", str(runs), "--duration-ms", str(ms), "--output", output]
    )
    subprocess.run(command, check=True, stdout=subprocess.DEVNULL)
    data = json.loads(output.read_text(encoding="utf-8"))
    if name in ("caffeine", "guava"):
        actual = data[name + "JarSha256"]
    else:
        expected = hashes["referenceDriver" if name == "reference" else "driver"]
        require(data["harnessAssemblySha256"].lower() == expected, "Changed .NET driver")
        actual = data["backendAssemblySha256"]
    require(actual.lower() == hashes[name], (name, "Changed backend bytes"))
    return data, check(data, name, spec, timing)


def main():
    matrix = dict(cases())
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--reference", type=Path, required=True, help="Pre-change LoadingCache.dll")
    parser.add_argument("--candidate", type=Path, default=PROBE.parent / "LoadingCache.dll")
    parser.add_argument("--output", type=Path, required=True, help="New JSONL file")
    parser.add_argument("--driver", type=Path, default=PROBE)
    parser.add_argument(
        "--reference-driver", type=Path, help="Same workload compiled for the reference API"
    )
    parser.add_argument("--jvm", type=Path, default=DIST, help="Gradle installDist directory")
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--cases", nargs="+", choices=matrix, default=list(matrix))
    parser.add_argument("--smoke", action="store_true", help="Short wiring check only")
    options = parser.parse_args()
    require(len(options.cases) == len(set(options.cases)), "Repeated case")
    timing = (1, 2, 100) if options.smoke else (7, 5, 350)
    rounds = 1 if options.smoke else 5
    drivers = {"reference": options.reference_driver or options.driver, "candidate": options.driver}
    configs = [
        json.loads(d.with_suffix(".runtimeconfig.json").read_bytes()) for d in drivers.values()
    ]
    require(configs[0] == configs[1], "Mismatched runtime configurations")
    lib = options.jvm / "lib"
    jars = {name: next_exact(lib, name) for name in ("caffeine", "guava", "jvm-benchmarks")}
    hashes = dict(
        driver=digest(options.driver),
        candidate=digest(options.candidate),
        referenceDriver=digest(drivers["reference"]),
        reference=digest(options.reference),
        memorycache=digest(options.driver.parent / "Microsoft.Extensions.Caching.Memory.dll"),
        **{name: digest(jar) for name, jar in jars.items()},
    )
    results = defaultdict(list)
    hosts = {}
    with tempfile.TemporaryDirectory() as temp, options.output.open("x", encoding="utf-8") as out:
        root = Path(temp)
        for arm, source in drivers.items():
            shutil.copytree(source.parent, root / arm)
            core = options.reference if arm == "reference" else options.candidate
            shutil.copyfile(core, root / arm / "LoadingCache.dll")
        position = 0
        for i in range(rounds):
            for index, (label, spec) in enumerate(matrix.items()):
                if label not in options.cases:
                    continue
                offset = (i + index) % len(BACKENDS)
                names = BACKENDS[offset:] + BACKENDS[:offset]
                for name in reversed(names) if index % 2 else names:
                    arm = "reference" if name == "reference" else "candidate"
                    driver = root / arm / drivers[arm].name
                    start = datetime.now(timezone.utc).isoformat()
                    data, cost = run(
                        options, driver, root / f"{position}.json", name, spec, timing, hashes
                    )
                    family = "net" if "backend" in data else "jvm"
                    host = (
                        data["runtime"],
                        data["architecture"],
                        data["processors"],
                        data.get("serverGc"),
                    )
                    require(hosts.setdefault(family, host) == host, "Runtime or host changed")
                    results[label, name].append(cost)
                    record = dict(
                        position=position,
                        case=label,
                        process=i + 1,
                        engine=name,
                        smoke=options.smoke,
                        startUTC=start,
                        hashes=hashes,
                        result=data,
                        inclusiveNsPerHit=cost,
                    )
                    print(json.dumps(record, separators=(",", ":")), file=out, flush=True)
                    print(f"{position + 1} {label} {name} {cost:.4f} ns/hit", flush=True)
                    position += 1
    for label in options.cases:
        for name in BACKENDS:
            values = results[label, name]
            require(len(values) == rounds, (label, name))
            print(
                f"{label} {name} {median(values):.4f} [{min(values):.4f}, {max(values):.4f}] ns/hit"
            )


def next_exact(lib, name):
    paths = list(lib.glob(name + "-[0-9]*.jar"))
    require(len(paths) == 1, f"Expected one {name} JAR in {lib}")
    return paths[0]


if __name__ == "__main__":
    main()
