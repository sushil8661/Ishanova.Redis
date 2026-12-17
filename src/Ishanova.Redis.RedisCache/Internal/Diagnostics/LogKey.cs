using System.Text;
using Ishanova.Redis.RedisCache.Internal.Compatibility;

namespace Ishanova.Redis.RedisCache.Internal.Diagnostics;

/// <summary>Hashes keys for log messages, so keys (which may contain personal data) are never logged (§9.13).</summary>
internal static class LogKey
{
    /// <summary>An 8-byte SHA-256 prefix is enough to correlate log lines without revealing the key.</summary>
    private const int HashPrefixBytes = 8;

    public static string Hash(string key) => TextEncoding.ToLowerHex(Hashing.Sha256(Encoding.UTF8.GetBytes(key)), HashPrefixBytes);
}
