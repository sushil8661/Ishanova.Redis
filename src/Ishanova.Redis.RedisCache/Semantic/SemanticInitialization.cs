namespace Ishanova.Redis.RedisCache.Semantic;

/// <summary>One record of a semantic initial load: a request (its prompt is the key), its response and optional options.</summary>
/// <typeparam name="T">The response type.</typeparam>
/// <param name="Request">The prompt, model and parameters the response answers.</param>
/// <param name="Value">The response.</param>
/// <param name="Options">Per-record options (expiration, tags, group); <see langword="null"/> uses the load's options.</param>
public readonly record struct SemanticInitializationRecord<T>(SemanticCacheRequest Request, T Value, SemanticCacheEntryOptions? Options = null);

/// <summary>Options of <c>ISemanticCache.InitializeAsync</c>.</summary>
public sealed record SemanticInitializationOptions
{
    /// <summary>
    /// The initialization name: one instance loads per name (and tenant), and a completed load is skipped until its
    /// completion marker expires or is invalidated. Default <c>"default"</c>. Independent of regular-cache initialization names.
    /// </summary>
    public string Name { get; init; } = "default";

    /// <summary>Options for records without their own; <see langword="null"/> uses the defaults.</summary>
    public SemanticCacheEntryOptions? EntryOptions { get; init; }

    /// <summary>
    /// What happens when the same request appears twice (same prompt after normalization, model, parameters and tenant).
    /// Default <see cref="CacheDuplicateKeyHandling.Overwrite"/>: the last record wins.
    /// </summary>
    public CacheDuplicateKeyHandling DuplicateKeys { get; init; } = CacheDuplicateKeyHandling.Overwrite;

    /// <summary>Reload even when a completed load is still current.</summary>
    public bool Force { get; init; }

    /// <summary>Stop at the first failed record instead of continuing and reporting it.</summary>
    public bool StopOnRecordFailure { get; init; }

    /// <summary>The most failed records kept in the result. Default 100.</summary>
    public int MaxReportedFailures { get; init; } = 100;
}
