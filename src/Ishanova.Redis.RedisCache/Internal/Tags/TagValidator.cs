using Ishanova.Redis.RedisCache.Internal.Entries;
using Ishanova.Redis.RedisCache.Internal.Keys;
using StackExchange.Redis;

namespace Ishanova.Redis.RedisCache.Internal.Tags;

/// <summary>
/// Decides whether an entry's snapshot is still current (§9.6): for every tag and for its scope-epoch (and tenant-epoch)
/// shard, the current token must exist and equal the captured token. A missing key invalidates, because it existed when
/// the entry was written and a recreated key gets a new incarnation (§7.0). A token replaced by a soft invalidation
/// makes the entry stale rather than invalid.
/// </summary>
internal sealed class TagValidator
{
    private readonly CacheKeyBuilder _keys;
    private readonly TagVersionCache? _boundedCache;

    /// <param name="keys">Builds tag keys from tag IDs.</param>
    /// <param name="boundedCache">The local token cache in Bounded mode; <see langword="null"/> in Strict mode.</param>
    public TagValidator(CacheKeyBuilder keys, TagVersionCache? boundedCache)
    {
        _keys = keys;
        _boundedCache = boundedCache;
    }

    public bool IsStrict => _boundedCache is null;

    /// <summary>
    /// Validates a snapshot. In Strict mode, current tokens come from <paramref name="prefetched"/> (read in the same
    /// pipeline as the entry) or from one more round trip; the read is not atomic, and that is safe (G-T2).
    /// </summary>
    /// <param name="database">The database to read uncached version keys from.</param>
    /// <param name="snapshot">The entry's captured versions.</param>
    /// <param name="scopeEpochKey">The entry's scope-epoch shard, or <see langword="null"/> when scope invalidation is disabled.</param>
    /// <param name="tenantEpochKey">The entry's tenant-epoch shard, or <see langword="null"/> for root entries or when scope invalidation is disabled.</param>
    /// <param name="prefetched">Version-key reads already sent in the entry's pipeline.</param>
    public async Task<SnapshotValidity> ValidateAsync(
        IDatabaseAsync database,
        VersionSnapshot snapshot,
        string? scopeEpochKey,
        string? tenantEpochKey,
        IReadOnlyDictionary<string, Task<RedisValue>>? prefetched)
    {
        if (!TryCollect(snapshot, scopeEpochKey, tenantEpochKey, out var versionKeys, out var expected))
        {
            return SnapshotValidity.Invalid;
        }

        if (versionKeys.Count == 0)
        {
            return SnapshotValidity.Current;
        }

        var current = _boundedCache is null
            ? await ReadStrictAsync(database, versionKeys, prefetched).ConfigureAwait(false)
            : await _boundedCache.GetManyAsync(database, versionKeys).ConfigureAwait(false);
        return Combine(current, expected);
    }

    /// <summary>The synchronous counterpart of <see cref="ValidateAsync"/>.</summary>
    public SnapshotValidity Validate(IDatabase database, VersionSnapshot snapshot, string? scopeEpochKey, string? tenantEpochKey)
    {
        if (!TryCollect(snapshot, scopeEpochKey, tenantEpochKey, out var versionKeys, out var expected))
        {
            return SnapshotValidity.Invalid;
        }

        if (versionKeys.Count == 0)
        {
            return SnapshotValidity.Current;
        }

        string?[] current;
        if (_boundedCache is null)
        {
            current = new string?[versionKeys.Count];
            for (var i = 0; i < current.Length; i++)
            {
                current[i] = database.StringGet(versionKeys[i]);
            }
        }
        else
        {
            current = _boundedCache.GetMany(database, versionKeys);
        }

        return Combine(current, expected);
    }

    /// <summary>
    /// Lists the version keys to check and the tokens they must hold. Returns <see langword="false"/> when the snapshot
    /// cannot be current: a tenant entry without a tenant epoch, or epochs captured while scope invalidation was enabled
    /// but read while it is disabled (turning the option off must not resurrect entries invalidated earlier).
    /// </summary>
    private bool TryCollect(
        VersionSnapshot snapshot,
        string? scopeEpochKey,
        string? tenantEpochKey,
        out List<string> versionKeys,
        out List<VersionToken> expected)
    {
        versionKeys = new List<string>(snapshot.Tags.Count + 3);
        expected = new List<VersionToken>(snapshot.Tags.Count + 3);
        if (scopeEpochKey is null)
        {
            if (!snapshot.ScopeEpoch.IsNone || !snapshot.TenantEpoch.IsNone)
            {
                return false;
            }
        }
        else
        {
            versionKeys.Add(scopeEpochKey);
            expected.Add(snapshot.ScopeEpoch);
            if (tenantEpochKey is not null)
            {
                if (snapshot.TenantEpoch.IsNone)
                {
                    return false;
                }

                versionKeys.Add(tenantEpochKey);
                expected.Add(snapshot.TenantEpoch);
            }
        }

        foreach (var tag in snapshot.Tags)
        {
            versionKeys.Add(_keys.TagKey(tag.TagId));
            expected.Add(tag.Token);
        }

        // A group context's version key lives in the tag key space under a distinct identifier (§9.5a).
        if (snapshot.Group is { } group)
        {
            versionKeys.Add(_keys.GroupKey(group.TagId));
            expected.Add(group.Token);
        }

        return true;
    }

    private static SnapshotValidity Combine(string?[] current, List<VersionToken> expected)
    {
        var validity = SnapshotValidity.Current;
        for (var i = 0; i < expected.Count; i++)
        {
            if (!VersionKeyValue.TryParse(current[i], out var value))
            {
                return SnapshotValidity.Invalid;
            }

            var check = value.Check(expected[i]);
            if (check == SnapshotValidity.Invalid)
            {
                return SnapshotValidity.Invalid;
            }

            if (check == SnapshotValidity.SoftStale)
            {
                validity = SnapshotValidity.SoftStale;
            }
        }

        return validity;
    }

    private static async Task<string?[]> ReadStrictAsync(
        IDatabaseAsync database,
        List<string> versionKeys,
        IReadOnlyDictionary<string, Task<RedisValue>>? prefetched)
    {
        // Each key is read with its own GET: MGET across hash slots fails in Cluster (§9.1).
        var reads = new Task<RedisValue>[versionKeys.Count];
        for (var i = 0; i < reads.Length; i++)
        {
            reads[i] = prefetched is not null && prefetched.TryGetValue(versionKeys[i], out var read)
                ? read
                : database.StringGetAsync(versionKeys[i]);
        }

        var values = new string?[reads.Length];
        for (var i = 0; i < reads.Length; i++)
        {
            values[i] = (string?)await reads[i].ConfigureAwait(false);
        }

        return values;
    }
}
