namespace Ishanova.Redis.RedisCache.Internal.Entries;

/// <summary>A decoded entry (ARCHITECTURE.md §7): control block, metadata and payload.</summary>
internal sealed class EntryEnvelope
{
    public EntryKind Kind { get; init; }

    public VersionToken Token { get; init; }

    /// <summary>Redis server time when the entry was written, in Unix milliseconds. Used only for the sliding lifetime cap.</summary>
    public long CreatedAtMs { get; init; }

    /// <summary>
    /// The physical TTL the entry was stored with (after jitter, including fail-safe retention); age = OriginalTtl − PTTL.
    /// </summary>
    public long OriginalTtlMs { get; init; }

    /// <summary>Fresh period; 0 means no soft expiry.</summary>
    public long FreshForMs { get; init; }

    /// <summary>Sliding window; 0 means no sliding expiration.</summary>
    public long SlidingMs { get; init; }

    /// <summary>Maximum lifetime of a sliding entry.</summary>
    public long MaxLifetimeMs { get; init; }

    /// <summary>
    /// How long the entry is kept after its logical expiration, only to be served by fail-safe when a reload fails.
    /// The entry is logically expired once PTTL ≤ retention.
    /// </summary>
    public long RetentionMs { get; init; }

    /// <summary>The application's version of the source data, when it supplied one.</summary>
    public long? SourceVersion { get; init; }

    /// <summary>Duration of the factory call that produced the entry, for early refresh (XFetch).</summary>
    public int LastFactoryDurationMs { get; init; }

    public uint TypeFingerprint { get; init; }

    public uint SerializerFingerprint { get; init; }

    public bool IsCompressed { get; init; }

    public VersionSnapshot Snapshot { get; init; } = VersionSnapshot.Empty;

    /// <summary>Payload bytes as stored (compressed when <see cref="IsCompressed"/>).</summary>
    public ReadOnlyMemory<byte> Payload { get; init; }
}
