namespace Ishanova.Redis.RedisCache.Internal.Entries;

/// <summary>Kind byte of the control block (§7.1).</summary>
internal enum EntryKind : byte
{
    Value = (byte)'V',
    NotFound = (byte)'N',
    Tombstone = (byte)'T',
}
