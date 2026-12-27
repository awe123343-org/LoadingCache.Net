"""Generate the paired Server GC cases. Paths point at the installed drivers."""

import csv
import itertools
import sys
from dataclasses import dataclass
from pathlib import Path

CONTRACT = {
    "weak-key-cleanup",
    "weak-value-cleanup",
    "sync-fanin-contract",
    "manual-sync-fanin-contract",
}
OBSERVE = {"removal-listener", "runtime-refresh", "refresh-auto"}
SCENARIOS = """
size-churn weight-churn weight-replace mixed ttl tti variable variable-update
ttl-cleanup tti-cleanup variable-cleanup runtime-maximum runtime-expiry
runtime-access runtime-refresh runtime-variable variable-put eviction-listener
removal-listener strong-lookup quiet-lookup weak-key-lookup weak-value-lookup
weak-key-cleanup weak-value-cleanup sync-miss manual-sync-miss sync-fanin-contract
manual-sync-fanin-contract async-completed-miss manual-async-completed-miss
async-gated-miss manual-async-gated-miss async-gated-fanin
manual-async-gated-fanin refresh-explicit refresh-auto bulk-sync bulk-async
prefetch-sync prefetch-async
""".split()
TRACES = "promote switch zipf cycle uniform bursts hotset-scan phase".split()


@dataclass(frozen=True)
class Cell:
    group: str
    action: str
    capacity: int = 65536
    workers: int = 1
    stats: str = "on"
    feature: str = "plain"
    reads: int = 0
    cycles: int = 1048576

    @property
    def key(self):
        return f"{self.group}-{self.action}-{self.capacity}-{self.workers}-{self.stats}-{self.feature}-{self.reads}"

    @property
    def driver(self):
        return {"scenario": "Scenario", "hit": "Hit", "trace": "MemoryCache"}.get(
            self.group, "Scaling"
        )

    @property
    def mode(self):
        if self.action in CONTRACT:
            return "contract"
        if self.action in OBSERVE:
            return "observe"
        if self.action == "trace-policy":
            return "policy"
        return self.group

    @property
    def unit(self):
        return {
            "contract": "checks",
            "policy": "hits",
            "trace": "request",
            "nested": "batch",
            "scenario": "cycle",
        }.get(self.group if self.mode == "observe" else self.mode, "op")

    def samples(self, java):
        if self.mode == "contract":
            return 1, 3
        if self.mode == "policy":
            return 1, 3
        if self.group == "scenario":
            return 20, 15
        if self.group == "hit":
            return 8, 9
        if self.group == "trace":
            return 4, 7
        if self.group == "resident":
            return 6, 7
        return (20 if java else 8), 9

    def arguments(self, java, inputs):
        warm, runs = self.samples(java)
        if self.group == "scenario":
            args = [
                "--scenario",
                self.action,
                "--capacity",
                self.capacity,
                "--seed",
                419,
                "--fan-in",
                4,
                "--statistics",
                self.stats,
                "--warmups",
                warm,
                "--runs",
                runs,
                "--cycles",
                self.cycles,
            ]
            if self.action == "trace-policy":
                args.extend(["--trace-file", inputs / "promote.json"])
            return args
        if self.group == "hit":
            return [
                *([] if java else ["--key-mode", "preboxed"]),
                "--capacity",
                self.capacity,
                "--residents",
                self.capacity,
                "--workers",
                self.workers,
                "--pattern",
                self.action,
                "--expiration",
                self.feature,
                "--statistics",
                self.stats,
                "--warmups",
                warm,
                "--runs",
                runs,
                "--duration-ms",
                250,
            ]
        if self.group == "trace":
            source = inputs / f"{self.action}.txt"
            if java:
                return ["trace", self.capacity, warm, runs, source, 2000]
            return [
                "--backend",
                "loadingcache",
                "--scenario",
                "trace",
                "--trace-file",
                source,
                "--capacity",
                self.capacity,
                "--workers",
                1,
                "--operations",
                self.cycles,
                "--statistics",
                "on",
                "--warmups",
                warm,
                "--runs",
                runs,
                "--minimum-warmup-ms",
                2000,
            ]
        if self.group == "resident":
            if java:
                return ["resident", self.capacity, warm, runs, self.action, 175]
            return [self.action, self.capacity, warm, runs, 175, "loadingcache"]
        if self.group == "nested":
            return ["nested", self.cycles, warm, runs, 4, self.action, *([] if java else ["on"])]
        args = ["stream-" + self.action, self.capacity, warm, runs, self.workers, self.cycles]
        if self.stats == "on":
            args.append(self.reads)
            if self.feature not in ("plain", "recent"):
                args.append(self.feature)
        return args


def scenarios(stats):
    for name in SCENARIOS:
        if name in CONTRACT:
            if stats == "off":
                continue
            cycles = 8
        elif name in {
            "size-churn",
            "weight-churn",
            "weight-replace",
            "mixed",
            "ttl",
            "tti",
            "eviction-listener",
            "strong-lookup",
            "quiet-lookup",
            "weak-key-lookup",
            "weak-value-lookup",
        }:
            cycles = 1000000
        elif name.endswith("-cleanup"):
            cycles = 20000
        elif name == "runtime-maximum":
            cycles = 4096
        else:
            cycles = 100000
        yield Cell("scenario", name, 1024, 4 if "fanin" in name else 1, stats, cycles=cycles)


def matrix():
    for reads in (0, 7):
        modes = (["recent", "shared"] if reads else ["plain"]) + [
            "ttl",
            "tti",
            "weight",
            "eviction",
        ]
        for feature, workers, action in itertools.product(modes, (1, 2, 10), ("get", "put")):
            yield Cell("stream", action, workers=workers, feature=feature, reads=reads)
    yield from scenarios("on")
    for workers, action in itertools.product((1, 2, 10), ("get", "put")):
        yield Cell("stream", action, workers=workers, stats="off")
    yield from scenarios("off")
    for stats, size, workers in itertools.product(("on", "off"), (1024, 65536), (1, 10)):
        for expiration in ("none", "write", "access", "both"):
            yield Cell("hit", "cycle", size, workers, stats, expiration, cycles=0)
        yield Cell("hit", "hot", size, workers, stats, "none", cycles=0)
    for size, name in itertools.product((1024, 65536), ("count", "observed")):
        yield Cell("resident", name, size, stats="off", cycles=0)
    for state in ("warm", "cold"):
        yield Cell("nested", state, 20480, cycles=4096)
    for trace in TRACES:
        yield Cell("trace", trace)
    yield Cell("scenario", "trace-policy", cycles=262144)


if __name__ == "__main__":
    from shlex import join

    out = csv.writer(sys.stdout, lineterminator="\n")
    out.writerow(["case", "mode", "unit", "driver", "dotnetArgs", "jvmArgs"])
    for cell in matrix():
        jvm = {"Hit": "caffeine-hit", "Scenario": "caffeine-scenarios"}.get(
            cell.driver, "scaling caffeine"
        )
        args = [
            join(map(str, cell.arguments(is_java, Path("inputs")))) for is_java in (False, True)
        ]
        out.writerow([cell.key, cell.mode, cell.unit, cell.driver, args[0], jvm + " " + args[1]])
