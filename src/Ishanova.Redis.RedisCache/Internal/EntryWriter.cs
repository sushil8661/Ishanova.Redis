using Ishanova.Redis.RedisCache.Internal.Cleanup;
using Ishanova.Redis.RedisCache.Internal.Compatibility;
using Ishanova.Redis.RedisCache.Internal.Diagnostics;
using Ishanova.Redis.RedisCache.Internal.Coordination;
using Ishanova.Redis.RedisCache.Internal.Entries;
using Ishanova.Redis.RedisCache.Internal.Keys;
using Ishanova.Redis.RedisCache.Internal.Local;
using Ishanova.Redis.RedisCache.Serialization;
using StackExchange.Redis;

namespace Ishanova.Redis.RedisCache.Internal;

/// <summary>A write request: what to store, under which snapshot and condition.</summary>
internal readonly struct EntryWriteRequest
{
    public EntryWriteRequest(
        EntryKeys keys,
        EntryKind kind,
        ResolvedEntryOptions options,
        VersionSnapshot snapshot,
        WriteMode mode,
        EntryState expected,
        int factoryDurationMs,
        long? sourceVersion = null)
    {
        Keys = keys;
        Kind = kind;
        Options = options;
        Snapshot = snapshot;
        Mode = mode;
        Expected = expected;
        FactoryDurationMs = factoryDurationMs;
        SourceVersion = sourceVersion ?? options.SourceVersion;
    }

    public EntryKeys Keys { get; }

    public EntryKind Kind { get; }

    public ResolvedEntryOptions Options { get; }

    public VersionSnapshot Snapshot { get; }

    public WriteMode Mode { get; }

    public EntryState Expected { get; }

    public int FactoryDurationMs { get; }

    /// <summary>The source version of the value: from the factory result for loads, from the options for SetAsync.</summary>
    public long? SourceVersion { get; }

    /// <summary>A <c>SetAsync</c> write: applied according to the call's <see cref="CacheEntryOptions.WriteCondition"/>.</summary>
    public static EntryWriteRequest ForSet(EntryKeys keys, ResolvedEntryOptions options, VersionSnapshot snapshot)
    {
        var mode = options.WriteCondition switch
        {
            CacheWriteCondition.IfNotExists => WriteMode.IfNotExists,
            CacheWriteCondition.IfExists => WriteMode.IfExists,
            _ => WriteMode.Unconditional,
        };
        return new EntryWriteRequest(keys, EntryKind.Value, options, snapshot, mode, EntryState.Absent, factoryDurationMs: 0);
    }
}

/// <summary>
/// The write path (§9.2 step 5.4, §9.3): serialize, apply TTL jitter, run <c>entry_write.lua</c>, then best-effort side
/// effects in one pipeline (membership hints, exact LRU, L1 update and event).
/// </summary>
internal sealed class EntryWriter
{
    private readonly CacheContext _context;

    public EntryWriter(CacheContext context)
    {
        _context = context;
    }

    public async ValueTask<CacheWriteResult> WriteAsync<T>(EntryWriteRequest request, T? value, string? markerOwner = null, LoadDeadline deadline = default)
    {
        if (!TryPrepare(request, value, out var prepared, out var failed))
        {
            return failed;
        }

        var keys = request.Keys;
        var command = prepared.ToCommand(request, _context, ReportsReplacement(request));
        var call = await _context.Redis
            .TryAsync("write", database => deadline.Expired
                ? Task.FromResult(new EntryWriteReply(default, WriteRejection.Deadline))
                : EntryStore.WriteAsync(database, keys, command, markerOwner))
            .ConfigureAwait(false);
        return Complete(request, prepared, command, call);
    }

    /// <summary>The synchronous counterpart of <see cref="WriteAsync{T}"/>; side effects still run in the background.</summary>
    public CacheWriteResult Write<T>(EntryWriteRequest request, T? value)
    {
        if (!TryPrepare(request, value, out var prepared, out var failed))
        {
            return failed;
        }

        var keys = request.Keys;
        var command = prepared.ToCommand(request, _context, ReportsReplacement(request));
        var call = _context.Redis.Try("write", database => EntryStore.Write(database, keys.EntryKey, command));
        return Complete(request, prepared, command, call);
    }

    private bool TryPrepare<T>(EntryWriteRequest request, T? value, out PreparedWrite prepared, out CacheWriteResult failed)
    {
        prepared = default;
        failed = null!;
        var payload = request.Kind == EntryKind.Value
            ? _context.Payloads.Encode(value)
            : EncodedPayload.Success(Array.Empty<byte>(), isCompressed: false);
        if (!payload.Succeeded)
        {
            failed = Report(request.Keys, CacheWriteResult.Failed(payload.Failure, payload.Exception));
            return false;
        }

        var plan = ExpirationPlan.Create(request, _context.Options.JitterRatio, _context.TombstoneTtlMs);
        var envelope = EntryEnvelopeCodec.Write(new EntryEnvelope
        {
            Kind = request.Kind,
            OriginalTtlMs = plan.TtlMs,
            FreshForMs = plan.FreshForMs,
            SlidingMs = plan.SlidingMs,
            MaxLifetimeMs = plan.MaxLifetimeMs,
            RetentionMs = plan.RetentionMs,
            SourceVersion = request.SourceVersion,
            LastFactoryDurationMs = request.FactoryDurationMs,
            TypeFingerprint = TypeFingerprint<T>.Value,
            SerializerFingerprint = _context.Payloads.FingerprintFor<T>(),
            IsCompressed = payload.IsCompressed,
            Snapshot = request.Snapshot,
            Payload = payload.Bytes,
        });
        prepared = new PreparedWrite(plan, envelope);
        return true;
    }

    private CacheWriteResult Complete(EntryWriteRequest request, PreparedWrite prepared, EntryWriteCommand command, Connection.RedisCall<EntryWriteReply> call)
    {
        var keys = request.Keys;
        if (!call.Succeeded)
        {
            return Report(keys, call.Failure!.ToWriteResult());
        }

        var reply = call.Value;
        switch (reply.Rejection)
        {
            case WriteRejection.None:
                var announced = command.ReportReplacement && Announces(request)
                    ? (reply.ReplacedLive ? InvalidationBus.UpdatedKind : InvalidationBus.AddedKind)
                    : InvalidationBus.WrittenKind;
                AfterWrite(keys, request.Snapshot, reply.NewToken, prepared.Envelope, prepared.Plan.TtlMs, announced);
                if (command.ReportReplacement)
                {
                    // Only writes sent while Added/Updated had subscribers know which of the two happened; a handler that
                    // subscribes while a write is in flight starts with the next write.
                    _context.RaiseKeyEvent(reply.ReplacedLive ? CacheEventTypes.Updated : CacheEventTypes.Added, keys, request.Kind == EntryKind.NotFound ? "not_found" : null, request.Options.Group, version: reply.NewToken.ToString());
                }

                return Report(keys, CacheWriteResult.Written);
            case WriteRejection.Deadline:
                return Report(keys, CacheWriteResult.Failed(CacheWriteFailureReason.Timeout));
            case WriteRejection.ConditionNotMet:
                return Report(keys, CacheWriteResult.ConditionNotMet);
            case WriteRejection.ForeignValue:
                return Report(keys, CacheWriteResult.Failed(CacheWriteFailureReason.ForeignValue));
            default:
                return Report(keys, CacheWriteResult.Superseded);
        }
    }

    /// <summary>
    /// Whether the write script must report "added" or "updated": for local Added/Updated handlers, and for writes announced
    /// to other instances. Otherwise the script skips that check (no cost when nobody listens).
    /// </summary>
    private bool ReportsReplacement(EntryWriteRequest request) =>
        _context.Events.IsEnabled(CacheEventTypes.Added | CacheEventTypes.Updated) || Announces(request);

    /// <summary>
    /// Whether a successful write is announced to other instances (<c>Events.EnableWriteNotifications</c>): values with an
    /// application key only, never cached "not found" answers or the library's own initialization markers.
    /// </summary>
    private bool Announces(EntryWriteRequest request) =>
        _context.WriteNotifications && request.Kind == EntryKind.Value && request.Keys.UserKey.Length > 0;

    private void AfterWrite(EntryKeys keys, VersionSnapshot snapshot, VersionToken token, byte[] envelope, long ttlMs, char announced)
    {
        // Tag hints exist only for the reclaimer; without it they would be pure write overhead (L-3). Group hints are always
        // recorded, because they also answer GetGroupMembersAsync (limitation 3).
        var tagHints = _context.Reclaimer is not null && snapshot.Tags.Count > 0;
        var recordMembership = tagHints || snapshot.Group is not null;
        var lru = _context.Lru;
        var localCache = _context.LocalCache;
        var publish = localCache is not null || announced != InvalidationBus.WrittenKind;
        if (recordMembership || lru is not null || publish)
        {
            _context.Background.Run("post-write", database => RunSideEffectsAsync(database, keys, snapshot, token, ttlMs, recordMembership, tagHints, publish ? announced : null));
        }

        localCache?.Set(keys.EntryKey, EnvelopeTokenPatch.WithToken(envelope, token), token, ttlMs);
    }

    private async Task RunSideEffectsAsync(IDatabase database, EntryKeys keys, VersionSnapshot snapshot, VersionToken token, long ttlMs, bool recordMembership, bool tagHints, char? publishKind)
    {
        var membership = recordMembership
            ? _context.Membership.RecordAsync(database, MembershipIndex.EntryKind, keys.EntryKey, token, MembershipOf(snapshot, tagHints), ttlMs)
            : Task.CompletedTask;
        var lruTouch = _context.Lru?.TouchAsync(database, keys.EntryKey);
        // One message serves both purposes: other instances' L1 evicts the key, and, for an announced write, listeners raise
        // Added or Updated. Receivers without write notifications treat the "a"/"u" kinds like "w".
        var published = publishKind is char kind
            ? _context.Bus.PublishAsync(database, _context.Bus.WithOrigin(InvalidationBus.EntryChanged(keys.EntryKey, token), kind))
            : Task.CompletedTask;

        try
        {
            await membership.ConfigureAwait(false);
        }
        catch (RedisException)
        {
            // A lost hint only delays reclamation to TTL (§11.4).
            _context.Metrics.MembershipWriteFailed();
        }

        if (lruTouch is not null)
        {
            _context.UnlinkEvicted(database, await lruTouch.ConfigureAwait(false));
        }

        await published.ConfigureAwait(false);
    }

    private CacheWriteResult Report(EntryKeys keys, CacheWriteResult result)
    {
        _context.Metrics.Write(result);
        if (!result.IsSuccess)
        {
            Log.WriteFailed(_context.Logger, _context.Name, LogKey.Hash(keys.EntryKey), result.ToString());
        }

        return result;
    }

    /// <summary>
    /// After a lifetime extension (TTL change, touch, sliding touch): records the entry's membership hints again when the
    /// new expiry falls into a later bucket than before, so group listings and the reclaimer still find a long-lived
    /// entry (P2-16). Re-recording the same member is idempotent; listings deduplicate a member found in two buckets.
    /// </summary>
    /// <param name="entryKey">The entry key.</param>
    /// <param name="envelope">The version that was extended.</param>
    /// <param name="previousPttlMs">The physical TTL before the extension (as read).</param>
    /// <param name="newPhysicalTtlMs">The physical TTL after it.</param>
    public void RecordExtendedMembership(string entryKey, EntryEnvelope envelope, long previousPttlMs, long newPhysicalTtlMs)
    {
        var tagHints = _context.Reclaimer is not null && envelope.Snapshot.Tags.Count > 0;
        if ((!tagHints && envelope.Snapshot.Group is null) || !_context.Membership.MovesToLaterBucket(previousPttlMs, newPhysicalTtlMs))
        {
            return;
        }

        var members = MembershipOf(envelope.Snapshot, tagHints);
        _context.Background.Run("membership-extend", async database =>
        {
            try
            {
                await _context.Membership.RecordAsync(database, MembershipIndex.EntryKind, entryKey, envelope.Token, members, newPhysicalTtlMs).ConfigureAwait(false);
            }
            catch (RedisException)
            {
                _context.Metrics.MembershipWriteFailed();
            }
        });
    }

    /// <summary>The version keys whose membership buckets record the entry: its tags (with the reclaimer) and its group context.</summary>
    private static IReadOnlyList<TagVersion> MembershipOf(VersionSnapshot snapshot, bool tagHints)
    {
        var tags = tagHints ? snapshot.Tags : VersionSnapshot.NoTags;
        if (snapshot.Group is not { } group)
        {
            return tags;
        }

        var all = new TagVersion[tags.Count + 1];
        for (var i = 0; i < tags.Count; i++)
        {
            all[i] = tags[i];
        }

        all[tags.Count] = group;
        return all;
    }

    /// <summary>A serialized envelope and its TTLs, ready to send.</summary>
    private readonly struct PreparedWrite
    {
        public PreparedWrite(ExpirationPlan plan, byte[] envelope)
        {
            Plan = plan;
            Envelope = envelope;
        }

        public ExpirationPlan Plan { get; }

        public byte[] Envelope { get; }

        public EntryWriteCommand ToCommand(EntryWriteRequest request, CacheContext context, bool reportReplacement)
        {
            // A later touch or TTL change can reduce retention even if the initial write has room for it.
            var fixedGroup = request.Snapshot.GroupRemainingMs is long remaining && remaining <= context.VersionKeyLifetimes.MaxEntryLifetimeMs;
            return new EntryWriteCommand(request.Mode, request.Expected, Plan.TtlMs, Envelope, request.SourceVersion, reportReplacement, fixedGroup ? context.TombstoneTtlMs : 0);
        }
    }

    /// <summary>The TTL fields of a write, with jitter, retention and the group-context bound applied.</summary>
    private readonly struct ExpirationPlan
    {
        private ExpirationPlan(long ttlMs, long freshForMs, long slidingMs, long maxLifetimeMs, long retentionMs)
        {
            TtlMs = ttlMs;
            FreshForMs = freshForMs;
            SlidingMs = slidingMs;
            MaxLifetimeMs = maxLifetimeMs;
            RetentionMs = retentionMs;
        }

        /// <summary>The physical TTL: the logical lifetime plus the retention period.</summary>
        public long TtlMs { get; }

        public long FreshForMs { get; }

        public long SlidingMs { get; }

        public long MaxLifetimeMs { get; }

        /// <summary>How long the entry is kept after its logical expiry.</summary>
        public long RetentionMs { get; }

        /// <summary>
        /// Jitter only shortens TTLs, never extends them, so freshness bounds still hold. The fresh period is scaled by
        /// the same factor, which also spreads soft expiry and keeps it below the hard TTL. Sliding windows are not
        /// jittered: their expiry already depends on access times.
        /// </summary>
        /// <remarks>
        /// Every entry is kept for the consistency window after its logical expiry (G-E5): while it is still stored, a load
        /// that observed an earlier state cannot write, so an expiry can never let an older load replace newer data. Values
        /// are additionally kept for <c>FailSafeRetention</c>. An entry of a fixed-lifetime group context is never stored
        /// longer than the context lives. If the retention is shortened, a separate same-slot tombstone
        /// protects loads that observed absence before this write, even if they belong to a different group.
        /// </remarks>
        public static ExpirationPlan Create(EntryWriteRequest request, double jitterRatio, long consistencyWindowMs)
        {
            var options = request.Options;
            if (request.Kind == EntryKind.NotFound)
            {
                var notFoundMs = Jitter(options.NotFoundExpiration, Factor(jitterRatio));
                return Bounded(request.Snapshot, notFoundMs, 0, 0, 0, consistencyWindowMs);
            }

            var expirationMs = (long)options.Expiration.TotalMilliseconds;
            if (options.SlidingExpiration is TimeSpan sliding)
            {
                var slidingMs = (long)sliding.TotalMilliseconds;
                return Bounded(request.Snapshot, slidingMs, 0, slidingMs, expirationMs, consistencyWindowMs);
            }

            var factor = Factor(jitterRatio);
            var freshForMs = options.FreshFor is TimeSpan fresh ? Jitter(fresh, factor) : 0;
            var retentionMs = consistencyWindowMs + (long)options.FailSafeRetention.TotalMilliseconds;
            return Bounded(request.Snapshot, Jitter(options.Expiration, factor), freshForMs, 0, expirationMs, retentionMs);
        }

        private static ExpirationPlan Bounded(VersionSnapshot snapshot, long logicalMs, long freshForMs, long slidingMs, long maxLifetimeMs, long retentionMs)
        {
            // The logical lifetime is decided first and only the retention gives way to a fixed group lifetime, so the
            // entry expires when it was asked to (or with its group), never earlier and never later (P1-07).
            if (snapshot.GroupRemainingMs is long groupRemainingMs && groupRemainingMs > 0)
            {
                logicalMs = Math.Min(logicalMs, groupRemainingMs);
                retentionMs = Math.Min(retentionMs, groupRemainingMs - logicalMs);
            }

            return new ExpirationPlan(logicalMs + retentionMs, freshForMs, slidingMs, maxLifetimeMs, retentionMs);
        }

        private static double Factor(double jitterRatio) => 1.0 - (ThreadSafeRandom.NextDouble() * jitterRatio);

        private static long Jitter(TimeSpan value, double factor) => Math.Max(1, (long)(value.TotalMilliseconds * factor));
    }
}
