-- semantic_remove: deletes a semantic document and leaves a tombstone with the next token (§9.12).
-- KEYS[1] document key, KEYS[2] tombstone key (same slot)
-- ARGV[1] fresh incarnation
-- ARGV[2] tombstone TTL in milliseconds
-- Returns the tombstone's token, or '' when the document or tombstone key holds data written by another client, which
-- is left untouched (G-E8).
local current_state, incarnation, counter = read_semantic_state(KEYS[1], KEYS[2])
if current_state == 'foreign' then
  return ''
end
local new_incarnation, new_counter = next_token_parts(incarnation, counter, ARGV[1])
local token = format_token(new_incarnation, new_counter)
redis.call('DEL', KEYS[1])
redis.call('SET', KEYS[2], token, 'PX', ARGV[2])
return token
