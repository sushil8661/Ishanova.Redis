#!/usr/bin/env bash
# Write notifications off vs on (Events.EnableWriteNotifications), same build, alternating order, 3 rounds.
# Runs against a DEDICATED server (the harness flushes it between runs).
# Usage: benchmarks/run-write-notification-ab.sh <redis-connection> <output-dir>
set -u
REDIS=${1:?redis connection}
OUT=${2:?output directory}
DLL=benchmarks/Ishanova.Redis.RedisCache.LoadTests/bin/Release/net10.0/Ishanova.Redis.RedisCache.LoadTests.dll
mkdir -p "$OUT"
run() { # mode round scenario read% rate
  local dir="$OUT/round$2-$1-$3-r$4-$5"
  echo "=== $(date -u +%H:%M:%S) round $2 notifications=$1 $3 r$4 $5 ops/s" | tee -a "$OUT/console.log"
  ISHANOVA_BENCH_WRITE_NOTIFICATIONS=$([ "$1" = on ] && echo 1 || echo 0) dotnet "$DLL" --scenario "$3" --records 100000 --payload 256 \
    --distribution zipf --read-percent "$4" --rate "$5" --seconds 30 --warmup 5 --redis "$REDIS" --out "$dir" >> "$OUT/console.log" 2>&1 \
    || echo "FAILED round $2 $1 $3 r$4 $5" | tee -a "$OUT/console.log"
}
for round in 1 2 3; do
  if [ $round = 2 ]; then order="on off"; else order="off on"; fi
  for scenario in "B1 50 10000" "B1 95 50000" "B2 50 5000" "B4 50 5000"; do
    set -- $scenario
    for mode in $order; do run $mode $round $1 $2 $3; done
  done
done
echo "=== done $(date -u +%H:%M:%S)" | tee -a "$OUT/console.log"
