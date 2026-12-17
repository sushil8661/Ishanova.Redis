-- semantic_write: stores a semantic document if its observed state is unchanged (§9.12).
-- KEYS[1] document key, KEYS[2] tombstone / version-fence key (same slot)
-- ARGV[1] expected state ('absent', 'invalid' or a token)
-- ARGV[2] fresh incarnation
-- ARGV[3] TTL in milliseconds
-- ARGV[4] scope hash (hex), ARGV[5] content key, ARGV[6] metadata bytes
-- ARGV[7] vector bytes (empty when similarity search is not permitted or embedding failed; the document is then
--         exact-addressable only and, through the index FILTER, not indexed at all)
-- ARGV[8] group tag (indexed: similarity searches never leave their group)
-- ARGV[9] normalized prompt (empty when the cache hashes keys)
-- ARGV[10] version-fence TTL in milliseconds: the document's TTL plus the consistency window
-- ARGV[1] may also be '*': write unconditionally (SetAsync), still advancing the token past any tombstone.
-- Returns {1, newToken} when written, {0, currentState} when superseded or when the key holds foreign data.
-- Invariants: G-E3/G-E4 for semantic documents (a removed document cannot be resurrected by a late load); G-E8 (data
-- written by another client is never overwritten). The version fence keeps the document's token for its lifetime plus
-- the consistency window, so a load that observed an earlier state fails even after the document expired naturally.
local current_state, incarnation, counter = read_semantic_state(KEYS[1], KEYS[2])
if current_state == 'foreign' then
  return {0, current_state}
end
if ARGV[1] ~= '*' and current_state ~= ARGV[1] then
  return {0, current_state}
end
local new_incarnation, new_counter = next_token_parts(incarnation, counter, ARGV[2])
local token = format_token(new_incarnation, new_counter)
redis.call('DEL', KEYS[1])
redis.call('HSET', KEYS[1], 'scope', ARGV[4], 'grp', ARGV[8], 'content', ARGV[5], 'meta', ARGV[6], 'ver', token)
if ARGV[9] ~= '' then
  redis.call('HSET', KEYS[1], 'prompt', ARGV[9])
end
if ARGV[7] ~= '' then
  redis.call('HSET', KEYS[1], 'vec', ARGV[7])
end
redis.call('PEXPIRE', KEYS[1], ARGV[3])
redis.call('SET', KEYS[2], token, 'PX', ARGV[10])
return {1, token}
