namespace Ishanova.Redis.RedisCache;

/// <summary>The result of a cache factory: a found value or a not-found answer, optionally with per-result options.</summary>
/// <typeparam name="T">The cached value type.</typeparam>
public readonly record struct CacheFactoryResult<T>
{
    private CacheFactoryResult(bool isFound, T? value, CacheEntryOptions? options, long? sourceVersion)
    {
        IsFound = isFound;
        Value = value;
        Options = options;
        SourceVersion = sourceVersion;
    }

    internal bool IsFound { get; }

    internal T? Value { get; }

    internal CacheEntryOptions? Options { get; }

    internal long? SourceVersion { get; }

    /// <summary>Creates a result carrying a value to cache.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Factory methods on the result type are the specified API (ARCHITECTURE.md §4.3) and read naturally at call sites.")]
    public static CacheFactoryResult<T> Found(T value) => new(true, value, null, null);

    /// <summary>Creates a not-found result, cached as a negative entry for <c>NotFoundExpiration</c>.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Factory methods on the result type are the specified API (ARCHITECTURE.md §4.3) and read naturally at call sites.")]
    public static CacheFactoryResult<T> NotFound() => new(false, default, null, null);

    /// <summary>Returns a copy whose cache entry uses <paramref name="options"/> instead of the call's options (for example a shorter expiration for partial data).</summary>
    public CacheFactoryResult<T> WithOptions(CacheEntryOptions options) => new(IsFound, Value, options, SourceVersion);

    /// <summary>
    /// Returns a copy carrying the version of the loaded source data (for example a row version). The cache then
    /// guarantees that a value with a lower source version never replaces one with a higher version, and that a load
    /// whose data is newer replaces an entry written concurrently from older data (G-E6).
    /// </summary>
    /// <param name="sourceVersion">The source data's version; higher means newer.</param>
    public CacheFactoryResult<T> WithSourceVersion(long sourceVersion) => new(IsFound, Value, Options, sourceVersion);
}

/// <summary>Information passed to a cache factory. Instances are immutable.</summary>
public sealed class CacheFactoryContext
{
    internal CacheFactoryContext(string key, bool hasStaleValue, bool isBackgroundRefresh)
    {
        Key = key;
        HasStaleValue = hasStaleValue;
        IsBackgroundRefresh = isBackgroundRefresh;
    }

    /// <summary>The cache key being loaded, as passed by the application.</summary>
    public string Key { get; }

    /// <summary>
    /// <see langword="true"/> when a stale value, or a value retained past its expiration by <c>FailSafeRetention</c>,
    /// exists and will be served if this factory fails (fail-safe).
    /// </summary>
    public bool HasStaleValue { get; }

    /// <summary><see langword="true"/> when the factory runs as a background or early refresh rather than for a waiting caller.</summary>
    public bool IsBackgroundRefresh { get; }
}
