#!/usr/bin/env python3
"""Compare the performance of two AKVR run bundles (A = before, B = after a change).

    python tools/akvr_compare.py <bundleA> <bundleB>
    python tools/akvr_compare.py --last2          # the two newest bundles in <workspace>/run-reports

Reads each bundle's akn_log.txt (per-second native log) and perf.csv (watcher). Prints one table:
fps, slow seconds, GPU busy, VR submit, draws/s, per activity (on foot / glide / vehicle), plus each bundle's
settings that differ. Standard library only; read-only.
"""
from __future__ import annotations

import argparse
import csv
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from akvr_triage import REPORTS, read_text, seconds_from_akn, stats  # noqa: E402


def load(bundle: Path) -> dict:
    logs = bundle / "logs"
    akn = next(iter(logs.glob("*akn__akn_log.txt")), None) if logs.exists() else None
    secs = seconds_from_akn(read_text(akn)) if akn else []
    perf = []
    if (bundle / "perf.csv").exists():
        with open(bundle / "perf.csv", encoding="utf-8-sig") as f:
            perf = list(csv.DictReader(f))
    settings = {}
    ini = next(iter(logs.glob("*akvr_settings.ini")), None) if logs.exists() else None
    if ini:
        for line in read_text(ini):
            if "=" in line and not line.startswith((";", "#", "[")):
                k, v = line.split("=", 1)
                settings[k.strip()] = v.strip()
    return {"secs": secs, "perf": perf, "settings": settings}


def row(label, a, b, fmt="%.1f", better="higher"):
    if a is None or b is None:
        return "%-38s %10s %10s" % (label, "n/a" if a is None else fmt % a, "n/a" if b is None else fmt % b)
    d = b - a
    good = (d > 0) == (better == "higher") if d else None
    mark = "" if good is None else ("  better" if good else "  worse")
    return "%-38s %10s %10s %+9.1f%s" % (label, fmt % a, fmt % b, d, mark)


def metrics(secs: list[dict], state: str | None = None) -> dict:
    v = [s for s in secs if state is None or s["state"] == state]
    if not v:
        return {}
    f = stats([s["fps"] for s in v])
    g = stats([s.get("gpu") for s in v])
    sub = stats([s.get("submit") for s in v])
    return {"n": len(v), "fps": f["mean"], "p5": f["p5"], "slow": 100.0 * sum(s["fps"] < 66 for s in v) / len(v),
            "gpu": g["p50"] if g else None, "submit": sub["p95"] if sub else None,
            "draws": sorted(s["draws"] for s in v)[len(v) // 2] / 1000.0}


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("bundles", nargs="*")
    ap.add_argument("--last2", action="store_true")
    a = ap.parse_args()
    if a.last2 or len(a.bundles) != 2:
        dirs = sorted((d for d in REPORTS.glob("*") if d.is_dir() and d.name[:1].isdigit()), key=lambda d: d.name)
        if len(dirs) < 2:
            sys.exit("need two bundles")
        pa, pb = dirs[-2], dirs[-1]
    else:
        pa, pb = Path(a.bundles[0]), Path(a.bundles[1])
    A, B = load(pa), load(pb)
    print("A = %s\nB = %s\n" % (pa.name, pb.name))
    print("%-38s %10s %10s %9s" % ("", "A", "B", "B-A"))
    for state in (None, "on foot", "glide/fall", "vehicle"):
        ma, mb = metrics(A["secs"], state), metrics(B["secs"], state)
        if not ma and not mb:
            continue
        print("--- %s (seconds: A %s, B %s)" % (state or "all gameplay", ma.get("n", 0), mb.get("n", 0)))
        print(row("fps mean", ma.get("fps"), mb.get("fps")))
        print(row("fps p5 (worst 5%)", ma.get("p5"), mb.get("p5")))
        print(row("% seconds below 66 fps", ma.get("slow"), mb.get("slow"), better="lower"))
        print(row("GPU busy median %", ma.get("gpu"), mb.get("gpu"), better="lower"))
        print(row("VR submit p95 ms", ma.get("submit"), mb.get("submit"), fmt="%.2f", better="lower"))
        print(row("game draws/s median (thousands)", ma.get("draws"), mb.get("draws"), better="lower"))
    pa_cpu = stats([float(r["cpu_pct"]) for r in A["perf"] if r.get("cpu_pct")])
    pb_cpu = stats([float(r["cpu_pct"]) for r in B["perf"] if r.get("cpu_pct")])
    if pa_cpu or pb_cpu:
        print("--- watcher")
        print(row("process CPU % of all cores (mean)", pa_cpu and pa_cpu["mean"], pb_cpu and pb_cpu["mean"], better="lower"))
    diff = sorted(k for k in set(A["settings"]) | set(B["settings"]) if A["settings"].get(k) != B["settings"].get(k))
    if diff:
        print("--- settings that differ")
        short = lambda v: v if len(v) <= 24 else v[:21] + "..."
        for k in diff:
            print("  %-28s A=%-24s B=%s" % (k, short(A["settings"].get(k, "-")), short(B["settings"].get(k, "-"))))
    print("\nNote: compare runs over the same route; activity mix changes the numbers more than most settings do.")


if __name__ == "__main__":
    main()
