using System.Globalization;

namespace Ishanova.Redis.RedisCache.Internal.Keys;

/// <summary>
/// The only component that builds keys, channels, stream and index names (ARCHITECTURE.md §2.2 rule 8, §6.2).
/// Every name starts with <c>&lt;KeyPrefix&gt;:&lt;scopeSegment&gt;:</c>, so no operation can reach outside its scope.
/// </summary>
internal sealed class CacheKeyBuilder
{
    private readonly string _scopePrefix;
    private readonly string _versionedPrefix;
    private readonly string _scopeSegment;
    private readonly int _scopeEpochShards;
    private readonly int _lruPartitions;
    private readonly bool _scopeInvalidation;
    private readonly bool _hashKeys;

    private const string GroupIdPrefix = "g";

    /// <param name="keyPrefix">The configured key prefix.</param>
    /// <param name="scopeSegment">The resolved scope segment.</param>
    /// <param name="schemaVersion">The configured schema version.</param>
    /// <param name="scopeEpochShards">Shards of the scope and tenant epochs.</param>
    /// <param name="lruPartitions">Partitions of the exact LRU.</param>
    /// <param name="scopeInvalidation">Whether entries carry scope and tenant epochs (<c>EnableScopeInvalidation</c>).</param>
    /// <param name="hashKeys">Whether identifiers are always hashed (<c>HashKeys</c>).</param>
    public CacheKeyBuilder(string keyPrefix, string scopeSegment, int schemaVersion, int scopeEpochShards, int lruPartitions, bool scopeInvalidation, bool hashKeys)
    {
        _scopeSegment = scopeSegment;
        _scopePrefix = keyPrefix + ":" + scopeSegment + ":";
        _versionedPrefix = _scopePrefix + "v" + schemaVersion.ToString(CultureInfo.InvariantCulture) + ":";
        _scopeEpochShards = scopeEpochShards;
        _lruPartitions = lruPartitions;
        _scopeInvalidation = scopeInvalidation;
        _hashKeys = hashKeys;
        EventsChannel = _scopePrefix + "events";
        ReclaimStream = _scopePrefix + "reclaim";
        // "-v2": the schema gained the group tag and the vector filter; the previous index is not reused.
        SemanticIndexName = _versionedPrefix + "semantic-v2";
        SemanticDocumentPrefix = _versionedPrefix + "s:";
    }

    public string ScopeSegment => _scopeSegment;

    /// <summary>The literal prefix shared by every key of this scope.</summary>
    public string ScopePrefix => _scopePrefix;

    public int ScopeEpochShards => _scopeEpochShards;

    public string EventsChannel { get; }

    public string ReclaimStream { get; }

    public string SemanticIndexName { get; }

    public string SemanticDocumentPrefix { get; }

    /// <summary>
    /// A key under the scope that is read, never written, by the health check: reading it through the entry script proves
    /// the connection is authenticated and the ACL user may run the cache's scripts on its keys.
    /// </summary>
    public string HealthProbeKey => _versionedPrefix + "e:{health}";

    /// <summary>Same slot and purge pattern as the group-capped entry.</summary>
    public static string GroupFenceKey(string entryKey) => entryKey + ":f";

    public EntryKeys ForEntry(string? tenant, string key) =>
        ForIdentifier(tenant, KeySegmentEncoder.EncodeIdentifier(tenant, key, _hashKeys), key);

    /// <summary>
    /// The completion marker and lease of an initial load. The "i:" (regular) and "j:" (semantic) identifier prefixes
    /// cannot collide with entry identifiers ("r:" or "h:") or with each other, whatever the user-chosen name (P2-04), and
    /// the marker lives in the entry key space, so scope purges and epochs cover it.
    /// </summary>
    public EntryKeys ForInitialization(string? tenant, string name, bool semantic = false) =>
        ForIdentifier(tenant, (semantic ? SemanticInitializationIdPrefix : InitializationIdPrefix) + KeySegmentEncoder.EncodeIdentifier(tenant, name, alwaysHash: true), string.Empty);

    /// <summary>The identifier prefix of a regular initialization marker.</summary>
    public const string InitializationIdPrefix = "i:";

    /// <summary>The identifier prefix of a semantic initialization marker.</summary>
    public const string SemanticInitializationIdPrefix = "j:";

    /// <summary>
    /// The keys of an entry known only by its entry key (from a membership index). The user key is recovered when the
    /// identifier is readable, and is empty otherwise. Returns <see langword="false"/> for a key of another kind or scope.
    /// </summary>
    public bool TryParseEntryKey(string? tenant, string entryKey, out EntryKeys keys)
    {
        keys = default;
        var prefix = _versionedPrefix + "e:{";
        if (!entryKey.StartsWith(prefix, StringComparison.Ordinal) || entryKey[entryKey.Length - 1] != '}')
        {
            return false;
        }

        var id = entryKey.Substring(prefix.Length, entryKey.Length - prefix.Length - 1);
        KeySegmentEncoder.TryDecodeReadable(id, out var userKey);
        keys = ForIdentifier(tenant, id, userKey);
        return true;
    }

    /// <summary>
    /// The keys of an entry known only by its entry key, with the tenant recovered from the identifier when it is readable
    /// (events about evictions and remote changes). Hashed identifiers yield an empty user key and no tenant.
    /// </summary>
    public bool TryParseEntryKey(string entryKey, out EntryKeys keys)
    {
        keys = default;
        var prefix = _versionedPrefix + "e:{";
        if (!entryKey.StartsWith(prefix, StringComparison.Ordinal) || entryKey[entryKey.Length - 1] != '}')
        {
            return false;
        }

        var id = entryKey.Substring(prefix.Length, entryKey.Length - prefix.Length - 1);
        KeySegmentEncoder.TryDecodeReadable(id, out var tenant, out var userKey);
        keys = ForIdentifier(tenant.Length == 0 ? null : tenant, id, userKey);
        return true;
    }

    private EntryKeys ForIdentifier(string? tenant, string id, string key)
    {
        var shard = StableHash.Bucket(id, _scopeEpochShards);
        return new EntryKeys(
            key,
            id,
            _versionedPrefix + "e:{" + id + "}",
            _versionedPrefix + "l:{" + id + "}",
            shard,
            EntryScopeEpochKey(shard),
            EntryTenantEpochKey(tenant, shard),
            tenant);
    }

    /// <summary>Whether scope and tenant epochs are part of every entry (<c>EnableScopeInvalidation</c>).</summary>
    public bool ScopeInvalidationEnabled => _scopeInvalidation;

    public string TagId(string? tenant, string tag) => KeySegmentEncoder.EncodeIdentifier(tenant, tag, _hashKeys);

    /// <summary>
    /// The identifier of a group context. The "g" prefix keeps group contexts apart from tags of the same name: their
    /// version keys and membership buckets never collide, while sharing the tag machinery (§9.5a).
    /// </summary>
    public string GroupId(string? tenant, string group) => GroupIdPrefix + KeySegmentEncoder.EncodeIdentifier(tenant, group, _hashKeys);

    /// <summary>The scope-epoch shard an entry captures, or <see langword="null"/> when scope invalidation is disabled.</summary>
    public string? EntryScopeEpochKey(int shard) => _scopeInvalidation ? ScopeEpochKey(shard) : null;

    /// <summary>The tenant-epoch shard a tenant entry captures, or <see langword="null"/> for root entries or when scope invalidation is disabled.</summary>
    public string? EntryTenantEpochKey(string? tenant, int shard) => _scopeInvalidation && tenant is not null ? TenantEpochKey(tenant, shard) : null;

    public string TagKey(string tagId) => _scopePrefix + "t:{" + tagId + "}";

    /// <summary>
    /// Recovers the tag or group name and its tenant from a version key (remote events). Hashed identifiers yield
    /// <see langword="null"/> names. Returns <see langword="false"/> for keys that are not tag or group version keys.
    /// </summary>
    public bool TryParseVersionKey(string versionKey, out string? tenant, out string? name, out bool isGroup)
    {
        tenant = null;
        name = null;
        var prefix = _scopePrefix + "t:{";
        isGroup = versionKey.StartsWith(prefix + GroupIdPrefix, StringComparison.Ordinal);
        if (!versionKey.StartsWith(prefix, StringComparison.Ordinal) || versionKey[versionKey.Length - 1] != '}')
        {
            return false;
        }

        var idStart = prefix.Length + (isGroup ? GroupIdPrefix.Length : 0);
        var id = versionKey.Substring(idStart, versionKey.Length - idStart - 1);
        if (KeySegmentEncoder.TryDecodeReadable(id, out var decodedTenant, out var decodedName))
        {
            tenant = decodedTenant.Length == 0 ? null : decodedTenant;
            name = decodedName;
        }

        return true;
    }

    /// <summary>The version key of a group context (§9.5a).</summary>
    public string GroupKey(string groupId) => TagKey(groupId);

    /// <summary>Whether a version key belongs to a group context rather than a tag or an epoch.</summary>
    public bool IsGroupKey(string versionKey) =>
        versionKey.StartsWith(_scopePrefix + "t:{" + GroupIdPrefix, StringComparison.Ordinal);

    /// <summary>Membership bucket of a tag. Shares the tag key's hash slot.</summary>
    public string MembershipKey(string tagId, long bucket) =>
        _scopePrefix + "m:{" + tagId + "}:" + bucket.ToString(CultureInfo.InvariantCulture);

    public string ScopeEpochKey(int shard)
    {
        var shardText = shard.ToString(CultureInfo.InvariantCulture);
        return _scopePrefix + "ep:{" + _scopeSegment + ":ep:" + shardText + "}";
    }

    public string TenantEpochKey(string tenant, int shard) =>
        _scopePrefix + "tep:{" + KeySegmentEncoder.EncodeIdentifier(tenant, string.Empty, _hashKeys) + "}:" + shard.ToString(CultureInfo.InvariantCulture);

    public int EpochShard(string id) => StableHash.Bucket(id, _scopeEpochShards);

    /// <summary>The epoch keys advanced by <c>InvalidateAllAsync</c> on the root view (null tenant) or a tenant view.</summary>
    public string[] EpochKeysFor(string? tenant)
    {
        var keys = new string[_scopeEpochShards];
        for (var shard = 0; shard < keys.Length; shard++)
        {
            keys[shard] = tenant is null ? ScopeEpochKey(shard) : TenantEpochKey(tenant, shard);
        }

        return keys;
    }

    public string LruPartitionKey(string entryKey)
    {
        var partition = StableHash.Bucket(entryKey, _lruPartitions).ToString(CultureInfo.InvariantCulture);
        return _scopePrefix + "lru:{" + _scopeSegment + ":lru:" + partition + "}";
    }

    public string SemanticDocumentKey(string documentId) => SemanticDocumentPrefix + "{" + documentId + "}";

    public string SemanticTombstoneKey(string documentId) => _versionedPrefix + "sx:{" + documentId + "}";

    public string SemanticLeaseKey(string documentId) => _versionedPrefix + "sl:{" + documentId + "}";

    public string ContentKey(string contentId) => _versionedPrefix + "c:{" + contentId + "}";

    /// <summary>
    /// SCAN MATCH patterns for a purge (§9.15): the whole scope, or the tenant's readable and hashed identifiers.
    /// </summary>
    public string[] PurgePatterns(string? tenant)
    {
        var scope = KeySegmentEncoder.EscapeGlob(_scopePrefix);
        if (tenant is null)
        {
            return new[] { scope + "*" };
        }

        return Array.ConvertAll(TenantIdentifierPrefixes(tenant), prefix => scope + "*{" + KeySegmentEncoder.EscapeGlob(prefix) + "*");
    }

    /// <summary>
    /// Every identifier form that belongs to <paramref name="tenant"/>: readable and hashed entry, tag and document
    /// identifiers, the same with the group prefix (group versions and group membership buckets), and regular and semantic
    /// initialization markers (always hashed). Purge scan patterns and the purge's exact ownership check both use this list,
    /// so a key the scan finds is never rejected by the check (P2-17).
    /// </summary>
    public static string[] TenantIdentifierPrefixes(string tenant)
    {
        var readable = "r:" + tenant.Length.ToString(CultureInfo.InvariantCulture) + ":" + tenant + ":";
        var hashed = "h:" + KeySegmentEncoder.TenantTag(tenant) + ":";
        return new[]
        {
            readable,
            hashed,
            GroupIdPrefix + readable,
            GroupIdPrefix + hashed,
            InitializationIdPrefix + hashed,
            SemanticInitializationIdPrefix + hashed,
        };
    }

    /// <summary>
    /// Whether a scanned key may be deleted by a purge. Tag and epoch version keys are always kept, so version tokens stay
    /// unique (§9.15 step 4). Shared structures (LRU partitions, the job stream) are kept for tenant purges. A running
    /// reclaimer recreates a deleted job stream and its consumer group on its next poll (NOGROUP).
    /// </summary>
    public bool IsPurgeable(string key, bool tenantPurge)
    {
        if (!key.StartsWith(_scopePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var kind = ReadKind(key, _scopePrefix.Length);
        switch (kind)
        {
            case "e":
            case "l":
            case "s":
            case "sx":
            case "sl":
            case "c":
            case "m":
                return true;
            case "lru":
            case "reclaim":
                return !tenantPurge;
            default:
                return false;
        }
    }

    private static string ReadKind(string key, int start)
    {
        var end = key.IndexOf(':', start);
        if (end < 0)
        {
            return key.Substring(start);
        }

        var segment = key.Substring(start, end - start);
        if (!IsSchemaVersionSegment(segment))
        {
            return segment;
        }

        var kindEnd = key.IndexOf(':', end + 1);
        return kindEnd < 0 ? key.Substring(end + 1) : key.Substring(end + 1, kindEnd - end - 1);
    }

    private static bool IsSchemaVersionSegment(string segment)
    {
        if (segment.Length < 2 || segment[0] != 'v')
        {
            return false;
        }

        for (var i = 1; i < segment.Length; i++)
        {
            if (segment[i] is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }
}
