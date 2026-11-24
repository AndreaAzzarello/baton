"""Prints the benchmark table from the results.csv files under a results folder (one folder per block, each with env.json).

    python tools/bench/table.py <folder> [--secondary]

Per scenario and client: rounds (warm-up left out), median, min and max of the time, mean rate, time to first byte, CPU, spread, connections
and the bytes the server sent beyond one copy of the file. Rows with an error or a wrong hash are counted and listed, never averaged in.
"""
import csv
import glob
import json
import os
import statistics as st
import sys

NAMES = {
    "engine-old": "Baton 1.4.2 engine",
    "engine-new": "Baton local engine",
    "baton-old": "Baton 1.4.2 end-to-end",
    "baton-new": "Baton local end-to-end",
    "aria2c": "aria2c -x8 -s8 -k1M",
    "curl": "curl",
    "browser-edge": "Edge",
    "browser-chrome": "Chrome",
}
ORDER = list(NAMES)


def number(value):
    try:
        return float(str(value).replace(",", "."))
    except ValueError:
        return None


def main():
    base = sys.argv[1]
    secondary = "--secondary" in sys.argv
    rows, envs = [], {}
    for folder in sorted(glob.glob(os.path.join(base, "*", ""))):
        if not os.path.exists(os.path.join(folder, "env.json")):
            continue
        env = json.load(open(os.path.join(folder, "env.json"), encoding="utf-8-sig"))
        envs[os.path.basename(folder.rstrip("\\/"))] = (env["Commit"][:7], env["TreeDirty"], env["DownloadManagersFound"])
        rows += list(csv.DictReader(open(os.path.join(folder, "results.csv"), encoding="utf-8-sig")))
    for name, (commit, dirty, managers) in envs.items():
        print(f"{name}: commit {commit}, tracked files modified: {dirty}, download managers found: {managers}")
    bad = [r for r in rows if r["warmup"] != "True" and (r["error"] or r["hashOk"] != "True")]
    print(f"rows {len(rows)}, failed or wrong hash: {len(bad)}")
    for r in bad[:10]:
        print("  ", r["scenario"], r["client"], r["error"][:100])

    def group(scenario, client):
        return [r for r in rows if r["scenario"] == scenario and r["client"] == client and r["warmup"] != "True" and not r["error"]]

    def median(g, key):
        values = [number(r[key]) for r in g if number(r[key]) is not None]
        return st.median(values) if values else float("nan")

    scenarios = sorted({r["scenario"] for r in rows})
    if not secondary:
        print(f"\n{'':4} {'client':24}{'n':>3}{'median s':>9}{'min':>8}{'max':>8}{'MB/s':>8}{'ttfb ms':>8}{'cpu s':>7}{'spread%':>8}{'conn':>5}{'extra MB':>9}")
        for s in scenarios:
            for c in ORDER:
                g = group(s, c)
                if not g:
                    continue
                t = [number(r["seconds"]) for r in g]
                m = st.median(t)
                print(f"{s:4} {NAMES[c]:24}{len(g):3}{m:9.2f}{min(t):8.2f}{max(t):8.2f}{median(g,'mbps'):8.1f}{median(g,'ttfbMs'):8.0f}"
                      f"{median(g,'cpuSeconds'):7.2f}{(max(t)-min(t))/m*100:8.1f}{median(g,'connections'):5.0f}{median(g,'extraMB'):9.1f}")
    else:
        print(f"\n{'':4} {'client':24}{'written MB':>11}{'write ops':>10}{'other ops':>10}{'db commits':>11}{'peak MB':>8}")
        for s in scenarios:
            for c in ORDER:
                g = group(s, c)
                if not g or c not in ("engine-old", "engine-new"):
                    continue
                print(f"{s:4} {NAMES[c]:24}{median(g,'writtenMB'):11.1f}{median(g,'writeOps'):10.0f}{median(g,'otherOps'):10.0f}{median(g,'dbCommits'):11.0f}{median(g,'peakMB'):8.0f}")


main()
