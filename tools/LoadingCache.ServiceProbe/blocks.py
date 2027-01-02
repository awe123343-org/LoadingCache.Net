"""Local resident crossover. The independent-host budget in run.py remains separate."""

import argparse
import csv
import json
import math
import os
import shutil
import subprocess
from pathlib import Path

from run import file_manifest, require, sha, validate_phases, write
from traffic import PROBE, serve


def compare(path, backend, expiry, stats, reverse, pairs, warmup, files, paired=False):
    raw = json.loads(path.read_bytes())
    hz = raw["frequency"]
    pid = raw["blocks"][0]["host"]["pid"]

    def p99(samples):
        return sorted(samples)[math.ceil(len(samples) * 0.99) - 1] * 1e6 / hz

    require(
        raw["diagnostic"] == "resident-blocks"
        and raw["rate"] == 2000
        and raw["paced"]
        and raw["warmupSeconds"] == warmup
        and raw["reverse"] == reverse
        and raw["pairs"] == pairs
        and isinstance(hz, int)
        and hz > 0,
        "Wrong diagnostic profile",
    )
    first = int(reverse)
    schedule = [(-2, 0, 1), (-1, first, 2000 * warmup), (-1, first ^ 1, 2000 * warmup)]
    schedule += [(p, first ^ (p & 1) ^ i, 4096) for p in range(pairs) for i in (0, 1)]
    records = []
    elapsed = [[], []]
    for (pair, arm, n), block in zip(schedule, raw["blocks"], strict=True):
        host = block["host"]
        phase = block["phase"]
        require((block["pair"], block["side"]) == (pair, arm), "Unexpected order")
        validate_phases(hz, 256, [(str(pair), phase, n)])
        require(
            host["backend"] == backend
            and host["expiry"] == expiry
            and host["statistics"] == stats
            and host["right"] == bool(arm)
            and host["frequency"] == hz
            and host["pid"] == pid
            and host["cacheHash"].lower() == files["LoadingCache.dll"]
            and host["probeHash"].lower() == files[PROBE]
            and host["serverGc"]
            and host["loads"] == 0
            and phase["Completed"] == n
            and 0 < host["cpuUs"] < math.inf,
            "Unexpected backend, incomplete block or invalid CPU sample",
        )
        drain = host["settled"]
        arms = host.get("arms")
        if paired:
            require(
                arms is not None
                and len(arms) == n
                and all(side is (bool(arm) ^ (i % 4 in (1, 2))) for i, side in enumerate(arms)),
                "Wrong request assignment",
            )
        else:
            require(arms is None, "Unexpected request pairing")
        if (arm or (paired and n > 1)) and backend == "cache":
            require(
                drain
                and drain["attempts"] > 0
                and all(
                    drain["final"][k] == 0
                    for k in (
                        "inFlightLoads",
                        "maintenanceBacklog",
                        "writeBufferBacklog",
                        "maintenanceFaults",
                    )
                ),
                "Incomplete drain",
            )
        else:
            require(drain is None, "Unexpected drain")
        total = phase["LatencyTicks"]
        dispatch = phase["DispatchTicks"]
        outside = [t - d for t, d in zip(total, dispatch, strict=True)]
        reads = host["reads"]
        require(all(0 <= a <= t for a, t in zip(reads, outside, strict=True)), "Unmatched read")
        require(max(phase["PendingAtDispatch"]) < 256, "Exceeded request limit")
        if pair < 0:
            continue

        if paired:
            for side, ticks in zip(arms, total, strict=True):
                elapsed[int(side)].append(ticks)
        else:
            elapsed[arm].extend(total)
        records.append(
            dict(
                trial=path.parent.name,
                pair=pair,
                arm=arm,
                runtime=host["runtime"],
                n=n,
                cpuUs=host["cpuUs"] / n,
                total99=p99(total),
                dispatch99=p99(dispatch),
                sent99=p99(outside),
                lookup99=p99(reads),
                maxPending=max(phase["PendingAtDispatch"]),
            )
        )
    summary = dict(name=path.parent.name, raw=sha(path), pid=pid, reverse=reverse)
    for arm, name in enumerate(("Left", "Right")):
        require(len(elapsed[arm]) == pairs * 4096, "Unbalanced trial")
        if not paired:
            summary[f"cpu{name}"] = sum(r["cpuUs"] for r in records if r["arm"] == arm) / pairs
        summary[f"p99{name}"] = p99(elapsed[arm])
    if paired:
        summary["cpuCombined"] = sum(r["cpuUs"] for r in records) / len(records)
    return records, summary


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dotnet", type=Path, required=True)
    parser.add_argument("--bin", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--smoke", action="store_true")
    parser.add_argument("--paired-requests", action="store_true")
    args = parser.parse_args()
    folder = args.output.resolve()
    folder.mkdir(parents=True)
    frozen = folder / "bin"
    shutil.copytree(args.bin, frozen)
    files = file_manifest(frozen)
    pairs, warmup, repeat = (2, 1, 1) if args.smoke else (16, 10, 3)
    base = [str(args.dotnet.resolve()), str(frozen / PROBE), "--block-pairs", str(pairs)]
    if args.paired_requests:
        base.append("--paired-requests")
    env = dict(os.environ, DOTNET_USE_POLLING_FILE_WATCHER="1")
    summary = dict(status="running", binaries=files, command=base, smoke=args.smoke, results=[])
    write(folder / "summary.json", summary)
    rows = []
    try:
        profiles = [("control", "ttl", False)]
        profiles += [("cache", e, s) for e in ("ttl", "tti") for s in (False, True)]
        for j in range(repeat):
            for backend, expiry, stats in profiles[j:] + profiles[:j]:
                trial = folder / f"{j}-{backend}-{expiry}-{int(stats)}"
                trial.mkdir()
                output = trial / "result.json"
                options = ["--expiry", expiry] + (["--statistics"] if stats else [])
                reverse = j == 1
                with serve(base, env, trial, backend, *options) as url:
                    command = [
                        *base,
                        "--mode",
                        "client",
                        "--url",
                        url,
                        "--warmup-seconds",
                        str(warmup),
                        "--output",
                        str(output),
                        "--reverse",
                        str(int(reverse)),
                        "--paced",
                    ]
                    with (trial / "client.log").open("wb") as log:
                        subprocess.run(
                            command,
                            env=env,
                            stdout=log,
                            stderr=subprocess.STDOUT,
                            check=True,
                            timeout=210,
                        )
                blocks, result = compare(
                    output, backend, expiry, stats, reverse, pairs, warmup, files, args.paired_requests
                )
                rows.extend(blocks)
                summary["results"].append(result)
                write(folder / "summary.json", summary)
                print(json.dumps(result), flush=True)
        require(file_manifest(frozen) == files, "Binary changed")
        with (folder / "blocks.csv").open("w", newline="") as file:
            writer = csv.DictWriter(file, fieldnames=list(rows[0]), lineterminator="\n")
            writer.writeheader()
            writer.writerows(rows)
        summary["status"] = "smoke-only" if args.smoke else "diagnostic-only"
    except BaseException:
        summary["status"] = "failed"
        raise
    finally:
        write(folder / "summary.json", summary)


if __name__ == "__main__":
    main()
