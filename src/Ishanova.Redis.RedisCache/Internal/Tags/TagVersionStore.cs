using Ishanova.Redis.RedisCache.Internal.Entries;
using Ishanova.Redis.RedisCache.Internal.Scripts;
using StackExchange.Redis;

namespace Ishanova.Redis.RedisCache.Internal.Tags;

/// <summary>
/// Commands on tag and epoch version keys (§9.5, §9.14). Both kinds use the same scripts. Each method only sends
/// commands; callers start several before awaiting, so they are pipelined into one round trip (§9.2 step 2).
/// </summary>
internal static class TagVersionStore
{
    /// <summary>Extra lifetime of version keys beyond <c>MaxEntryLifetime</c>, so they always outlive the entries that captured them.</summary>
    public static readonly TimeSpan VersionKeyLifetimeMargin = TimeSpan.FromHours(1);

    private const string HardMode = "h";
    private const string SoftMode = "s";
    private const string KeepLifetimeFlag = "k";

    /// <summary>Returns the current token of a version key, creating it with a fresh incarnation if missing.</summary>
    public static Task<RedisResult> Capture(IDatabaseAsync database, string versionKey, long ttlMs) =>
        LuaScripts.EvaluateAsync(database, LuaScripts.TagCapture, new RedisKey[] { versionKey }, new RedisValue[] { VersionToken.NewIncarnation(), ttlMs });

    /// <summary>The synchronous counterpart of <see cref="Capture"/>.</summary>
    public static RedisResult CaptureSync(IDatabase database, string versionKey, long ttlMs) =>
        LuaScripts.Evaluate(database, LuaScripts.TagCapture, new RedisKey[] { versionKey }, new RedisValue[] { VersionToken.NewIncarnation(), ttlMs });

    /// <summary>
    /// Advances a version key to a token that differs from every earlier token. A soft invalidation keeps the replaced
    /// token as servable-stale (see <see cref="VersionKeyValue"/>).
    /// </summary>
    /// <param name="database">The database.</param>
    /// <param name="versionKey">The tag, epoch or group-context version key.</param>
    /// <param name="ttlMs">The lifetime of a key created by this call, and the minimum lifetime of an existing one.</param>
    /// <param name="soft">Whether entries captured before stay servable as stale.</param>
    /// <param name="keepLifetime">
    /// Whether an existing key keeps its remaining lifetime: a fixed-lifetime group context must not be extended by an
    /// invalidation.
    /// </param>
    public static Task<RedisResult> Invalidate(IDatabaseAsync database, string versionKey, long ttlMs, bool soft = false, bool keepLifetime = false) =>
        LuaScripts.EvaluateAsync(
            database,
            LuaScripts.TagInvalidate,
            new RedisKey[] { versionKey },
            new RedisValue[] { VersionToken.NewIncarnation(), ttlMs, soft ? SoftMode : HardMode, keepLifetime ? KeepLifetimeFlag : string.Empty });

    /// <summary>
    /// Captures a snapshot for one entry: its scope-epoch shard (unless scope invalidation is disabled), its
    /// tenant-epoch shard (tenant entries), its tags and its group context. Runs before the factory (G-T4). All captures
    /// are sent before the first await, so they share one round trip.
    /// </summary>
    public static async Task<VersionSnapshot> CaptureSnapshotAsync(
        IDatabaseAsync database,
        string? scopeEpochKey,
        string? tenantEpochKey,
        VersionKeySet versions,
        VersionKeyLifetimes lifetimes)
    {
        var scopeEpoch = scopeEpochKey is null ? null : Capture(database, scopeEpochKey, lifetimes.VersionKeyTtlMs);
        var tenantEpoch = tenantEpochKey is null ? null : Capture(database, tenantEpochKey, lifetimes.VersionKeyTtlMs);
        var tags = new Task<RedisResult>[versions.TagIds.Length];
        for (var i = 0; i < tags.Length; i++)
        {
            tags[i] = Capture(database, versions.TagKeys[i], lifetimes.VersionKeyTtlMs);
        }

        var group = versions.GroupKey is null ? null : CaptureGroup(database, versions, lifetimes);

        var tagVersions = tags.Length == 0 ? VersionSnapshot.NoTags : new TagVersion[tags.Length];
        for (var i = 0; i < tags.Length; i++)
        {
            ((TagVersion[])tagVersions)[i] = new TagVersion(versions.TagIds[i], ScriptReplies.ParseToken(await tags[i].ConfigureAwait(false)));
        }

        var scopeToken = scopeEpoch is null ? default : ScriptReplies.ParseToken(await scopeEpoch.ConfigureAwait(false));
        var tenantToken = tenantEpoch is null ? default : ScriptReplies.ParseToken(await tenantEpoch.ConfigureAwait(false));
        return group is null
            ? new VersionSnapshot(scopeToken, tenantToken, tagVersions)
            : WithGroup(scopeToken, tenantToken, tagVersions, versions.GroupId!, await group.ConfigureAwait(false));
    }

    /// <summary>The synchronous counterpart of <see cref="CaptureSnapshotAsync"/>; each capture is its own round trip.</summary>
    public static VersionSnapshot CaptureSnapshot(
        IDatabase database,
        string? scopeEpochKey,
        string? tenantEpochKey,
        VersionKeySet versions,
        VersionKeyLifetimes lifetimes)
    {
        var tagVersions = versions.TagIds.Length == 0 ? VersionSnapshot.NoTags : new TagVersion[versions.TagIds.Length];
        for (var i = 0; i < versions.TagIds.Length; i++)
        {
            ((TagVersion[])tagVersions)[i] = new TagVersion(versions.TagIds[i], ScriptReplies.ParseToken(CaptureSync(database, versions.TagKeys[i], lifetimes.VersionKeyTtlMs)));
        }

        var scopeToken = scopeEpochKey is null ? default : ScriptReplies.ParseToken(CaptureSync(database, scopeEpochKey, lifetimes.VersionKeyTtlMs));
        var tenantToken = tenantEpochKey is null ? default : ScriptReplies.ParseToken(CaptureSync(database, tenantEpochKey, lifetimes.VersionKeyTtlMs));
        if (versions.GroupKey is null)
        {
            return new VersionSnapshot(scopeToken, tenantToken, tagVersions);
        }

        var group = LuaScripts.Evaluate(database, LuaScripts.GroupCapture, new RedisKey[] { versions.GroupKey }, GroupCaptureArguments(versions, lifetimes));
        return WithGroup(scopeToken, tenantToken, tagVersions, versions.GroupId!, group);
    }

    /// <summary>Returns the group context's token and remaining lifetime, creating the context if it is missing (§9.5a).</summary>
    private static Task<RedisResult> CaptureGroup(IDatabaseAsync database, VersionKeySet versions, VersionKeyLifetimes lifetimes) =>
        LuaScripts.EvaluateAsync(database, LuaScripts.GroupCapture, new RedisKey[] { versions.GroupKey! }, GroupCaptureArguments(versions, lifetimes));

    private static RedisValue[] GroupCaptureArguments(VersionKeySet versions, VersionKeyLifetimes lifetimes) => new RedisValue[]
    {
        VersionToken.NewIncarnation(),
        versions.GroupLifetimeMs,
        lifetimes.MaxEntryLifetimeMs,
        lifetimes.VersionKeyTtlMs,
    };

    private static VersionSnapshot WithGroup(VersionToken scopeToken, VersionToken tenantToken, IReadOnlyList<TagVersion> tags, string groupId, RedisResult groupReply)
    {
        var parts = ScriptReplies.Array(groupReply, 2);
        var group = new TagVersion(groupId, ScriptReplies.ParseToken(parts[0]));
        return new VersionSnapshot(scopeToken, tenantToken, tags, group, (long)parts[1]);
    }
}

/// <summary>The lifetimes version keys are created and renewed with.</summary>
internal readonly struct VersionKeyLifetimes
{
    public VersionKeyLifetimes(long versionKeyTtlMs, long maxEntryLifetimeMs)
    {
        VersionKeyTtlMs = versionKeyTtlMs;
        MaxEntryLifetimeMs = maxEntryLifetimeMs;
    }

    /// <summary>Tags, epochs and renewing group contexts: <c>MaxEntryLifetime</c> + 1 hour, so they outlive every entry.</summary>
    public long VersionKeyTtlMs { get; }

    public long MaxEntryLifetimeMs { get; }
}
