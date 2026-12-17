#!/usr/bin/env bash
# Runs the end-to-end benchmark matrix (ARCHITECTURE.md §15) against a DEDICATED server (it is flushed between runs).
# Usage: benchmarks/run-load-matrix.sh <redis-connection> <output-dir>
set -u
REDIS=${1:?redis connection}
OUT=${2:?output directory}
DLL=benchmarks/Ishanova.Redis.RedisCache.LoadTests/bin/Release/net10.0/Ishanova.Redis.RedisCache.LoadTests.dll
mkdir -p "$OUT"
run() { # scenario records payload distribution read% rate
  echo "=== $(date -u +%H:%M:%S) $*" | tee -a "$OUT/console.log"
  dotnet "$DLL" --scenario "$1" --records "$2" --payload "$3" --distribution "$4" --read-percent "$5" --rate "$6" \
    --seconds 30 --warmup 5 --redis "$REDIS" --out "$OUT" >> "$OUT/console.log" 2>&1 || echo "FAILED $*" | tee -a "$OUT/console.log"
}
# A: every scenario, 100k records, 256 B, Zipf 0.99, 95/5, 5 000 ops/s
for s in B0 B1 B1-GetOrCreate B2 B3 B4; do run "$s" 100000 256 zipf 95 5000; done
# B: 1M records, uniform
for s in B0 B1; do run "$s" 1000000 256 uniform 95 5000; done
# C: 4 KiB payloads
for s in B0 B1; do run "$s" 100000 4096 zipf 95 5000; done
# D: write-heavy 50/50
for s in B0 B1 B2; do run "$s" 100000 256 zipf 50 5000; done
# E: higher arrival rates, to find where latency degrades
for rate in 20000 50000; do for s in B0 B1; do run "$s" 100000 256 zipf 95 "$rate"; done; done
echo "=== done $(date -u +%H:%M:%S)" | tee -a "$OUT/console.log"
