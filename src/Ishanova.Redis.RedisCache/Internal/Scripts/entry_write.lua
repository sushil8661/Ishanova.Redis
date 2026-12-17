-- entry_write: stores an entry envelope, subject to a write condition and an optional source version (§10.2).
-- KEYS[1] entry key
-- ARGV[1] mode: 'u' always (SetAsync), 'v' if the stored state is unchanged (load-then-write), 'n' if no live entry
--         exists, 'x' if a live entry exists
-- ARGV[2] expected state for mode 'v': 'absent', 'invalid' or a token
-- ARGV[3] fresh incarnation, used only when the key holds no readable token
-- ARGV[4] TTL in milliseconds
-- ARGV[5] envelope bytes with a zeroed token and created-at in the control block
-- ARGV[6] the new entry's source version (16 order-preserving hex digits), or '' when it has none
-- ARGV[7] '1' to report whether a live value was replaced (one extra PTTL; requested only when Added/Updated events
--         have subscribers), '' otherwise
-- Returns {1, newToken, previousState, replacedLive} when written (replacedLive is 1 when a live value was replaced), or {0, '', currentState, reason} when not written, where reason
-- is 'superseded', 'outdated' (the stored entry has a higher source version), 'condition' or 'foreign'.
-- Invariants: G-E3 (a load never overwrites a version it did not observe, unless its source version is higher);
-- G-E6 (a lower source version never replaces a higher one); I-17 (values written by other clients are never
-- replaced); tokens never repeat (§7.0). The payload is stored as sent and only the control block is patched.
-- KEYS[2] shadow fence, KEYS[3] initialization lease, ARGV[8] required owner, ARGV[9] fence duration.
-- Check and publish in this single script. A delayed former owner may never mark a successor's run.
if ARGV[8] ~= '' and redis.call('GET', KEYS[3]) ~= ARGV[8] then
  return {0, '', '', 'lease'}
end
local entry = read_entry(KEYS[1])
if entry.state == 'absent' and KEYS[2] then
  local fence = read_entry(KEYS[2])
  if fence.kind == 'T' then
    entry = fence
  end
end
local mode = ARGV[1]
local new_version = ARGV[6]
if entry.state == 'foreign' then
  return {0, '', entry.state, 'foreign'}
end

-- Source versions compare as strings: the encoding preserves numeric order. Tombstones carry no source version.
local stored_version = nil
if entry.kind ~= 'T' then
  stored_version = entry.source_version
end
if new_version ~= '' and stored_version and stored_version > new_version then
  return {0, '', entry.state, 'outdated'}
end

if mode == 'v' and entry.state ~= ARGV[2] then
  -- A load whose source data is provably newer than the stored entry replaces it even though it did not observe it.
  local newer = new_version ~= '' and stored_version and new_version > stored_version
  if not newer then
    return {0, '', entry.state, 'superseded'}
  end
elseif mode == 'n' and is_live(KEYS[1], entry) then
  return {0, '', entry.state, 'condition'}
elseif mode == 'x' and not is_live(KEYS[1], entry) then
  return {0, '', entry.state, 'condition'}
end

local replaced_live = 0
if ARGV[7] == '1' and entry.kind == 'V' and is_live(KEYS[1], entry) then
  replaced_live = 1
end
local new_incarnation, new_counter = next_token_parts(entry.incarnation, entry.counter, ARGV[3])
if tonumber(ARGV[9]) > 0 then
  local fence = read_entry(KEYS[2])
  if fence.state ~= 'absent' and fence.kind ~= 'T' then
    return {0, '', 'foreign', 'foreign'}
  end
  local shadow = 'IC2T' .. new_incarnation .. format_counter(new_counter) .. format_counter(server_time_ms())
    .. '0' .. format_counter(0) .. format_counter(0)
  redis.call('SET', KEYS[2], shadow, 'PX', ARGV[9])
end
redis.call('SET', KEYS[1], ARGV[5], 'PX', ARGV[4])
redis.call('SETRANGE', KEYS[1], 4, new_incarnation .. format_counter(new_counter) .. format_counter(server_time_ms()))
return {1, format_token(new_incarnation, new_counter), entry.state, replaced_live}
