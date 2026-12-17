-- entry_remove: replaces an entry with a tombstone that carries the next version token (§9.4).
-- KEYS[1] entry key
-- ARGV[1] fresh incarnation, used only when the key holds no readable token
-- ARGV[2] tombstone TTL in milliseconds (longer than any load window, §10.2)
-- Returns the tombstone's token, or '' when the key holds a value written by another client, which is left untouched.
-- Invariants: G-E4 (any load that observed an earlier state fails its version check while the tombstone lives);
-- I-17 (values written by other clients are never removed).
-- Tombstone layout (format '2', 85 bytes): 'IC2T', token, created-at, no source version, zero retention.
local entry = read_entry(KEYS[1])
if entry.state == 'foreign' then
  return ''
end
local new_incarnation, new_counter = next_token_parts(entry.incarnation, entry.counter, ARGV[1])
local tombstone = 'IC2T' .. new_incarnation .. format_counter(new_counter) .. format_counter(server_time_ms())
  .. '0' .. format_counter(0) .. format_counter(0)
redis.call('SET', KEYS[1], tombstone, 'PX', ARGV[2])
return format_token(new_incarnation, new_counter)
