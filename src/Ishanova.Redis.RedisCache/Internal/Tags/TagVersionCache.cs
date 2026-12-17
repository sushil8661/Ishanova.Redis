using Ishanova.Redis.RedisCache.Internal.Entries;
using Microsoft.Extensions.Caching.Memory;
using StackExchange.Redis;

namespace Ishanova.Redis.RedisCache.Internal.Tags;

/// <summary>
/// Bounded mode: an in-process cache of tag and epoch tokens, each trusted for at most <c>BoundedStaleness</c> (§9.6).
/// Invalidation events remove entries early. A pub/sub disconnect clears the cache, so validation is effectively Strict
/// until it repopulates.
/// </summary>
internal sealed class TagVersionCache : IDisposable
{
    /// <summary>Bounds memory: version keys are few (tags × tenants), and evicting one only costs a Redis read.</summary>
    private const long MaxEntries = 100_000;

    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = MaxEntries });
    private readonly TimeSpan _staleness;

    /// <summary>
    /// Advanced by every removal and clear. A read publishes its tokens only if no removal happened since it started, so a
    /// reply that left Redis before an invalidation cannot repopulate the cache after it (P2-13).
    /// </summary>
    private readonly object _gate = new();
    private long _generation;

    public TagVersionCache(TimeSpan staleness)
    {
        _staleness = staleness;
    }

    /// <summary>Returns the token text of each key (null when the key is missing), reading only the uncached keys from Redis.</summary>
    public Task<string?[]> GetManyAsync(IDatabaseAsync database, IReadOnlyList<string> versionKeys) =>
        GetManyAsync(versionKeys, database, static (db, key) => db.StringGetAsync(key));

    /// <summary>The reading logic, with the Redis read supplied by the caller (tests defer it to order it against invalidations).</summary>
    internal async Task<string?[]> GetManyAsync<TState>(IReadOnlyList<string> versionKeys, TState state, Func<TState, string, Task<RedisValue>> readKey)
    {
        var values = new string?[versionKeys.Count];
        var read = StartRead();
        var pending = new List<(int Index, Task<RedisValue> Read)>();
        for (var i = 0; i < versionKeys.Count; i++)
        {
            if (_cache.TryGetValue(versionKeys[i], out CachedVersion? cached))
            {
                values[i] = cached!.Token;
            }
            else
            {
                pending.Add((i, readKey(state, versionKeys[i])));
            }
        }

        foreach (var (index, reply) in pending)
        {
            var token = (string?)await reply.ConfigureAwait(false);
            values[index] = token;
            Publish(read, versionKeys[index], token);
        }

        return values;
    }


    /// <summary>The synchronous counterpart of <see cref="GetManyAsync"/>.</summary>
    public string?[] GetMany(IDatabase database, IReadOnlyList<string> versionKeys)
    {
        var values = new string?[versionKeys.Count];
        var read = StartRead();
        for (var i = 0; i < versionKeys.Count; i++)
        {
            if (_cache.TryGetValue(versionKeys[i], out CachedVersion? cached))
            {
                values[i] = cached!.Token;
                continue;
            }

            var token = (string?)database.StringGet(versionKeys[i]);
            values[i] = token;
            Publish(read, versionKeys[i], token);
        }

        return values;
    }

    /// <summary>
    /// Returns the current tokens of every key when all are cached and parseable, so <c>SetAsync</c> can skip the
    /// capture round trip in Bounded mode. A cached token is at most <c>BoundedStaleness</c> old; an older token only
    /// makes the written entry invalid sooner, never valid for longer, so this is safe (G-T2).
    /// </summary>
    public bool TryGetCurrentTokens(IReadOnlyList<string> versionKeys, out VersionToken[] tokens)
    {
        tokens = new VersionToken[versionKeys.Count];
        for (var i = 0; i < versionKeys.Count; i++)
        {
            if (!_cache.TryGetValue(versionKeys[i], out CachedVersion? cached)
                || !VersionKeyValue.TryParse(cached!.Token, out var value))
            {
                return false;
            }

            tokens[i] = value.Current;
        }

        return true;
    }

    public void Remove(string versionKey)
    {
        lock (_gate)
        {
            _generation++;
            _cache.Remove(versionKey);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _generation++;
            _cache.Compact(1.0);
        }
    }

    public void Dispose() => _cache.Dispose();

    private (long Generation, long Started) StartRead()
    {
        lock (_gate)
        {
            return (_generation, System.Diagnostics.Stopwatch.GetTimestamp());
        }
    }

    /// <summary>
    /// Caches a token read by <paramref name="read"/> unless a removal happened since it started. Its trust lasts
    /// <c>BoundedStaleness</c> from the start of the read, not from its reply, which may have been delayed.
    /// </summary>
    private void Publish((long Generation, long Started) read, string versionKey, string? token)
    {
        var remaining = _staleness - ElapsedSince(read.Started);
        if (remaining <= TimeSpan.Zero)
        {
            return;
        }

        lock (_gate)
        {
            if (_generation == read.Generation)
            {
                _cache.Set(versionKey, new CachedVersion(token), new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = remaining, Size = 1 });
            }
        }
    }

    private static TimeSpan ElapsedSince(long timestamp) =>
        TimeSpan.FromSeconds((System.Diagnostics.Stopwatch.GetTimestamp() - timestamp) / (double)System.Diagnostics.Stopwatch.Frequency);

    /// <summary>Wraps the token so that a missing key (null) is cached too, which avoids repeated reads of a lost key.</summary>
    private sealed class CachedVersion
    {
        public CachedVersion(string? token)
        {
            Token = token;
        }

        public string? Token { get; }
    }
}
