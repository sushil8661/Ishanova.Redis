#!/usr/bin/env bash
# Records the WSL2/Ubuntu environment used for the test and benchmark runs.
set -u
echo "== date";        date -u +%Y-%m-%dT%H:%M:%SZ
echo "== os-release";  grep -E '^(PRETTY_NAME|VERSION_CODENAME)=' /etc/os-release
echo "== kernel";      uname -a
echo "== cpu";         lscpu | grep -E 'Model name|^CPU\(s\)|Thread|Core'
echo "== memory";      free -m
echo "== disk";        df -h / | tail -1
echo "== network";     ip -4 addr show eth0 | grep inet
echo "== systemd";     ps -p 1 -o comm=
echo "== redis repo codenames"
for codename in resolute noble jammy; do
  printf '%s ' "$codename"; curl -s -o /dev/null -w '%{http_code}\n' "https://packages.redis.io/deb/dists/$codename/Release"
done
echo "== existing redis"; command -v redis-server || echo "none"
