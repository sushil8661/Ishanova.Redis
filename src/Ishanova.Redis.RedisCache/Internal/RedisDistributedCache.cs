using Ishanova.Redis.RedisCache.Internal.Compatibility;
using Microsoft.Extensions.Caching.Distributed;

namespace Ishanova.Redis.RedisCache.Internal;

/// <summary>
/// <see cref="IDistributedCache"/> over one cache view, so libraries written against the standard abstraction
/// (session state, output caching, third-party components) use the same Redis scope, isolation and failure policy.
/// Values are stored raw, without serialization. Both the synchronous and asynchronous methods are real implementations;
/// neither blocks on the other.
/// </summary>
/// <remarks>
/// Mapping: <see cref="DistributedCacheEntryOptions.AbsoluteExpiration"/> and
/// <see cref="DistributedCacheEntryOptions.AbsoluteExpirationRelativeToNow"/> become <c>Expiration</c>;
/// <see cref="DistributedCacheEntryOptions.SlidingExpiration"/> becomes <c>SlidingExpiration</c>, and a sliding entry
/// without an absolute expiration lives at most <c>MaxEntryLifetime</c>. With no expiration set, the cache's
/// <c>DefaultEntryOptions</c> apply. A stale or softly invalidated entry is returned, like <c>GetAsync</c> does.
/// Failures: reads return <see langword="null"/> (a miss) unless <c>ThrowOnReadFailure</c> is set; writes that fail throw
/// <see cref="CacheWriteException"/>; removes and refreshes throw <see cref="CacheUnavailableException"/>.
/// </remarks>
internal sealed class RedisDistributedCache : IDistributedCache
{
    private readonly RedisCacheView _cache;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _maxEntryLifetime;

    public RedisDistributedCache(RedisCacheView cache, TimeProvider timeProvider, TimeSpan maxEntryLifetime)
    {
        _cache = cache;
        _timeProvider = timeProvider;
        _maxEntryLifetime = maxEntryLifetime;
    }

    public byte[]? Get(string key) => ValueOf(_cache.Get<byte[]>(key));

    public async Task<byte[]?> GetAsync(string key, CancellationToken token = default) =>
        ValueOf(await _cache.GetAsync<byte[]>(key, token).ConfigureAwait(false));

    public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
    {
        Guard.NotNull(value, nameof(value));
        ThrowIfFailed(_cache.Set(key, value, ToEntryOptions(options)));
    }

    public async Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
    {
        Guard.NotNull(value, nameof(value));
        ThrowIfFailed(await _cache.SetAsync(key, value, ToEntryOptions(options), token).ConfigureAwait(false));
    }

    public void Refresh(string key) => _cache.Touch(key);

    public async Task RefreshAsync(string key, CancellationToken token = default) =>
        await _cache.TouchAsync(key, token).ConfigureAwait(false);

    public void Remove(string key) => _cache.Remove(key);

    public async Task RemoveAsync(string key, CancellationToken token = default) =>
        await _cache.RemoveAsync(key, token).ConfigureAwait(false);

    /// <summary>
    /// <see cref="IDistributedCache"/> writes return nothing, so a write that did not happen must throw, as Microsoft's Redis
    /// implementation does; otherwise callers could not tell (known limitation 6). This applies whatever
    /// <c>ThrowOnWriteFailure</c> says, which governs <see cref="IRedisCache"/>, whose writes return a result.
    /// </summary>
    private static void ThrowIfFailed(CacheWriteResult result)
    {
        if (result.Status is CacheWriteStatus.Failed or CacheWriteStatus.OutcomeUnknown)
        {
            throw new CacheWriteException(result);
        }
    }

    private static byte[]? ValueOf(CacheResult<byte[]> result) =>
        result.Status is CacheResultStatus.Hit or CacheResultStatus.StaleHit ? result.Value : null;

    private CacheEntryOptions? ToEntryOptions(DistributedCacheEntryOptions options)
    {
        Guard.NotNull(options, nameof(options));
        var expiration = options.AbsoluteExpirationRelativeToNow;
        if (options.AbsoluteExpiration is { } absolute)
        {
            var remaining = absolute - _timeProvider.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(options), absolute, "The absolute expiration value must be in the future.");
            }

            expiration = expiration is { } relative && relative < remaining ? relative : remaining;
        }

        var sliding = options.SlidingExpiration;
        if (expiration is null && sliding is null)
        {
            return null;
        }

        if (sliding is { } window)
        {
            // IDistributedCache allows unbounded sliding entries; here every entry has a maximum lifetime (§5.3).
            var maximum = expiration ?? _maxEntryLifetime;
            return new CacheEntryOptions { Expiration = maximum, SlidingExpiration = window < maximum ? window : maximum };
        }

        return new CacheEntryOptions { Expiration = expiration };
    }
}
