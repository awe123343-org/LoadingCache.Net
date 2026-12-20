"""Recreate the exact newline-separated streams used by the trace probes."""

import argparse
import bisect
import csv
import hashlib
import math
import random
from pathlib import Path


CAPACITY = 1024
LENGTH = 524288
TRACES = ("cycle", "uniform", "zipf", "hotset-scan", "phase", "burst", "tail")


def requests(kind):
    c = CAPACITY
    if kind in ("burst", "tail"):
        burst = kind == "burst"
        rng = random.Random(441 if burst else 711)
        yield from range(c)
        for phase in range(32 if burst else 16):
            start = phase * (c // 8)
            for _ in range(32768 if burst else 196608):
                yield start + rng.randrange(c // 8)
            if not burst:
                for _ in range(8192):
                    yield start + c // 8 + rng.randrange(c // 8)
            yield from range(100000 + phase * c, 100000 + (phase + 1) * c)
            yield from range(start, start + (c // 8 if burst else c // 4))
        return

    state = 419
    if kind == "zipf":
        cdf = []
        total = 0.0
        for i in range(4 * c):
            total += 1.0 / math.pow(i + 1, 1.1)
            cdf.append(total)
    for i in range(LENGTH):
        state = (state * 1664525 + 1013904223) & 0xFFFFFFFF
        if kind == "cycle":
            yield i % (c + c // 8)
        elif kind == "uniform":
            yield state * (4 * c) >> 32
        elif kind == "zipf":
            yield bisect.bisect_left(cdf, (state + 0.5) / (2 ** 32) * total)
        elif kind == "hotset-scan":
            yield state * (c // 2) >> 32 if i % (8 * c) < 6 * c else c + i
        elif kind == "phase":
            yield (state * (c // 2) >> 32) + (0 if i < LENGTH // 2 else 2 * c)
        else:
            raise ValueError(kind)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("destination", type=Path, help="New output directory")
    parser.add_argument("--cases", nargs="+", choices=TRACES, default=TRACES)
    options = parser.parse_args()
    with Path(__file__).with_name("processes.csv").open(newline="") as source:
        expected = {}
        for row in csv.DictReader(source):
            if row["series"].endswith("trace"):
                stamp = int(row["operations"]), row["inputHash"]
                if expected.setdefault(row["case"], stamp) != stamp:
                    raise ValueError(f"Inconsistent references for {row['case']}")
    options.destination.mkdir()
    for kind in dict.fromkeys(options.cases):
        digest = hashlib.sha256()
        path = options.destination / (kind + ".txt")
        with path.open("xb") as out:
            for n, key in enumerate(requests(kind), 1):
                line = f"{key}\n".encode("ascii")
                out.write(line)
                digest.update(line)
        if (n, digest.hexdigest()) != expected[kind]:
            raise ValueError(f"{kind} does not match the recorded length and SHA-256")
        print(kind, n, digest.hexdigest())


if __name__ == "__main__":
    main()
