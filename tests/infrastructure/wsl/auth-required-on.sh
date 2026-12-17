#!/usr/bin/env bash
# Run only against the dedicated standalone2 test instance, between the normal suites and X20.
# X20 intentionally supplies invalid credentials. Its endpoint variable needs no working password.
set -euo pipefail
port="${1:-6390}"
dir=/var/lib/ishanova-test/standalone2
state="$dir/.auth-test"
cli=(redis-cli -e -p "$port" --raw)
[[ $("${cli[@]}" CONFIG GET dir | tail -1) == "$dir" && $("${cli[@]}" ACL USERS) == default ]] ||
  { echo 'Expected the dedicated test instance with its original ACL.' >&2; exit 1; }
umask 077
password=$("${cli[@]}" ACL GENPASS)
[[ $password =~ ^[[:xdigit:]]{64}$ ]]
(set -o noclobber; printf '%s\n' "$password" > "$state")
# Pass the randomly generated password on stdin. This user needs only ACL administration and PING.
printf '>%s' "$password" | "${cli[@]}" -x ACL SETUSER isc-test-admin reset on '+acl|setuser' '+ping' >/dev/null
[[ $(REDISCLI_AUTH="$password" "${cli[@]}" --user isc-test-admin PING) == PONG ]]
"${cli[@]}" ACL SETUSER default off >/dev/null
echo "For X20 set ISHANOVA_TEST_REDIS_AUTH_REQUIRED=127.0.0.1:$port|unused|unused"
echo "Restore the server with auth-required-off.sh $port when finished."
