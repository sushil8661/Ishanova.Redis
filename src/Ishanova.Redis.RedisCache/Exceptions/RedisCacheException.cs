namespace Ishanova.Redis.RedisCache;

/// <summary>Base type of every exception thrown by Ishanova.Redis.RedisCache.</summary>
/// <remarks>
/// <para>Catch this type to handle every library-specific failure in one place. Argument, state, disposal and
/// cancellation errors use the standard .NET exceptions (<see cref="ArgumentException"/>,
/// <see cref="InvalidOperationException"/>, <see cref="ObjectDisposedException"/>, <see cref="OperationCanceledException"/>).</para>
/// <para>Messages never contain cache keys, tenant IDs, values or prompts; keys appear only as hashed prefixes that
/// match the library's log messages.</para>
/// </remarks>
public abstract partial class RedisCacheException : Exception
{
    /// <summary>Initializes the exception.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The underlying exception, if any.</param>
    protected RedisCacheException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
