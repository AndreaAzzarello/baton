"""Reads the request logs kept by s5-timeline.ps1 and says, per client, where the time goes.

    python tools/bench/analyze-log.py <folder>

For every request that was cut or refused (503), the wait before the client asked for the same bytes again (the next request that starts at
the resume point), and how much of the run had fewer connections open than the client wanted.
"""
import glob
import json
import os
import statistics as st
import sys


def load(path):
    text = open(path, encoding="utf-8-sig").read()
    data = json.loads(text)
    return data if isinstance(data, list) else [data]


def main():
    folder = sys.argv[1]
    by_client = {}
    for path in sorted(glob.glob(os.path.join(folder, "*.json"))):
        name = os.path.basename(path)[:-5]          # s5-<client>-<run>
        client = name.split("-", 1)[1].rsplit("-", 1)[0]
        by_client.setdefault(client, []).append(load(path))

    for client, runs in by_client.items():
        gaps_cut, gaps_503, spans, cuts, refused, requests, stalls = [], [], [], 0, 0, 0, 0
        for log in runs:
            log = sorted(log, key=lambda e: e["startMs"])
            requests += len(log)
            spans.append((max(e["endMs"] for e in log) - min(e["startMs"] for e in log)) / 1000)
            for e in log:
                if e["firstByteMs"] >= 0 and e["status"] in (200, 206) and e["firstByteMs"] - e["startMs"] > 500:
                    stalls += 1
                if e["status"] == 503:
                    refused += 1
                    # the next request for the same first byte
                    follow = [f for f in log if f["startMs"] > e["startMs"] and f["from"] == e["from"] and f is not e]
                    if follow:
                        gaps_503.append((follow[0]["startMs"] - e["endMs"]) / 1000)
                elif e["cut"]:
                    cuts += 1
                    resume = (e["from"] or 0) + e["sent"]
                    follow = [f for f in log if f["startMs"] >= e["endMs"] and (f["from"] or 0) >= resume and (f["from"] or 0) - resume < 1_000_000]
                    if follow:
                        gaps_cut.append((follow[0]["startMs"] - e["endMs"]) / 1000)

        def show(label, values):
            if values:
                print(f"    {label:34} n={len(values):3}  median {st.median(values):5.2f} s  min {min(values):5.2f}  max {max(values):5.2f}")
            else:
                print(f"    {label:34} none")

        print(f"{client}: {len(runs)} runs, median span {st.median(spans):.2f} s, {requests / len(runs):.1f} requests per run, "
              f"{cuts / len(runs):.1f} cuts, {refused / len(runs):.1f} 503, {stalls / len(runs):.1f} slow starts (>500 ms) per run")
        show("wait before resuming after a cut", gaps_cut)
        show("wait before retrying after a 503", gaps_503)


main()
