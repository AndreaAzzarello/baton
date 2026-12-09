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

- **O3b, a download without a free permit waits in the budget, not in the HTTP pool** (found in the real trial of step 4, see `HISTORY.md`; code `0ddb80f`, clean tree at `0c4b5ff`, no download manager, alternated with the engine of `57efd01`; S2 10 rounds, S4, S6, S7, S7b 5 rounds, 100 MB; results in `Baton-bench\2026-12-08-fix-vs-57efd01-s2` and `-rest`). Rule: a correctness fix, kept when nothing gets worse by more than 3 %. Median seconds, `57efd01` -> fix: S2 2.72 -> 2.72 (range 2.71-2.79 and 2.71-2.83), S4 13.33 -> 13.34, S6 6.96 -> 6.94, S7 33.37 -> 33.19, S7b 33.18 -> 33.37 (+0.6 %, inside its 1.8-2.4 % spread). Requests open at once on the server 16 in every round of S7 and S7b (both), `429` 0 and 12 in S4 (both), the last of ten downloads gets its first byte after 139 -> 136 ms (S7) and 143 -> 141 ms (S7b), the first completes at 19.9 s in both. Connections opened and the engine's own peak move between 16 and 24 in the same way for both (S7b median 30 -> 42 on 5 rounds, ranges 26-42 and 26-49: the probe of a download that has to wait is now a permit-holding open request instead of a one-byte one, and the spread of this count between rounds is as large as the difference). Write calls, transactions, peak memory unchanged. The fairness the fix is for (a download added while another holds every connection) is not what S7 does (ten start together), so it is shown by the unit tests and by the trial, not by these numbers.

## STOP table: Baton 1.4.2 against HEAD (1.5, O1-O7b, O5 discarded)

Measured on 2026-11-25 in one session (`Baton-bench6-11-25-STOP`, blocks e1-e6), clean tree (`34a6c72`; `e16a72d` changes only the bench), no download manager running, EngineBench and BenchServer rebuilt in Release with `--no-incremental`, rounds alternated between all clients of a scenario, round 0 of each series (warm-up) left out. 706 rows, none failed, every hash right. Clients: the engines of 1.4.2 (`src-1.4.2`) and of HEAD; the **end-to-end** rows are the real `Baton.exe` (1.4.2 from the verified release, HEAD from `dotnet publish`) driven by the real `batonctl.exe` of the same folder, with `BATON_DATA` on a new folder (its own registry in memory, data and pipe; the script waits for the pipe whose name ends with the hash of that folder, gives `batonctl` the same variable, stops only the process it started) and the time taken from the server's log, first request to last byte of the files; references in the same session: curl, aria2c (`-x8 -s8 -k1M`), Edge and Chrome (headless, temporary profiles, no download manager). S1 and S4 give curl and the browsers one connection (a single connection at 2 MB/s: 52 s), which is what they do. S6, S7, S7b, S9 and S9r are engine only (pause, ten downloads, a capacity test), S5 has no browsers (the browser cannot be made to retry like a download manager).
Columns: **spread** = (max - min) / median, **MAD** = median absolute deviation / median; the noise measured for the same binary is at most 1.85 % (S1-S7) and 38 % (S8 time), see above. The bars of the plan: S4 at most 1.1 x aria2c, S2 more than 0.95 x curl.

**Summary against the bars.** S4: HEAD 13.35 s, aria2c 13.44 s: **0.99 x** (bar 1.1). S2 (10 rounds): curl 2.63 s, HEAD engine 2.72 s: curl / HEAD = **0.967** (bar above 0.95); end to end 2.66 s: 0.99. Time within 1 % of 1.4.2 in S1, S2, S3, S4, S6, S7, S7b, S9 and S9r; S8 -4.4 % (engine) and -4.7 % (end to end), inside its noise; **S5 -27.6 % (engine) and -27.8 % (end to end)**, three seeds of the faults, 10 rounds each. Write calls -87 % (S8 -50 %), database transactions -45 % (S1) to -72 % (S7), connections of S7 133 -> 40, the last of ten downloads gets its first byte after 0.14 s instead of 16.7 s, first byte end to end 93 -> 40 ms (S1). The price: peak memory of S7 80.7 -> 84.0 MB (+4.1 %), S7b 80.3 -> 83.8 MB (+4.4 %), S8 59.6 -> 61.6 MB (+3.4 %), the other scenarios -1.4..+1.4 %: each step stayed under its 3 % line (O1 +2.7 %, O6 up to +2.3 %), the sum is a little over 3 % and under the 10 % that the plan allows against 1.4.2.

**Reading S5 (the two groups).** The faults follow the bytes asked for (seed, first byte of the request, attempt), the same for every client, and a stolen tail that starts 8 KiB earlier or later can meet a stall of 0.8 s or not: with the same seed, rounds fall in two groups (about 4.3 s and 6.1 s) that medians of 10 rounds do not always separate. That is why S5 is read by seed and with the three seeds together, never by one number. Per seed: seeds 7 and 11 HEAD 4.3-4.4 s against 6.0-6.8 s of 1.4.2 (-28 % engine in both, -37 % and -28 % end to end), seed 13 engine 5.52 -> 5.05 s (-8.5 %) but **end to end 5.12 -> 5.40 s (+5.5 %)**: here HEAD is bimodal (3.84-5.42 s, a fast group of 4 s) and 1.4.2 is 4.73-5.47 s, the ranges overlap and the median says nothing; I report it as it is and do not draw a conclusion from one seed. aria2c: 4.55 s over the 30 rounds (4.38-5.25 s by seed), HEAD 4.41 s, 1.4.2 6.09 s. **curl** retries the whole download with `-C -`: 33.4 s (31.6-35.6, 15 rounds, 5 per seed), one connection at 4 MB/s plus the retries. The first measure of curl in S5 (block e3) is not used: its `-w` times are those of the last retry only (0.35-4.5 s for 100 MB at 4 MB/s, impossible); the bench now times curl in S5 by the wall time of the process (commit `e16a72d`), block e6, 5 rounds per seed, alternated with the HEAD engine (4.51 s, 4.28-4.65, 15 rounds: close to the 4.41 s of e3).

**Fairness of S7 and S7b** (ten downloads from one host, cap 16, S7b refuses a 17th request with 429; medians of 5 rounds): time 33.43 -> 33.25 s (S7) and 33.46 -> 33.70 s (S7b, +0.7 %, inside the 2 % spread); at most **16** requests open at once on the server (both), **0** answers 429 (both); connections opened 133 -> 40 and 136 -> 38; the last download gets its first byte after **139 ms** instead of 16.7 s (S7b 119 ms instead of 16.7 s), nobody is left without a connection; the first download completes at 19.9 s instead of 23.3 s (S7) and 30.8 s (S7b): they advance together; no deadlock (every hash right). The engine holds at most 21 connections of its own against 80 (a download that waits for a permit holds none).

### What each step gained or cost, measured

| Step | Verdict | Measured gain | Cost / note |
|---|---|---|---|
| O1 progress saved every 5 s or 64 MB | kept | database transactions -14 % (S2) to -71 % (S7: 373 -> 108), -33..-61 % elsewhere; time, bytes and write calls unchanged | peak memory S7 +2.7 % (80.6 -> 82.7 MB); crash test (20 kills): same hash |
| O2 Retry-After respected, +-20 % jitter | kept | correctness and respect for servers: a 429/503 that says how long is waited for (up to 120 s, longer goes back to the queue) | time within 1.7 % in S4, S5 and S2: nothing worse |
| O3 per-server connection budget, fair redistribution | kept | S7: connections 139 -> 34, last download first byte 16.7 s -> 0.33 s, first completion 30.7 s -> 19.9 s, at most 16 requests, 0 x 429 | time 33.5 -> 33.7 s (reported, not a reason to drop it); the first version (2552 connections, +31 %) was discarded and corrected |
| O4 immediate start (the probe is the first data request) | kept | first byte of the engine -35 % (S1 147 -> 96 ms), end to end 92 -> 40 ms; S5 per seed -32 / -10 / -1 % against the engine before it | S7b connections 34 -> 38; nothing else worse; the S5 schedule of the bench had to be fixed first |
| O5 adaptive connections | **discarded** | S9 -44 % (a capacity test, won by construction); real benefit never shown | S1 with a slow start +6.2 % (limit 3 %): reverted (`00ebca6`), parameters not changed after the measure |
| O7 quick reconnection after a mid-body cut | kept | S5 4.87 -> 4.36 s (-10.5 %) | S4 and S2 unchanged |
| O7b a quick reconnection is not a failure | kept | S5 seed 11 5.35 -> 4.55 s (-15 %); seed 13 unchanged; seed 7 only the lottery of the bench | S4 and S2 unchanged |
| O6 grouped writes (128 KiB) | kept | write calls -87 % (S8 -50 %); S8 CPU -21.8 % (20 rounds) | peak memory S7 +1.5 %, S8 +2.3 %; crash test (20 kills) on, now checks after every kill that what is saved is on disk |
| **All, 1.4.2 -> HEAD** | | S5 -27.6 %, first byte e2e -57 %, write calls -87 %, transactions -45..-72 %, S7 fairness | peak memory +3.4..+4.4 % (S7, S7b, S8), under the 10 % allowed; time elsewhere unchanged |

### The tables

#### s1

| client | rounds | median s | min | max | spread | MAD | MB/s | first byte ms |
|---|---|---|---|---|---|---|---|---|
| curl | 5 | 52.46 | 52.46 | 52.47 | 0.0 % | 0.0 % | 2.0 | 41 |
| aria2c -x8 -s8 -k1M | 5 | 7.03 | 6.99 | 7.05 | 0.9 % | 0.1 % | 14.9 | 40 |
| Edge | 5 | 52.56 | 52.55 | 52.57 | 0.0 % | 0.0 % | 2.0 | 40 |
| Chrome | 5 | 52.54 | 52.53 | 52.56 | 0.1 % | 0.0 % | 2.0 | 40 |
| 1.4.2 engine | 5 | 6.73 | 6.71 | 6.75 | 0.6 % | 0.2 % | 15.6 | 157 |
| HEAD engine | 5 | 6.75 | 6.72 | 6.76 | 0.5 % | 0.2 % | 15.5 | 105 |
| 1.4.2 end-to-end | 5 | 6.66 | 6.66 | 6.68 | 0.4 % | 0.0 % | 15.7 | 93 |
| HEAD end-to-end | 5 | 6.68 | 6.67 | 6.69 | 0.2 % | 0.0 % | 15.7 | 40 |

#### s2

| client | rounds | median s | min | max | spread | MAD | MB/s | first byte ms |
|---|---|---|---|---|---|---|---|---|
| curl | 10 | 2.63 | 2.63 | 2.63 | 0.1 % | 0.0 % | 39.8 | 11 |
| aria2c -x8 -s8 -k1M | 10 | 2.79 | 2.71 | 2.83 | 4.1 % | 0.8 % | 37.6 | 10 |
| Edge | 10 | 2.75 | 2.74 | 2.79 | 1.7 % | 0.3 % | 38.1 | 10 |
| Chrome | 10 | 2.74 | 2.73 | 2.78 | 1.8 % | 0.3 % | 38.2 | 10 |
| 1.4.2 engine | 10 | 2.73 | 2.71 | 2.80 | 3.4 % | 0.4 % | 38.4 | 88 |
| HEAD engine | 10 | 2.72 | 2.71 | 2.75 | 1.3 % | 0.2 % | 38.5 | 83 |
| 1.4.2 end-to-end | 10 | 2.66 | 2.66 | 2.66 | 0.2 % | 0.1 % | 39.4 | 32 |
| HEAD end-to-end | 10 | 2.66 | 2.66 | 2.66 | 0.2 % | 0.0 % | 39.5 | 10 |

#### s3

| client | rounds | median s | min | max | spread | MAD | MB/s | first byte ms |
|---|---|---|---|---|---|---|---|---|
| curl | 5 | 10.52 | 10.52 | 10.52 | 0.1 % | 0.0 % | 10.0 | 29 |
| aria2c -x8 -s8 -k1M | 5 | 10.63 | 10.60 | 10.67 | 0.7 % | 0.3 % | 9.9 | 28 |
| Edge | 5 | 10.64 | 10.62 | 10.65 | 0.3 % | 0.1 % | 9.9 | 27 |
| Chrome | 5 | 10.65 | 10.62 | 10.69 | 0.6 % | 0.2 % | 9.8 | 28 |
| 1.4.2 engine | 5 | 10.64 | 10.61 | 10.65 | 0.4 % | 0.1 % | 9.9 | 129 |
| HEAD engine | 5 | 10.59 | 10.58 | 10.61 | 0.3 % | 0.1 % | 9.9 | 93 |
| 1.4.2 end-to-end | 5 | 10.58 | 10.57 | 10.58 | 0.1 % | 0.0 % | 9.9 | 27 |
| HEAD end-to-end | 5 | 10.53 | 10.52 | 10.55 | 0.3 % | 0.1 % | 10.0 | 26 |

#### s4

| client | rounds | median s | min | max | spread | MAD | MB/s | first byte ms |
|---|---|---|---|---|---|---|---|---|
| curl | 5 | 52.48 | 52.48 | 52.49 | 0.0 % | 0.0 % | 2.0 | 52 |
| aria2c -x8 -s8 -k1M | 5 | 13.44 | 13.34 | 13.52 | 1.3 % | 0.6 % | 7.8 | 43 |
| Edge | 5 | 52.56 | 52.55 | 52.57 | 0.0 % | 0.0 % | 2.0 | 43 |
| Chrome | 5 | 52.56 | 52.53 | 52.58 | 0.1 % | 0.0 % | 2.0 | 43 |
| 1.4.2 engine | 5 | 13.35 | 13.34 | 13.35 | 0.1 % | 0.0 % | 7.9 | 185 |
| HEAD engine | 5 | 13.35 | 13.34 | 13.37 | 0.2 % | 0.1 % | 7.9 | 113 |
| 1.4.2 end-to-end | 5 | 13.28 | 13.27 | 13.28 | 0.1 % | 0.0 % | 7.9 | 107 |
| HEAD end-to-end | 5 | 13.28 | 13.28 | 13.30 | 0.1 % | 0.0 % | 7.9 | 48 |

#### s5

| client | rounds | median s | min | max | spread | MAD | MB/s | first byte ms |
|---|---|---|---|---|---|---|---|---|
| curl | 15 | 33.38 | 31.59 | 35.63 | 12.1 % | 2.2 % | 3.1 | 40 |
| aria2c -x8 -s8 -k1M | 30 | 4.55 | 4.14 | 6.00 | 40.9 % | 8.6 % | 23.0 | 41 |
| 1.4.2 engine | 30 | 6.09 | 4.80 | 7.33 | 41.6 % | 5.1 % | 17.2 | 939 |
| HEAD engine | 30 | 4.41 | 3.92 | 5.48 | 35.4 % | 1.4 % | 23.8 | 101 |
| 1.4.2 end-to-end | 30 | 6.04 | 4.73 | 7.29 | 42.3 % | 9.6 % | 17.4 | 891 |
| HEAD end-to-end | 30 | 4.36 | 3.84 | 5.42 | 36.1 % | 2.1 % | 24.0 | 40 |

#### s8

| client | rounds | median s | min | max | spread | MAD | MB/s | first byte ms |
|---|---|---|---|---|---|---|---|---|
| curl | 20 | 1.50 | 1.26 | 1.91 | 43.5 % | 7.3 % | 713.7 | 1 |
| aria2c -x8 -s8 -k1M | 20 | 3.86 | 3.35 | 4.18 | 21.6 % | 1.1 % | 278.3 | 0 |
| Edge | 20 | 1.83 | 1.68 | 1.98 | 16.4 % | 2.5 % | 587.5 | 0 |
| Chrome | 20 | 1.76 | 1.67 | 2.07 | 22.8 % | 2.6 % | 609.7 | 0 |
| 1.4.2 engine | 20 | 0.90 | 0.87 | 0.95 | 8.3 % | 2.2 % | 1188.3 | 73 |
| HEAD engine | 20 | 0.86 | 0.79 | 1.19 | 46.7 % | 7.5 % | 1244.7 | 61 |
| 1.4.2 end-to-end | 20 | 0.86 | 0.82 | 0.91 | 10.2 % | 2.2 % | 1254.3 | 13 |
| HEAD end-to-end | 20 | 0.82 | 0.80 | 1.04 | 29.4 % | 1.3 % | 1309.2 | 0 |

#### s1r

| client | rounds | median s | min | max | spread | MAD | MB/s | first byte ms |
|---|---|---|---|---|---|---|---|---|
| 1.4.2 engine | 5 | 6.87 | 6.86 | 6.89 | 0.5 % | 0.2 % | 15.3 | 179 |
| HEAD engine | 5 | 6.93 | 6.92 | 6.95 | 0.3 % | 0.0 % | 15.1 | 169 |

#### s6

| client | rounds | median s | min | max | spread | MAD | MB/s | first byte ms |
|---|---|---|---|---|---|---|---|---|
| 1.4.2 engine | 5 | 6.81 | 6.79 | 6.83 | 0.6 % | 0.0 % | 15.4 | 155 |
| HEAD engine | 5 | 6.87 | 6.85 | 6.90 | 0.6 % | 0.1 % | 15.3 | 122 |

#### s7

| client | rounds | median s | min | max | spread | MAD | MB/s | first byte ms |
|---|---|---|---|---|---|---|---|---|
| 1.4.2 engine | 5 | 33.43 | 33.35 | 33.98 | 1.9 % | 0.2 % | 31.4 | 169 |
| HEAD engine | 5 | 33.25 | 33.18 | 33.87 | 2.1 % | 0.2 % | 31.5 | 114 |

#### s7b

| client | rounds | median s | min | max | spread | MAD | MB/s | first byte ms |
|---|---|---|---|---|---|---|---|---|
| 1.4.2 engine | 5 | 33.46 | 33.34 | 33.84 | 1.5 % | 0.3 % | 31.3 | 167 |
| HEAD engine | 5 | 33.70 | 33.23 | 33.87 | 1.9 % | 0.5 % | 31.1 | 114 |

#### s9

| client | rounds | median s | min | max | spread | MAD | MB/s | first byte ms |
|---|---|---|---|---|---|---|---|---|
| 1.4.2 engine | 5 | 13.23 | 13.22 | 13.23 | 0.1 % | 0.0 % | 7.9 | 144 |
| HEAD engine | 5 | 13.23 | 13.21 | 13.23 | 0.2 % | 0.0 % | 7.9 | 94 |

#### s9r

| client | rounds | median s | min | max | spread | MAD | MB/s | first byte ms |
|---|---|---|---|---|---|---|---|---|
| 1.4.2 engine | 5 | 13.23 | 13.22 | 13.25 | 0.2 % | 0.0 % | 7.9 | 158 |
| HEAD engine | 5 | 13.26 | 13.25 | 13.26 | 0.1 % | 0.0 % | 7.9 | 127 |

#### S5 per seed (seconds: median, min-max, rounds)

| seed | curl | aria2c -x8 -s8 -k1M | 1.4.2 engine | HEAD engine | 1.4.2 end-to-end | HEAD end-to-end |
|---|---|---|---|---|---|---|
| 7 | 35.56 (35.54-35.63, 5) | 4.45 (4.14-6.00, 10) | 6.11 (6.01-7.33, 10) | 4.39 (4.34-4.74, 10) | 6.83 (5.97-7.29, 10) | 4.31 (4.26-4.63, 10) |
| 11 | 33.38 (33.34-34.53, 5) | 4.38 (4.32-4.41, 10) | 6.09 (6.08-7.33, 10) | 4.40 (4.37-4.73, 10) | 6.04 (6.03-7.25, 10) | 4.33 (4.32-4.60, 10) |
| 13 | 33.29 (31.59-33.35, 5) | 5.25 (4.84-5.31, 10) | 5.52 (4.80-5.54, 10) | 5.05 (3.92-5.48, 10) | 5.12 (4.73-5.47, 10) | 5.40 (3.84-5.42, 10) |

#### S7 / S7b (10 downloads from one host; medians)

| scenario | engine | rounds | time s | engine peak conn | server peak requests | 429 | connections | last download first byte ms | first completion ms | peak MB |
|---|---|---|---|---|---|---|---|---|---|---|
| s7 | 1.4.2 engine | 5 | 33.43 | 80 | 16 | 0 | 133 | 16737 | 23253 | 80.7 |
| s7 | HEAD engine | 5 | 33.25 | 21 | 16 | 0 | 40 | 139 | 19865 | 84.0 |
| s7b | 1.4.2 engine | 5 | 33.46 | 80 | 16 | 0 | 136 | 16675 | 30790 | 80.3 |
| s7b | HEAD engine | 5 | 33.70 | 21 | 16 | 0 | 38 | 119 | 19915 | 83.8 |

#### Secondary metrics, engine (medians)

| scenario | engine | written MB | write calls | db commits | peak MB | CPU s |
|---|---|---|---|---|---|---|
| s1 | 1.4.2 engine | 100.1 | 6455 | 11 | 65.7 | 0.75 |
| s1 | HEAD engine | 100.1 | 827 | 6 | 64.8 | 0.61 |
| s2 | 1.4.2 engine | 100.1 | 6389 | 7 | 65.2 | 0.80 |
| s2 | HEAD engine | 100.1 | 827 | 6 | 65.0 | 0.61 |
| s3 | 1.4.2 engine | 100.1 | 2760 | 15 | 54.5 | 0.77 |
| s3 | HEAD engine | 100.1 | 831 | 7 | 54.5 | 0.48 |
| s4 | 1.4.2 engine | 100.1 | 4125 | 18 | 58.4 | 1.42 |
| s4 | HEAD engine | 100.1 | 831 | 7 | 58.5 | 0.56 |
| s5 | 1.4.2 engine | 100.1 | 6438 | 10 | 66.2 | 0.84 |
| s5 | HEAD engine | 100.1 | 828 | 6 | 65.5 | 0.68 |
| s6 | 1.4.2 engine | 100.1 | 6479 | 14 | 67.6 | 1.09 |
| s6 | HEAD engine | 100.1 | 847 | 8 | 67.4 | 0.67 |
| s7 | 1.4.2 engine | 1003.1 | 65718 | 365 | 80.7 | 5.92 |
| s7 | HEAD engine | 1000.9 | 8442 | 103 | 84.0 | 3.58 |
| s7b | 1.4.2 engine | 1003.2 | 65855 | 372 | 80.3 | 5.88 |
| s7b | HEAD engine | 1000.9 | 8448 | 103 | 83.8 | 3.75 |
| s8 | 1.4.2 engine | 1024.0 | 16428 | 5 | 59.6 | 1.27 |
| s8 | HEAD engine | 1024.0 | 8216 | 5 | 61.6 | 1.03 |
| s9 | 1.4.2 engine | 100.1 | 6483 | 18 | 57.7 | 1.08 |
| s9 | HEAD engine | 100.1 | 831 | 7 | 58.5 | 0.83 |

e6 engine-new (continuity check, same session conditions as the curl rows): 15 rounds, median 4.51, 4.28-4.65

## Final table at 500 MB (1.5, step 4)

Baton 1.4.2 (release verified by hash, 165,826,172 bytes) against the tree at `3acddb8` (clean; `src/` is the code of `0ddb80f`, the fix O3b), 500 MiB files (524,288,000 bytes, 524.3 MB), 10 alternated rounds plus a warm-up per client and scenario, no other download manager running (`env.json`), server pinned to the upper half of the cores and clients to the lower half. Three blocks run on the same day (`Baton-bench6-12-08-500MB-b1`, `-b2`, `-b3`), merged by `tools/bench/table.py`: 154 rows, none with an error or a wrong hash. "End-to-end" is the real `Baton.exe` started in an isolated profile and driven through `batonctl`; "engine" is `EngineBench` (the download engine alone, no UI, no database of the app). Seconds: median, minimum and maximum of the 10 rounds; MB/s is those 524,288,000 bytes over the median (decimal megabytes, 1 MB = 1,000,000 bytes).

| Scenario | Client | Median s | Min | Max | MB/s | First byte ms | CPU s | Spread % | Connections |
|---|---|---|---|---|---|---|---|---|---|
| S1 (2 MB/s per connection, 40 ms) | 1.4.2 engine | 32.97 | 32.95 | 32.98 | 15.9 | 146 | 2.80 | 0.1 | 8 |
| S1 | HEAD engine | 32.98 | 32.97 | 33.00 | 15.9 | 96 | 2.21 | 0.1 | 8 |
| S1 | 1.4.2 end-to-end | 32.91 | 32.90 | 32.91 | 15.9 | 91 | 5.08 | 0.0 | 8 |
| S1 | HEAD end-to-end | 32.93 | 32.92 | 32.93 | 15.9 | 40 | 4.08 | 0.0 | 8 |
| S2 (one 40 MB/s link) | 1.4.2 engine | 13.23 | 13.22 | 13.25 | 39.6 | 86 | 3.05 | 0.2 | 8 |
| S2 | HEAD engine | 13.27 | 13.25 | 13.28 | 39.5 | 63 | 1.73 | 0.3 | 8 |
| S2 | 1.4.2 end-to-end | 13.16 | 13.16 | 13.17 | 39.8 | 31 | 4.48 | 0.0 | 8 |
| S2 | HEAD end-to-end | 13.20 | 13.20 | 13.21 | 39.7 | 10 | 3.41 | 0.1 | 8 |
| S4 (4 requests at most, 429 beyond) | 1.4.2 engine | 65.76 | 65.75 | 65.80 | 8.0 | 149 | 4.18 | 0.1 | 8 |
| S4 | HEAD engine | 65.77 | 65.76 | 65.81 | 8.0 | 96 | 2.55 | 0.1 | 8 |
| S4 | 1.4.2 end-to-end | 65.72 | 65.70 | 65.72 | 8.0 | 92 | 6.54 | 0.0 | 8 |
| S4 | HEAD end-to-end | 65.72 | 65.71 | 65.72 | 8.0 | 40 | 5.05 | 0.0 | 8 |
| S7 (10 downloads, one host; engine only) | 1.4.2 engine | 165.21 | 165.04 | 175.37 | 31.7 | 174 | 26.26 | 6.2 | 162 |
| S7 | HEAD engine | 165.03 | 164.27 | 165.87 | 31.8 | 123 | 14.25 | 1.0 | 46 |

How to read it:
- **Time.** The rule of step 4 (nothing slower than 3 %) holds with a wide margin: the largest difference in any row is +0.30 % (S2: 13.23 -> 13.27 s the engine, 13.16 -> 13.20 s end-to-end). The links are the limit in these scenarios, so what moves is the cost around them, not the time.
- **Cost.** CPU time drops in every pair: engine -21 % (S1), -43 % (S2), -39 % (S4), -46 % (S7); end-to-end -20 %, -24 %, -23 %. First byte is 56 to 68 % earlier end-to-end (S1 91 -> 40 ms, S2 31 -> 10 ms, S4 92 -> 40 ms). Peak memory is the same (72-77 MB the engine, 196-200 MB the whole app).
- **Wire.** S4: 12 answers `429` in every round of every client, as before. The extra bytes sent beyond one copy of the file are 0.0 MB (S7: 0.1 -> 0.0).
- **S7, the one that changes.** Same total time, but 10 downloads from one host used to open 162 connections (median; 80 at once) and the last download waited a median 33.0 s for its first byte (up to 125 s); now 46 connections (at most 30 at once), the last one starts after 154 ms (median; up to 521 ms), the first download completes at 98.6 s instead of 159.1 s, and the database sees 333 commits instead of 1,674. Spread of the time falls from 6.2 % to 1.0 %.
- **Declared as a calculation, not a measure:** at 2 MB/s on one connection a 500 MB file takes 262 s (524,288,000 / 2,000,000); this is the S1 link limit divided into the file, not a run of any client.
- **Not measured at 500 MB:** S5 (faults), S6 (pause), S7b, S8, S9 and the other products' clients: the 100 MB tables above stand for them; S6 and S7b were measured again with the fix at 100 MB (O3b).

## Size of an interface language (1.5, step 5)

What one more language costs in `Baton.exe`, measured on a throw-away worktree of the commit that adds the selector (`b2ec095`), Release,
`dotnet publish src\Baton.App -c Release -r win-x64` (self-contained, single file), one run each (the output is deterministic):

| Languages built | `Baton.exe` (bytes) |
|---|---|
| `en` + `it` (as shipped) | 165,854,844 |
| `en` alone (`Strings.it.resx` removed, `languages.props` set to `en`) | 165,061,341 |
| Difference: the Italian satellite, 1,182 texts | 793,503 (0.79 MB, 0.48 %) |

A translation with fewer texts costs a little less. The lite build is below. The figure is of the plain `publish`
command: the release packages come from `tools/build-packages.ps1` and are not compared with it here.

## The lite build (1.5, step 3)

The lite build is the same program, framework-dependent: it needs the .NET 10 Desktop Runtime on the PC and does not carry its own.
Measured on a throw-away worktree of `39ff922`, Release, `dotnet publish src\Baton.App -c Release -r win-x64 -p:BatonFlavor=lite`
(and, for the command line, `dotnet publish src\Baton.Cli -c Release -r win-x64 --self-contained`, as the release does), one run each:

| | Size (bytes) | MB |
|---|---|---|
| `Baton.exe`, full build (`en` + `it`, measured at `b2ec095`) | 165,854,844 | 165.85 |
| `Baton.exe`, lite build (`en` + `it`): one file, no other file in the folder | 34,572,876 | 34.57 |
| `batonctl.exe` (self-contained, trimmed; the same in both builds) | 15,544,868 | 15.54 |
| `Baton-<version>-portable-lite.zip` (lite `Baton.exe`, `batonctl.exe`, `portable.flag`, licences, extension) | 16,838,945 | 16.84 |
| Measured again at `0ddb80f` (step 4, build 1.5.0, after the fix O3b): full `Baton.exe` | 165,868,156 | 165.87 |
| the same, lite `Baton.exe` (its bytes differ, the size does not: the single file is padded to its alignment) | 34,572,876 | 34.57 |
| the same, `Baton-1.5.0-portable-lite.zip` (the commit hash inside `Baton.exe` moves the compressed size a little) | 16,839,069 | 16.84 |
| the same, `Baton-1.5.0-portable.zip` (full `Baton.exe`; compared with the lite zip, not with the bare `Baton.exe`) | 72,808,953 | 72.81 |
| At `00a1865` (the Status column fix, build with `ContinuousIntegrationBuild`): full `Baton.exe` 165,868,156 and lite 34,572,876 (unchanged); `Baton-1.5.0-portable-lite.zip` 16,839,155 and `Baton-1.5.0-portable.zip` 72,809,043 (the zip sizes of the first local builds) | | |
| The released 1.5.0 files, built by the release workflow on the CI (Inno and the zips are made by PowerShell 7 there): `Baton-1.5.0-portable-lite.zip` 17,416,069 and `Baton-1.5.0-portable.zip` 75,316,627; `Baton.exe` 165,868,156 and lite 34,572,876 are the same bytes as the local build (the READMEs quote these) | | |

The zip stays under the 30 MB the plan set, and the lite program runs as one single file, which is what the updater needs (it replaces
`Baton.exe` and nothing else). The lite build does not start on a PC without the runtime (the message is Windows' own, from the
program's host); that case was not tried here.

One interface language costs far less on the lite build than on the full one:

| Languages built (lite) | `Baton.exe` (bytes) |
|---|---|
| `en` + `it` | 34,572,876 |
| `en` alone | 34,463,134 |
| Difference: the Italian satellite of Baton, 1,182 texts | 109,742 (0.11 MB, 0.32 %) |

On the full build the same change saves 793,503 bytes (0.79 MB): there the language switch also removes the Italian resources of the
.NET framework that the full build carries. On the lite build those come from the runtime on the PC, so only Baton's own texts count.
