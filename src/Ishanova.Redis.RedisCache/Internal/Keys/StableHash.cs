namespace Ishanova.Redis.RedisCache.Internal.Keys;

/// <summary>
/// FNV-1a over UTF-16 code units. Used to pick epoch shards and LRU partitions, so it must give the same result
/// in every process and on every target framework (string.GetHashCode is randomized per process).
/// </summary>
internal static class StableHash
{
    private const uint OffsetBasis = 2166136261;
    private const uint Prime = 16777619;

    public static uint Compute(string text)
    {
        var hash = OffsetBasis;
        foreach (var character in text)
        {
            hash = (hash ^ (byte)character) * Prime;
            hash = (hash ^ (byte)(character >> 8)) * Prime;
        }

        return hash;
    }

    public static int Bucket(string text, int bucketCount) => (int)(Compute(text) % (uint)bucketCount);
}
