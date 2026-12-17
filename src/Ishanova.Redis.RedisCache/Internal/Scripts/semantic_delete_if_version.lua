-- semantic_delete_if_version: replaces a semantic document with a tombstone only if it still holds the expected token.
-- KEYS[1] document key, KEYS[2] tombstone key (same slot)
-- ARGV[1] expected token
-- ARGV[2] tombstone TTL in milliseconds
-- Returns 1 when replaced, 0 otherwise (also for any key that is not one of this library's documents).
-- Invariants: lazy and active cleanup never delete a newer document version. The tombstone keeps the document's own
-- token, so a load that observed the (invalid) document can still write its result (defect 8: after a scope
-- invalidation the first reload was discarded because the lazy delete removed the state the load had observed).
if semantic_version(KEYS[1]) ~= ARGV[1] or read_semantic_state(KEYS[1], KEYS[2]) ~= ARGV[1] then
  return 0
end
redis.call('UNLINK', KEYS[1])
redis.call('SET', KEYS[2], ARGV[1], 'PX', ARGV[2])
return 1
