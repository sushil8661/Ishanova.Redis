using Ishanova.Redis.RedisCache.Internal.Entries;
using StackExchange.Redis;

namespace Ishanova.Redis.RedisCache.Internal.Scripts;

/// <summary>Decodes script replies. A malformed reply indicates a defect or foreign data, so it is rejected rather than trusted.</summary>
internal static class ScriptReplies
{
    /// <exception cref="RedisReplyException">The reply is not a version token.</exception>
    public static VersionToken ParseToken(RedisResult reply) => ParseToken((string?)reply);

    /// <exception cref="RedisReplyException">The text is not a version token.</exception>
    public static VersionToken ParseToken(string? text) =>
        VersionToken.TryParse(text, out var token)
            ? token
            : throw new RedisReplyException("A cache script returned an unexpected version token.");

    /// <summary>Casts a multi-bulk script reply, rejecting any other reply type.</summary>
    /// <exception cref="RedisReplyException">The reply is not an array of the expected length.</exception>
    public static RedisResult[] Array(RedisResult reply, int minimumLength)
    {
        if (reply.Resp2Type != ResultType.Array || reply.IsNull)
        {
            throw new RedisReplyException("A cache script returned " + reply.Resp2Type + " where an array was expected.");
        }

        var parts = (RedisResult[])reply!;
        return parts.Length >= minimumLength
            ? parts
            : throw new RedisReplyException("A cache script returned " + parts.Length + " values where " + minimumLength + " were expected.");
    }
}
