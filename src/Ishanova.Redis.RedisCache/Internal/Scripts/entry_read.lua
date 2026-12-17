#!lua flags=no-writes
-- entry_read: returns an entry's value and remaining TTL in one atomic step (§9.1).
-- KEYS[1] entry key
-- Returns {value or nil, pttl}. pttl is -2 when the key does not exist.
-- Invariant: value and PTTL describe the same version, so freshness is never computed from a mix.
-- KEYS[2] optional shadow tombstone for a group-capped entry.
local value = redis.call('GET', KEYS[1])
if not value and KEYS[2] then
  local fence = read_entry(KEYS[2])
  if fence.kind == 'T' then
    return {redis.call('GET', KEYS[2]), redis.call('PTTL', KEYS[2])}
  end
end
if not value then
  return {false, -2}
end
return {value, redis.call('PTTL', KEYS[1])}
