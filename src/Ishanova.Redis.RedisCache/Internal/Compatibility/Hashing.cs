using System.Security.Cryptography;

namespace Ishanova.Redis.RedisCache.Internal.Compatibility;

/// <summary>One-shot hashing, using the allocation-free inbox APIs where the target framework has them.</summary>
internal static class Hashing
{
    public static byte[] Sha256(byte[] data)
    {
#if NET8_0_OR_GREATER
        return SHA256.HashData(data);
#else
        using var algorithm = SHA256.Create();
        return algorithm.ComputeHash(data);
#endif
    }

    /// <summary>SHA-1 is required by Redis to address cached Lua scripts (EVALSHA); it is not used for security.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA5350:Do Not Use Weak Cryptographic Algorithms", Justification = "Redis identifies cached scripts by their SHA-1 digest.")]
    public static byte[] Sha1(byte[] data)
    {
#if NET8_0_OR_GREATER
        return SHA1.HashData(data);
#else
        using var algorithm = SHA1.Create();
        return algorithm.ComputeHash(data);
#endif
    }
}
