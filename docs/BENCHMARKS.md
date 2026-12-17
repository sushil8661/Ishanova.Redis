# Benchmarks

This file indexes raw benchmark results committed under `benchmarks/results/`, each with its environment (hardware,
OS, runtime, Redis version and topology, network). It contains **no estimated or extrapolated numbers**.

## Results

### 2026-12-17, release-audit build, A/B against the release candidate (`benchmarks/results/2026-12-17-ab-release-audit/`, `benchmarks/results/2026-12-17-micro-release-audit/`)

The previous release candidate's build and the release-audit build, 3 rounds in alternating order, same machine,
server and settings (100 000 records, 256 B, zipf 0.99, 30 s). All 24 runs: 0 failures, 0 drops, target rate reached.

| Scenario | p99 µs, previous → audit (median of 3) | p99.9 µs, previous → audit | Commands/op |
|---|---|---|---|
| B1, 95% reads, 50 000 ops/s | 904 → 744 | 1 474 → 1 641 | 4.25, unchanged |
| B1, 50% reads, 10 000 ops/s | 558 → 576 | 906 → 882 | 6.49, unchanged |
| B2 tagged, 95% reads, 5 000 ops/s | 471 → 465 | 882 → 771 | 8.00, unchanged |
| B2 tagged, 50% reads, 5 000 ops/s | 585 → 649 | 1 320 → 1 353 | 16.97, unchanged |

No confirmed regression, and the same Redis commands per operation. The tagged 50%-write scenario was slower in all
three pairs (p50 +5%, p99 +11%, ranges overlapping); see the run's NOTES.md. Micro-benchmarks: all 18 are equal or
faster than the 2026-12-16 rerun, with identical allocations.

### 2026-12-16, release candidate, WSL2 via the VM address (`benchmarks/results/2026-12-16-wsl2-e2e-release-vmip/`, `benchmarks/results/2026-12-16-wsl2-micro-release/`)

Library after the 32 review fixes and the packaging fix; same harness, machine, server and method as the set below
(its baseline). One run per row. All 17 rows: 0 exceptions, 0 failures reported by library results, 0 dropped
operations, target rate reached. Commands per operation and Redis memory per record are identical to the baseline.

| Scenario | Records | Payload | Keys | Read % | Target ops/s | p50 µs | p99 µs (baseline) | p99.9 µs (baseline) | Max µs | Redis cmds/op | Redis CPU % | Redis bytes/record |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| B0 | 100 000 | 256 B | Zipf 0.99 | 95 | 5 000 | 108 (150) | 252 (365) | 518 (611) | 903 | 1 | 6.6 | 406 |
| B1 | 100 000 | 256 B | Zipf 0.99 | 95 | 5 000 | 139 (181) | 402 (491) | 633 (717) | 1 748 | 4.25 | 12.3 | 564 |
| B1-GetOrCreate | 100 000 | 256 B | Zipf 0.99 | 95 | 5 000 | 136 (162) | 383 (471) | 621 (759) | 4 755 | 4.25 | 12.3 | 564 |
| B2 | 100 000 | 256 B | Zipf 0.99 | 95 | 5 000 | 242 (316) | 478 (796) | 57 727 (1 719) | 87 423 | 8 | 18.8 | 1165 |
| B3 | 100 000 | 256 B | Zipf 0.99 | 95 | 5 000 | 148 (186) | 398 (509) | 640 (767) | 1 604 | 3.88 | 13.8 | 1166 |
| B4 | 100 000 | 256 B | Zipf 0.99 | 95 | 5 000 | 21 (43) | 433 (557) | 3 523 (4 251) | 20 847 | 2.02 | 8.1 | 1167 |
| B0 | 1 000 000 | 256 B | uniform | 95 | 5 000 | 108 (160) | 252 (383) | 566 (591) | 3 389 | 1 | 6.6 | 396 |
| B1 | 1 000 000 | 256 B | uniform | 95 | 5 000 | 139 (190) | 403 (529) | 636 (854) | 8 215 | 4.25 | 12.7 | 557 |
| B0 | 100 000 | 4 KiB | Zipf 0.99 | 95 | 5 000 | 122 (141) | 365 (438) | 561 (679) | 3 201 | 1 | 7.9 | 5206 |
| B1 | 100 000 | 4 KiB | Zipf 0.99 | 95 | 5 000 | 135 (198) | 450 (635) | 721 (1 113) | 15 127 | 4.25 | 11.3 | 437 |
| B0 | 100 000 | 256 B | Zipf 0.99 | 50 | 5 000 | 102 (143) | 247 (369) | 534 (615) | 2 139 | 1 | 5.9 | 401 |
| B1 | 100 000 | 256 B | Zipf 0.99 | 50 | 5 000 | 236 (297) | 483 (856) | 780 (2 034) | 3 197 | 6.49 | 20.6 | 566 |
| B2 | 100 000 | 256 B | Zipf 0.99 | 50 | 5 000 | 361 (435) | 605 (802) | 1 172 (1 637) | 2 373 | 16.97 | 30.3 | 1166 |
| B0 | 100 000 | 256 B | Zipf 0.99 | 95 | 20 000 | 146 (162) | 294 (354) | 563 (664) | 3 923 | 1 | 19.6 | 412 |
| B1 | 100 000 | 256 B | Zipf 0.99 | 95 | 20 000 | 173 (160) | 434 (497) | 624 (880) | 3 937 | 4.25 | 38.9 | 565 |
| B0 | 100 000 | 256 B | Zipf 0.99 | 95 | 50 000 | 127 (127) | 374 (369) | 1 050 (974) | 19 039 | 1 | 30 | 406 |
| B1 | 100 000 | 256 B | Zipf 0.99 | 95 | 50 000 | 221 (192) | 1 033 (862) | 3 077 (1 623) | 16 263 | 4.25 | 63.2 | 566 |

Baseline values in brackets. Most rows are faster than the baseline, raw StackExchange.Redis (B0) included, so the
gain is attributed to the environment, not the library. The keep-awake helper failed during this run (see NOTES.md).

**Resolved by an alternating A/B rerun** (`benchmarks/results/2026-12-16-ab-rerun/NOTES.md`; old and new code, 3 rounds):
the B1 50 000 ops/s tail increase is not a regression (new median p99 794 µs against 1 400 µs for the old code; the
release candidate ranges from 695 to 1 911 µs between runs), and the 87 ms pause in B2 did not recur in 9 runs. The
micro-benchmark rows that ran slower at the start did not reproduce in a rerun
(`benchmarks/results/2026-12-16-wsl2-micro-rerun/NOTES.md`); allocations are identical in all 18.

### 2026-12-15, final code after the semantic and scope changes, WSL2 via the VM address (`benchmarks/results/2026-12-15-wsl2-e2e-final-vmip/`)

**This is the current result set.** Library and harness after the final verification (the harness counts failures
that the library reports in its results, not only exceptions). Same machine, Redis server (6390), scenarios and
method as the sets below, with one difference: **the client connected to the WSL2 virtual machine's address
(<wsl-ip>:6390) instead of `127.0.0.1`.** The laptop was on mains power and kept awake; no build or test ran
during the matrix. One run per row.

Why the address changed: on mains power, raw StackExchange.Redis (B0, 50 % writes) through `127.0.0.1` measured p99 7.1
and 7.2 ms in two runs, against 0.34 and 0.47 ms through the VM address; the library (B2) 13.7 to 14.6 ms against 0.75 to
0.77 ms. Inside Redis, every command of the B2 run stayed below 0.07 ms at p99.9 (`INFO latencystats`). The tail came
from WSL2's localhost forwarding, which serves `127.0.0.1` from Windows, not from Redis or the library. Evidence:
`benchmarks/results/2026-12-15-b2-investigation/` (`ac-power/`, `ac-power-vm-ip/`, `server-latency/`, `NOTES.md`).
Because the transport differs, compare these rows with each other; compare them with the older sets only with care.

| Scenario | Records | Payload | Keys | Read % | Target ops/s | p50 µs | p95 µs | p99 µs | p99.9 µs | Max µs | Redis cmds/op¹ | Redis CPU %² | Redis bytes/record |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| B0 | 100 000 | 256 B | Zipf 0.99 | 95 | 5 000 | 150 | 254 | 365 | 611 | 6 487 | 1 | 8.0 | 406 |
| B1 | 100 000 | 256 B | Zipf 0.99 | 95 | 5 000 | 181 | 361 | 491 | 717 | 3 461 | 4.25 | 13.8 | 565 |
| B1-GetOrCreate | 100 000 | 256 B | Zipf 0.99 | 95 | 5 000 | 162 | 337 | 471 | 759 | 4 171 | 4.25 | 12.5 | 565 |
| B2 | 100 000 | 256 B | Zipf 0.99 | 95 | 5 000 | 316 | 505 | 796 | 1 719 | 4 455 | 8 | 18.3 | 1 167 |
| B3 | 100 000 | 256 B | Zipf 0.99 | 95 | 5 000 | 186 | 397 | 509 | 767 | 4 795 | 3.88 | 14.0 | 1 168 |
| B4 | 100 000 | 256 B | Zipf 0.99 | 95 | 5 000 | 43 | 402 | 557 | 4 251 | 22 575 | 2.02 | 8.9 | 1 166 |
| B0 | 1 000 000 | 256 B | uniform | 95 | 5 000 | 160 | 272 | 383 | 591 | 3 561 | 1 | 8.1 | 396 |
| B1 | 1 000 000 | 256 B | uniform | 95 | 5 000 | 190 | 390 | 529 | 854 | 9 023 | 4.25 | 13.7 | 557 |
| B0 | 100 000 | 4 KiB | Zipf 0.99 | 95 | 5 000 | 141 | 265 | 438 | 679 | 2 191 | 1 | 7.8 | 5 206 |
| B1 | 100 000 | 4 KiB | Zipf 0.99 | 95 | 5 000 | 198 | 432 | 635 | 1 113 | 7 227 | 4.25 | 13.0 | 437³ |
| B0 | 100 000 | 256 B | Zipf 0.99 | 50 | 5 000 | 143 | 254 | 369 | 615 | 1 685 | 1 | 7.9 | 406 |
| B1 | 100 000 | 256 B | Zipf 0.99 | 50 | 5 000 | 297 | 578 | 856 | 2 034 | 5 779 | 6.49 | 20.3 | 565 |
| B2 | 100 000 | 256 B | Zipf 0.99 | 50 | 5 000 | 435 | 628 | 802 | 1 637 | 3 251 | 16.97 | 30.7 | 1 167 |
| B0 | 100 000 | 256 B | Zipf 0.99 | 95 | 20 000 | 162 | 272 | 354 | 664 | 5 627 | 1 | 17.8 | 406 |
| B1 | 100 000 | 256 B | Zipf 0.99 | 95 | 20 000 | 160 | 331 | 497 | 880 | 7 651 | 4.25 | 39.1 | 565 |
| B0 | 100 000 | 256 B | Zipf 0.99 | 95 | 50 000 | 127 | 220 | 369 | 974 | 20 255 | 1 | 31.2 | 406 |
| B1 | 100 000 | 256 B | Zipf 0.99 | 95 | 50 000 | 192 | 510 | 862 | 1 623 | 13 103 | 4.25 | 62.6 | 565 |

All 17 rows: 0 exceptions, **0 failures reported by library results**, 0 dropped operations, and the achieved rate equal
to the target (B2 95/5: 4 999.9; 20 000 and 50 000 ops/s: 19 999.9 and 49 999.8, for B0 and B1 alike).

**The tagged write-heavy tail (B2, 50 % writes).** The earlier sets measured p99 4 307 µs (first set) and 12 151 µs
(previous final set). The investigation found no library cause: commands per operation are unchanged at 16.97; Redis
executes the write script in 6.4 µs on average (p99.9 66 µs); the client thread pool queued at most 54 work items. The tail
appeared through `127.0.0.1` for raw StackExchange.Redis too, and disappeared through the VM address (p99 802 µs). On
battery power, the same scenario ran into 5 s timeouts, which the old harness had counted as successes. With mains power
and the VM address, B2's p99 is 1.6 times B1's at 5 % writes (796 against 491 µs) and about equal at 50 % writes
(802 against 856 µs), while B2 runs 1.9 to 2.6 times the Redis commands per operation. No library code was changed for it.

**Not re-measured on this code:** the initial-load scale runs (below; the loader changed only by sharing its
coordination with the semantic warm-up) and the micro-benchmarks (the hot path did not change).

### 2026-12-15, final code, WSL2 (`benchmarks/results/2026-12-15-wsl2-e2e-final/`, `benchmarks/results/2026-12-15-wsl2-micro-final/`)

**Superseded** by the set above for the end-to-end rows; kept for its initial-load and micro-benchmark measurements.
Measured through `127.0.0.1`, before the harness counted reported failures.

Same machine, server and method as the first set below; library after the final implementation campaign
(including the write-path fix described in CHANGELOG.md). One run per row.

**Read these limits first:**

- **Only the 5 000 ops/s rows are valid.** The 20 000 and 50 000 ops/s rows of this run are not published: Windows
  entered Modern Standby during them (invalid results kept in `invalid-system-standby/` with the evidence), and a
  rerun after resume was still degraded (raw StackExchange.Redis B0 lost 118 325 operations at 50 000 ops/s). High
  load has therefore **not** been measured on the final code; the only high-load numbers are those of the first set.
- **The harness does not count reported failures of library calls.** The library scenarios discard the
  `CacheResult`/`CacheWriteResult` they receive, so a read or write that reported a Redis failure is counted as
  completed (`operationsFailed` counts only exceptions). In the rows below, commands per operation match fully
  working runs, which indicates that no failures were hidden, but the harness does not prove it. Fixing the harness
  is an open item (KNOWN-LIMITATIONS.md).
- Earlier attempts of this matrix are kept for transparency, not used: `...-final-run1-contaminated/` (sample
  builds ran during it) and `...-final-run2-before-write-fix/` (code before the fix of one extra command per write).

| Scenario | Records | Payload | Keys | Read % | Target ops/s | p50 µs | p95 µs | p99 µs | p99.9 µs | Max µs | Redis cmds/op¹ | Redis CPU %² | Redis bytes/record |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| B0 | 100 000 | 256 B | Zipf 0.99 | 95 | 5 000 | 139 | 229 | 4 029 | 13 223 | 18 991 | 1 | 10.3 | 406 |
| B1 | 100 000 | 256 B | Zipf 0.99 | 95 | 5 000 | 160 | 339 | 457 | 5 767 | 11 271 | 4.25 | 17.0 | 565 |
| B1-GetOrCreate | 100 000 | 256 B | Zipf 0.99 | 95 | 5 000 | 160 | 339 | 418 | 884 | 14 031 | 4.25 | 16.8 | 565 |
| B2 | 100 000 | 256 B | Zipf 0.99 | 95 | 5 000 | 334 | 429 | 646 | 1 989 | 11 447 | 8 | 30.6 | 1 186 |
| B3 | 100 000 | 256 B | Zipf 0.99 | 95 | 5 000 | 172 | 353 | 463 | 1 503 | 12 399 | 3.88 | 19.5 | 1 192 |
| B4 | 100 000 | 256 B | Zipf 0.99 | 95 | 5 000 | 17 | 355 | 452 | 3 775 | 15 495 | 2.03 | 10.7 | 1 192 |
| B0 | 1 000 000 | 256 B | uniform | 95 | 5 000 | 142 | 209 | 3 063 | 13 215 | 23 375 | 1 | 10.7 | 396 |
| B1 | 1 000 000 | 256 B | uniform | 95 | 5 000 | 163 | 347 | 452 | 6 587 | 14 175 | 4.25 | 17.2 | 557 |
| B0 | 100 000 | 4 KiB | Zipf 0.99 | 95 | 5 000 | 149 | 222 | 442 | 1 102 | 6 039 | 1 | 11.4 | 5 206 |
| B1 | 100 000 | 4 KiB | Zipf 0.99 | 95 | 5 000 | 173 | 378 | 527 | 1 509 | 10 303 | 4.25 | 17.5 | 437³ |
| B0 | 100 000 | 256 B | Zipf 0.99 | 50 | 5 000 | 143 | 200 | 302 | 647 | 6 727 | 1 | 11.4 | 406 |
| B1 | 100 000 | 256 B | Zipf 0.99 | 50 | 5 000 | 310 | 412 | 542 | 1 000 | 6 919 | 6.49 | 26.6 | 565 |
| B2 | 100 000 | 256 B | Zipf 0.99 | 50 | 5 000 | 447 | 3 943 | 12 151 | 17 263 | 20 111 | 16.97 | 41.0 | 1 166 |

All rows: 0 failed (exceptions) and 0 dropped operations; achieved rate equal to the target (B2 50/50: 4 999.9).

What changed against the first set: medians within about 5 % in every scenario. Commands per operation are
identical. Tail latencies (p99 and above) vary between single runs on this machine in both directions, for raw
StackExchange.Redis (B0) as much as for the library, so differences in the tails are not attributed to the library.
One exception repeats in every run of the final matrix: **B2 at 50 % writes** (three tags, Strict) has a much worse
p95/p99 than in the first set (p99 12 151 µs against 4 307 µs; 10 335 and 12 231 µs in the two earlier attempts),
with the same commands per operation. The cause, WSL2 localhost forwarding, is explained in the set above.

**Initial load** (`InitializeAsync`; `tests/results/2026-12-15-final-campaign/20-initial-load-scale.md`; batch 1 000,
4 batches in flight, port 6390):

| Runtime | Records | Time | Peak working set | Redis memory |
|---|---|---|---|---|
| .NET 10 | 10 000 | 0.23 s | 75 MB | 3 MB |
| .NET 10 | 200 000 | 3.18 s | 132 MB | 72 MB |
| .NET 10 | 1 000 000 | 14.2 s (70 394 records/s) | 258 MB | 362 MB |
| .NET Framework 4.8.1 | 10 000 | 0.36 s | — | — |
| .NET Framework 4.8.1 | 200 000 | 3.65 s | — | — |
| .NET Framework 4.8.1 | 1 000 000 | 17.5 s (57 196 records/s) | 274 MB | — |

Every load wrote all records, spot checks found them, a second call reported `Skipped`, and the source was enumerated
once. Managed allocations on .NET 10: about 7.4 KB per record (short-lived).

**Micro-benchmarks** (`2026-12-15-wsl2-micro-final/results/`): within 7 % of the first set, identical allocations.

### 2026-12-15, first set, before the final campaign, WSL2 (`benchmarks/results/2026-12-15-wsl2-e2e/`, `benchmarks/results/2026-12-15-wsl2-micro/`)

The same harness limit applies to this set: reported failures of library calls are not counted (see above).

Environment: client .NET 10.0.12 on Windows 11 (i7-13620H, 8 cores / 16 threads); Redis 8.12.2 standalone in WSL2
(Ubuntu 26.04.1) on the same machine, reached through WSL2 localhost forwarding (not a real network); no persistence.
StackExchange.Redis 2.13.23. Each row is one run: 30 s measured after a 5 s warm-up, open-loop arrivals, latency
measured from the intended start. Read the `NOTES.md` file of the result set before using these numbers.

Scenarios: B0 raw StackExchange.Redis `GET` / `SET PX` with the same JSON serialization; B1 library `GetAsync` /
`SetAsync`, no tags; B1-GetOrCreate library `GetOrCreateAsync`; B2 three tags per entry, Strict; B3 three tags,
Bounded; B4 three tags, Bounded, L1 enabled. Defaults otherwise (scope invalidation and reclaim on).

| Scenario | Records | Payload | Keys | Read % | Target ops/s | p50 µs | p95 µs | p99 µs | p99.9 µs | Max µs | Redis cmds/op¹ | Redis CPU %² | Redis bytes/record |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| B0 | 100 000 | 256 B | Zipf 0.99 | 95 | 5 000 | 146 | 214 | 314 | 783 | 7 015 | 1 | 11.2 | 406 |
| B1 | 100 000 | 256 B | Zipf 0.99 | 95 | 5 000 | 164 | 344 | 422 | 1 150 | 14 087 | 4.25 | 17.0 | 564 |
| B1-GetOrCreate | 100 000 | 256 B | Zipf 0.99 | 95 | 5 000 | 164 | 346 | 428 | 1 316 | 11 199 | 4.25 | 17.6 | 564 |
| B2 | 100 000 | 256 B | Zipf 0.99 | 95 | 5 000 | 334 | 439 | 758 | 9 599 | 16 431 | 8 | 30.2 | 1 165 |
| B3 | 100 000 | 256 B | Zipf 0.99 | 95 | 5 000 | 171 | 348 | 432 | 777 | 4 719 | 3.88 | 18.8 | 1 165 |
| B4 | 100 000 | 256 B | Zipf 0.99 | 95 | 5 000 | 18 | 345 | 440 | 2 361 | 20 431 | 2.02 | 10.6 | 1 166 |
| B0 | 1 000 000 | 256 B | uniform | 95 | 5 000 | 135 | 187 | 270 | 569 | 1 175 | 1 | 11.5 | 396 |
| B1 | 1 000 000 | 256 B | uniform | 95 | 5 000 | 162 | 339 | 426 | 4 859 | 13 807 | 4.25 | 17.1 | 557 |
| B0 | 100 000 | 4 KiB | Zipf 0.99 | 95 | 5 000 | 151 | 208 | 427 | 664 | 2 791 | 1 | 11.7 | 5 206 |
| B1 | 100 000 | 4 KiB | Zipf 0.99 | 95 | 5 000 | 178 | 371 | 511 | 846 | 6 239 | 4.25 | 17.4 | 436³ |
| B0 | 100 000 | 256 B | Zipf 0.99 | 50 | 5 000 | 142 | 198 | 617 | 5 631 | 13 183 | 1 | 11.1 | 406 |
| B1 | 100 000 | 256 B | Zipf 0.99 | 50 | 5 000 | 314 | 427 | 630 | 7 427 | 24 127 | 6.49 | 26.5 | 564 |
| B2 | 100 000 | 256 B | Zipf 0.99 | 50 | 5 000 | 420 | 652 | 4 307 | 13 815 | 18 351 | 16.97 | 40.6 | 1 165 |
| B0 | 100 000 | 256 B | Zipf 0.99 | 95 | 20 000 | 235 | 2 030 | 5 323 | 6 487 | 8 807 | 1 | 43.3 | 406 |
| B1 | 100 000 | 256 B | Zipf 0.99 | 95 | 20 000 | 278 | 1 501 | 3 215 | 4 191 | 7 647 | 4.25 | 62.0 | 564 |
| B0 | 100 000 | 256 B | Zipf 0.99 | 95 | 50 000 | 459 | 4 407 | 5 843 | 12 319 | 18 127 | 1 | 59.0 | 406 |
| B1 | 100 000 | 256 B | Zipf 0.99 | 95 | 50 000 | 637 | 3 447 | 5 967 | 11 215 | 20 927 | 4.25 | 75.9 | 564 |

All runs: 0 failed and 0 dropped operations; achieved rate equal to the target rate (B2 50/50: 4 997.7 ops/s).

¹ Includes commands executed inside Lua scripts; not network round trips.
² `used_cpu_sys + used_cpu_user` of the Redis process over the measured period, as a percentage of one core.
³ Lower than B0 because the library compresses payloads at or above 4 KiB (`CompressionThresholdBytes`). The test payload is a repeated character, which compresses far better than real data; do not read this as a typical saving.

Micro-benchmarks (BenchmarkDotNet 0.15.8, default job, .NET 10.0.12): see
`benchmarks/results/2026-12-15-wsl2-micro/results/*-report-github.md` for means, errors and allocations of key
building, payload encoding and decoding (256 B, 4 KiB, 64 KiB), envelope encoding and decoding, and SingleFlight.

Not run yet: B5 (exact LRU), B6/B7 (semantic), B8 (invalidation and reclaimer under load), R1 (HybridCache and
FusionCache baselines), Zipf s = 1.2, expiry bursts, 10k/200k/500k record counts, 64 KiB end-to-end payloads.

## Method (ARCHITECTURE.md §15)

- **Micro-benchmarks** (BenchmarkDotNet, no Redis): envelope encoding and decoding, key building, payload
  serialization and compression.
- **End-to-end load tests**: open-loop load against real Redis at 200 000 and 1 000 000 cached records. They compare
  this library with direct StackExchange.Redis usage and with other caching libraries as baselines, and record latency
  percentiles, throughput, round trips per operation and memory per entry.

Each published result is the tool's raw output.

## Write notifications off vs on (2026-12-17)

`Events.EnableWriteNotifications`, same build, 3 alternating rounds, Redis 8.12.2 on WSL2 through the localhost relay
(absolute latencies are not comparable with the sections above). Details:
`benchmarks/results/2026-12-17-write-notifications-ab/NOTES.md`.

- **Off (default).** The measured Redis command counts per operation matched the release-audit build.
- **On.** In the 50% write workloads, Redis commands per **operation** increased by 1.00 without L1
  (B1 and B2) and 0.50 with L1 (B4). With 5% writes the increase was 0.10 (B1). These figures include
  commands inside Lua. In these overwrite workloads the script checks the previous value with `PTTL`,
  and `PUBLISH` carries the notification. L1 already publishes an eviction message and reuses it.
- The median of the three p50 values for **all operations** rose by about 11% (B1, 50% writes),
  13% (B1, 5% writes) and 8% (B2, 50% writes). B4 with L1 moved from 248 to 250 µs.
  Each histogram combines reads and writes. All 24 runs reported zero failures and zero drops.
