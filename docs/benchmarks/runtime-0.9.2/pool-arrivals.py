"""Pool exact scheduled-write tails across one to four PacedWriters processes."""

import array
import csv
import sys
from pathlib import Path

WINDOWS = 8
PROCESSES = 4
REQUESTS = 327_680
SIZES = {"dispatch": REQUESTS // 64, "call": REQUESTS, "queue": REQUESTS, "total": REQUESTS}


def rank(n, denominator):
    """One-based rank from the end for index floor((n - 1) * (1 - 1/d))."""
    return n - (n - 1) * (denominator - 1) // denominator


def read_windows(path):
    ticks = array.array("q")
    ticks.frombytes(path.read_bytes())
    if sys.byteorder != "little":
        ticks.byteswap()
    if not ticks or ticks[0] <= 0:
        raise ValueError(f"Invalid tick frequency in {path}")
    offset = 1
    for _ in range(WINDOWS):
        for phase, n in SIZES.items():
            # Drivers round up n / 1000 before adding one boundary element.
            keep = (n * WINDOWS * PROCESSES + 999) // 1000 + 1
            part = ticks[offset : offset + keep]
            if len(part) != keep or part[0] < 0 or any(a > b for a, b in zip(part, part[1:])):
                raise ValueError(f"Invalid {phase} samples in {path}")
            yield phase, [v * 1_000_000 / ticks[0] for v in part]
            offset += keep
    if offset != len(ticks):
        raise ValueError(f"Unexpected trailing data in {path}")


def pool(paths):
    if not 1 <= len(paths) <= PROCESSES or len(set(paths)) != len(paths):
        raise ValueError("Provide one to four distinct files for the same workload and engine")
    samples = {phase: [] for phase in SIZES}
    for path in paths:
        for phase, part in read_windows(path):
            samples[phase].extend(part)
    for phase, values in samples.items():
        n = SIZES[phase] * WINDOWS * len(paths)
        values.sort()
        yield phase, n, values[-rank(n, 1000)], values[-rank(n, 10000)], values[-1]


if __name__ == "__main__":
    writer = csv.writer(sys.stdout, lineterminator="\n")
    writer.writerow(["phase", "samples", "p999us", "p9999us", "maxUs"])
    for phase, n, *latencies in pool([Path(p).resolve() for p in sys.argv[1:]]):
        writer.writerow([phase, n, *(f"{v:.3f}" for v in latencies)])
