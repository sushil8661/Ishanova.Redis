-- entry_expire: changes the remaining lifetime of one entry version (§9.16).
-- KEYS[1] entry key
-- ARGV[1] expected token (a replaced version is never changed)
-- ARGV[2] new TTL in milliseconds
-- ARGV[3] replacement bytes of the 8-byte original-TTL metadata field (empty for sliding entries, whose freshness does
--         not depend on it), so freshness restarts with the new lifetime
-- ARGV[4] created-at in milliseconds (Redis server time, from the control block); sliding entries only
-- ARGV[5] maximum lifetime in milliseconds; sliding entries only
-- ARGV[6] byte offset of the original-TTL field (EnvelopeLayout.OriginalTtlOffset)
-- ARGV[7] new 16-digit hex retention field, or empty to keep it (lowered when a group cap leaves less room, so the
--         logical lifetime readers compute, PTTL - retention, stays the requested one)
-- ARGV[8] byte offset of the retention field (EnvelopeLayout.RetentionOffset)
-- Returns 1 when the TTL was changed, 0 otherwise.
local current_state = read_entry_state(KEYS[1])
if current_state ~= ARGV[1] then
  return 0
end
local ttl = tonumber(ARGV[2])
if ARGV[3] == '' then
  -- A sliding entry never outlives its maximum lifetime.
  ttl = math.min(ttl, tonumber(ARGV[4]) + tonumber(ARGV[5]) - server_time_ms())
  if ttl <= 0 then
    return 0
  end
else
  redis.call('SETRANGE', KEYS[1], ARGV[6], ARGV[3])
end
if ARGV[7] ~= '' then
  redis.call('SETRANGE', KEYS[1], ARGV[8], ARGV[7])
end
redis.call('PEXPIRE', KEYS[1], ttl)
return 1
