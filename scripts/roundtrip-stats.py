#!/usr/bin/env python3
"""Round-trip statistics from FactorySim ledger files. Standard library only.

Usage: scripts/roundtrip-stats.py ledger.jsonl [ledger2.jsonl.gz ...]
Percentiles are nearest-rank on the raw values, nothing is interpolated or dropped. The first cycles carry process start-up, so each line is shown
over all cycles and again without the first 10. Times are real milliseconds; factory time is not involved.
"""
import gzip
import json
import math
import sys

SPANS = [
    ("Track-in: request bit to Ack in PLC memory", "start", "answerMs"),
    ("Track-in: request bit to the tick that read it", "start", "roundTripMs"),
    ("Track-out: request bit to Ack in PLC memory", "eject", "answerMs"),
    ("Track-out: request bit to the tick that read it", "eject", "roundTripMs"),
]
SKIP = 10


def rank(values, p):
    ordered = sorted(values)
    return ordered[max(0, math.ceil(p / 100 * len(ordered)) - 1)]


def row(values):
    if not values:
        return None
    return {"n": len(values), "p50": round(rank(values, 50), 1), "p95": round(rank(values, 95), 1), "max": round(max(values), 1)}


def main(paths):
    report = {}
    for path in paths:
        with (gzip.open if path.endswith(".gz") else open)(path, "rt", encoding="utf-8") as f:
            lines = [json.loads(line) for line in f]
        report[path] = {}
        for title, kind, field in SPANS:
            values = [l[field] for l in lines if l["kind"] == kind and l.get(field) is not None]
            report[path][title] = {"all": row(values), "without_first_10": row(values[SKIP:])}
    json.dump(report, sys.stdout, indent=2, ensure_ascii=False)
    print()


if __name__ == "__main__":
    if len(sys.argv) < 2:
        sys.exit("사용법: scripts/roundtrip-stats.py ledger.jsonl [...]")
    main(sys.argv[1:])
