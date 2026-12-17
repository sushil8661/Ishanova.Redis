#!/usr/bin/env bash
# Process ownership for the test infrastructure. Only processes this project started are ever stopped: a process is
# selected only through a PID file under the project's root, and only when the running process with that PID still
# has the expected executable and its working directory inside that root. Nothing is selected by name or command line,
# so unrelated Redis, Sentinel or Toxiproxy processes on the host are never touched. Stale PID files are ignored.
#
# PROC_ROOT can point at a fake /proc tree (tests/infrastructure/wsl/test-lib-processes.sh).

PROC_ROOT=${PROC_ROOT:-/proc}

# owned_pids ROOT: prints "<pid> <pidfile>" for every PID file under ROOT whose process is confirmed as ours.
owned_pids() {
  local root=$1 pidfile pid exe cwd name
  [ -d "$root" ] || return 0
  for pidfile in "$root"/*/*.pid; do
    [ -f "$pidfile" ] || continue
    pid=$(tr -dc '0-9' < "$pidfile")
    [ -n "$pid" ] || continue
    [ -d "$PROC_ROOT/$pid" ] || continue
    exe=$(readlink "$PROC_ROOT/$pid/exe" 2>/dev/null) || continue
    cwd=$(readlink "$PROC_ROOT/$pid/cwd" 2>/dev/null) || continue
    name=${exe##*/}
    case "$name" in
      redis-server | redis-sentinel | redis-check-rdb | toxiproxy-server | redis-cli) ;;
      *) continue ;;
    esac
    # The process must run in the directory that holds its PID file (every instance is started there).
    [ "$cwd" = "$(dirname "$pidfile")" ] || continue
    echo "$pid $pidfile"
  done
}

# stop_owned ROOT: stops every confirmed process under ROOT and removes the PID files.
stop_owned() {
  local root=$1 pid pidfile
  owned_pids "$root" | while read -r pid pidfile; do
    kill "$pid" 2>/dev/null || true
    for _ in $(seq 1 50); do kill -0 "$pid" 2>/dev/null || break; sleep 0.1; done
    rm -f "$pidfile"
  done
}
