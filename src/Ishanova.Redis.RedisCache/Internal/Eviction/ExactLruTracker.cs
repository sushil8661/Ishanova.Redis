using Ishanova.Redis.RedisCache.Internal.Keys;
using Ishanova.Redis.RedisCache.Internal.Scripts;
using StackExchange.Redis;

namespace Ishanova.Redis.RedisCache.Internal.Eviction;

/// <summary>
/// Optional exact LRU (§9.10): an O(1) doubly linked list per partition in a Redis hash. Ordering is exact within a
/// partition. Each read hit costs one extra script execution and replicated write, which is why it is opt-in (D7).
/// </summary>
internal sealed class ExactLruTracker
{
    private readonly CacheKeyBuilder _keys;
    private readonly int _partitionCapacity;
    private readonly long _partitionTtlMs;

    public ExactLruTracker(CacheKeyBuilder keys, int capacity, int partitions, TimeSpan maxEntryLifetime)
    {
        _keys = keys;
        _partitionCapacity = Math.Max(1, (capacity + partitions - 1) / partitions);
        _partitionTtlMs = (long)maxEntryLifetime.TotalMilliseconds;
    }

    /// <summary>Moves the entry to the head (inserting it if needed) and returns the entry keys evicted from the tail.</summary>
    public async Task<string[]> TouchAsync(IDatabaseAsync database, string entryKey)
    {
        var reply = await LuaScripts.EvaluateAsync(
            database,
            LuaScripts.LruTouch,
            new RedisKey[] { _keys.LruPartitionKey(entryKey) },
            new RedisValue[] { entryKey, _partitionCapacity, _partitionTtlMs }).ConfigureAwait(false);
        return (string[]?)reply ?? Array.Empty<string>();
    }

    public Task<RedisResult> RemoveAsync(IDatabaseAsync database, string entryKey) =>
        LuaScripts.EvaluateAsync(database, LuaScripts.LruRemove, new RedisKey[] { _keys.LruPartitionKey(entryKey) }, new RedisValue[] { entryKey });
}
