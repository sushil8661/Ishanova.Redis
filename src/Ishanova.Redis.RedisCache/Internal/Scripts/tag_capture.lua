-- tag_capture: returns the current token of a tag or epoch key, creating it if missing (§9.2 step 2).
-- KEYS[1] tag or epoch key
-- ARGV[1] fresh incarnation, used only when the key is missing
-- ARGV[2] TTL in milliseconds (MaxEntryLifetime + 1 h); only ever extended
-- Returns the current token (without a soft-previous suffix).
-- Invariant: the key exists when an entry captures it, so a later absence means loss and invalidates (§9.6).
local value = redis.call('GET', KEYS[1])
if not value then
  value = format_token(ARGV[1], 1)
  redis.call('SET', KEYS[1], value, 'PX', ARGV[2])
else
  redis.call('PEXPIRE', KEYS[1], ARGV[2], 'GT')
end
return current_token_of(value)
