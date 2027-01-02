#!/usr/bin/env python3
"""Paired loopback HTTP experiment with a weighted cache and a real HTTP origin."""

import argparse
import csv
import json
import math
import os
import platform
import shutil
import statistics
import subprocess
import time
from contextlib import contextmanager
from pathlib import Path

from run import ROOT, file_manifest, require, sha, source_paths, validate_client, write

PROBE = "LoadingCache.ServiceProbe.dll"


def percentiles(samples, frequency, name):
    ordered = sorted(samples)
    require(frequency > 0 and ordered and ordered[0] >= 0, f"Invalid {name} samples")
    return {
        name + suffix + "Us": round(
            ordered[math.ceil(p * len(ordered)) - 1] * 1_000_000 / frequency, 3
        )
        for suffix, p in [("P50", 0.50), ("P99", 0.99), ("P999", 0.999), ("Max", 1)]
    }


def summarise(result, profile, expiry, assembly):
    validate_client(result, profile)
    server = result["server"]
    require(server["serverGc"] and server["assembly"].lower() == assembly, "Wrong runtime or DLL")
    require(
        server["expiry"] == expiry
        and server["capacity"] == 1024
        and server["units"] == 2304
        and server["maxLoads"] == 64
        and server["ttlSeconds"] == server["originMilliseconds"] == 4,
        "Server profile changed",
    )
    for phase in ("readiness", "warmup", "measured"):
        p = result[phase]
        require(p["Completed"] == p["Offered"], f"Incomplete {phase}")
        require("DispatchTicks" in p, f"Missing {phase} dispatch times")
    p = result["measured"]
    n = p["Offered"]
    before, after = server["before"], server["end"]["final"]
    require(
        server["reserved"] == 0
        and 0 < server["residents"] <= server["capacity"]
        and server["residents"] <= server["weight"] <= server["units"],
        "Cache outside its bounds after cleanup",
    )
    for field in (
        "loadFailures",
        "loadTimeouts",
        "loadRejections",
        "loadCancellations",
        "maintenanceFaults",
        "maintenanceBacklog",
        "writeBufferBacklog",
        "inFlightLoads",
    ):
        require(before[field] == after[field] == 0, f"Unexpected {field}")
    counts = {
        key: after[key] - before[key]
        for key in (
            "hits",
            "misses",
            "loadsStarted",
            "loadSuccesses",
            "coalescedWaiters",
            "expiredRemovals",
            "sizeRemovals",
            "weightRemovals",
            "droppedReadEvents",
        )
    }
    require(
        server["count"] == n == counts["hits"] + counts["misses"]
        and counts["misses"] == counts["loadSuccesses"] + counts["coalescedWaiters"]
        and server["originLoads"] == server["loads"] == after["loadSuccesses"]
        and len(server["backend"]) == counts["loadsStarted"]
        and server["loadsBefore"] == before["loadSuccesses"]
        and counts["loadSuccesses"] == counts["loadsStarted"] > 0,
        "Request, flight and HTTP origin counts disagree",
    )
    require(counts["coalescedWaiters"] > 0 and counts["hits"] > 0, "No joining or reuse")
    if profile["seconds"] >= 30:
        require(counts["weightRemovals"] > 0, "No capacity pressure")
        if expiry == "ttl":
            require(counts["expiredRemovals"] > 0, "No expiry pressure")
    timings, modes, origin = server["lookups"], server["immediate"], server["originOverlap"]
    before_origin = server["beforeOrigin"]
    require(
        len(timings) == len(modes) == len(origin) == len(before_origin) == n,
        "Incomplete lookup samples",
    )
    require(server["cpuSeconds"] > 0 and server["bytes"] > 0, "Invalid CPU or allocation")
    require(
        server["gen0"] >= server["gen1"] >= server["gen2"] >= 0 and server["pauseSeconds"] >= 0,
        "Invalid GC observation",
    )
    row = {
        "runtime": server["runtime"],
        "expiry": expiry,
        "requests": n,
        **counts,
        "residents": server["residents"],
        "weight": server["weight"],
        "cpuUs": round(server["cpuSeconds"] * 1_000_000 / n, 3),
        "bytes": round(server["bytes"] / n, 3),
        "gcPauseMs": round(server["pauseSeconds"] * 1000, 3),
        "gen0": server["gen0"],
        "gen1": server["gen1"],
        "gen2": server["gen2"],
        "immediate": sum(modes),
        "pendingAtDispatchP99": sorted(p["PendingAtDispatch"])[math.ceil(0.99 * n) - 1],
        "pendingAtDispatchMax": max(p["PendingAtDispatch"]),
    }
    row.update(percentiles(p["LatencyTicks"], result["stopwatchFrequency"], "http"))
    row.update(percentiles(p["DispatchTicks"], result["stopwatchFrequency"], "dispatch"))
    row.update(percentiles(server["backend"], server["frequency"], "origin"))
    require(server["frequency"] == result["stopwatchFrequency"], "Incompatible clock frequencies")
    after_dispatch = [
        total - dispatch
        for total, dispatch in zip(p["LatencyTicks"], p["DispatchTicks"], strict=True)
    ]
    require(
        all(
            # A hit can finish within one clock tick. An untouched slot has
            # both a zero duration and a false completion flag.
            (lookup > 0 or completed is True) and 0 <= overlap <= lookup <= elapsed
            for overlap, lookup, elapsed, completed in zip(
                origin, timings, after_dispatch, modes, strict=True
            )
        )
        and sum(origin) >= sum(server["backend"]) > 0,
        "Inconsistent request timing or missing lookup",
    )
    row.update(percentiles(after_dispatch, server["frequency"], "afterDispatch"))
    # Compare the intervals of the same slow requests. Subtracting two
    # percentiles would combine unrelated samples.
    slow = sorted(range(n), key=p["LatencyTicks"].__getitem__, reverse=True)[: math.ceil(n / 100)]
    row["tailCount"] = len(slow)
    # The residual includes scheduling the waiter's continuation. It is
    # wall time in the handler, not CPU time spent by the cache.
    residual = [t - o for t, o in zip(timings, origin, strict=True)]
    require(
        all(0 <= b <= t for b, t in zip(before_origin, residual, strict=True)),
        "Origin intervals exceed the lookup",
    )
    transport = [t - h for t, h in zip(after_dispatch, timings, strict=True)]
    for name, samples in (
        ("Dispatch", p["DispatchTicks"]),
        ("Http", transport),
        ("Origin", origin),
        ("Residual", residual),
    ):
        row[f"tail{name}Dominated"] = sum(2 * samples[i] > p["LatencyTicks"][i] for i in slow)
        row[f"tail{name}Share"] = round(
            sum(samples[i] for i in slow) / sum(p["LatencyTicks"][i] for i in slow), 6
        )
    row.update(percentiles(transport, server["frequency"], "transport"))
    # Before the origin starts, the owner reserves a key and starts the loader.
    # After it finishes, the cache publishes and the caller resumes. A waiter
    # joining an active load sees only the part overlapping its own lookup.
    suspended = [i for i in range(n) if not modes[i]]
    for name, samples in (
        ("Residual", [residual[i] for i in suspended]),
        ("BeforeOrigin", [before_origin[i] for i in suspended]),
        ("AfterOrigin", [residual[i] - before_origin[i] for i in suspended]),
    ):
        row.update(percentiles(samples, server["frequency"], "suspended" + name))
    slow = sorted(suspended, key=residual.__getitem__, reverse=True)[
        : math.ceil(len(suspended) / 100)
    ]
    total = sum(residual[i] for i in slow)
    row["suspendedTailAfterOriginShare"] = (
        round(sum(residual[i] - before_origin[i] for i in slow) / total, 6) if total else None
    )
    for ms in (10, 50):
        row[f"over{ms}ms"] = sum(1000 * t > ms * server["frequency"] for t in p["LatencyTicks"])
    for completed, name in ((True, "immediate"), (False, "suspended")):
        samples = [t for t, mode in zip(timings, modes, strict=True) if mode is completed]
        row.update(percentiles(samples, server["frequency"], name))
        requests = [t for t, mode in zip(after_dispatch, modes, strict=True) if mode is completed]
        row.update(percentiles(requests, server["frequency"], name + "Http"))
    return row


@contextmanager
def serve(command, env, folder, role, *extra):
    ready = folder / (role + ".txt")
    args = [*command, "--backend", role, "--ready-file", ready, *extra]
    with (folder / (role + ".log")).open("wb") as log:
        proc = subprocess.Popen(args, env=env, stdout=log, stderr=subprocess.STDOUT)
        try:
            start = time.monotonic()
            while True:
                require(proc.poll() is None, f"{role} stopped in {folder}")
                require(time.monotonic() - start < 30, f"{role} startup timeout")
                if ready.exists() and (address := ready.read_text().strip()):
                    break
                time.sleep(0.02)
            yield address
            require(proc.poll() is None, f"{role} exited during measurement")
        finally:
            if proc.poll() is None:
                proc.terminate()
            try:
                proc.wait(timeout=10)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait()
                raise


def trial(command, env, folder, profile, expiry):
    folder.mkdir()
    output = folder / "result.json"
    with serve(command, env, folder, "origin") as origin:
        with serve(command, env, folder, "cache", "--origin", origin, "--expiry", expiry) as url:
            args = [*command, "--mode", "client", "--url", url, "--output", output]
            if profile["paced"]:
                args.append("--paced")
            with (folder / "client.log").open("wb") as log:
                subprocess.run(
                    args,
                    env=env,
                    check=True,
                    stdout=log,
                    stderr=subprocess.STDOUT,
                    timeout=profile["warmupSeconds"] + profile["seconds"] + 90,
                )
    return json.loads(output.read_bytes())


def paired(rows, smoke):
    """Keep both candidate A/A trials separate from the comparison with the reference."""
    rounds = 1 if smoke else 4
    by_arm = {(r["expiry"], r["round"], r["arm"]): r for r in rows}
    require(len(by_arm) == len(rows) == (4 if smoke else 32), "Incomplete trial matrix")
    require(len({r["runtime"] for r in rows}) == 1, "Runtime changed between trials")
    for expiry in ("ttl", "variable"):
        for metric in (
            "cpuUs",
            "bytes",
            "loadSuccesses",
            "httpP99Us",
            "httpP999Us",
            "afterDispatchP99Us",
            "immediateP99Us",
            "suspendedResidualP99Us",
            "suspendedBeforeOriginP99Us",
            "suspendedAfterOriginP99Us",
            "originP99Us",
        ):

            def samples(arm):
                return [by_arm[expiry, i, arm][metric] for i in range(1, rounds + 1)]

            def changes(before, after):
                return [
                    round(100 * (b / a - 1), 3) if a else None
                    for a, b in zip(before, after, strict=True)
                ]

            reference, candidate = samples("reference"), samples("candidate")
            yield {
                "expiry": expiry,
                "metric": metric,
                "referenceMedian": statistics.median(reference),
                "candidateMedian": statistics.median(candidate),
                "pairedChangesPercent": changes(reference, candidate),
                "aaChangesPercent": [] if smoke else changes(samples("left"), samples("right")),
            }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dotnet", default=shutil.which("dotnet"), type=Path)
    parser.add_argument("--framework", choices=("net8.0", "net10.0"), default="net10.0")
    parser.add_argument("--reference", required=True, type=Path)
    parser.add_argument("--candidate", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument(
        "--probe-build",
        type=Path,
        help="Release directory built against the older assembly version",
    )
    parser.add_argument("--smoke", action="store_true")
    parser.add_argument("--paced", action="store_true", help="Spin between client arrivals")
    args = parser.parse_args()
    folder = args.output.resolve()
    folder.mkdir(parents=True)
    build = (
        args.probe_build or ROOT / "tools/LoadingCache.ServiceProbe/bin/Release" / args.framework
    )
    require((build / PROBE).exists(), "Build the probe in Release first")
    profile = dict(
        mixed=True,
        paced=args.paced,
        rate=2000,
        maxPending=256,
        timeoutMilliseconds=5000,
        warmupSeconds=2 if args.smoke else 10,
        seconds=4 if args.smoke else 30,
    )
    env = dict(os.environ, DOTNET_gcServer="1", DOTNET_NOLOGO="1")
    dotnet = args.dotnet.resolve()
    binaries = {}
    for name, dll in (("reference", args.reference), ("candidate", args.candidate)):
        target = folder / name
        shutil.copytree(build, target)
        shutil.copyfile(dll, target / "LoadingCache.dll")
        (target / "LoadingCache.pdb").unlink(missing_ok=True)
        binaries[name] = file_manifest(target)
    for name, digest in binaries["reference"].items():
        if name not in ("LoadingCache.dll", "LoadingCache.pdb"):
            require(binaries["candidate"][name] == digest, f"Unmatched driver file {name}")
    sources = {path: sha(ROOT / path) for path in source_paths()}
    write(
        folder / "manifest.json",
        {
            "profile": profile,
            "platform": platform.platform(),
            "dotnet": str(dotnet),
            "framework": args.framework,
            "binaries": binaries,
            "sources": sources,
        },
    )
    rows = []
    with (folder / "trials.csv").open("w", newline="") as file:
        writer = None
        for index in range(1 if args.smoke else 4):
            for slot, expiry in enumerate(("ttl", "variable")):
                order = (
                    ["reference", "candidate"]
                    if args.smoke
                    else ["reference", "candidate", "left", "right"]
                )
                if (index + slot) % 2:
                    order.reverse()
                if index >= 2:
                    order = order[2:] + order[:2]
                for arm in order:
                    version = "reference" if arm == "reference" else "candidate"
                    target = folder / version
                    case = folder / f"{index + 1}-{expiry}-{arm}"
                    print(case.name, flush=True)
                    command = [
                        dotnet,
                        target / PROBE,
                        "--mixed",
                        "--rate",
                        str(profile["rate"]),
                        "--warmup-seconds",
                        str(profile["warmupSeconds"]),
                        "--seconds",
                        str(profile["seconds"]),
                    ]
                    result = trial(command, env, case, profile, expiry)
                    version_prefix = ".NET " + args.framework.removeprefix("net") + "."
                    require(
                        result["server"]["runtime"].startswith(version_prefix), "Wrong framework"
                    )
                    require(file_manifest(target) == binaries[version], "Driver changed")
                    digest = binaries[version]["LoadingCache.dll"]
                    row = {
                        "round": index + 1,
                        "arm": arm,
                        "dll": digest,
                        **summarise(result, profile, expiry, digest),
                        "raw": sha(case / "result.json"),
                    }
                    if writer is None:
                        writer = csv.DictWriter(file, fieldnames=list(row))
                        writer.writeheader()
                    writer.writerow(row)
                    file.flush()
                    rows.append(row)
    require(sources == {path: sha(ROOT / path) for path in source_paths()}, "Sources changed")
    write(
        folder / "summary.json",
        {
            "status": "smoke-only" if args.smoke else "diagnostic-only",
            "requests": sum(r["requests"] for r in rows),
            "trialsSha256": sha(folder / "trials.csv"),
            "comparisons": list(paired(rows, args.smoke)),
        },
    )


if __name__ == "__main__":
    main()
