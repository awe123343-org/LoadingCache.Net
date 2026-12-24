"""Cross-check quiescent removal snapshots in a completed EnduranceProbe log."""

import hashlib
import json
import sys
from pathlib import Path


def issues(cache):
    n = cache["Notifications"]
    if n["Queued"] or n["HandlerRunning"]:
        yield "work after quiescence"
    if n["HandlerFailures"] or n["ScheduleRejections"]:
        yield "callback or scheduling failure"
    if cache["ListenerCalls"] != n["Delivered"] or n["Invoked"] != n["Delivered"]:
        yield "callback count changed"
    if n["Enqueued"] != n["Invoked"] + n["DroppedSchedule"] + n["DroppedShutdown"]:
        yield "unsettled admissions"
    if cache["StatisticsEnabled"]:
        s = cache["Statistics"]
        removed = sum(v for k, v in s.items() if k.endswith("Removals")) + s["Collected"]
        if s["ListenerDrops"] != n["Dropped"] or removed != n["Delivered"] + n["Dropped"]:
            yield "removal totals disagree"


def audit(path):
    data = path.read_bytes()
    records = [json.loads(line) for line in data.splitlines()]
    start, end = records[0], records[-1]
    if start["Event"] != "start" or end["Event"] != "passed":
        raise ValueError("Expected a completed, passing probe")
    snapshots = enabled = inconsistent = delivered = dropped = 0
    clears = []
    for record in records:
        if record["Event"] not in ("progress", "cleared"):
            continue
        cleared = record["Event"] == "cleared"
        if cleared:
            clears.append(record["cycle"])
        if sorted(c["Mode"] for c in record["Caches"]) != [0, 1, 2, 3]:
            raise ValueError("Expected all four caches")
        for cache in record["Caches"]:
            snapshots += 1
            enabled += cache["StatisticsEnabled"]
            if cleared:
                delivered += cache["Notifications"]["Delivered"]
                dropped += cache["Notifications"]["Dropped"]
            problems = list(issues(cache))
            if problems:
                inconsistent += 1
                print(record["Event"], record["cycle"], cache["Mode"], problems)
    if clears != list(range(end["Cycles"])) or not snapshots:
        raise ValueError("Expected one final clear per generation")
    print(start["Runtime"], start["CacheAssemblySha256"].lower(), hashlib.sha256(data).hexdigest())
    print(snapshots, "snapshots,", enabled, "with statistics,", inconsistent, "inconsistent")
    print(delivered, "delivered,", dropped, "dropped")
    return inconsistent


if __name__ == "__main__":
    if len(sys.argv) != 2:
        raise SystemExit("Usage: notifications.py path/to/endurance.log")
    sys.exit(int(audit(Path(sys.argv[1])) != 0))
