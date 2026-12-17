namespace Ishanova.Redis.RedisCache.Internal.Scripts;

/// <summary>
/// Redis returned a reply the library cannot interpret (a malformed token or an unexpected type). Thrown inside Redis
/// commands only, and classified as a server defect, so a foreign or corrupted value never escapes a read as a raw
/// exception (ARCHITECTURE.md §12.1).
/// </summary>
internal sealed class RedisReplyException : Exception
{
    public RedisReplyException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
