-- Shared helpers. LuaScriptRegistry prepends this prelude to every script (after an optional
-- shebang line), so each script stays focused on one responsibility without duplicated helpers.
--
-- Version tokens are "<incarnation>:<counter>": 16 lowercase hex characters each (ARCHITECTURE.md §7.0).
-- Tokens are compared for equality only. A key that is lost and recreated gets a fresh incarnation
-- supplied by the client, so its tokens never repeat earlier ones.

local function format_counter(counter)
  return string.format('%016x', counter)
end

local function format_token(incarnation, counter)
  return incarnation .. ':' .. format_counter(counter)
end

local function parse_token(token)
  if not token or #token ~= 33 or not string.match(token, '^%x+:%x+$') or string.sub(token, 17, 17) ~= ':' then
    return nil, nil
  end
  local counter = tonumber(string.sub(token, 18, 33), 16)
  if not counter then
    return nil, nil
  end
  return string.sub(token, 1, 16), counter
end

local function server_time_ms()
  local time = redis.call('TIME')
  return tonumber(time[1]) * 1000 + math.floor(tonumber(time[2]) / 1000)
end

-- Reads an entry key's control block (§7.1). The first 36 bytes are the same in every format revision, so tokens of
-- entries written by an older library version are still recognised and can be replaced.
-- Returns a table:
--   state          'absent', 'foreign' (not written by this library: never overwritten or removed), 'invalid'
--                  (written by this library but unreadable: replaceable) or the entry's token
--   incarnation, counter   the parsed token, or nil
--   kind           'V' value, 'N' not found, 'T' tombstone, or nil
--   source_version the 16-hex-digit order-preserving source version, or nil when the entry has none
--   retention_ms   how long the entry is kept after its logical expiry (format '2'; 0 for older formats)
local function read_entry(key)
  local key_type = redis.call('TYPE', key)['ok']
  if key_type == 'none' then
    return { state = 'absent' }
  end
  if key_type ~= 'string' then
    return { state = 'foreign' }
  end
  local block = redis.call('GETRANGE', key, 0, 84)
  if #block < 2 or string.sub(block, 1, 2) ~= 'IC' then
    return { state = 'foreign' }
  end
  if #block < 36 then
    return { state = 'invalid' }
  end
  local incarnation = string.sub(block, 5, 20)
  local counter = tonumber(string.sub(block, 21, 36), 16)
  if not counter or not string.match(incarnation, '^%x+$') then
    return { state = 'invalid' }
  end
  local entry = {
    state = format_token(incarnation, counter),
    incarnation = incarnation,
    counter = counter,
    kind = string.sub(block, 4, 4),
    retention_ms = 0,
  }
  if string.sub(block, 3, 3) == '2' and #block == 85 then
    if string.sub(block, 53, 53) == '1' then
      entry.source_version = string.sub(block, 54, 69)
    end
    entry.retention_ms = tonumber(string.sub(block, 70, 85), 16) or 0
  end
  return entry
end

-- Whether an entry is logically live: a value or not-found entry that has not reached its logical expiry (an entry
-- is kept for retention_ms after it, only for fail-safe and to block older loads from writing, §10.2).
local function is_live(key, entry)
  if entry.kind ~= 'V' and entry.kind ~= 'N' then
    return false
  end
  return redis.call('PTTL', key) > entry.retention_ms
end

-- Compatibility wrapper for scripts that only need the state and the parsed token.
local function read_entry_state(key)
  local entry = read_entry(key)
  return entry.state, entry.incarnation, entry.counter
end

-- The next token after an observed state: same incarnation and counter + 1, or a fresh incarnation
-- (from the client) starting at 1 when there is no readable previous token.
local function next_token_parts(incarnation, counter, fresh_incarnation)
  if incarnation then
    return incarnation, counter + 1
  end
  return fresh_incarnation, 1
end

-- The version token of a semantic document, or nil when the key is not one of this library's documents (absent, not a
-- hash, or a hash without a readable 'ver'). Never raises on foreign data types.
local function semantic_version(doc_key)
  if redis.call('TYPE', doc_key)['ok'] ~= 'hash' then
    return nil
  end
  local version = redis.call('HGET', doc_key, 'ver')
  if version and parse_token(version) then
    return version
  end
  return nil
end

-- Reads the state of a semantic document (hash field 'ver') or, failing that, its tombstone / version fence.
-- States: a token; 'absent'; 'invalid' (a hash with the library's fields but an unreadable version: a corrupted document
-- of ours, replaceable, like a corrupted entry); 'foreign' (data written by another client at the document or tombstone
-- key: never overwritten or removed, G-E8).
local function read_semantic_state(doc_key, tombstone_key)
  -- Check the second key even if the document is live. Every mutation replaces this fence.
  local tombstone_type = redis.call('TYPE', tombstone_key)['ok']
  local fence, fence_incarnation, fence_counter
  if tombstone_type ~= 'none' then
    if tombstone_type ~= 'string' then
      return 'foreign', nil, nil
    end
    fence = redis.call('GET', tombstone_key)
    fence_incarnation, fence_counter = parse_token(fence)
    if not fence_incarnation then
      return 'foreign', nil, nil
    end
  end
  local doc_type = redis.call('TYPE', doc_key)['ok']
  if doc_type ~= 'none' then
    if doc_type ~= 'hash' then
      return 'foreign', nil, nil
    end
    local version = redis.call('HGET', doc_key, 'ver')
    local incarnation, counter = parse_token(version or nil)
    if incarnation then
      return version, incarnation, counter
    end
    if redis.call('HEXISTS', doc_key, 'scope') == 1 and redis.call('HEXISTS', doc_key, 'content') == 1 then
      return 'invalid', nil, nil
    end
    return 'foreign', nil, nil
  end
  return fence or 'absent', fence_incarnation, fence_counter
end

-- The current token of a tag or epoch key value: '<token>' or '<token>~<softPreviousToken>' (soft invalidation).
local function current_token_of(value)
  if not value then
    return nil
  end
  return string.sub(value, 1, 33)
end
