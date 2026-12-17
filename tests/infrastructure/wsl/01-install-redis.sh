#!/usr/bin/env bash
# Installs official Redis Open Source 8 from packages.redis.io (temporary test environment).
set -euo pipefail
export DEBIAN_FRONTEND=noninteractive
apt-get update -q
apt-get install -y -q lsb-release curl gpg ca-certificates
curl -fsSL https://packages.redis.io/gpg | gpg --dearmor --yes -o /usr/share/keyrings/redis-archive-keyring.gpg
chmod 644 /usr/share/keyrings/redis-archive-keyring.gpg
echo "deb [signed-by=/usr/share/keyrings/redis-archive-keyring.gpg] https://packages.redis.io/deb $(lsb_release -cs) main" \
  > /etc/apt/sources.list.d/redis.list
apt-get update -q
echo "== available versions"; apt-cache policy redis | sed -n 1,6p || true
apt-get install -y -q redis
# The packaged default instance is not used; every test topology runs its own instances.
systemctl disable --now redis-server 2>/dev/null || true
echo "== installed"; redis-server --version; redis-cli --version
ls /usr/lib/redis/modules 2>/dev/null || ls /usr/lib/redis 2>/dev/null || true
