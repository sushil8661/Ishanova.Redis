namespace Ishanova.Redis.RedisCache;

/// <summary>A cache write failed and <c>RedisCacheOptions.ThrowOnWriteFailure</c> is enabled.</summary>
/// <remarks>
/// For read-through calls the value was loaded successfully; only storing it failed. Inspect
/// <see cref="CacheWriteResult.Status"/>: <see cref="CacheWriteStatus.OutcomeUnknown"/> means the write may have been applied.
/// Retrying <c>SetAsync</c> is safe.
/// </remarks>
public sealed partial class CacheWriteException : RedisCacheException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="writeResult">The failed write's result.</param>
    public CacheWriteException(CacheWriteResult writeResult)
        : base("The cache write did not succeed: " + writeResult + ".", writeResult?.Exception)
    {
        WriteResult = writeResult ?? throw new ArgumentNullException(nameof(writeResult));
    }

    /// <summary>The failed write's result.</summary>
    public CacheWriteResult WriteResult { get; }
}
