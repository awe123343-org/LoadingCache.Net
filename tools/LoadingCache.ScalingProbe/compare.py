"""Run the same workload against two prebuilt cache assemblies."""

import argparse
import hashlib
import json
import math
import shutil
import subprocess
import tempfile
from datetime import datetime, timezone
from pathlib import Path
from statistics import median

PROBE = "LoadingCache.ScalingProbe.dll"
BIN = Path(__file__).parent / "bin/Release/net10.0"


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def require(condition, message):
    if not condition:
        raise ValueError(message)


def costs(data, args):
    require(data["arguments"] == args, "Unexpected probe parameters")
    n, warmups, runs = map(int, args[1:4])
    samples = data["samples"]
    require(len(samples) == warmups + runs, "Sample count mismatch")
    result = []
    for i, row in enumerate(samples):
        require(row["Warmup"] == (i < warmups), "Unexpected warmup position")
        elapsed, count = row["InclusiveMs"], row["Operations"]
        require(0 < row["ForegroundMs"] <= elapsed and math.isfinite(elapsed), "Invalid timing")
        require(count > 0, "No completed work")
        if args[0] == "nested":
            fanout = int(args[4])
            total = fanout * n * (n + 1) // 2 + n * n * fanout * (fanout + 1) // 2
            require(count == n and row["Checksum"] == total, "Nested result mismatch")
            require(row["BackendCalls"] == (1 if args[5] == "warm" else fanout + 1), "Loader count")
            result.append(elapsed)
        elif args[0] in ("stream-get", "stream-put"):
            additions = int(args[5])
            calls = additions if args[0] == "stream-get" else 0
            lookups = additions * int(args[6]) if len(args) >= 7 else 0
            require(
                count == additions + lookups
                and row["Checksum"] == additions * (additions - 1) // 2,
                "Stream result mismatch",
            )
            require(
                row["BackendCalls"] == calls
                and 0 <= row["Hits"] <= lookups
                and row["Misses"] == calls + lookups - row["Hits"],
                "Stream request count mismatch",
            )
            if len(args) >= 7:
                require(
                    row["Evictions"] == additions
                    and 0 <= row["DroppedReadEvents"] <= row["Hits"]
                    and row["LockContentions"] >= 0,
                    "Stream eviction or observation count mismatch",
                )
            result.append(1_000_000 * elapsed / count)
        elif args[0] in ("await-miss", "task-miss"):
            require(
                count == n == row["BackendCalls"] and row["Checksum"] == count * 1025,
                "Completed load mismatch",
            )
            require(row["Misses"] == (count if args[4] == "on" else 0), "Miss count mismatch")
            result.append(1_000_000 * elapsed / count)
        else:
            if args[0] in ("count", "dict", "dict-ttl", "dict-tti", "dict-both", "copy"):
                expected = count * n
            else:
                cycles, tail = divmod(count, n)
                expected = cycles * n * (n + 1) // 2 + tail * (tail + 1) // 2
                if args[0] in ("observed", "observed-ttl"):
                    require(count % 4096 == 0, "Partial observation chunk")
                    expected += count // 256 * n
            require(row["Checksum"] == expected, "Resident result mismatch")
            result.append(1_000_000 * elapsed / count)
    return result[warmups:]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--driver", type=Path, default=BIN / PROBE)
    parser.add_argument(
        "--reference-driver", type=Path, help="Same workload compiled for the reference API"
    )
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--pairs", type=int, default=5)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("reference", type=Path)
    parser.add_argument("candidate", type=Path)
    parser.add_argument("workload", nargs="+", help="One timed ScalingProbe invocation")
    options = parser.parse_args()
    args = options.workload
    manual = len(args) == 6 and args[0] in ("observed", "count") and args[-1] == "loadingcache"
    lengths = {"nested": (7,), "stream-get": (6, 7, 8), "stream-put": (6, 7, 8)}
    require(manual or len(args) in lengths.get(args[0], (5,)), "Supply one timed workload")
    drivers = {"reference": options.reference_driver or options.driver, "candidate": options.driver}
    require(
        options.pairs > 0 and all(d.name == PROBE for d in drivers.values()),
        "Check pairs and drivers",
    )
    configs = [
        json.loads(d.with_suffix(".runtimeconfig.json").read_bytes()) for d in drivers.values()
    ]
    require(configs[0] == configs[1], "Mismatched runtime configurations")
    binaries = {"reference": options.reference, "candidate": options.candidate}
    hashes = {name: digest(path) for name, path in binaries.items()}
    driver_hashes = {name: digest(path) for name, path in drivers.items()}
    medians = {name: [] for name in binaries}
    hosts = set()
    with tempfile.TemporaryDirectory() as folder, options.output.open("x", encoding="utf-8") as out:
        for name, driver in drivers.items():
            root = Path(folder) / name
            shutil.copytree(driver.parent, root)
            shutil.copyfile(binaries[name], root / "LoadingCache.dll")
        for i in range(options.pairs):
            for name in binaries if i % 2 == 0 else reversed(binaries):
                start = datetime.now(timezone.utc).isoformat()
                raw = subprocess.check_output(
                    [options.dotnet, Path(folder) / name / PROBE, *args], text=True
                )
                data = json.loads(raw)
                require(data["probeSha256"].lower() == driver_hashes[name], "Different probe bytes")
                require(data["cacheSha256"].lower() == hashes[name], "Different core bytes")
                hosts.add((data["runtime"], data["architecture"], data["serverGc"]))
                require(len(hosts) == 1, "Runtime, architecture or GC changed")
                cost = median(costs(data, args))
                medians[name].append(cost)
                record = dict(pair=i + 1, image=name, startUTC=start, median=cost, result=data)
                print(json.dumps(record, separators=(",", ":")), file=out, flush=True)
                print(f"Pair {i + 1} {name} {cost:.6g}", flush=True)
    unit = "ms/batch" if args[0] == "nested" else "ns/op"
    for name, values in medians.items():
        print(f"{name} {median(values):.5g} [{min(values):.5g}, {max(values):.5g}] {unit}")
    print(
        f"Reference / candidate {median(medians['reference']) / median(medians['candidate']):.3f}x"
    )


if __name__ == "__main__":
    main()
