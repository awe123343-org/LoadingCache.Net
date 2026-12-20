"""Compare frozen LoadingCache assemblies on the four v1 self-regression profiles."""

import argparse
import hashlib
import itertools
import json
import shutil
import subprocess
import tempfile
from pathlib import Path
from statistics import median

TOOLS = Path(__file__).resolve().parents[1]
CASES = {
    "resident": (0, 7),
    "mixed": (786432, 21),
    "size-churn": (524288, 6),
    "async-completed-miss": (327680, 9),
}


def require(valid, detail):
    if not valid:
        raise ValueError(detail)


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def plan(smoke):
    for index in range(1 if smoke else 3):
        cells = itertools.product((8, 10), ("off", "on"), CASES)
        for n, (runtime, stats, case) in enumerate(cells):
            step = 1 if (index + n) % 2 == 0 else -1
            pairs = [("reference", "candidate"), ("left", "right")]
            for pair in pairs[::step]:
                for label in pair[::step]:
                    yield dict(
                        round=index + 1, runtime=runtime, stats=stats, case=case, label=label
                    )


def profile(job, smoke):
    scenario = job["case"]
    cycles, warm = CASES[scenario]
    options = dict(
        capacity=1024, runs=2 if smoke else 5, warmups=1 if smoke else warm, statistics=job["stats"]
    )
    if scenario == "resident":
        return "HitProbe", dict(
            options,
            backend="loadingcache",
            key_mode="preboxed",
            residents=1024,
            pattern="cycle",
            workers=1,
            expiration="none",
            duration_ms=100 if smoke else 350,
            diagnostics="on",
        )
    return "ScenarioProbe", dict(
        options, scenario=scenario, cycles=4096 if smoke else cycles, fan_in=4
    )


def check(job, data, smoke, driver, cache):
    probe, options = profile(job, smoke)
    require(data["runtime"].startswith(f".NET {job['runtime']}."), job)
    hit = probe == "HitProbe"
    if hit:
        require(data["backendAssemblySha256"].lower() == cache, job)
        require(data["harnessAssemblySha256"].lower() == driver, job)
        require(not data.get("failure") and data["backend"] == "loadingcache", job)
        require(data["workers"] == 1 and data["keyMode"] == "preboxed", job)
        require(data["expiration"] == "none" and data["pattern"] == "cycle", job)
        require(data["durationMilliseconds"] == options["duration_ms"], job)
    else:
        require(
            data["cacheSha256"].lower() == cache and data["harnessSha256"].lower() == driver, job
        )
        require(data["options"]["scenario"] == job["case"], job)
        require(data["options"]["cycles"] == options["cycles"], job)
        require(data["options"]["seed"] == 419 and data["traceSha256"] is None, job)
    actual = data if hit else data["options"]
    stats = job["stats"] == "on"
    require(actual["statistics"] == stats and actual["capacity"] == 1024, job)
    require(all(actual[k] == options[k] for k in ("warmups", "runs")), job)
    require(len(data["samples"]) == options["warmups"] + options["runs"], job)
    rows = []
    for i, s in enumerate(data["samples"]):
        require(s["warmup"] == (i < options["warmups"]), job)
        require(s["sampleIndex" if hit else "index"] == i, job)
        if hit:
            n = s["operations"]
            turns, tail = divmod(n, 1024)
            require(n > 0 and s["workersOperations"] == [n] and s["misses"] == 0, job)
            require(s["checksum"] == (turns * 1024 * 1025 + tail * (tail + 1)) // 2, job)
            require(s["boundsPassed"] and s["residentCount"] == s["weightedSize"] == 1024, job)
            require(not stats or (s["hitsDelta"] == n and s["missesDelta"] == 0), job)
            before, after = s["diagnostics"]["before"], s["diagnostics"]["after"]
            require(0 <= after["reserved"] - before["reserved"] <= n, job)
            if stats:
                require(
                    sum(after[k] - before[k] for k in ("reserved", "droppedFull", "droppedFailed"))
                    == n,
                    job,
                )
            seconds = s["wallSeconds"] + s["cleanupSeconds"]
            allocated = s["managedAllocatedBytes"]
        else:
            n = options["cycles"]
            calls = n if job["case"] == "async-completed-miss" else 0
            require(s["validated"] and s["name"] == job["case"] and s["checksum"] > 0, job)
            require(s["operations"] == n + calls and s["backendCalls"] == calls, job)
            require(s["maintenanceBacklog"] == 0 and s["bulkCalls"] == s["callbacks"] == 0, job)
            require(0 < s["finalCount"] == s["finalWeight"] <= s["maximum"] == 1024, job)
            seconds, allocated = s["seconds"], s["allocatedBytes"]
        require(seconds > 0 and s["processCpuTicks"] >= 0 and allocated >= 0, job)
        if not s["warmup"]:
            rows.append((1e9 * seconds / n, 100 * s["processCpuTicks"] / n, allocated / n))
    return dict(zip(("wallNs", "cpuNs", "bytes"), map(median, zip(*rows))))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--reference", required=True, type=Path, help="Reference LoadingCache.dll")
    parser.add_argument(
        "--reference-tools",
        type=Path,
        default=TOOLS,
        help="Built tools directory for an API-incompatible reference. Keep the workload identical.",
    )
    parser.add_argument(
        "--candidate",
        type=Path,
        default=TOOLS.parent / "src/LoadingCache/bin/Release/net8.0/LoadingCache.dll",
    )
    parser.add_argument(
        "--output", required=True, type=Path, help="New JSONL file with all samples"
    )
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--smoke", action="store_true", help="Short wiring check only")
    args = parser.parse_args()
    files = {"reference": args.reference, "candidate": args.candidate}
    hashes = {label: digest(path) for label, path in files.items()}
    require(len(set(hashes.values())) == 2, "Reference and candidate are identical")
    for runtime, probe in itertools.product(("net8.0", "net10.0"), ("HitProbe", "ScenarioProbe")):
        project = "LoadingCache." + probe
        folder = Path(project) / "bin/Release" / runtime
        for tools in {TOOLS, args.reference_tools}:
            for suffix in (".dll", ".deps.json", ".runtimeconfig.json"):
                path = tools / folder / (project + suffix)
                require(path.is_file(), f"Missing probe build output {path}")
        config = folder / (project + ".runtimeconfig.json")
        require(
            json.loads((TOOLS / config).read_bytes())
            == json.loads((args.reference_tools / config).read_bytes()),
            f"Different runtime configurations for {project} {runtime}",
        )
    drivers = {}
    with tempfile.TemporaryDirectory() as directory, args.output.open("x", encoding="utf8") as out:
        root = Path(directory)
        for job in plan(args.smoke):
            probe, options = profile(job, args.smoke)
            project = "LoadingCache." + probe
            runtime = f"net{job['runtime']}.0"
            source = "reference" if job["label"] == "reference" else "candidate"
            tools = args.reference_tools if source == "reference" else TOOLS
            target = root / source / runtime / project
            dll = target / (project + ".dll")
            if not target.exists():
                shutil.copytree(tools / project / "bin/Release" / runtime, target)
                drivers[dll] = digest(dll)
            shutil.copyfile(files[source], target / "LoadingCache.dll")
            output = root / "sample.json"
            output.unlink(missing_ok=True)
            command = [args.dotnet, str(dll), "--output", str(output)]
            for key, value in options.items():
                command.extend(["--" + key.replace("_", "-"), str(value)])
            subprocess.run(command, check=True, stdout=subprocess.DEVNULL)
            data = json.loads(output.read_text(encoding="utf8"))
            medians = check(job, data, args.smoke, drivers[dll], hashes[source])
            print(
                json.dumps(
                    dict(job, smoke=args.smoke, medians=medians, result=data), separators=(",", ":")
                ),
                file=out,
                flush=True,
            )
            print(*job.values(), *[round(v, 4) for v in medians.values()], flush=True)


if __name__ == "__main__":
    main()
