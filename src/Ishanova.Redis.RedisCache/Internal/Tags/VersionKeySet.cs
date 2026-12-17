namespace Ishanova.Redis.RedisCache.Internal.Tags;

/// <summary>
/// The tag and group-context version keys of one entry, resolved once per call. Tags and the group context are
/// validated the same way (§9.6); they differ in cardinality (an entry has at most one group context) and in lifetime
/// (a group context can have a fixed lifetime, §9.5a).
/// </summary>
internal sealed class VersionKeySet
{
    public static readonly VersionKeySet None = new(Array.Empty<string>(), Array.Empty<string>(), null, null, 0);

    public VersionKeySet(string[] tagIds, string[] tagKeys, string? groupId, string? groupKey, long groupLifetimeMs)
    {
        TagIds = tagIds;
        TagKeys = tagKeys;
        GroupId = groupId;
        GroupKey = groupKey;
        GroupLifetimeMs = groupLifetimeMs;
        ValidationKeys = groupKey is null ? tagKeys : Append(tagKeys, groupKey);
    }

    public string[] TagIds { get; }

    public string[] TagKeys { get; }

    /// <summary>The group context's identifier, or <see langword="null"/> when the entry belongs to no group.</summary>
    public string? GroupId { get; }

    public string? GroupKey { get; }

    /// <summary>The lifetime a group context gets when this call creates it (renewing contexts outlive every entry).</summary>
    public long GroupLifetimeMs { get; }

    /// <summary>Every version key known before the entry is read: prefetched in Strict mode, in the entry's pipeline.</summary>
    public IReadOnlyList<string> ValidationKeys { get; }

    /// <summary>Whether no tag or group context must be captured.</summary>
    public bool IsEmpty => TagIds.Length == 0 && GroupId is null;

    /// <summary>Only the group context, for a write whose tags come from a caller-supplied <c>TagSnapshot</c>.</summary>
    public VersionKeySet GroupOnly() => new(Array.Empty<string>(), Array.Empty<string>(), GroupId, GroupKey, GroupLifetimeMs);

    private static string[] Append(string[] keys, string key)
    {
        var all = new string[keys.Length + 1];
        Array.Copy(keys, all, keys.Length);
        all[keys.Length] = key;
        return all;
    }
}
