namespace Ishanova.Redis.RedisCache.Internal.Keys;

/// <summary>The keys belonging to one cache entry. The entry and its lease share a hash slot (§6.1).</summary>
internal readonly struct EntryKeys
{
    public EntryKeys(string userKey, string id, string entryKey, string leaseKey, int epochShard, string? scopeEpochKey, string? tenantEpochKey, string? tenant = null)
    {
        Tenant = tenant;
        UserKey = userKey;
        Id = id;
        EntryKey = entryKey;
        LeaseKey = leaseKey;
        EpochShard = epochShard;
        ScopeEpochKey = scopeEpochKey;
        TenantEpochKey = tenantEpochKey;
    }

    /// <summary>The key as passed by the application.</summary>
    /// <summary>The tenant of the view the keys were built for; reported in events.</summary>
    public string? Tenant { get; }

    public string UserKey { get; }

    /// <summary>The encoded identifier (§6.1).</summary>
    public string Id { get; }

    public string EntryKey { get; }

    public string LeaseKey { get; }

    public int EpochShard { get; }

    /// <summary>The scope-epoch shard every snapshot of this entry includes (§9.14), or <see langword="null"/> when scope invalidation is disabled.</summary>
    public string? ScopeEpochKey { get; }

    /// <summary>The tenant-epoch shard, or <see langword="null"/> for root entries or when scope invalidation is disabled.</summary>
    public string? TenantEpochKey { get; }
}
