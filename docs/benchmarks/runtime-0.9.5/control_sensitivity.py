"""Sensitivity of a resident A/A pair to one second of scheduled traffic.

Run on the two verified raw.json files or the shared trial.json file.
This script has no role in the admission decision.
"""

import argparse
import bisect
import hashlib
import json
import math
from pathlib import Path


def quantiles(values, width):
    """Return nearest-rank p99 and then each hypothetical omission."""
    n = len(values)
    rank = (n - width) // 100
    # With width observations unavailable, the remaining tail rank
    # cannot reach beyond this many of the original slowest requests.
    tail = sorted(range(n), key=values.__getitem__, reverse=True)
    yield values[tail[n // 100]]
    order = {key: i for i, key in enumerate(tail[: rank + width + 1])}
    live = [r for k, r in order.items() if k >= width]
    yield values[tail[live[rank]]]
    for right in range(width, n):
        if right - width in order:
            bisect.insort(live, order[right - width])
        if right in order:
            live.pop(bisect.bisect_left(live, order[right]))
        yield values[tail[live[rank]]]


def measure(arm):
    sample = arm["measured"]
    raw = sample["LatencyTicks"]
    if (
        sample["Completed"] != len(raw)
        or len(raw) != 60_000
        or sample["Outcomes"] != ["completed"] * len(raw)
        or arm["server"]["actualLoads"] != 0
        or min(raw) <= 0
    ):
        raise ValueError("Expected a complete resident control")
    result = list(quantiles(raw, 2_000))
    scale = 1_000_000 / arm["stopwatchFrequency"]
    if not math.isclose(result[0] * scale, sample["P99Microseconds"]):
        raise ValueError("Full p99 mismatch")
    return [x * scale for x in result]


def compare(paths):
    inputs = [path.read_bytes() for path in paths]
    hashes = [hashlib.sha256(payload).hexdigest() for payload in inputs]
    paired = len(inputs) == 1
    if paired:
        first, second = json.loads(inputs[0])
    elif len(inputs) == 2:
        first, second = map(json.loads, inputs)
    else:
        raise ValueError("Provide one shared trial or two independent runs")
    a, b = map(measure, (first, second))
    result = {
        "p99FirstUs": a[0],
        "p99SecondUs": b[0],
        "fullPct": 100 * (b[0] / a[0] - 1),
        "minPct": 100 * (min(b) / max(a) - 1),
        "maxPct": 100 * (max(b) / min(a) - 1),
        "alignedMinPct": None,
        "alignedMaxPct": None,
        "firstDigest": hashes[0],
        "secondDigest": hashes[-1],
    }
    if paired:
        deltas = [100 * (y / x - 1) for x, y in zip(a, b, strict=True)]
        result.update(alignedMinPct=min(deltas), alignedMaxPct=max(deltas))
    return result


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("paths", type=Path, nargs="+")
    print(json.dumps(compare(parser.parse_args().paths), indent=2))
