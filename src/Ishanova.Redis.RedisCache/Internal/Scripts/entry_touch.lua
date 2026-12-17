-- entry_touch: extends a sliding entry, never beyond its maximum lifetime (§9.1 step 6).
-- KEYS[1] entry key
-- ARGV[1] expected token (a replaced version is never touched)
-- ARGV[2] physical TTL in milliseconds: the sliding window plus the retention, capped by a fixed group lifetime
-- ARGV[3] created-at in milliseconds (Redis server time, from the control block)
-- ARGV[4] maximum lifetime plus retention, in milliseconds
-- ARGV[5] new 16-digit hex retention field, or empty to keep it (lowered when a group cap leaves less room, so the
--         logical lifetime readers compute, PTTL - retention, stays the sliding window)
-- ARGV[6] byte offset of the retention field (EnvelopeLayout.RetentionOffset)
-- Returns 1 when the TTL was set, 0 otherwise.
local current_state = read_entry_state(KEYS[1])
if current_state ~= ARGV[1] then
  return 0
end
local remaining_lifetime = tonumber(ARGV[3]) + tonumber(ARGV[4]) - server_time_ms()
local new_ttl = math.min(tonumber(ARGV[2]), remaining_lifetime)
if new_ttl <= 0 then
  return 0
end
if ARGV[5] ~= '' then
  redis.call('SETRANGE', KEYS[1], ARGV[6], ARGV[5])
end
redis.call('PEXPIRE', KEYS[1], new_ttl)
return 1
