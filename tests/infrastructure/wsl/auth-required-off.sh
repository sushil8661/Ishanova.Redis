#!/usr/bin/env bash
# Restore the dedicated test server and remove the single-use account and secret.
set -euo pipefail
port="${1:-6390}"
dir=/var/lib/ishanova-test/standalone2
state="$dir/.auth-test"
cli=(redis-cli -e -p "$port" --raw)
read -r password < "$state"
[[ $password =~ ^[[:xdigit:]]{64}$ ]]
REDISCLI_AUTH="$password" "${cli[@]}" --user isc-test-admin ACL SETUSER default on >/dev/null
[[ $("${cli[@]}" CONFIG GET dir | tail -1) == "$dir" ]]
"${cli[@]}" ACL DELUSER isc-test-admin >/dev/null
rm -f -- "$state"
echo "PING: $("${cli[@]}" PING)  users: $("${cli[@]}" ACL USERS | tr '\n' ' ')"
