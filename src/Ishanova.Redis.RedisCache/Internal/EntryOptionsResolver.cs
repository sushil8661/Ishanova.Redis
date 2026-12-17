using Ishanova.Redis.RedisCache.Configuration;

namespace Ishanova.Redis.RedisCache.Internal;

/// <summary>Whether options are resolved for a read-through load or for <c>SetAsync</c>; some rules differ (§5.3).</summary>
internal enum EntryOperation
{
    Load,
    Set,
}

/// <summary>
/// Merges per-call options with the cache's <c>DefaultEntryOptions</c> and the library defaults, and enforces the
/// validation rules of ARCHITECTURE.md §5.3. Violations throw <see cref="ArgumentException"/> naming the rule.
/// </summary>
internal sealed class EntryOptionsResolver
{
    private readonly RedisCacheOptions _options;
    private readonly CacheEntryOptions _defaults;
    private readonly ResolvedEntryOptions _resolvedDefaults;

    public EntryOptionsResolver(RedisCacheOptions options)
    {
        _options = options;
        _defaults = options.DefaultEntryOptions ?? new CacheEntryOptions();
        _resolvedDefaults = ResolveCore(null, EntryOperation.Load);
    }

    /// <summary>The longest factory timeout any call may use; it sizes tombstones so a remove always outlives a load (G-E4).</summary>
    public TimeSpan MaxFactoryTimeout => _defaults.FactoryTimeout ?? RedisCacheDefaults.FactoryTimeout;

    /// <summary>Validates the cache-level defaults; called at startup so configuration errors surface early.</summary>
    public void ValidateDefaults() => ResolveCore(null, EntryOperation.Load);

    public ResolvedEntryOptions Resolve(CacheEntryOptions? call, EntryOperation operation) =>
        call is null && operation == EntryOperation.Load ? _resolvedDefaults : ResolveCore(call, operation);

    private ResolvedEntryOptions ResolveCore(CacheEntryOptions? call, EntryOperation operation)
    {
        var expiration = call?.Expiration ?? _defaults.Expiration ?? RedisCacheDefaults.Expiration;
        var freshFor = call?.FreshFor ?? _defaults.FreshFor;
        var sliding = call?.SlidingExpiration ?? _defaults.SlidingExpiration;
        var notFoundExpiration = call?.NotFoundExpiration ?? _defaults.NotFoundExpiration ?? RedisCacheDefaults.NotFoundExpiration;
        var factoryTimeout = call?.FactoryTimeout ?? MaxFactoryTimeout;

        RequirePositive(expiration, nameof(CacheEntryOptions.Expiration));
        Require(expiration <= _options.MaxEntryLifetime, "Expiration must not exceed MaxEntryLifetime (" + _options.MaxEntryLifetime + ").");
        RequirePositive(notFoundExpiration, nameof(CacheEntryOptions.NotFoundExpiration));
        Require(notFoundExpiration <= _options.MaxEntryLifetime, "NotFoundExpiration must not exceed MaxEntryLifetime.");
        RequirePositive(factoryTimeout, nameof(CacheEntryOptions.FactoryTimeout));
        Require(
            factoryTimeout <= MaxFactoryTimeout,
            "FactoryTimeout must not exceed the cache's DefaultEntryOptions.FactoryTimeout (" + MaxFactoryTimeout + "), which sizes remove tombstones (G-E4).");

        if (freshFor is TimeSpan fresh)
        {
            Require(fresh > TimeSpan.Zero && fresh < expiration, "FreshFor must be greater than zero and less than Expiration.");
        }

        if (sliding is TimeSpan slidingWindow)
        {
            Require(freshFor is null, "SlidingExpiration and FreshFor are mutually exclusive.");
            Require(slidingWindow > TimeSpan.Zero && slidingWindow <= expiration, "SlidingExpiration must be greater than zero and not exceed Expiration.");
        }

        var retention = call?.FailSafeRetention ?? _defaults.FailSafeRetention ?? RedisCacheDefaults.FailSafeRetention;
        Require(retention >= TimeSpan.Zero, "FailSafeRetention must not be negative.");
        Require(expiration + retention <= _options.MaxEntryLifetime, "Expiration plus FailSafeRetention must not exceed MaxEntryLifetime (" + _options.MaxEntryLifetime + ").");
        Require(retention == TimeSpan.Zero || sliding is null, "FailSafeRetention is not supported with SlidingExpiration.");
        Require(
            call?.EnableFailSafe != true || freshFor is not null || retention > TimeSpan.Zero,
            "EnableFailSafe requires FreshFor or FailSafeRetention, because only stale or retained values can be served when a load fails.");

        var group = ResolveGroup(call?.Group ?? _defaults.Group);
        var groupExpiration = call?.GroupExpiration ?? _defaults.GroupExpiration;
        if (groupExpiration is TimeSpan groupLifetime)
        {
            Require(
                groupLifetime > TimeSpan.Zero && groupLifetime <= _options.MaxEntryLifetime,
                "GroupExpiration must be greater than zero and not exceed MaxEntryLifetime (" + _options.MaxEntryLifetime + ").");
        }

        Require(call?.SourceVersion is null || operation == EntryOperation.Set, "SourceVersion is accepted only by SetAsync; a factory returns it with CacheFactoryResult.WithSourceVersion.");
        Require(_defaults.SourceVersion is null, "SourceVersion cannot be a cache-wide default.");
        var writeCondition = call?.WriteCondition ?? CacheWriteCondition.Always;
        Require(writeCondition is CacheWriteCondition.Always or CacheWriteCondition.IfNotExists or CacheWriteCondition.IfExists, "WriteCondition has an unknown value.");
        Require(writeCondition == CacheWriteCondition.Always || operation == EntryOperation.Set, "WriteCondition is accepted only by SetAsync.");
        Require(_defaults.WriteCondition is null, "WriteCondition cannot be a cache-wide default.");

        var snapshot = call?.TagSnapshot;
        Require(snapshot is null || operation == EntryOperation.Set, "TagSnapshot is accepted only by SetAsync.");
        var tags = ResolveTags(call?.Tags ?? _defaults.Tags ?? snapshot?.TagNames, snapshot);
        Require(
            snapshot?.GroupName is null || string.Equals(snapshot.GroupName, group, StringComparison.Ordinal),
            "TagSnapshot was captured for group '" + snapshot?.GroupName + "', but the entry's Group differs.");

        return new ResolvedEntryOptions
        {
            Expiration = expiration,
            FreshFor = freshFor,
            SlidingExpiration = sliding,
            NotFoundExpiration = notFoundExpiration,
            Tags = tags,
            TagSnapshot = snapshot,
            UseDistributedLock = call?.UseDistributedLock ?? _defaults.UseDistributedLock ?? RedisCacheDefaults.UseDistributedLock,
            EnableEarlyRefresh = call?.EnableEarlyRefresh ?? _defaults.EnableEarlyRefresh ?? RedisCacheDefaults.EnableEarlyRefresh,
            Group = group,
            GroupExpiration = groupExpiration,
            FailSafeRetention = retention,
            SourceVersion = call?.SourceVersion,
            WriteCondition = writeCondition,
            EnableFailSafe = (freshFor is not null || retention > TimeSpan.Zero) && (call?.EnableFailSafe ?? _defaults.EnableFailSafe ?? RedisCacheDefaults.EnableFailSafe),
            FactoryTimeout = factoryTimeout,
        };
    }

    private string? ResolveGroup(string? group)
    {
        if (group is null)
        {
            return null;
        }

        Require(group.Length > 0, "Group must not be empty.");
        Require(group.Length <= _options.MaxTagLength, "Group exceeds MaxTagLength (" + _options.MaxTagLength + ").");
        return group;
    }

    private IReadOnlyList<string> ResolveTags(IReadOnlyCollection<string>? requested, CacheTagSnapshot? snapshot)
    {
        if (requested is null || requested.Count == 0)
        {
            Require(snapshot is null || snapshot.TagNames.Count == 0, "TagSnapshot must cover the same tags as Tags.");
            return Array.Empty<string>();
        }

        var tags = new List<string>(requested.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tag in requested)
        {
            Require(!string.IsNullOrEmpty(tag), "Tags must not be null or empty.");
            Require(tag.Length <= _options.MaxTagLength, "A tag exceeds MaxTagLength (" + _options.MaxTagLength + ").");
            if (seen.Add(tag))
            {
                tags.Add(tag);
            }
        }

        Require(tags.Count <= _options.MaxTagsPerEntry, "An entry cannot carry more than MaxTagsPerEntry (" + _options.MaxTagsPerEntry + ") tags.");
        Require(snapshot is null || SameTags(seen, snapshot.TagNames), "TagSnapshot must cover the same tags as Tags.");
        return tags;
    }

    private static bool SameTags(HashSet<string> tags, IReadOnlyCollection<string> snapshotTags)
    {
        if (tags.Count != snapshotTags.Count)
        {
            return false;
        }

        foreach (var tag in snapshotTags)
        {
            if (!tags.Contains(tag))
            {
                return false;
            }
        }

        return true;
    }

    private static void RequirePositive(TimeSpan value, string name) => Require(value > TimeSpan.Zero, name + " must be greater than zero.");

    private static void Require(bool condition, string rule)
    {
        if (!condition)
        {
            throw new ArgumentException(rule);
        }
    }
}
