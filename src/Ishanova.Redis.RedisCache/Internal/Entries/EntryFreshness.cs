namespace Ishanova.Redis.RedisCache.Internal.Entries;

/// <summary>Freshness classes of a stored entry (§7.2).</summary>
internal enum FreshnessState
{
    Fresh,
    Stale,

    /// <summary>Past its logical expiry and kept only for fail-safe and the consistency window; never served as a hit.</summary>
    Expired,
}

/// <summary>
/// Classifies freshness from Redis PTTL, never from application clocks: age = original TTL − PTTL (§7.2). An entry is
/// stored for its retention period beyond its logical lifetime, so its logical remaining lifetime is PTTL − retention.
/// </summary>
internal static class EntryFreshness
{
    /// <summary>PTTL reply for a key without an expiry. The library always sets one, so this only happens for foreign keys.</summary>
    private const long NoExpiry = -1;

    /// <summary>The logical remaining lifetime: what the application sees as the entry's time-to-live.</summary>
    public static long LogicalRemainingMs(EntryEnvelope envelope, long pttlMs) =>
        pttlMs == NoExpiry ? pttlMs : pttlMs - envelope.RetentionMs;

    public static FreshnessState Classify(EntryEnvelope envelope, long pttlMs)
    {
        if (pttlMs == NoExpiry)
        {
            return FreshnessState.Fresh;
        }

        if (LogicalRemainingMs(envelope, pttlMs) <= 0)
        {
            return FreshnessState.Expired;
        }

        if (envelope.FreshForMs <= 0 || envelope.SlidingMs > 0)
        {
            return FreshnessState.Fresh;
        }

        var ageMs = envelope.OriginalTtlMs - pttlMs;
        return ageMs < envelope.FreshForMs ? FreshnessState.Fresh : FreshnessState.Stale;
    }

    /// <summary>Time until the next expiry boundary (soft if stale-while-revalidate is used, else hard), for XFetch.</summary>
    public static long RemainingUntilRefreshBoundaryMs(EntryEnvelope envelope, long pttlMs)
    {
        if (envelope.FreshForMs <= 0 || envelope.SlidingMs > 0)
        {
            return LogicalRemainingMs(envelope, pttlMs);
        }

        var ageMs = envelope.OriginalTtlMs - pttlMs;
        return envelope.FreshForMs - ageMs;
    }
}
