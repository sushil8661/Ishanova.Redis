-- lease_release: releases a distributed lease only if this caller still owns it (§10.6).
-- KEYS[1] lease key
-- ARGV[1] owner token
-- Returns 1 when released, 0 otherwise.
if redis.call('GET', KEYS[1]) == ARGV[1] then
  return redis.call('DEL', KEYS[1])
end
return 0
