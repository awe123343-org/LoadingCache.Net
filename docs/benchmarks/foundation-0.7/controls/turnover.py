"""Reproduce the moving, mixed and recovery traces for the turnover check."""

import argparse
import hashlib
import math
from bisect import bisect_left
from itertools import accumulate
from pathlib import Path
from random import Random


def moving(mode, n, blocks, stage):
    rng = Random(6451039 + 11 * n + stage)
    size = blocks * n
    if mode.startswith("zipf"):
        alpha = {"zipfSkew": 1.23, "zipfWide": 0.91, "zipfShift": 1.10, "zipfWalk": 1.04}[mode]
        ranks = list(accumulate(1 / (i + 1) ** alpha for i in range(4 * n)))
    for i in range(size):
        if mode.startswith("zipf"):
            shift = {
                "zipfSkew": 0,
                "zipfWide": 0,
                "zipfShift": 3 * n * (i // (size // 3 + 1)),
                "zipfWalk": (i // n) * (n // 8),
            }[mode]
            yield bisect_left(ranks, rng.random() * ranks[-1]) + shift
        elif mode == "loop":
            yield i % (n + n // 16)
        elif mode == "loopWide":
            yield i % (n + n // 2)
        elif mode == "uniform":
            yield rng.randrange(3 * n)
        elif mode == "anchored":
            yield (
                rng.randrange(n // 8)
                if rng.random() < 0.55
                else (i // n) * n + n + rng.randrange(n // 2)
            )
        elif mode == "scan":
            yield rng.randrange(n // 4) if i // n % 3 != 2 else n + i
        elif mode == "sparse":
            yield rng.randrange(n // 64) if rng.random() < 0.12 else i + n
        elif mode == "moving":
            yield (
                i + n * blocks
                if rng.random() < 0.2
                else i // (n // 2) * (n // 8) + rng.randrange(n // 8)
            )
        elif mode == "carousel":
            yield i // (3 * n) % 4 * n + rng.randrange(n // 2)
        elif mode == "stationary":
            yield rng.randrange(n // 3) + min(i // (2 * n), 4) * n
        elif mode == "growing":
            yield rng.randrange(min(int(n * 1.4), n // 16 + i // 9))
        elif mode == "drift":
            yield (i // (n // 4)) * (n // 16) + rng.randrange(n // 4)
        elif mode == "spikes":
            yield (
                rng.randrange(n // 8)
                if rng.random() < 0.85
                else n + (i // n) * n + rng.randrange(n // 2)
            )
        elif mode == "bounce":
            yield n * (i // (n // 2) % 3) + rng.randrange(n // 3)
        elif mode == "trail":
            yield rng.randrange(max(1, i - n // 6), i + 2)
        elif mode == "expandingLoop":
            yield i % (n + n * (i // (4 * n) + 1) // 10)
        elif mode == "oldScan":
            yield i % (n // 2) if i < n * 5 or i >= size - n * 5 else n + i
        elif mode == "twoWindows":
            yield (
                (n + i // n * n + rng.randrange(n // 4))
                if (i // n) % 3 == 1
                else rng.randrange(n // 3)
            )
        elif mode == "reuse":
            yield rng.randrange(n // 2) if i % 8 < 3 else n + i // 8
        elif mode == "prefix":
            yield rng.randrange(n // 2) if i < size // 4 or i >= 3 * size // 4 else n + i // 4
        elif mode == "falloff":
            yield (
                n + i // 8
                if i < size // 3
                else (rng.randrange(n // 2) if i % 4 != 0 else n + size + i)
            )
        elif mode == "periodic":
            yield (i // n) * n + rng.randrange(n // 6) if i % 10 < 3 else 2 * size + i
        else:
            raise ValueError(mode)


def mixed(name, n, blocks):
    rng = Random(0xD4419 + n)
    total = n * blocks
    if name in ("skew", "reversal"):
        ranks = list(accumulate(math.pow(i + 1, -0.96) for i in range(5 * n)))
    for i in range(total):
        segment = i // (n * 3)
        hot = rng.randrange(n // 3)
        if name == "chase":
            yield total + i if i % 5 == 0 else (2 * i // (3 * n)) * n + rng.randrange(n // 5)
        elif name == "ring":
            yield i % (n + n // 5)
        elif name == "resident":
            yield hot if rng.random() < 0.68 else n + i // n * n + rng.randrange(n // 2)
        elif name == "sweep":
            yield n + i if i // n % 5 == 2 else hot
        elif name == "rotation":
            yield (segment % 5) * n + rng.randrange(3 * n // 5)
        elif name == "echo":
            yield hot if i % 5 == 0 else n + i // 5
        elif name == "pulse":
            yield hot if i // n % 3 != 0 else (segment + 1) * n + rng.randrange(n // 5)
        elif name == "skew":
            yield bisect_left(ranks, rng.random() * ranks[-1])
        elif name == "reversal":
            yield (
                (i // n) * n + hot
                if i < total // 2
                else total + bisect_left(ranks, rng.random() * ranks[-1])
            )
        else:
            raise ValueError(name)


def steady(name, n, blocks):
    rng = Random(977319 + 7 * n)
    base = blocks * n * 2
    for i in range(n * blocks):
        t = i // n
        origin = (t // 7) % 7 * n
        steady = rng.randrange(n // 4)
        if name == "surge":
            yield (
                n * (i // (2 * n)) + rng.randrange(n // 3)
                if t < blocks // 3
                else (base + steady if i % 4 else base + n + i)
            )
        elif name == "restart":
            yield rng.randrange(n // 2) if t % 25 < 16 else i + n
        elif name == "sticky":
            yield steady if i % 6 <= 1 else n + i // 6
        elif name == "rebase":
            yield steady if t < blocks // 3 else origin + n + rng.randrange(n // 2)
        elif name == "flicker":
            yield steady if t % 7 == 0 else n + origin + rng.randrange(n // 2)
        elif name == "displaced":
            yield (
                (i // n) * n + rng.randrange(n * 3 // 4) if rng.randrange(10) < 6 else base + steady
            )
        elif name == "lag":
            yield i % (n + n // 3) if t % 30 < 15 else base + steady
        elif name == "blocks":
            yield i // n * n + int(rng.random() ** 2 * n) if t % 4 else base + i
        else:
            raise ValueError(name)


def emit(folder, names, source, *parameters):
    folder.mkdir(parents=True)
    for case in names.split():
        path = folder / (case + ".txt")
        with path.open("x", encoding="ascii", newline="\n") as stream:
            for key in source(case, *parameters):
                stream.write(f"{key}\n")
        print(hashlib.sha256(path.read_bytes()).hexdigest(), folder.name, path.name)


def uniform(case, n, blocks):
    share, sample = map(int, case.split("_"))
    rng = Random(1204331 + sample)
    universe = 24 * n // share
    for _ in range(blocks * n):
        yield rng.randrange(universe)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("--uniform-only", action="store_true")
    args = parser.parse_args()
    root = args.output
    if args.uniform_only:
        names = " ".join(f"{share:02}_{i}" for share in (3, 6, 12, 18) for i in range(5))
        for n, blocks in ((8192, 64), (65536, 16)):
            emit(root / f"uniform-{n}", names, uniform, n, blocks)
        raise SystemExit(0)
    inputs = {
        0: "loop loopWide uniform zipfSkew zipfWide zipfShift anchored scan sparse moving carousel stationary",
        1: "growing drift spikes bounce trail expandingLoop oldScan twoWindows zipfWalk reuse prefix falloff periodic",
    }
    for n, blocks, stage in (
        (1024, 128, 0),
        (8192, 24, 0),
        (1024, 128, 1),
        (8192, 48, 1),
        (65536, 16, 1),
    ):
        emit(root / f"trials-{n}-{blocks}-{stage}", inputs[stage], moving, n, blocks, stage)
    for n, blocks in ((1024, 120), (8192, 36), (65536, 18)):
        emit(
            root / f"challenge-{n}",
            "chase ring resident sweep rotation echo pulse skew reversal",
            mixed,
            n,
            blocks,
        )
    for n, blocks in ((513, 320), (1024, 256), (8192, 96), (65536, 30)):
        emit(
            root / f"steady-{n}",
            "surge restart sticky rebase flicker displaced lag blocks",
            steady,
            n,
            blocks,
        )
