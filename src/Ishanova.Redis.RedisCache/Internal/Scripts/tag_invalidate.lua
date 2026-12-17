-- tag_invalidate: advances a tag or epoch key to a token that differs from every earlier one (§9.5).
-- KEYS[1] tag or epoch key
-- ARGV[1] fresh incarnation, used only when the key is missing or unreadable
-- ARGV[2] minimum TTL in milliseconds
-- ARGV[3] mode: 'h' hard (entries captured earlier become invalid) or 's' soft (entries captured with the token
--         being replaced stay servable as stale until refreshed, or until the next invalidation)
-- ARGV[4] 'k' to keep an existing key's remaining lifetime (fixed-lifetime group contexts), or ''
-- Returns the new current token.
-- Invariant: G-T1/G-T2. Tokens never return to an earlier value, even after the key was lost.
local previous = current_token_of(redis.call('GET', KEYS[1]) or nil)
local incarnation, counter = parse_token(previous)
if not incarnation then
  incarnation, counter = ARGV[1], 0
  previous = nil
end
local token = format_token(incarnation, counter + 1)
local value = token
if ARGV[3] == 's' and previous then
  value = token .. '~' .. previous
end
local remaining = redis.call('PTTL', KEYS[1])
if ARGV[4] == 'k' and remaining > 0 then
  redis.call('SET', KEYS[1], value, 'KEEPTTL')
  return token
end
local ttl = math.max(remaining, tonumber(ARGV[2]))
redis.call('SET', KEYS[1], value, 'PX', ttl)
return token
