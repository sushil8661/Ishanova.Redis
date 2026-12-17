#!/usr/bin/env bash
# Z-10 command audit (ARCHITECTURE.md §16.6): captures MONITOR on the standalone server during a full test run and
# checks that no forbidden command was sent and that every key touched lies in the cache namespace ("isc:").
# Usage: 10-command-audit.sh start | analyse
set -u
ROOT=/var/lib/ishanova-test
CAPTURE=$ROOT/monitor.log
# shellcheck source=lib-processes.sh
source "$(dirname "$0")/lib-processes.sh"

# Stops only the MONITOR client this script started (its PID file), never another redis-cli on the host.
stop_monitor() {
  stop_owned "$ROOT/monitor-owner" 2>/dev/null || true
}

start() {
  stop_monitor
  mkdir -p "$ROOT/monitor-owner/monitor"
  (cd "$ROOT/monitor-owner/monitor" && nohup redis-cli -p 6379 monitor > "$CAPTURE" 2>&1 & echo $! > redis-cli.pid)
  sleep 1
  echo "monitor started"
}

# Prints "<COMMAND> <key>" for every key argument of a key-touching command. EVAL/EVALSHA list their keys explicitly.
keys_of_commands() {
  perl -ne '
    my @t = /"((?:[^"\\]|\\.)*)"/g;
    next unless @t;
    my $c = uc $t[0];
    my @keys;
    if ($c eq "EVALSHA" || $c eq "EVAL") {
      my $n = $t[2];
      @keys = @t[3 .. 2 + $n] if $n =~ /^\d+$/ && $n > 0;
    } elsif ($c =~ /^(SET|GET|DEL|UNLINK|HSET|HGETALL|ZADD|ZRANGEBYSCORE|ZREM|XADD|XAUTOCLAIM|XREADGROUP|XACK|XPENDING|XGROUP|EXPIRE|PEXPIRE|EXPIREAT|PTTL|SETRANGE|GETRANGE|TYPE|EXISTS|PUBLISH|SUBSCRIBE)$/) {
      my $first = ($c eq "XGROUP") ? $t[2] : $t[1];
      @keys = ($first);
    }
    print "$c $_\n" for grep { defined } @keys;
  ' "$CAPTURE"
}

analyse() {
  stop_monitor
  sleep 1
  echo "== captured commands: $(wc -l < "$CAPTURE")"
  echo "== forbidden commands (FLUSHALL, FLUSHDB, KEYS, SWAPDB): count"
  grep -c -E -i '\] "(flushall|flushdb|keys|swapdb)"' "$CAPTURE"
  echo "== command mix (top 30)"
  sed -E 's/^[0-9.]+ \[[^]]*\] "([^"]+)".*/\1/' "$CAPTURE" | tr 'a-z' 'A-Z' | sort | uniq -c | sort -rn | head -30
  echo "== keys touched: total / inside isc: / outside isc:"
  keys_of_commands > "$CAPTURE.keys"
  wc -l < "$CAPTURE.keys"
  grep -c ' isc:' "$CAPTURE.keys"
  grep -v ' isc:' "$CAPTURE.keys" | wc -l
  echo "== keys outside isc: grouped by command and key prefix"
  grep -v ' isc:' "$CAPTURE.keys" | sed -E 's/^([A-Z]+) ([^:]*:?).*/\1 \2*/' | sort | uniq -c | sort -rn | head -20
}

case "${1:-}" in
  start) start ;;
  analyse) analyse ;;
  *) echo "usage: $0 start|analyse"; exit 2 ;;
esac
