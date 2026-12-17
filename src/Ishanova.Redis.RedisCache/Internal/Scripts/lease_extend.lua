-- lease_extend: renews a distributed lease only if this caller still owns it (initialization lease).
-- KEYS[1] lease key
-- ARGV[1] owner token
-- ARGV[2] new TTL in milliseconds
-- Returns 1 when renewed, 0 when the lease expired or belongs to another owner.
if redis.call('GET', KEYS[1]) == ARGV[1] then
  return redis.call('PEXPIRE', KEYS[1], ARGV[2])
end
return 0
