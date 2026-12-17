-- lru_remove: unlinks an entry from its exact-LRU partition (§9.10).
-- KEYS[1] partition hash
-- ARGV[1] entry key
-- Returns 1 when removed, 0 when the entry was not tracked.
local partition = KEYS[1]
local node = ARGV[1]
if redis.call('HEXISTS', partition, 'n:' .. node) == 0 then
  return 0
end

local function field(name)
  local value = redis.call('HGET', partition, name)
  if not value then
    return ''
  end
  return value
end

local previous = field('p:' .. node)
local following = field('n:' .. node)
if previous ~= '' then
  redis.call('HSET', partition, 'n:' .. previous, following)
else
  redis.call('HSET', partition, 'h', following)
end
if following ~= '' then
  redis.call('HSET', partition, 'p:' .. following, previous)
else
  redis.call('HSET', partition, 't', previous)
end
redis.call('HDEL', partition, 'p:' .. node, 'n:' .. node)
redis.call('HINCRBY', partition, 'c', -1)
return 1
