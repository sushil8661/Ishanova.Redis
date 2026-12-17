-- semantic_expire: sets a semantic document's TTL if it still holds the version that was read (SetTimeToLiveAsync).
-- KEYS[1] document key, KEYS[2] version-fence key (same slot)
-- ARGV[1] expected version token
-- ARGV[2] new TTL in milliseconds
-- ARGV[3] new version-fence TTL in milliseconds (the new TTL plus the consistency window)
-- Returns 1 when the TTL was set, 0 when the document is gone or was replaced.
-- The caller extends the shared content first, so a document never outlives its content. The fence moves with the
-- document, so it still protects the document's version for the consistency window after the new expiry.
if semantic_version(KEYS[1]) ~= ARGV[1] or read_semantic_state(KEYS[1], KEYS[2]) ~= ARGV[1] then
  return 0
end
redis.call('PEXPIRE', KEYS[1], ARGV[2])
redis.call('SET', KEYS[2], ARGV[1], 'PX', ARGV[3])
return 1
