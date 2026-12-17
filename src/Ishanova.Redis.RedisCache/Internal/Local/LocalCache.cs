using Ishanova.Redis.RedisCache.Internal.Entries;
using Microsoft.Extensions.Caching.Memory;

namespace Ishanova.Redis.RedisCache.Internal.Local;

/// <summary>An L1 entry: the envelope bytes as stored in Redis, plus enough to estimate the remaining TTL locally.</summary>
internal sealed class LocalEntry
{
    public LocalEntry(byte[] envelope, VersionToken token, long pttlAtStoreMs, long storedTimestamp)
    {
        Envelope = envelope;
        Token = token;
        PttlAtStoreMs = pttlAtStoreMs;
        StoredTimestamp = storedTimestamp;
    }

    public byte[] Envelope { get; }

    public VersionToken Token { get; }

    public long PttlAtStoreMs { get; }

    public long StoredTimestamp { get; }
}

/// <summary>
/// The optional in-process L1 cache (§9.11). It stores envelope bytes rather than objects, so callers never share
/// mutable instances; each hit deserializes again. Entries live for min(<c>LocalCache.MaxAge</c>, remaining TTL).
/// </summary>
internal sealed class LocalCache : IDisposable
{
    private readonly MemoryCache _cache;
    private readonly TimeSpan _maxAge;
    private readonly TimeProvider _timeProvider;
    private long _sizeBytes;

    public LocalCache(LocalCacheOptions options, TimeProvider timeProvider)
    {
        _cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = options.SizeLimitBytes });
        _maxAge = options.MaxAge;
        _timeProvider = timeProvider;
    }

    public long SizeBytes => Interlocked.Read(ref _sizeBytes);

    public bool TryGet(string entryKey, out LocalEntry entry)
    {
        if (_cache.TryGetValue(entryKey, out LocalEntry? cached))
        {
            entry = cached!;
            return true;
        }

        entry = null!;
        return false;
    }

    /// <summary>The PTTL estimated from the stored PTTL and local elapsed time. Only used for freshness of L1 hits.</summary>
    public long EstimatePttlMs(LocalEntry entry) =>
        entry.PttlAtStoreMs - (long)_timeProvider.GetElapsedTime(entry.StoredTimestamp).TotalMilliseconds;

    public void Set(string entryKey, byte[] envelope, VersionToken token, long pttlMs)
    {
        var lifetime = TimeSpan.FromMilliseconds(Math.Min(_maxAge.TotalMilliseconds, pttlMs));
        if (lifetime <= TimeSpan.Zero)
        {
            return;
        }

        var entry = new LocalEntry(envelope, token, pttlMs, _timeProvider.GetTimestamp());
        var options = new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = lifetime, Size = envelope.Length };
        options.RegisterPostEvictionCallback(static (key, value, reason, state) =>
        {
            var cache = (LocalCache)state!;
            Interlocked.Add(ref cache._sizeBytes, -((LocalEntry)value!).Envelope.Length);
            if (reason == EvictionReason.Capacity)
            {
                cache.Evicted?.Invoke((string)key);
            }
        }, this);

        Interlocked.Add(ref _sizeBytes, envelope.Length);
        _cache.Set(entryKey, entry, options);
    }

    /// <summary>Called with the entry key when the size limit evicts an entry (not on expiry, removal or replacement).</summary>
    public Action<string>? Evicted { get; set; }

    public void Remove(string entryKey) => _cache.Remove(entryKey);

    /// <summary>Evicts the entry unless it holds <paramref name="token"/>. Tokens are unordered, so any difference evicts.</summary>
    public void EvictIfDifferent(string entryKey, VersionToken token)
    {
        if (TryGet(entryKey, out var entry) && entry.Token != token)
        {
            _cache.Remove(entryKey);
        }
    }

    public void Clear() => _cache.Compact(1.0);

    public void Dispose() => _cache.Dispose();
}
