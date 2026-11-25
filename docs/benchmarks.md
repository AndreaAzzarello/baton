# Benchmarks

How fast Baton downloads, measured against a local server that can be made slow, limited, flaky or unlimited, and how each speed change of
version 1.5 was judged. The tools are in `tools/bench/` (not in any package); the raw results (CSV, `env.json`) are kept outside the
repository, in `%LOCALAPPDATA%\Baton-bench\<date>\`, and every `env.json` records the full commit, whether tracked files were modified,
the versions and hashes of the clients, the power plan and the state of Defender and Windows Update.

## What is measured

A local server (`tools/bench/BenchServer`, loopback only) serves a file of known content and logs every request. Scenarios:

| | Scenario | What it shows |
|---|---|---|
| S1 | Each connection limited to 2 MB/s, 40 ms round trip | What several connections gain over one |
| S2 | One 40 MB/s link, no per-connection limit | That nothing is lost when one connection already fills the link |
| S3 | Server without Range support | The cost of finding that out |
| S4 | At most 4 simultaneous requests, `429` beyond | Respect for a server that limits connections |
| S5 | Cut connections, `503`, stalls (seeded) | Behaviour on an unstable network (simulated by the server, no TCP slow start) |
| S6 | Paused at 30 % and started again | Bytes downloaded twice |
| S7 | Ten downloads from one host | Fairness and connections per host |
| S8 | Unlimited loopback, 1 GB | Disk and CPU costs |
| S1r | S1 with a simulated slow start (`ramp=300`: a new connection goes from 10 % to its limit in about 300 ms) | What the real network does to connections added late |
| S9 | One 16 MB/s link, 4 MB/s per connection, the total halves above 4 open requests (`penalty=4`) | **Capacity test**: a policy that can see the drop and go back to 4 wins by construction (as several connections win S1); it shows the policy can do it, not that real servers behave so |
| S9r | S9 with the slow start | The same, with the cost of adding connections |

**The schedule of S5 changed during step 2 (commit of the bench fix after `7af0a81`).** The server used to draw its faults (a `503`, where a connection is cut, a stall) from the seed and the *order* of the requests, so a client that makes one request less before them (O4 drops the one-byte probe) got every fault on another request: the same seed was not the same schedule. The faults now follow the bytes asked for: the seed of the faults (`fseed`, `-FaultSeed` of `run-bench.ps1`), the first byte of the request and how many times that first byte was asked for before (a one-byte probe has a series of its own). Every client meets the same faults at the same offsets. The `seed=7` that S5 carried was never read (the content seed `42` came first), so the old schedule was in fact seed 42 by order. Consequence: the S5 numbers of the baseline and of O1, O2 and O7 (and the S5 of step 2 before this fix) are valid only as historical data with the old schedule; S5 is measured again with three seeds (7, 11, 13), five rounds each, reported separately and as a median.

Clients: Baton's engine (a real `DownloadService` with a temporary store, built from the v1.4.2 tag and from the current commit), the real
`Baton.exe` driven by `batonctl.exe` (end to end, in an isolated copy with its own data folder and pipe), `curl`, `aria2c`, and Edge and
Chrome (headless, standard settings, extensions off). The browsers' parallel download setting is off by default and was not changed.
`aria2c` is the official 1.37.0 release; the project publishes no hash, so the one pinned in `tools/bench/get-aria2.ps1` is that of
Scoop's public manifest for the same file. A download manager that hooks into browsers makes a browser run invalid: the tools refuse to
measure while one is running, and fail a run in which the server did not see the browser's own request.

Method: rounds alternate between clients, the first round of each series is a warm-up and is left out, the server and the clients run on
separate cores, times come from the server's clock for the end-to-end and external clients and from the engine itself for the engine.
Reported per scenario: median, minimum, maximum and number of rounds. 100 MB files while iterating, 500 MB for the final table.

## Noise and thresholds

The same binary measured ten times: S1 to S7 vary by at most 1.85 % between fastest and slowest round. S8 finishes in under a second and varies
by 38 % in time and 35 % in CPU, so there a gain must reach **10 % in time or 20 % in CPU, over 20 rounds**; the byte and call counts of S8
do not vary (0.08 %) and keep the common rule.

CPU is much noisier than time: the same binary, ten rounds, varies by 25 % to 116 % between its extremes (median absolute deviation 8 % to
23 %) in S1 to S7, and 6 % in S8. A CPU change counts only when it is larger than three times that deviation, with at least ten rounds;
otherwise CPU is reported and does not decide. Time, bytes written, write calls and database transactions are steady and decide.
Peak memory varies by about 2 %.

An optimization is kept when it gains **at least 5 % on one metric** and **no other metric is worse by more than 3 %**. The optimizations
that exist for correctness or for the servers' sake (O1 to O3) are kept when nothing gets worse by more than 3 %.

## Targets and how each is judged

- **S1**: at least 3 times faster than the browser and at least 0.9 times the speed of `aria2c -x8 -s8 -k1M`.
- **S2**: at least 0.95 times `curl`. The margin of 1.4.2 is narrow (0.96), so S2 is measured again, ten rounds, after every optimization;
  one that takes it below 0.95 is corrected or dropped.
- **S3**: at most 1.1 times `curl`, without errors.
- **S4**: the reference is `aria2c -x8 -s8 -k1M`, not `curl` (which uses a single connection and cannot reach the limit): at most 1.1 times
  `aria2c`, without errors.
- **S7**: O3 reduces the connections to one host on purpose, so the total time does not decide. It is judged on the most connections ever open
  to the host (not above the cap), no `429`, fairness (no download left without a connection, time to the first completion) and no deadlock.
  The total time is reported and cannot discard O3.
- **Time to first byte** (end to end, first byte of data): at most `curl` plus one round trip. This is the target of O4 (immediate start) and
  is measured before and after it.
- **CPU and memory** at most 10 % above 1.4.2.
- **8 against 16 connections** is judged on S2 and S4 as well as S1; 16 becomes the default only with more than 20 % on S1 and no `429` anywhere.
- **Secondary metrics** (for O1 and O6): total CPU, bytes written, write calls and database transactions, under the same 5 % and 3 % rule.
  Flushes to disk cannot be counted from outside; the code has one flush site per checkpoint, so their number is **derived** from the
  checkpoint transactions and is an estimate, not a measurement.

The connection count of a run (from the server's log) includes the probe and every reconnection after a cut or a refusal; a difference of
one between two builds is not a finding. In S7 the maximum number of simultaneous connections is what O3 is judged on.

The absolute time of S8 changes between sessions (the same 1.4.2 engine took 0.88 s one day and 1.44 s another, with Defender and the rest
unchanged); only clients alternated in the same session are compared.

## Limits

S8's file fits in the system cache, so it measures CPU and write calls rather than the disk itself. The unstable network is simulated by the
server. Machines without the .NET runtime, other disks and real networks were not measured.

## Baseline: v1.4.2 (2026-11-24)

Median seconds, 100 MB (S8: 1 GB, 20 rounds).

| | Engine 1.4.2 | End to end 1.4.2 | aria2c | curl | Edge | Chrome |
|---|---|---|---|---|---|---|
| S1 | 6.72 | 6.66 | 7.05 | 52.46 | 52.56 | 52.55 |
| S2 | 2.73 | 2.66 | 2.76 | 2.63 | 2.79 | 2.74 |
| S3 | 10.60 | 10.55 | 10.59 | 10.50 | 10.62 | 10.61 |
| S4 | 13.30 | 13.25 | 13.32 | 52.46 | 52.55 | 52.53 |
| S5 | 4.88 | 4.81 | 4.20 | | | |
| S6 | 6.80 | | | | | |
| S7 | 33.71 (135 connections) | | | | | |
| S8 | 0.88 | 0.79 | 3.45 | 2.01 | 2.04 | 2.02 |

First byte of data, end to end: 93 ms in S1, S4 and S5 (limit: `curl` 41 plus 40 = 81), 31 ms in S2 (limit 21), 21 ms in S3 (limit 40).
Engine 1.4.2 secondary metrics, S1: 100.1 MB written, 6,455 write calls, 11 database transactions; S8: 1,024 MB, 16,430 calls, 5 transactions.

## Changes of 1.5, one line each

- **O1, progress saved every 5 s or 64 MB** (commit `fce3ef9`, measured at `05cd165`, no download manager running, 5 rounds, S2 and S7 10, S8 20):
  database transactions fall by 14 % (S2) to 71 % (S7: 373 to 108) and by 33-61 % elsewhere; time (within 0.4 %), bytes written and write calls
  (at most 1.9 % fewer) are unchanged; peak memory is the same except S7 (80.6 to 82.7 MB, +2.7 %, under the 3 % line); S2 against `curl`
  stays at 0.97. CPU is noisy and was not judged. Kept.
- **O2, Retry-After respected** (commit `89512bc`, no download manager running, S4 and S5 5 rounds, S2 10): a refusal that asks to wait is waited for (up to 120 s, longer goes back to the queue), the other backoffs vary by +-20 %. Time within 1.7 % in S4 and S5 and 0.1 % in S2 (2.72 s, 0.97 of `curl` as in the baseline), bytes written and write calls unchanged; nothing worse than 3 %. Correctness and respect for servers: kept.
- **O3, per-server connection budget** (commit `a2bcf7b`, clean tree, no download manager, S7 and S7b 5 rounds, S2 10): ten downloads from one server, cap 16. Time unchanged (33.5 s old, 33.7 s new), most requests open at once 16 (both), no `429` (S7b: server refuses a 17th request), connections opened 139 -> 34, the last download gets its first byte after 0.33 s instead of 16.7 s (nobody left without a connection), the first download finishes at 19.9 s instead of 30.7 s (they advance together). S2 2.72 s, 0.97 of `curl`, unchanged; CPU and memory within noise. A first version that gave a permit back every 256 KiB whenever anyone waited opened 2552 connections and took +31 % (S7): discarded and corrected, see `HISTORY.md`. Kept.
- **O7, quick reconnection after a mid-body cut** (commit `f6393db`, clean tree, no download manager, S5 and S4 5 rounds, S2 10): S5 (unstable) 4.87 s -> 4.36 s (-10.5 %, range 4.87-4.89 against 4.34-4.37), bytes written and requests unchanged (14), database transactions 9 -> 6; S4 13.31 s both, same 12 refusals; S2 2.72 s both (0.97 of `curl`); CPU and memory within noise. Kept.
- **O4, immediate start: the probe is the first data request** (commit `7af0a81`, bench fix `6de31fc`, clean tree, no download manager, alternated with the engine of `02e85ad` in the same session; S1, S4, S7, S7b 5 rounds, S2 and S3 10, S1 CPU 10): time to first byte as the engine sees it falls by about a third in every scenario (S1 147 -> 96 ms, S2 97 -> 76, S3 103 -> 88, S4 149 -> 96, S7 last download 324 -> 116) and end to end by more than half (92 -> 40 ms in S1, S4 and S5; limit 81). Time, bytes written, write calls, database transactions and peak memory are unchanged (within 1.5 %). Requests per download: S1 9 -> 8, S4 21 -> 20, S7 130 -> 102 in total; connections opened: S1 8 -> 8, S4 8 -> 8, S7 39 -> 36, S7b 34 -> 38 (the probe closed when its range is taken over is a connection that does not go back to the pool: +0.4 per download in S7b, none elsewhere); no `429` beyond the 12 of S4 (the same as before); S3 (no Range) opens 1 connection instead of 2. Bytes the server sent beyond one copy of the file: S8 3.1 -> 4.0 MB over 1 GB, S7 0.7 -> 0.03 MB. S1 CPU at 10 rounds 0.78 -> 0.84 s (MAD 0.09 and 0.16: noise; the +35 % at 5 rounds was noise too).
  **S5, three seeds of the faults** (7, 11, 13; 5 rounds each, medians; the schedule is the new one, see above): against the engine before O4 6.30 -> 4.27 s, 6.34 -> 5.73, 4.67 -> 4.62 (-32 %, -10 %, -1 %); against 1.4.2 6.04 -> 6.10, 7.30 -> 4.41, 4.81 -> 4.61 (+1 %, -40 %, -4 %); end to end against 1.4.2 5.98 -> 6.04, 7.24 -> 5.36, 4.74 -> 4.55 (+1 %, -26 %, -4 %); `aria2c` 4.17, 4.34, 5.21. No seed is worse than 3 %. Two things to know when reading S5: with seeds 7 and 11 the one-byte probe of the old engines draws a `503` (first byte after about 940 ms, a second lost) while the data request that replaces it does not, so part of the gain is one request less to be refused; and the rounds of the new engine fall in two groups (4.3 s and 6.1 s) with the same seed, because a retry that lands on a different moment meets another fault, so five rounds do not tell the groups apart (seed 7: median 6.10 in one block, 4.27 in the other, same binary). A first measurement with the old schedule showed +17 % (4.34 -> 5.08 s): the fault schedule had moved, not the engine (see `HISTORY.md`). Kept.
- **O7b, a quick reconnection is not a failure** (commit `ae51a99`, clean tree, no download manager, alternated with the engine of `6380274`; S5 three seeds of the faults 10 rounds each, S4 5, S2 10): found by reading the server logs of 20 rounds (see `HISTORY.md`): a `503` that meets a quick reconnection waited 1.8-2.4 s instead of 1 s. S5 seed 11 (every round meets that `503`) 5.35 -> 4.55 s (-15 %; range 4.40-5.96 -> 4.38-4.78), seed 13 4.61 -> 4.61 s (no such `503`), seed 7 5.78 -> 4.42 s but this one is the two-group lottery of the bench, not O7b (slow rounds, 6.1 s: 6 of 10 against 3 of 10; fast rounds 4.26-4.37 against 4.28-4.52); requests, bytes written, write calls and transactions unchanged; S4 13.31 -> 13.30 s with the same refusals; S2 2.72 -> 2.73 s (0.97 of `curl`). CPU seed 13 0.86 -> 1.01 s is inside the noise (not judged). Kept. **Reading S5**: the two groups of seed 7 come from the bench, not from the engine (the faults are drawn from the exact first byte of a request, which moves by 8-16 KiB with timing: a stolen tail that starts at byte 90,251,264 meets a stall, one at 90,259,456 does not; `curl` alone gives 2.65 s and 0.41 s on those ranges). Until the schedule is made stable, a decision on S5 uses 10 rounds per seed and the three seeds together, and a seed that is bimodal is read by its two groups, not by its median.
- **O5, adaptive connections: discarded** (code at `359b1bd`, reverted at `00ebca6`; clean tree, no download manager, alternated with the engine of `d5756b5`; S1 and S1r 10 rounds, S2 10, S3-S4 5, S5 three seeds 10 rounds, S6 5, S7 and S7b 5, S9 and S9r 5, S8 20). Policy fixed before the measure: start with 4, first measure 100 ms after each of the 4 has delivered 256 KiB, then 8; second measure 100 ms after every added connection has delivered 256 KiB and at least 1 s after the step; back to 4 only for a 429, a 503 on an added connection or a fall below 0.95; less than +10 % per added connection keeps 8; files under 16 MiB not touched. **Rule of the plan: discarded if S1 with the slow start is worse by more than 3 %, parameters not to be changed after the measure.** S1r 6.92 -> 7.35 s (**+6.2 %**), S1 6.73 -> 7.03 s (+4.6 %), S6 6.86 -> 7.41 s (+8.1 %): four connections that start late cost about 0.3 s over 100 MB, more than the 3 % the plan allowed. What it gained: S9 (capacity test) 13.21 -> 7.43 s (-44 %) and S9r 13.27 -> 7.67 s (-42 %), by construction (it goes back to 4 when the total halves); S4 the same 13.3 s and the same 12 refusals (its two refusals per connection were already few: the engine retires an added connection after two); S2, S3, S7 and S7b within 1.5 % in time (S7 connections 33 -> 37, S7b 33 -> 40); S5 seeds 7, 11, 13 -0.6 %, +0.1 % and -29 % (the last is the two-group lottery of seed 7, not O5); S8 -6 % (inside its noise, under the 10 % bar). CPU is noisy and was not judged (S1 +17 %, S6 +33 %). **The real benefit was never shown**: S9 is won by construction, and no public server was tried. A cheaper variant (a shorter delay before the added four, or reacting only to 429/503 and a fall without the first measure) would change the parameters after seeing the numbers and is not tried here; it can be proposed as a new step with its own plan. Reported as: not demonstrated, discarded.
- **O6, grouped writes** (code `5402863`, clean tree, no download manager, alternated with the engine of `2aa7436`; S1, S1r, S3, S4, S6, S7, S7b, S9, S9r 5 rounds, S2 10, S5 three seeds 10 rounds, S8 20; results in `Baton-bench6-11-25-O6`). Rule fixed before the measure: kept if write calls fall by 5 % or more and no metric (memory included) is worse by more than 3 %; S8 time 10 %, S8 CPU 20 %. Write calls: S1 6,434 -> 827 (-87.1 %), S2 -87.0 %, S3, S4, S5, S6, S9 -87 %, S7 64,398 -> 8,442 (-86.9 %), S8 16,431 -> 8,216 (-50.0 %: reads there are 64 KiB, the buffer holds two). Time within 2.1 % everywhere (S1 6.74 -> 6.74 s, S2 2.73 -> 2.73, S4 13.34 -> 13.32, S7 33.77 -> 33.19, S8 0.99 -> 1.01 s, inside its noise), bytes written and database transactions unchanged. **Memory, the risk of the step**: peak 128 KiB buffer instead of 64 KiB per connection; S7 83.0 -> 84.3 MB (+1.5 %), S7b +1.8 %, S8 60.4 -> 61.8 MB (+2.3 %, the closest to the 3 % line), the other scenarios -0.1..-1.8 %. CPU (reported, not judged except S8): S8 1.36 -> 1.06 s (-21.8 %, 20 rounds, over the 20 % bar), S1-S7 -13..-51 % (noisy). Durability: the crash test (20 kills) checks after each kill that what the database calls written is on disk. Kept. A buffer of 256 KiB was not tried: it would add about 3 MB in S7 (+3.6 %), over the line.
