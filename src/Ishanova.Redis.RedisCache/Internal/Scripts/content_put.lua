-- content_put: stores deduplicated semantic response content, or extends its TTL if it exists (§9.12).
-- KEYS[1] content key (content-addressed, immutable)
-- ARGV[1] content bytes
-- ARGV[2] TTL in milliseconds
-- Returns 1 when created, 0 when extended.
-- Invariant: content outlives every document that references it, because TTLs only grow (PEXPIRE GT).
if redis.call('SET', KEYS[1], ARGV[1], 'NX', 'PX', ARGV[2]) then
  return 1
end
redis.call('PEXPIRE', KEYS[1], ARGV[2], 'GT')
return 0
