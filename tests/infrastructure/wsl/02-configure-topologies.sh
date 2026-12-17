#!/usr/bin/env bash
# Creates and starts every Redis test topology inside WSL. Safe to re-run: it stops existing instances first.
# Layout: /var/lib/ishanova-test/<instance>/{redis.conf,data}. Nothing is persisted (tests start from empty servers).
set -euo pipefail
ROOT=/var/lib/ishanova-test
MODULES=/usr/lib/redis/modules
TOXIPROXY_VERSION=v2.13.0
# shellcheck source=lib-processes.sh
source "$(dirname "$0")/lib-processes.sh"

# Stops only the instances this script started (PID files under $ROOT, identity checked); see lib-processes.sh.
stop_all() {
  stop_owned "$ROOT"
}

write_base_conf() { # name port extra...
  local name=$1 port=$2; shift 2
  mkdir -p "$ROOT/$name"
  cat > "$ROOT/$name/redis.conf" <<CONF
port $port
bind 127.0.0.1 -::1
protected-mode yes
daemonize yes
dir $ROOT/$name
pidfile $ROOT/$name/redis.pid
logfile $ROOT/$name/redis.log
save ""
appendonly no
CONF
  for line in "$@"; do echo "$line" >> "$ROOT/$name/redis.conf"; done
}

with_modules() {
  printf 'loadmodule %s\n' "$MODULES/redisbloom.so" "$MODULES/redisearch.so" "$MODULES/rejson.so" "$MODULES/redistimeseries.so"
}

wait_ping() { # port
  for _ in $(seq 1 50); do redis-cli -p "$1" ping >/dev/null 2>&1 && return 0; sleep 0.2; done
  echo "port $1 did not answer" >&2; return 1
}

stop_all
rm -rf "$ROOT"; mkdir -p "$ROOT"

echo "== standalone (6379, modules: search/json/bloom/timeseries)"
write_base_conf standalone 6379
with_modules >> "$ROOT/standalone/redis.conf"
redis-server "$ROOT/standalone/redis.conf"; wait_ping 6379

echo "== dedicated second standalone (6390)"
write_base_conf standalone2 6390
redis-server "$ROOT/standalone2/redis.conf"; wait_ping 6390

echo "== sentinel topology: primary 6400, replica 6401, sentinels 26400-26402, master 'ishanova'"
write_base_conf sentinel-primary 6400
write_base_conf sentinel-replica 6401 "replicaof 127.0.0.1 6400"
redis-server "$ROOT/sentinel-primary/redis.conf"; wait_ping 6400
redis-server "$ROOT/sentinel-replica/redis.conf"; wait_ping 6401
for port in 26400 26401 26402; do
  mkdir -p "$ROOT/sentinel-$port"
  cat > "$ROOT/sentinel-$port/sentinel.conf" <<CONF
port $port
bind 127.0.0.1 -::1
daemonize yes
dir $ROOT/sentinel-$port
pidfile $ROOT/sentinel-$port/sentinel.pid
logfile $ROOT/sentinel-$port/sentinel.log
sentinel monitor ishanova 127.0.0.1 6400 2
sentinel down-after-milliseconds ishanova 2000
sentinel failover-timeout ishanova 10000
sentinel parallel-syncs ishanova 1
CONF
  redis-server "$ROOT/sentinel-$port/sentinel.conf" --sentinel; wait_ping "$port"
done

echo "== cluster: 7000-7005 (3 primaries + 3 replicas)"
for port in 7000 7001 7002 7003 7004 7005; do
  write_base_conf "cluster-$port" "$port" "cluster-enabled yes" "cluster-config-file nodes.conf" \
    "cluster-node-timeout 5000" "cluster-announce-ip 127.0.0.1" \
    "cluster-bus-port-protected-mode no" # bus binds 127.0.0.1 inside WSL only; no remote host can reach it
  redis-server "$ROOT/cluster-$port/redis.conf"; wait_ping "$port"
done
redis-cli --cluster create 127.0.0.1:7000 127.0.0.1:7001 127.0.0.1:7002 127.0.0.1:7003 127.0.0.1:7004 127.0.0.1:7005 \
  --cluster-replicas 1 --cluster-yes
for _ in $(seq 1 50); do
  redis-cli -p 7000 cluster info | grep -q 'cluster_state:ok' && break; sleep 0.5
done
redis-cli -p 7000 cluster info | grep -E 'cluster_state|cluster_known_nodes|cluster_size'

echo "== toxiproxy $TOXIPROXY_VERSION (API 8474)"
if [ ! -x /usr/local/bin/toxiproxy-server ]; then
  curl -fsSL -o /usr/local/bin/toxiproxy-server \
    "https://github.com/Shopify/toxiproxy/releases/download/$TOXIPROXY_VERSION/toxiproxy-server-linux-amd64"
  chmod +x /usr/local/bin/toxiproxy-server
fi
mkdir -p "$ROOT/toxiproxy"
(cd "$ROOT/toxiproxy" && nohup /usr/local/bin/toxiproxy-server -host 127.0.0.1 -port 8474 > toxiproxy.log 2>&1 & echo $! > toxiproxy.pid)
for _ in $(seq 1 50); do curl -fs http://127.0.0.1:8474/version >/dev/null && break; sleep 0.2; done
echo "toxiproxy $(curl -fs http://127.0.0.1:8474/version)"

echo "== summary"
for port in 6379 6390 6400 6401 7000 7001 7002 7003 7004 7005; do
  printf '%s role=%s version=%s\n' "$port" "$(redis-cli -p $port role | head -1)" \
    "$(redis-cli -p $port info server | grep redis_version | tr -d '\r')"
done
redis-cli -p 26400 sentinel get-master-addr-by-name ishanova
redis-cli -p 6379 module list | grep -E '^name$' -A1 | grep -v -E '^(name|--)$' | tr '\n' ' '; echo
