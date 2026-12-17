-- group_capture: returns the current token of a group context and its remaining lifetime, creating it if missing.
-- KEYS[1] group version key
-- ARGV[1] fresh incarnation, used only when the key is missing
-- ARGV[2] lifetime in milliseconds of a group context created by this call
-- ARGV[3] MaxEntryLifetime in milliseconds
-- ARGV[4] lifetime in milliseconds of a renewing group context (MaxEntryLifetime + 1 h)
-- Returns {token, pttl}.
-- A group context created with a fixed lifetime (at most MaxEntryLifetime) is never extended: when it expires, every
-- entry that captured it becomes invalid at once, and entries are never stored longer than it lives. A renewing group
-- context (created with a lifetime beyond MaxEntryLifetime) is extended on every capture, like a tag (§9.5a).
local value = redis.call('GET', KEYS[1])
if not value then
  value = format_token(ARGV[1], 1)
  redis.call('SET', KEYS[1], value, 'PX', ARGV[2])
  return {current_token_of(value), tonumber(ARGV[2])}
end
local pttl = redis.call('PTTL', KEYS[1])
if pttl > tonumber(ARGV[3]) then
  redis.call('PEXPIRE', KEYS[1], ARGV[4], 'GT')
  pttl = redis.call('PTTL', KEYS[1])
end
return {current_token_of(value), pttl}
