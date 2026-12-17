namespace Ishanova.Redis.RedisCache.Internal.Entries;

/// <summary>A tag's identifier (§6.1) and the token captured for it.</summary>
internal readonly struct TagVersion
{
    public TagVersion(string tagId, VersionToken token)
    {
        TagId = tagId;
        Token = token;
    }

    public string TagId { get; }

    public VersionToken Token { get; }
}

/// <summary>
/// The versions an entry was written under: its scope-epoch shard, its tenant-epoch shard (none for root entries), its
/// tags and its group context. An entry is valid only while every current token still equals the captured one (§9.6).
/// </summary>
internal sealed class VersionSnapshot
{
    public static readonly IReadOnlyList<TagVersion> NoTags = Array.Empty<TagVersion>();

    /// <summary>The snapshot of an untagged, ungrouped entry when scope invalidation is disabled: nothing to validate.</summary>
    public static readonly VersionSnapshot Empty = new(default, default, NoTags);

    public VersionSnapshot(VersionToken scopeEpoch, VersionToken tenantEpoch, IReadOnlyList<TagVersion> tags, TagVersion? group = null, long? groupRemainingMs = null)
    {
        ScopeEpoch = scopeEpoch;
        TenantEpoch = tenantEpoch;
        Tags = tags;
        Group = group;
        GroupRemainingMs = groupRemainingMs;
    }

    public VersionToken ScopeEpoch { get; }

    public VersionToken TenantEpoch { get; }

    public IReadOnlyList<TagVersion> Tags { get; }

    /// <summary>The group context the entry belongs to, if any: its identifier and the token captured for it.</summary>
    public TagVersion? Group { get; }

    /// <summary>
    /// The remaining lifetime of a group context with a fixed lifetime, as observed at capture. Entries are never stored
    /// longer, so a group's entries expire with it. Not stored in the envelope.
    /// </summary>
    public long? GroupRemainingMs { get; }

    /// <summary>A copy that takes its group context from <paramref name="captured"/>.</summary>
    public VersionSnapshot WithGroupOf(VersionSnapshot captured) => new(ScopeEpoch, TenantEpoch, Tags, captured.Group, captured.GroupRemainingMs);
}
