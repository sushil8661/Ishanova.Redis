-- entry_delete_if_version: replaces an entry with a tombstone only if it still holds the expected token.
-- KEYS[1] entry key
-- ARGV[1] expected token
-- ARGV[2] tombstone TTL in milliseconds (longer than any load window, §10.2)
-- Returns 1 when replaced, 0 otherwise.
-- Invariants: lazy and active cleanup never delete a newer version (I-16). The tombstone keeps the deleted entry's own
-- token, so a load that observed that (invalid) entry can still write its result, exactly as if the entry were still
-- stored, while readers see nothing. Deleting the key outright made such a load fail its version check (defect 8).
local entry = read_entry(KEYS[1])
if entry.state ~= ARGV[1] then
  return 0
end
if entry.kind == 'T' then
  return 1
end
local tombstone = 'IC2T' .. entry.incarnation .. format_counter(entry.counter) .. format_counter(server_time_ms())
  .. '0' .. format_counter(0) .. format_counter(0)
redis.call('SET', KEYS[1], tombstone, 'PX', ARGV[2])
return 1
