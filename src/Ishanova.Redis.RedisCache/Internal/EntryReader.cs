using Ishanova.Redis.RedisCache.Internal.Entries;
using Ishanova.Redis.RedisCache.Internal.Keys;
using Ishanova.Redis.RedisCache.Internal.Local;
using Ishanova.Redis.RedisCache.Serialization;
using StackExchange.Redis;

namespace Ishanova.Redis.RedisCache.Internal;

/// <summary>An entry as read from Redis and validated, before it is typed.</summary>
internal readonly struct RawEntryRead
{
    public RawEntryRead(byte[]? value, EnvelopeReadResult decoded, SnapshotValidity validity, long pttlMs)
    {
        Value = value;
        Decoded = decoded;
        Validity = validity;
        PttlMs = pttlMs;
    }

    /// <summary>The stored bytes, or <see langword="null"/> when the key is absent.</summary>
    public byte[]? Value { get; }

    public EnvelopeReadResult Decoded { get; }

    public SnapshotValidity Validity { get; }

    public long PttlMs { get; }

    /// <summary>
    /// The envelope of a value or not-found entry that is within its logical lifetime and whose snapshot is not
    /// hard-invalidated.
    /// </summary>
    public EntryEnvelope? LiveEnvelope =>
        Decoded.Envelope is { Kind: not EntryKind.Tombstone } envelope
        && Validity != SnapshotValidity.Invalid
        && EntryFreshness.LogicalRemainingMs(envelope, PttlMs) > 0
            ? envelope
            : null;
}

/// <summary>
/// The read path of ARCHITECTURE.md §9.1: L1, then one pipelined round trip for the entry plus its epoch shards (and
/// known tags in Strict mode), validation, freshness, and best-effort side effects (lazy delete, sliding touch, LRU, L1).
/// Redis being unavailable reads as a miss carrying the failure reason; reads never throw for that.
/// </summary>
internal sealed class EntryReader
{
    /// <summary>Sliding entries are touched only when less than 90% of the window remains, so reads do not write every time.</summary>
    private const double SlidingTouchThresholdRatio = 0.9;

    private readonly CacheContext _context;

    public EntryReader(CacheContext context)
    {
        _context = context;
    }

    public async ValueTask<EntryRead<T>> ReadAsync<T>(EntryKeys keys, IReadOnlyList<string> knownTagKeys, bool allowLocal)
    {
        if (allowLocal && _context.LocalCache is { } localCache && localCache.TryGet(keys.EntryKey, out var localEntry))
        {
            var localRead = await TryReadLocalAsync<T>(keys, localCache, localEntry).ConfigureAwait(false);
            if (localRead is not null)
            {
                return localRead;
            }
        }

        var call = await _context.Redis.TryAsync("read", database => ReadRawAsync(database, keys, knownTagKeys)).ConfigureAwait(false);
        return call.Succeeded ? Complete<T>(keys, call.Value) : EntryRead<T>.Unavailable(call.Failure!.ReadFailure);
    }

    /// <summary>The synchronous counterpart of <see cref="ReadAsync{T}"/>. The L1 cache is used only when validating its entry needs no Redis call.</summary>
    public EntryRead<T> Read<T>(EntryKeys keys)
    {
        if (_context.LocalCache is { } localCache && localCache.TryGet(keys.EntryKey, out var localEntry))
        {
            var validation = _context.Redis.Try("validate-local", database => ValidateLocal(database, keys, localCache, localEntry));
            if (validation.Succeeded && validation.Value is { } localRead)
            {
                return Interpret<T>(keys, localRead, CacheValueSource.LocalCache);
            }
        }

        var call = _context.Redis.Try("read", database => ReadRaw(database, keys));
        return call.Succeeded ? Complete<T>(keys, call.Value) : EntryRead<T>.Unavailable(call.Failure!.ReadFailure);
    }

    /// <summary>
    /// Sends the entry read and its version reads without awaiting first, so a caller can pipeline other commands (a
    /// lease, a capture) into the same round trip (§9.2 step 5.1).
    /// </summary>
    public async Task<RawEntryRead> ReadRawAsync(IDatabase database, EntryKeys keys, IReadOnlyList<string> knownTagKeys)
    {
        var entryRead = EntryStore.ReadAsync(database, keys.EntryKey);
        var prefetched = _context.Validator.IsStrict ? Prefetch(database, keys, knownTagKeys) : null;
        try
        {
            var (value, pttl) = await entryRead.ConfigureAwait(false);
            if (value is null)
            {
                return new RawEntryRead(null, default, SnapshotValidity.Invalid, pttl);
            }

            var decoded = EntryEnvelopeCodec.Read(value);
            if (decoded.Envelope is not { Kind: not EntryKind.Tombstone } envelope)
            {
                return new RawEntryRead(value, decoded, SnapshotValidity.Invalid, pttl);
            }

            var validity = await _context.Validator
                .ValidateAsync(database, envelope.Snapshot, keys.ScopeEpochKey, keys.TenantEpochKey, prefetched)
                .ConfigureAwait(false);
            return new RawEntryRead(value, decoded, validity, pttl);
        }
        finally
        {
            ObserveUnused(prefetched);
        }
    }

    /// <summary>Types a raw read, applies freshness, and runs the hit side effects (sliding touch, LRU, L1).</summary>
    public EntryRead<T> Complete<T>(EntryKeys keys, RawEntryRead raw)
    {
        var read = Interpret<T>(keys, raw, CacheValueSource.RedisCache);
        if (read.Envelope is not null && read.IsServable)
        {
            AfterRedisHit(keys, read.Envelope, raw.Value!, raw.PttlMs, raw.Validity);
        }

        return read;
    }

    /// <summary>The synchronous counterpart of <see cref="ReadRawAsync"/>, for entry-only reads.</summary>
    public RawEntryRead ReadRaw(IDatabase database, EntryKeys keys)
    {
        var (value, pttl) = EntryStore.Read(database, keys.EntryKey);
        if (value is null)
        {
            return new RawEntryRead(null, default, SnapshotValidity.Invalid, pttl);
        }

        var decoded = EntryEnvelopeCodec.Read(value);
        if (decoded.Envelope is not { Kind: not EntryKind.Tombstone } envelope)
        {
            return new RawEntryRead(value, decoded, SnapshotValidity.Invalid, pttl);
        }

        var validity = _context.Validator.Validate(database, envelope.Snapshot, keys.ScopeEpochKey, keys.TenantEpochKey);
        return new RawEntryRead(value, decoded, validity, pttl);
    }

    /// <summary>
    /// Starts the version-key reads in the same pipeline as the entry read (§9.1 step 2). The epoch shards are always
    /// known from the key; tags are known when the caller passed them.
    /// </summary>
    private static Dictionary<string, Task<RedisValue>> Prefetch(IDatabaseAsync database, EntryKeys keys, IReadOnlyList<string> knownTagKeys)
    {
        var reads = new Dictionary<string, Task<RedisValue>>(StringComparer.Ordinal);
        if (keys.ScopeEpochKey is not null)
        {
            reads[keys.ScopeEpochKey] = database.StringGetAsync(keys.ScopeEpochKey);
        }

        if (keys.TenantEpochKey is not null)
        {
            reads[keys.TenantEpochKey] = database.StringGetAsync(keys.TenantEpochKey);
        }

        foreach (var tagKey in knownTagKeys)
        {
            if (!reads.ContainsKey(tagKey))
            {
                reads[tagKey] = database.StringGetAsync(tagKey);
            }
        }

        return reads;
    }

    private async Task<EntryRead<T>?> TryReadLocalAsync<T>(EntryKeys keys, LocalCache localCache, LocalEntry localEntry)
    {
        // L1 requires Bounded mode (§5.3), so validation normally uses only the local tag cache and costs no round trip.
        var validation = await _context.Redis.TryAsync(
            "validate-local",
            database => ValidateLocalAsync(database, keys, localCache, localEntry)).ConfigureAwait(false);
        if (!validation.Succeeded || validation.Value is not { } raw)
        {
            return null;
        }

        var read = Interpret<T>(keys, raw, CacheValueSource.LocalCache);
        return read.IsServable ? read : null;
    }

    private async Task<RawEntryRead?> ValidateLocalAsync(IDatabase database, EntryKeys keys, LocalCache localCache, LocalEntry localEntry)
    {
        var decoded = EntryEnvelopeCodec.Read(localEntry.Envelope);
        if (decoded.Envelope is not { Kind: not EntryKind.Tombstone } envelope)
        {
            localCache.Remove(keys.EntryKey);
            return null;
        }

        var validity = await _context.Validator.ValidateAsync(database, envelope.Snapshot, keys.ScopeEpochKey, keys.TenantEpochKey, null).ConfigureAwait(false);
        return AcceptLocal(keys, localCache, localEntry, decoded, validity);
    }

    private RawEntryRead? ValidateLocal(IDatabase database, EntryKeys keys, LocalCache localCache, LocalEntry localEntry)
    {
        var decoded = EntryEnvelopeCodec.Read(localEntry.Envelope);
        if (decoded.Envelope is not { Kind: not EntryKind.Tombstone } envelope)
        {
            localCache.Remove(keys.EntryKey);
            return null;
        }

        var validity = _context.Validator.Validate(database, envelope.Snapshot, keys.ScopeEpochKey, keys.TenantEpochKey);
        return AcceptLocal(keys, localCache, localEntry, decoded, validity);
    }

    private static RawEntryRead? AcceptLocal(EntryKeys keys, LocalCache localCache, LocalEntry localEntry, EnvelopeReadResult decoded, SnapshotValidity validity)
    {
        var pttl = localCache.EstimatePttlMs(localEntry);
        if (validity == SnapshotValidity.Invalid || decoded.Envelope is null || EntryFreshness.LogicalRemainingMs(decoded.Envelope, pttl) <= 0)
        {
            localCache.Remove(keys.EntryKey);
            return null;
        }

        return new RawEntryRead(localEntry.Envelope, decoded, validity, pttl);
    }

    private EntryRead<T> Interpret<T>(EntryKeys keys, RawEntryRead raw, CacheValueSource source)
    {
        if (raw.Value is null)
        {
            return EntryRead<T>.Miss(EntryState.Absent);
        }

        var decoded = raw.Decoded;
        var envelope = decoded.Envelope;
        if (envelope is null)
        {
            _context.ReportInvalidPayload(keys.EntryKey, decoded.InvalidReason!);
            return EntryRead<T>.Miss(decoded.State);
        }

        if (envelope.Kind == EntryKind.Tombstone)
        {
            return EntryRead<T>.Miss(decoded.State);
        }

        if (envelope.TypeFingerprint != TypeFingerprint<T>.Value || envelope.SerializerFingerprint != _context.Payloads.FingerprintFor<T>())
        {
            _context.ReportInvalidPayload(keys.EntryKey, envelope.TypeFingerprint != TypeFingerprint<T>.Value ? "type_mismatch" : "serializer_mismatch");
            return EntryRead<T>.Miss(decoded.State);
        }

        if (raw.Validity == SnapshotValidity.Invalid)
        {
            _context.Metrics.TagValidationRejected();
            var stale = envelope.Token;
            _context.Background.Run("lazy-delete", database => EntryStore.DeleteIfVersion(database, keys.EntryKey, stale, _context.TombstoneTtlMs));
            return EntryRead<T>.Miss(decoded.State);
        }

        var freshness = EntryFreshness.Classify(envelope, raw.PttlMs);
        if (envelope.Kind == EntryKind.NotFound)
        {
            // A soft-invalidated or expired negative entry is not served: "not found" is the answer most likely to have changed.
            return raw.Validity == SnapshotValidity.SoftStale || freshness == FreshnessState.Expired
                ? EntryRead<T>.Miss(decoded.State)
                : new EntryRead<T>(ReadStatus.NotFound, source, default, envelope, decoded.State, raw.PttlMs);
        }

        if (!_context.Payloads.TryDecode<T>(envelope.Payload, envelope.IsCompressed, out var typedValue, out var error))
        {
            _context.ReportInvalidPayload(keys.EntryKey, "deserialization_failed", error);
            return EntryRead<T>.Miss(decoded.State);
        }

        var status = freshness switch
        {
            FreshnessState.Expired => ReadStatus.Expired,
            FreshnessState.Fresh when raw.Validity == SnapshotValidity.Current => ReadStatus.Fresh,
            _ => ReadStatus.Stale,
        };
        return new EntryRead<T>(status, source, typedValue, envelope, decoded.State, raw.PttlMs);
    }

    private void AfterRedisHit(EntryKeys keys, EntryEnvelope envelope, byte[] value, long pttlMs, SnapshotValidity validity)
    {
        if (envelope.SlidingMs > 0 && EntryFreshness.LogicalRemainingMs(envelope, pttlMs) < envelope.SlidingMs * SlidingTouchThresholdRatio)
        {
            _context.Background.Run("sliding-touch", async database =>
            {
                var capMs = await CacheContext.GroupLifetimeCapAsync(database, _context.Keys, envelope).ConfigureAwait(false);
                if ((long)await EntryStore.Touch(database, keys.EntryKey, envelope, capMs).ConfigureAwait(false) == 1)
                {
                    _context.Writer.RecordExtendedMembership(keys.EntryKey, envelope, pttlMs, EntryStore.CapLifetime(envelope.SlidingMs, envelope.RetentionMs, capMs).PhysicalMs);
                }
            });
        }

        if (_context.Lru is { } lru)
        {
            _context.Background.Run("lru-touch", async database =>
            {
                var evicted = await lru.TouchAsync(database, keys.EntryKey).ConfigureAwait(false);
                _context.UnlinkEvicted(database, evicted);
            });
        }

        // Soft-stale entries are about to be refreshed; keeping them out of L1 lets the refreshed value replace them sooner.
        if (validity == SnapshotValidity.Current)
        {
            _context.LocalCache?.Set(keys.EntryKey, value, envelope.Token, pttlMs);
        }
    }

    /// <summary>Observes every prefetched read, so failures of reads the validation did not need are not reported as unobserved.</summary>
    private static void ObserveUnused(Dictionary<string, Task<RedisValue>>? prefetched)
    {
        if (prefetched is null)
        {
            return;
        }

        foreach (var read in prefetched.Values)
        {
            _ = read.ContinueWith(static task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
}
