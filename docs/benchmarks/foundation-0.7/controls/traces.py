"""Export reproducible 0.7.0 trace inputs for both runtimes."""

import argparse
import hashlib
from bisect import bisect_left
from itertools import accumulate
from pathlib import Path


def generate(folder, large):
    capacity, size = (65536, 1048576) if large else (1024, 524288)
    ranks = list(accumulate(1 / (i + 1) ** 1.1 for i in range(capacity * 4)))
    kinds = ["cycle", "phase", "uniform", "hotset-scan", "zipf"]
    if large:
        kinds.extend(["switch", "promote", "bursts"])
    for kind in kinds:
        path = folder / f"{kind}.txt"
        state = 419
        with path.open("x", encoding="ascii", newline="\n") as stream:
            for i in range(size):
                state = (state * 1664525 + 1013904223) & 0xFFFFFFFF
                hot = (state * (capacity // 2)) >> 32
                if kind == "cycle":
                    key = i % (capacity + capacity // 8)
                elif kind == "phase":
                    key = hot if i < size // 2 else hot + capacity * 2
                elif kind == "uniform":
                    key = (state * capacity * 4) >> 32
                elif kind == "hotset-scan":
                    key = hot if i % (capacity * 8) < capacity * 6 else capacity + i
                elif kind == "switch":
                    key = (state * 16384 >> 32) + (i // 65536 % 12) * 16384
                    if i % 8 == 0:
                        key = size + i
                elif kind == "promote":
                    key = (state * 49152 >> 32) + (49152 if 393216 <= i < 786432 else 0)
                elif kind == "bursts":
                    if i % 3 == 0:
                        key = state * 8192 >> 32
                    elif i % 3 == 1:
                        key = hot + (i // 8192) * 4096 + 8192
                    else:
                        key = size + i
                else:
                    key = bisect_left(ranks, (state + 0.5) / (1 << 32) * ranks[-1])
                stream.write(f"{key}\n")
        print(hashlib.sha256(path.read_bytes()).hexdigest(), path.name)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("--large", action="store_true")
    args = parser.parse_args()
    args.output.mkdir(parents=True, exist_ok=False)
    generate(args.output, args.large)
