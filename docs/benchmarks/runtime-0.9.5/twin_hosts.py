"""Replay the same scheduled arrivals against two fresh service processes."""

import argparse
import contextlib
import csv
import json
import os
import subprocess
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[3] / "tools/LoadingCache.ServiceProbe"))
from run import file_manifest, metrics, require, sha
from traffic import PROBE, serve


def audit(path, profile, files, kind, expiry, stats, reverse):
    payload = json.loads(path.read_bytes())
    require(len(payload) == 2, "Missing server")
    left, right = (x["server"] for x in payload)
    require(
        all(
            left[field] == right[field]
            for field in (
                "runtime",
                "architecture",
                "os",
                "logicalProcessors",
                "coreLibrarySha256",
                "aspNetCoreAssemblySha256",
            )
        )
        and left["argv"] != right["argv"]
        and payload[0]["stopwatchFrequency"] == payload[1]["stopwatchFrequency"],
        "Mismatched or repeated service process",
    )
    rows = []
    for side, result in enumerate(payload):
        host = result["server"]
        role = kind if side else "control"
        require(
            result["side"] == side
            and result["reverse"] == reverse
            and host["backend"] == role
            and host["expiry"] == expiry
            and host["statistics"] == (side == 1 and stats)
            and host["runtime"] == ".NET " + result["runtime"]
            and host["serverGc"]
            and result["serverGc"]
            and host["cacheAssemblySha256"].lower() == files["LoadingCache.dll"]
            and host["probeAssemblySha256"].lower() == files[PROBE],
            "Wrong application, runtime or pairing",
        )
        data = metrics(result, profile, role)
        require(data["valid"], "Incomplete service trial")
        rows.append(
            {
                **data,
                "backend": role,
                "stats": host["statistics"],
                "wall": host["wallSecondsIncludingDrain"],
                "requests": host["measuredRequests"],
            }
        )
    for phase in ["readiness", "warmup", "measured"]:
        a, b = [x[phase]["DispatchTicks"] for x in payload]
        for i, (x, y) in enumerate(zip(a, b, strict=True)):
            order = (i ^ (i >> 1) ^ reverse) & 1
            require(x >= y if order else x <= y, "Changed send order")
    return rows


def main():
    parser = argparse.ArgumentParser()
    for key in ["dotnet", "server", "client", "output"]:
        parser.add_argument("--" + key, type=Path, required=True)
    parser.add_argument("--smoke", action="store_true")
    parser.add_argument("--verify", action="store_true")
    parser.add_argument("--paced", action="store_true", help="Use a dedicated spinning dispatcher.")
    args = parser.parse_args()
    cmd = [str(args.dotnet.resolve()), str(args.server.resolve() / PROBE)]
    env = dict(os.environ, DOTNET_gcServer="1", DOTNET_USE_POLLING_FILE_WATCHER="1")
    profile = dict(
        rate=2000,
        warmupSeconds=1 if args.smoke else 10,
        seconds=2 if args.smoke else 30,
        maxPending=256,
        timeoutMilliseconds=5000,
        paced=args.paced,
    )
    files = file_manifest(args.server)
    client = sha(args.client)
    rows = []
    if not args.verify:
        args.output.mkdir(parents=True)
    precise = True
    cells = [("control", "ttl", False)] + [
        ("cache", e, s) for e in ("ttl", "tti") for s in (False, True)
    ]
    if args.smoke:
        cells = [cells[0], cells[-1]]
    for kind, expiry, stats in cells:
        if not precise and kind == "cache" and not args.smoke:
            break
        for rep in range(1 if args.smoke else 3):
            reverse = int(rep == 1)
            folder = args.output / f"{kind}-{expiry}-{int(stats)}-{rep}"
            raw = folder / "trial.json"
            if not args.verify:
                with contextlib.ExitStack() as stack:
                    urls = ["", ""]
                    for side in [reverse, 1 - reverse]:
                        home = folder / str(side)
                        home.mkdir(parents=True)
                        opts = ["--expiry", expiry]
                        if side and stats:
                            opts.append("--statistics")
                        urls[side] = stack.enter_context(
                            serve(cmd, env, home, kind if side else "control", *opts)
                        )
                    with (folder / "client.log").open("wb") as log:
                        subprocess.run(
                            [
                                cmd[0],
                                args.client.resolve(),
                                *urls,
                                raw.resolve(),
                                str(reverse),
                                str(profile["warmupSeconds"]),
                                str(profile["seconds"]),
                                *(["--paced"] if args.paced else []),
                            ],
                            env=env,
                            stdout=log,
                            stderr=subprocess.STDOUT,
                            timeout=120,
                            check=True,
                        )
            a, b = audit(raw, profile, files, kind, expiry, stats, reverse)
            cpu = b["cpuSecondsPerRequest"] / a["cpuSecondsPerRequest"] - 1
            p99 = b["p99Microseconds"] / a["p99Microseconds"] - 1
            if kind == "control" and max(abs(cpu), abs(p99)) > 0.05:
                precise = False
            print(
                folder.name, "CPU and p99 %", round(100 * cpu, 2), round(100 * p99, 2), flush=True
            )
            for side, data in enumerate([a, b]):
                rows.append(
                    dict(
                        test=kind,
                        expiry=expiry,
                        rep=rep,
                        side=side,
                        **data,
                        core=files["LoadingCache.dll"],
                        probe=files[PROBE],
                        client=client,
                        raw=sha(raw),
                    )
                )
    require(sha(args.client) == client and file_manifest(args.server) == files, "Binary changed")
    summary = args.output / "results.csv"
    if args.verify:
        with summary.open() as f:
            require(
                list(csv.DictReader(f)) == [{k: str(v) for k, v in x.items()} for x in rows],
                "Summary mismatch",
            )
    else:
        with summary.open("x", newline="") as f:
            writer = csv.DictWriter(f, fieldnames=list(rows[0]), lineterminator="\n")
            writer.writeheader()
            writer.writerows(rows)


if __name__ == "__main__":
    main()
