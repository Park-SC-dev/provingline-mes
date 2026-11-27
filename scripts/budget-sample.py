#!/usr/bin/env python3
"""Per-process CPU and memory sampler for the server budget (docs/measurements/m0-budget.md). Standard library only, macOS ps.

  scripts/budget-sample.py sample <out.csv> [seconds=1800] [interval=5]   sample the running demo stack
  scripts/budget-sample.py stats <out.csv> [more.csv ...]                 mean, p95 and max per process, as JSON
  scripts/budget-sample.py slopes <out.csv> <from_min> <to_min> [...]     ordinary least squares RSS slope (MiB/min) per process over each window of the run

CPU is the CPU time a process used between two samples divided by the real time between them, in percent of ONE core (200% = both cores of a 2-core
server). ps's own %cpu on macOS is a decaying average and is not used. A postgres backend that appears between two samples counts its whole CPU time
in that interval; one that exits loses its last interval (small: backends here are long-lived). RSS is resident memory in MiB; shared pages are
counted once per process, so the postgres sum over-counts shared buffers (an upper bound, said so in the report).
Rows: Plant.Api, Eap.Gateway, FactorySim, Ops.Console (dotnet, found by dll name), postgres (the demo cluster's main process and every descendant, summed),
process-compose, and "sum" (the five programs, process-compose not in it). Percentiles are nearest-rank on the raw samples, nothing is dropped or interpolated.
"""
import csv
import math
import os
import subprocess
import sys
import time

DOTNET = ["Plant.Api", "Eap.Gateway", "FactorySim", "Ops.Console"]
ROWS = DOTNET + ["postgres", "process-compose"]


def cputime(text):  # "12.51", "1:02.03", "1:02:03.40", "1-02:03:04" -> seconds
    days = 0
    if "-" in text:
        d, text = text.split("-", 1)
        days = int(d)
    secs = 0.0
    for part in text.split(":"):
        secs = secs * 60 + float(part)
    return days * 86400 + secs


def snapshot():
    out = subprocess.run(["ps", "-axo", "pid=,ppid=,rss=,time=,command="], capture_output=True, text=True, check=True).stdout
    procs = {}
    for line in out.splitlines():
        f = line.split(None, 4)
        if len(f) < 5:
            continue
        procs[int(f[0])] = (int(f[1]), int(f[2]), cputime(f[3]), f[4])
    return procs


def classify(procs):
    """pid -> row name. postgres = the process started with -D <...>/vgf/pg and everything below it."""
    names = {}
    roots = [pid for pid, (_, _, _, cmd) in procs.items() if "/postgres " in cmd and " -p 55440" in cmd]
    for pid, (ppid, _, _, cmd) in procs.items():
        for n in DOTNET:
            if cmd.split()[0].endswith("dotnet") and f"/{n}.dll" in cmd:
                names[pid] = n
        if os.path.basename(cmd.split()[0]) == "process-compose":
            names.setdefault(pid, "process-compose")
    children = {}
    for pid, (ppid, _, _, _) in procs.items():
        children.setdefault(ppid, []).append(pid)
    stack = list(roots)
    while stack:
        p = stack.pop()
        names[p] = "postgres"
        stack.extend(children.get(p, []))
    return names


def sample(path, seconds, interval):
    prev, prev_t = None, None
    deadline = time.monotonic() + seconds
    with open(path, "w", newline="") as fh:
        w = csv.writer(fh)
        w.writerow(["epoch", "elapsed_s", "name", "processes", "cpu_pct_of_one_core", "rss_mib", "load1", "load5", "load15"])
        start = time.monotonic()
        while True:
            now = time.monotonic()
            procs = snapshot()
            names = classify(procs)
            load = os.getloadavg()
            if prev is not None:
                dt = now - prev_t
                total_cpu, total_rss = 0.0, 0.0
                for row in ROWS:
                    pids = [p for p, n in names.items() if n == row]
                    cpu = 0.0
                    for p in pids:
                        used = procs[p][2] - (prev[p][2] if p in prev else 0.0)
                        cpu += max(used, 0.0)
                    pct = 100.0 * cpu / dt
                    rss = sum(procs[p][1] for p in pids) / 1024.0
                    w.writerow([f"{time.time():.0f}", f"{now - start:.1f}", row, len(pids), f"{pct:.2f}", f"{rss:.1f}", *[f"{x:.2f}" for x in load]])
                    if row != "process-compose":
                        total_cpu += pct
                        total_rss += rss
                w.writerow([f"{time.time():.0f}", f"{now - start:.1f}", "sum", "", f"{total_cpu:.2f}", f"{total_rss:.1f}", *[f"{x:.2f}" for x in load]])
                fh.flush()
            prev, prev_t = {p: v for p, v in procs.items()}, now
            if now >= deadline:
                return
            time.sleep(max(0.0, interval - (time.monotonic() - now)))


def rank(values, p):
    ordered = sorted(values)
    return ordered[max(0, math.ceil(p / 100 * len(ordered)) - 1)]


def stats(paths):
    series = {}
    for path in paths:
        with open(path, newline="") as fh:
            for r in csv.DictReader(fh):
                s = series.setdefault(r["name"], {"cpu": [], "rss": []})
                s["cpu"].append(float(r["cpu_pct_of_one_core"]))
                s["rss"].append(float(r["rss_mib"]))
    report = {}
    for name, s in series.items():
        report[name] = {"samples": len(s["cpu"])}
        for key in ("cpu", "rss"):
            v = s[key]
            report[name][key] = {"mean": round(sum(v) / len(v), 2), "p95": round(rank(v, 95), 2), "max": round(max(v), 2)}
    return report


def slopes(path, windows):
    """OLS of rss_mib on elapsed minutes for each process, over each (from, to) window in minutes since the first sample."""
    series = {}
    with open(path, newline="") as fh:
        for r in csv.DictReader(fh):
            series.setdefault(r["name"], []).append((float(r["elapsed_s"]) / 60.0, float(r["rss_mib"])))
    report = {}
    for name, pts in series.items():
        report[name] = {}
        for lo, hi in windows:
            xs = [(x, y) for x, y in pts if lo <= x <= hi]
            n = len(xs)
            mx = sum(x for x, _ in xs) / n
            my = sum(y for _, y in xs) / n
            sxx = sum((x - mx) ** 2 for x, _ in xs)
            report[name][f"{lo:g}-{hi:g} min"] = {"n": n, "mib_per_min": round(sum((x - mx) * (y - my) for x, y in xs) / sxx, 2), "rss_start": round(xs[0][1], 1), "rss_end": round(xs[-1][1], 1)}
    return report


if __name__ == "__main__":
    import json
    if len(sys.argv) >= 3 and sys.argv[1] == "sample":
        sample(sys.argv[2], float(sys.argv[3]) if len(sys.argv) > 3 else 1800, float(sys.argv[4]) if len(sys.argv) > 4 else 5)
    elif len(sys.argv) >= 3 and sys.argv[1] == "stats":
        print(json.dumps(stats(sys.argv[2:]), indent=2))
    elif len(sys.argv) >= 5 and sys.argv[1] == "slopes":
        nums = [float(a) for a in sys.argv[3:]]
        print(json.dumps(slopes(sys.argv[2], list(zip(nums[0::2], nums[1::2]))), indent=2))
    else:
        sys.exit(__doc__)
