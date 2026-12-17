namespace Ishanova.Redis.RedisCache;

/// <summary>
/// Tag and scope versions captured with <see cref="IRedisCache.CaptureTagVersionsAsync(CacheEntryOptions, CancellationToken)"/> before loading a value,
/// to pass to <c>SetAsync</c> through <see cref="CacheEntryOptions.TagSnapshot"/>. Opaque and immutable.
/// </summary>
/// <remarks>
/// A snapshot belongs to the cache view (scope and tenant) that captured it; using it with another view throws
/// <see cref="ArgumentException"/>. If any captured tag, the captured group context, or the scope is invalidated before
/// the value is stored, the stored entry is invalid to readers (G-T5). Capture with
/// <see cref="IRedisCache.CaptureTagVersionsAsync(CacheEntryOptions, CancellationToken)"/> to cover a group as well.
/// </remarks>
public sealed class CacheTagSnapshot
{
    internal CacheTagSnapshot(
        string owner,
        IReadOnlyDictionary<string, Internal.Entries.TagVersion> tags,
        Internal.Entries.VersionToken[] scopeEpochs,
        Internal.Entries.VersionToken[] tenantEpochs,
        string? groupName = null,
        Internal.Entries.TagVersion? group = null,
        long? groupRemainingMs = null,
        long capturedAt = 0)
    {
        Owner = owner;
        GroupName = groupName;
        Group = group;
        GroupRemainingMs = groupRemainingMs;
        CapturedAt = capturedAt;
        Tags = tags;
        TagNames = new List<string>(tags.Keys).AsReadOnly();
        ScopeEpochs = scopeEpochs;
        TenantEpochs = tenantEpochs;
    }

    /// <summary>The tags covered by this snapshot.</summary>
    public IReadOnlyCollection<string> TagNames { get; }

    /// <summary>
    /// The group context covered by this snapshot, or <see langword="null"/> when it was captured without one (then a
    /// <c>SetAsync</c> with a <c>Group</c> captures the group at write time).
    /// </summary>
    public string? GroupName { get; }

    /// <summary>The captured version of the group context.</summary>
    internal Internal.Entries.TagVersion? Group { get; }

    /// <summary>The group context's remaining lifetime when captured; reduced by the time since capture when used.</summary>
    internal long? GroupRemainingMs { get; }

    /// <summary>A <see cref="TimeProvider"/> timestamp of the capture.</summary>
    internal long CapturedAt { get; }

    /// <summary>Identifies the cache view (scope segment and tenant) that captured the snapshot.</summary>
    internal string Owner { get; }

    /// <summary>Captured tag versions keyed by tag name.</summary>
    internal IReadOnlyDictionary<string, Internal.Entries.TagVersion> Tags { get; }

    /// <summary>Captured tokens of every scope-epoch shard, indexed by shard (the entry's shard is only known at write time).</summary>
    internal Internal.Entries.VersionToken[] ScopeEpochs { get; }

    /// <summary>Captured tokens of every tenant-epoch shard; empty for the root view.</summary>
    internal Internal.Entries.VersionToken[] TenantEpochs { get; }
}
