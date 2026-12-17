namespace Ishanova.Redis.RedisCache;

/// <summary>How an initial load treats a key that repeats within the load or already exists in Redis.</summary>
public enum CacheDuplicateKeyHandling
{
    /// <summary>
    /// The last record of a repeated key wins within the load, and every record replaces the value in Redis. The usual
    /// choice when the source is the source of truth.
    /// </summary>
    Overwrite,

    /// <summary>
    /// The first record of a repeated key wins within the load, and values already cached in Redis are kept (written
    /// with <see cref="CacheWriteCondition.IfNotExists"/>). For warming a cache without replacing fresher values.
    /// </summary>
    Skip,

    /// <summary>A key that repeats within the load stops it with <see cref="CacheInitializationStatus.Failed"/>.</summary>
    Fail,
}

/// <summary>Per-call options of <c>InitializeAsync</c>.</summary>
/// <example>
/// <code language="csharp">
/// var result = await cache.InitializeAsync(
///     CacheInitializationSource.FromItems(products, p => "product:" + p.Id,
///         p => new CacheEntryOptions { Group = "category:" + p.CategoryId, Tags = new[] { "products" } }),
///     new CacheInitializationOptions { Name = "products", EntryOptions = new CacheEntryOptions { Expiration = TimeSpan.FromHours(6) } });
/// </code>
/// </example>
public sealed record CacheInitializationOptions
{
    /// <summary>
    /// Identifies this initialization: its completion marker and its cross-instance lease. Instances that initialize the
    /// same data must use the same name; different data sets must use different names. Default <c>"default"</c>.
    /// Non-empty, at most <c>MaxTagLength</c> characters.
    /// </summary>
    public string Name { get; init; } = "default";

    /// <summary>
    /// Options applied to every record that does not supply its own (a record's own options replace these entirely).
    /// <c>Tags</c> and <c>Group</c> given here also apply to the completion marker, so invalidating them makes the next
    /// <c>InitializeAsync</c> load again. <see langword="null"/> uses the cache defaults.
    /// </summary>
    public CacheEntryOptions? EntryOptions { get; init; }

    /// <summary>Default <see cref="CacheDuplicateKeyHandling.Overwrite"/>.</summary>
    public CacheDuplicateKeyHandling DuplicateKeys { get; init; } = CacheDuplicateKeyHandling.Overwrite;

    /// <summary>
    /// Whether repeated keys within the load are detected. Detection keeps every key of the load in memory (about
    /// 50–100 bytes per key); disable it for very large loads whose source guarantees unique keys. Default <see langword="true"/>.
    /// Repeated keys are still written idempotently when it is disabled.
    /// </summary>
    public bool DetectDuplicateKeys { get; init; } = true;

    /// <summary>
    /// Load even if this initialization already completed and its data is still current. Default <see langword="false"/>:
    /// a completed initialization is skipped until its completion marker expires (with the default entry expiration) or
    /// is invalidated.
    /// </summary>
    public bool Force { get; init; }

    /// <summary>
    /// Whether a record that cannot be stored stops the load. Default <see langword="false"/>: such records are counted
    /// and reported, and the load ends with <see cref="CacheInitializationStatus.CompletedWithErrors"/>.
    /// </summary>
    public bool StopOnRecordFailure { get; init; }

    /// <summary>The most failed records kept in <see cref="CacheInitializationResult.Failures"/>. Default 100. From 0 to 10 000.</summary>
    public int MaxReportedFailures { get; init; } = 100;
}
