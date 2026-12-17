#!/usr/bin/env bash
# Regression test for P3-05: the infrastructure scripts select only processes the project started.
# Builds a fake /proc tree and a fake project root, then checks owned_pids. Never signals a real process.
# Usage: bash tests/infrastructure/wsl/test-lib-processes.sh   (exit code 0 = passed)
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
export PROC_ROOT=$work/proc
# shellcheck source=lib-processes.sh
source "$here/lib-processes.sh"

root=$work/ishanova-test
fake_process() { # pid exe cwd
  mkdir -p "$PROC_ROOT/$1"
  ln -s "$2" "$PROC_ROOT/$1/exe"
  ln -s "$3" "$PROC_ROOT/$1/cwd"
}

mkdir -p "$root/standalone" "$root/sentinel-26400" "$root/toxiproxy" "$root/stale" "$root/reused" "$root/moved" "$work/other"

# Ours: a Redis server, a Sentinel (same binary) and Toxiproxy, each running in its own instance directory.
echo 101 > "$root/standalone/redis.pid";       fake_process 101 /usr/bin/redis-server "$root/standalone"
echo 102 > "$root/sentinel-26400/sentinel.pid"; fake_process 102 /usr/bin/redis-server "$root/sentinel-26400"
echo 103 > "$root/toxiproxy/toxiproxy.pid";    fake_process 103 /usr/local/bin/toxiproxy-server "$root/toxiproxy"
# Not ours: unrelated Sentinel and Toxiproxy on the host, without a PID file in our root.
fake_process 201 /usr/bin/redis-server /etc/redis
fake_process 202 /usr/local/bin/toxiproxy-server "$work/other"
# Stale PID file: the process is gone.
echo 301 > "$root/stale/redis.pid"
# Reused PID: our PID file now names an unrelated program.
echo 302 > "$root/reused/redis.pid";  fake_process 302 /usr/bin/postgres "$root/reused"
# Same name, but it runs elsewhere: not the instance that wrote the PID file.
echo 303 > "$root/moved/redis.pid";   fake_process 303 /usr/bin/redis-server /var/lib/redis
# A PID file with garbage.
mkdir -p "$root/garbage"; echo "not-a-pid" > "$root/garbage/redis.pid"

actual=$(owned_pids "$root" | awk '{print $1}' | sort | tr '\n' ' ')
expected="101 102 103 "
if [ "$actual" != "$expected" ]; then
  echo "FAILED: selected '$actual', expected '$expected'" >&2
  exit 1
fi

# A missing root selects nothing.
[ -z "$(owned_pids "$work/missing")" ] || { echo "FAILED: missing root selected processes" >&2; exit 1; }
echo "passed: only the project's own processes are selected ($actual)"
