"""Compares two engine clients of the same results folder, metric by metric, with the keep/discard rule of docs/benchmarks.md.

    python tools/bench/compare.py <folder> [old=engine-old] [new=engine-new]

A change is the new median over the old one in percent (negative = better for time, CPU, calls, bytes, commits). A metric "gains" at 5 % or
more, "worsens" at more than 3 %; S8's time and CPU have their own, higher bars (10 % and 20 %) because of their noise.
"""
import csv
import glob
import json
import os
import statistics as st
import sys

METRICS = [("seconds", "time s"), ("cpuSeconds", "CPU s"), ("peakMB", "peak MB"), ("writtenMB", "written MB"),
           ("writeOps", "write calls"), ("dbCommits", "db commits"), ("connections", "connections")]


def number(value):
    try:
        return float(str(value).replace(",", "."))
    except ValueError:
        return None


def main():
    base = sys.argv[1]
    old = sys.argv[2] if len(sys.argv) > 2 else "engine-old"
    new = sys.argv[3] if len(sys.argv) > 3 else "engine-new"
    rows = []
    for folder in sorted(glob.glob(os.path.join(base, "*", ""))):
        if os.path.exists(os.path.join(folder, "env.json")):
            env = json.load(open(os.path.join(folder, "env.json"), encoding="utf-8-sig"))
            print(f"{os.path.basename(folder.rstrip(chr(92) + '/'))}: commit {env['Commit'][:7]}, modified: {env['TreeDirty']}, download managers: {env['DownloadManagersFound']}")
            rows += list(csv.DictReader(open(os.path.join(folder, "results.csv"), encoding="utf-8-sig")))
    bad = [r for r in rows if r["warmup"] != "True" and (r["error"] or r["hashOk"] != "True")]
    print(f"rows {len(rows)}, failed or wrong hash: {len(bad)}\n")

    def median(scenario, client, key):
        v = [number(r[key]) for r in rows if r["scenario"] == scenario and r["client"] == client and r["warmup"] != "True" and not r["error"]
             and number(r[key]) is not None]
        return (st.median(v), len(v)) if v else (None, 0)

    print(f"{'':4}{'metric':13}{'old':>11}{'new':>11}{'change %':>10}  verdict   (rounds old/new)")
    for scenario in sorted({r["scenario"] for r in rows}):
        for key, label in METRICS:
            (a, na), (b, nb) = median(scenario, old, key), median(scenario, new, key)
            if a is None or b is None or a == 0:
                continue
            change = (b - a) / a * 100
            bar_gain, bar_worse = 5.0, 3.0
            if scenario == "s8" and key == "seconds":
                bar_gain = 10.0
            if scenario == "s8" and key == "cpuSeconds":
                bar_gain = 20.0
            verdict = "gain" if change <= -bar_gain else "WORSE" if change > bar_worse else "-"
            if key == "connections":
                verdict = "info"    # counts the probe and any retry; a difference of one is not a regression (S7 is judged on its own, by O3)
            if key == "cpuSeconds" and scenario != "s8":
                verdict = "noisy"   # CPU varies 8-23 % (MAD) on the same binary in S1-S7: it is reported, not judged
            print(f"{scenario:4}{label:13}{a:11.2f}{b:11.2f}{change:+10.1f}  {verdict:8}  ({na}/{nb})")


main()
