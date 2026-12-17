namespace Ishanova.Redis.RedisCache;

/// <summary>The condition a <c>SetAsync</c> write is subject to. The check and the write are one atomic step in Redis.</summary>
public enum CacheWriteCondition
{
    /// <summary>Always write (the default).</summary>
    Always,

    /// <summary>
    /// Write only if the key has no live entry: it is absent, removed, or past its expiration (a value retained for
    /// fail-safe does not count). Use it to publish a value only once, for example from several instances at startup.
    /// </summary>
    IfNotExists,

    /// <summary>Write only if the key has a live entry (a value or a cached "not found"), for example to update without re-creating.</summary>
    IfExists,
}
