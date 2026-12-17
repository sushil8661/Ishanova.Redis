using System.Buffers.Binary;
using Ishanova.Redis.RedisCache.Internal.Compatibility;
using Ishanova.Redis.RedisCache.Internal.Keys;
using Ishanova.Redis.RedisCache.Internal.Scripts;
using StackExchange.Redis;

namespace Ishanova.Redis.RedisCache.Internal.Entries;

/// <summary>The condition a write is subject to, as <c>entry_write.lua</c> applies it.</summary>
internal enum WriteMode
{
    /// <summary>Always writes (SetAsync).</summary>
    Unconditional,

    /// <summary>Writes only if the stored state is still the observed one (load-then-write).</summary>
    IfVersion,

    /// <summary>Writes only if no live entry exists.</summary>
    IfNotExists,

    /// <summary>Writes only if a live entry exists.</summary>
    IfExists,
}

/// <summary>Why <c>entry_write.lua</c> did not write.</summary>
internal enum WriteRejection
{
    None,

    /// <summary>The stored version is not the one the load observed.</summary>
    Superseded,

    /// <summary>The stored entry has a higher source version.</summary>
    OutdatedSourceVersion,

    /// <summary>The write condition (if-not-exists, if-exists) was not met.</summary>
    ConditionNotMet,

    /// <summary>The key holds a value written by another client.</summary>
    ForeignValue,

    Deadline,
}

/// <summary>The decoded reply of <c>entry_write.lua</c>.</summary>
internal readonly struct EntryWriteReply
{
    public EntryWriteReply(VersionToken newToken, WriteRejection rejection, bool replacedLive = false)
    {
        NewToken = newToken;
        Rejection = rejection;
        ReplacedLive = replacedLive;
    }

    /// <summary>Whether the write replaced a live value (an update) rather than creating one (an add).</summary>
    public bool ReplacedLive { get; }

    public bool Written => Rejection == WriteRejection.None;

    public VersionToken NewToken { get; }

    public WriteRejection Rejection { get; }
}

/// <summary>The arguments of one <c>entry_write.lua</c> call.</summary>
internal readonly struct EntryWriteCommand
{
    public EntryWriteCommand(WriteMode mode, EntryState expectedState, long ttlMs, byte[] envelope, long? sourceVersion, bool reportReplacement = false, long fenceMs = 0)
    {
        FenceMs = fenceMs;
        ReportReplacement = reportReplacement;
        Mode = mode;
        ExpectedState = expectedState;
        TtlMs = ttlMs;
        Envelope = envelope;
        SourceVersion = sourceVersion;
    }

    public WriteMode Mode { get; }

    public EntryState ExpectedState { get; }

    /// <summary>The physical TTL: the logical lifetime plus the retention period.</summary>
    public long TtlMs { get; }

    public byte[] Envelope { get; }

    public long? SourceVersion { get; }

    /// <summary>Whether the script reports if a live value was replaced (costs one PTTL; only for Added/Updated events).</summary>
    public bool ReportReplacement { get; }

    public long FenceMs { get; }
}

/// <summary>
/// The entry and lease commands (§8). Methods only send commands; the caller decides what to pipeline and how failures
/// are handled (through <c>RedisExecutor</c>). Synchronous variants exist for the synchronous API surface and share the
/// argument and reply handling with their asynchronous counterparts.
/// </summary>
internal static class EntryStore
{
    private const string UnconditionalMode = "u";
    private const string IfVersionMode = "v";
    private const string IfNotExistsMode = "n";
    private const string IfExistsMode = "x";

    /// <summary>Reads value and PTTL atomically. Returns (null, -2) for a missing key.</summary>
    public static async Task<(byte[]? Value, long PttlMs)> ReadAsync(IDatabaseAsync database, string entryKey) =>
        ParseRead(await LuaScripts.EvaluateAsync(database, LuaScripts.EntryRead, FencedKeys(entryKey), Array.Empty<RedisValue>()).ConfigureAwait(false));

    public static (byte[]? Value, long PttlMs) Read(IDatabase database, string entryKey) =>
        ParseRead(LuaScripts.Evaluate(database, LuaScripts.EntryRead, FencedKeys(entryKey), Array.Empty<RedisValue>()));

    public static async Task<EntryWriteReply> WriteAsync(IDatabaseAsync database, EntryKeys keys, EntryWriteCommand command, string? markerOwner) =>
        ParseWrite(await LuaScripts.EvaluateAsync(database, LuaScripts.EntryWrite, WriteKeys(keys.EntryKey, command, markerOwner is null ? null : keys.LeaseKey), WriteArguments(command, markerOwner)).ConfigureAwait(false));

    public static EntryWriteReply Write(IDatabase database, string entryKey, EntryWriteCommand command) =>
        ParseWrite(LuaScripts.Evaluate(database, LuaScripts.EntryWrite, WriteKeys(entryKey, command, null), WriteArguments(command, null)));

    /// <summary>Replaces the entry with a tombstone. Returns <see langword="null"/> when the key holds a value written by another client, which is left untouched.</summary>
    public static async Task<VersionToken?> RemoveAsync(IDatabaseAsync database, string entryKey, long tombstoneTtlMs) =>
        ParseRemove(await LuaScripts.EvaluateAsync(database, LuaScripts.EntryRemove, Keys(entryKey), RemoveArguments(tombstoneTtlMs)).ConfigureAwait(false));

    /// <summary>The synchronous counterpart of <see cref="RemoveAsync"/>.</summary>
    public static VersionToken? Remove(IDatabase database, string entryKey, long tombstoneTtlMs) =>
        ParseRemove(LuaScripts.Evaluate(database, LuaScripts.EntryRemove, Keys(entryKey), RemoveArguments(tombstoneTtlMs)));

    /// <summary>Replaces the entry with a tombstone carrying its own token, if it still holds <paramref name="expected"/>.</summary>
    public static Task<RedisResult> DeleteIfVersion(IDatabaseAsync database, string entryKey, VersionToken expected, long tombstoneTtlMs) =>
        LuaScripts.EvaluateAsync(database, LuaScripts.EntryDeleteIfVersion, Keys(entryKey), new RedisValue[] { expected.ToString(), tombstoneTtlMs });

    /// <param name="database">The database.</param>
    /// <param name="entryKey">The entry.</param>
    /// <param name="envelope">The version to touch.</param>
    /// <param name="capMs">The longest physical TTL allowed: the remaining lifetime of the entry's group context (limitation 5).</param>
    public static Task<RedisResult> Touch(IDatabaseAsync database, string entryKey, EntryEnvelope envelope, long capMs = long.MaxValue) =>
        LuaScripts.EvaluateAsync(database, LuaScripts.EntryTouch, Keys(entryKey), TouchArguments(envelope, capMs));

    public static bool TouchNow(IDatabase database, string entryKey, EntryEnvelope envelope, long capMs = long.MaxValue) =>
        (long)LuaScripts.Evaluate(database, LuaScripts.EntryTouch, Keys(entryKey), TouchArguments(envelope, capMs)) == 1;

    /// <summary>
    /// Sets the remaining lifetime of the version described by <paramref name="envelope"/>. For non-sliding entries the
    /// original-TTL field is rewritten as well, so freshness restarts with the new lifetime.
    /// </summary>
    public static async Task<bool> ExpireAsync(IDatabaseAsync database, string entryKey, EntryEnvelope envelope, long ttlMs, long capMs = long.MaxValue) =>
        (long)await LuaScripts.EvaluateAsync(database, LuaScripts.EntryExpire, Keys(entryKey), ExpireArguments(envelope, ttlMs, capMs)).ConfigureAwait(false) == 1;

    public static bool Expire(IDatabase database, string entryKey, EntryEnvelope envelope, long ttlMs, long capMs = long.MaxValue) =>
        (long)LuaScripts.Evaluate(database, LuaScripts.EntryExpire, Keys(entryKey), ExpireArguments(envelope, ttlMs, capMs)) == 1;

    /// <summary>Acquires a lease with SET NX PX (§10.6). The lease only reduces duplicate work; it never guards correctness.</summary>
    public static Task<bool> TryAcquireLease(IDatabaseAsync database, string leaseKey, string owner, TimeSpan ttl) =>
        database.StringSetAsync(leaseKey, owner, ttl, When.NotExists);

    /// <summary>Releases a lease only if this owner still holds it.</summary>
    public static Task<RedisResult> ReleaseLease(IDatabaseAsync database, string leaseKey, string owner) =>
        LuaScripts.EvaluateAsync(database, LuaScripts.LeaseRelease, Keys(leaseKey), new RedisValue[] { owner });

    /// <summary>Renews a lease only if this owner still holds it; <see langword="false"/> when it was lost.</summary>
    public static async Task<bool> ExtendLease(IDatabaseAsync database, string leaseKey, string owner, TimeSpan ttl) =>
        (long)await LuaScripts.EvaluateAsync(database, LuaScripts.LeaseExtend, Keys(leaseKey), new RedisValue[] { owner, (long)ttl.TotalMilliseconds }).ConfigureAwait(false) == 1;

    // Suffixes after the hash tag share the entry's Cluster slot. Only capped writes create a shadow token.
    private static RedisKey[] FencedKeys(string key) => new RedisKey[] { key, CacheKeyBuilder.GroupFenceKey(key) };

    private static RedisKey[] WriteKeys(string key, EntryWriteCommand command, string? leaseKey) =>
        leaseKey is not null ? new RedisKey[] { key, CacheKeyBuilder.GroupFenceKey(key), leaseKey }
        : command.FenceMs > 0 || command.Mode == WriteMode.IfVersion ? FencedKeys(key) : Keys(key);

    private static RedisKey[] Keys(string key) => new RedisKey[] { key };

    private static (byte[]? Value, long PttlMs) ParseRead(RedisResult reply)
    {
        var parts = ScriptReplies.Array(reply, 2);
        return ((byte[]?)parts[0], (long)parts[1]);
    }

    private static RedisValue[] WriteArguments(EntryWriteCommand command, string? markerOwner) => new RedisValue[]
    {
        ModeArgument(command.Mode),
        command.ExpectedState.ScriptArgument,
        VersionToken.NewIncarnation(),
        command.TtlMs,
        command.Envelope,
        command.SourceVersion is long version ? EnvelopeLayout.EncodeSourceVersion(version) : string.Empty,
        command.ReportReplacement ? "1" : string.Empty,
        markerOwner ?? string.Empty,
        command.FenceMs,
    };

    private static string ModeArgument(WriteMode mode) => mode switch
    {
        WriteMode.IfVersion => IfVersionMode,
        WriteMode.IfNotExists => IfNotExistsMode,
        WriteMode.IfExists => IfExistsMode,
        _ => UnconditionalMode,
    };

    private static EntryWriteReply ParseWrite(RedisResult reply)
    {
        var parts = ScriptReplies.Array(reply, 3);
        if ((long)parts[0] == 1)
        {
            return new EntryWriteReply(ScriptReplies.ParseToken((string?)parts[1]), WriteRejection.None, parts.Length > 3 && (long)parts[3] == 1);
        }

        var reason = parts.Length > 3 ? (string?)parts[3] : null;
        return new EntryWriteReply(default, reason switch
        {
            "outdated" => WriteRejection.OutdatedSourceVersion,
            "condition" or "lease" => WriteRejection.ConditionNotMet,
            "foreign" => WriteRejection.ForeignValue,
            _ => WriteRejection.Superseded,
        });
    }

    private static VersionToken? ParseRemove(RedisResult reply)
    {
        var text = (string?)reply;
        return string.IsNullOrEmpty(text) ? null : ScriptReplies.ParseToken(text);
    }

    private static RedisValue[] RemoveArguments(long tombstoneTtlMs) => new RedisValue[] { VersionToken.NewIncarnation(), tombstoneTtlMs };

    /// <summary>
    /// The physical TTL and retention of a lifetime change under a group cap: the logical lifetime is kept (capped only by
    /// the group) and only the retention gives way, the same rule as a write (P1-07).
    /// </summary>
    /// <param name="logicalMs">The requested logical lifetime.</param>
    /// <param name="retentionMs">The entry's current retention.</param>
    /// <param name="capMs">The group context's remaining lifetime, or <see cref="long.MaxValue"/>.</param>
    public static (long PhysicalMs, long RetentionMs) CapLifetime(long logicalMs, long retentionMs, long capMs)
    {
        var logical = Math.Min(logicalMs, capMs);
        var retention = Math.Min(retentionMs, capMs - logical);
        return (logical + retention, retention);
    }

    /// <summary>
    /// The physical window keeps the entry's retention period beyond its logical window, so a touched entry still
    /// guards against older loads after its logical expiry (§10.2). When a group cap leaves less room, the stored
    /// retention is lowered with it, so the logical lifetime the readers compute stays the sliding window.
    /// </summary>
    private static RedisValue[] TouchArguments(EntryEnvelope envelope, long capMs)
    {
        var (physicalMs, retentionMs) = CapLifetime(envelope.SlidingMs, envelope.RetentionMs, capMs);
        return new RedisValue[]
        {
            envelope.Token.ToString(),
            physicalMs,
            envelope.CreatedAtMs,
            envelope.MaxLifetimeMs + retentionMs,
            RetentionPatch(envelope, retentionMs),
            EnvelopeLayout.RetentionOffset,
        };
    }

    /// <param name="envelope">The version to change.</param>
    /// <param name="ttlMs">The new logical time-to-live; the retention period is added to it.</param>
    /// <param name="capMs">The longest physical TTL allowed (the group context's remaining lifetime).</param>
    private static RedisValue[] ExpireArguments(EntryEnvelope envelope, long ttlMs, long capMs)
    {
        var (physicalTtlMs, retentionMs) = CapLifetime(ttlMs, envelope.RetentionMs, capMs);
        RedisValue originalTtl = Array.Empty<byte>();
        if (envelope.SlidingMs <= 0)
        {
            var bytes = new byte[sizeof(long)];
            BinaryPrimitives.WriteInt64LittleEndian(bytes, physicalTtlMs);
            originalTtl = bytes;
        }

        return new RedisValue[]
        {
            envelope.Token.ToString(),
            physicalTtlMs,
            originalTtl,
            envelope.CreatedAtMs,
            envelope.MaxLifetimeMs + retentionMs,
            EnvelopeLayout.OriginalTtlOffset,
            RetentionPatch(envelope, retentionMs),
            EnvelopeLayout.RetentionOffset,
        };
    }

    /// <summary>The new retention field (hex) when it changes, or empty to leave the stored field as it is.</summary>
    private static RedisValue RetentionPatch(EntryEnvelope envelope, long retentionMs) =>
        retentionMs == envelope.RetentionMs ? RedisValue.EmptyString : TextEncoding.ToHex16((ulong)retentionMs);
}
