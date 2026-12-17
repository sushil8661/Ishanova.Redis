-- lru_touch: moves an entry to the head of an exact-LRU partition, inserting it if absent (§9.10).
-- KEYS[1] partition hash. Fields: h (head), t (tail), c (count), p:<entry> (previous), n:<entry> (next).
-- ARGV[1] entry key
-- ARGV[2] partition capacity
-- ARGV[3] partition TTL in milliseconds
-- Returns the entry keys evicted from the tail (only when an insert exceeded the capacity).
-- Every step is O(1); evicting e entries is O(e).
local partition = KEYS[1]
local node = ARGV[1]
local capacity = tonumber(ARGV[2])

local function field(name)
  local value = redis.call('HGET', partition, name)
  if not value then
    return ''
  end
  return value
end

local function unlink(entry)
  local previous = field('p:' .. entry)
  local following = field('n:' .. entry)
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
  redis.call('HDEL', partition, 'p:' .. entry, 'n:' .. entry)
end

local function push_head(entry)
  local head = field('h')
  redis.call('HSET', partition, 'p:' .. entry, '', 'n:' .. entry, head)
  if head ~= '' then
    redis.call('HSET', partition, 'p:' .. head, entry)
  else
    redis.call('HSET', partition, 't', entry)
  end
  redis.call('HSET', partition, 'h', entry)
end

local evicted = {}
if redis.call('HEXISTS', partition, 'n:' .. node) == 1 then
  if field('h') ~= node then
    unlink(node)
    push_head(node)
  end
else
  push_head(node)
  local count = redis.call('HINCRBY', partition, 'c', 1)
  while count > capacity do
    local tail = field('t')
    if tail == '' or tail == node then
      break
    end
    unlink(tail)
    count = redis.call('HINCRBY', partition, 'c', -1)
    evicted[#evicted + 1] = tail
  end
end
redis.call('PEXPIRE', partition, ARGV[3])
return evicted
