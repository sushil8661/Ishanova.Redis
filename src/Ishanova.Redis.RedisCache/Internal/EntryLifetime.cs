using Ishanova.Redis.RedisCache.Internal.Entries;
using Ishanova.Redis.RedisCache.Internal.Keys;

namespace Ishanova.Redis.RedisCache.Internal;

/// <summary>
/// Time-to-live inspection and changes (§9.18). Each reads the entry with its validation first, so an invalidated or
/// removed entry is reported as absent, and changes only the exact version it read: a concurrent write always wins.
/// Failures throw <see cref="CacheUnavailableException"/>, so an outage is never mistaken for an absent entry.
/// </summary>
internal sealed class EntryLifetime
{
    private static readonly IReadOnlyList<string> s_noTags = Array.Empty<string>();

    private readonly CacheContext _context;

    public EntryLifetime(CacheContext context)
    {
        _context = context;
    }

    public async ValueTask<TimeSpan?> GetTimeToLiveAsync(EntryKeys keys, CancellationToken cancellationToken)
    {
        var raw = await ReadLiveAsync("ttl", keys, cancellationToken).ConfigureAwait(false);
        return raw.LiveEnvelope is { } envelope ? TimeSpan.FromMilliseconds(EntryFreshness.LogicalRemainingMs(envelope, raw.PttlMs)) : null;
    }

    public async ValueTask<bool> SetTimeToLiveAsync(EntryKeys keys, TimeSpan timeToLive, CancellationToken cancellationToken)
    {
        if (timeToLive <= TimeSpan.Zero || timeToLive > _context.Options.MaxEntryLifetime)
        {
            throw new ArgumentOutOfRangeException(nameof(timeToLive), timeToLive, "The time-to-live must be positive and must not exceed MaxEntryLifetime.");
        }

        var raw = await ReadLiveAsync("expire", keys, cancellationToken).ConfigureAwait(false);
        if (raw.LiveEnvelope is not { } envelope)
        {
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var ttlMs = (long)timeToLive.TotalMilliseconds;
        var capMs = long.MaxValue;
        var changed = await _context.Redis
            .RunOrThrowAsync("expire", async database =>
            {
                capMs = await CacheContext.GroupLifetimeCapAsync(database, _context.Keys, envelope).ConfigureAwait(false);
                return await EntryStore.ExpireAsync(database, keys.EntryKey, envelope, ttlMs, capMs).ConfigureAwait(false);
            }, cancellationToken)
            .ConfigureAwait(false);
        if (changed)
        {
            _context.Writer.RecordExtendedMembership(keys.EntryKey, envelope, raw.PttlMs, EntryStore.CapLifetime(ttlMs, envelope.RetentionMs, capMs).PhysicalMs);
        }

        if (changed)
        {
            // L1 copies carry the old freshness; dropping them makes the next read observe the change.
            _context.LocalCache?.Remove(keys.EntryKey);
        }

        return changed;
    }

    public async ValueTask<bool> TouchAsync(EntryKeys keys, CancellationToken cancellationToken)
    {
        var raw = await ReadLiveAsync("touch", keys, cancellationToken).ConfigureAwait(false);
        if (raw.LiveEnvelope is not { } envelope)
        {
            return false;
        }

        if (envelope.SlidingMs <= 0)
        {
            return true;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var capMs = long.MaxValue;
        var reply = await _context.Redis
            .RunOrThrowAsync("touch", async database =>
            {
                capMs = await CacheContext.GroupLifetimeCapAsync(database, _context.Keys, envelope).ConfigureAwait(false);
                return await EntryStore.Touch(database, keys.EntryKey, envelope, capMs).ConfigureAwait(false);
            }, cancellationToken)
            .ConfigureAwait(false);
        var touched = (long)reply == 1;
        if (touched)
        {
            _context.Writer.RecordExtendedMembership(keys.EntryKey, envelope, raw.PttlMs, EntryStore.CapLifetime(envelope.SlidingMs, envelope.RetentionMs, capMs).PhysicalMs);
        }

        return touched;
    }


    /// <summary>Whether a servable value exists (fresh or stale; not-found answers do not count). Nothing is deserialized.</summary>
    public async ValueTask<bool> ExistsAsync(EntryKeys keys, CancellationToken cancellationToken)
    {
        var raw = await ReadLiveAsync("exists", keys, cancellationToken).ConfigureAwait(false);
        return raw.LiveEnvelope is { Kind: EntryKind.Value };
    }

    /// <summary>The synchronous counterpart of <see cref="ExistsAsync"/>, using synchronous Redis calls.</summary>
    public bool Exists(EntryKeys keys) =>
        _context.Redis.RunOrThrow("exists", database => _context.Reader.ReadRaw(database, keys)).LiveEnvelope is { Kind: EntryKind.Value };

    /// <summary>The synchronous counterpart of <see cref="GetTimeToLiveAsync"/>.</summary>
    public TimeSpan? GetTimeToLive(EntryKeys keys)
    {
        var raw = _context.Redis.RunOrThrow("ttl", database => _context.Reader.ReadRaw(database, keys));
        return raw.LiveEnvelope is { } envelope ? TimeSpan.FromMilliseconds(EntryFreshness.LogicalRemainingMs(envelope, raw.PttlMs)) : null;
    }

    /// <summary>The synchronous counterpart of <see cref="SetTimeToLiveAsync"/>.</summary>
    public bool SetTimeToLive(EntryKeys keys, TimeSpan timeToLive)
    {
        if (timeToLive <= TimeSpan.Zero || timeToLive > _context.Options.MaxEntryLifetime)
        {
            throw new ArgumentOutOfRangeException(nameof(timeToLive), timeToLive, "The time-to-live must be positive and must not exceed MaxEntryLifetime.");
        }

        var raw = _context.Redis.RunOrThrow("expire", database => _context.Reader.ReadRaw(database, keys));
        if (raw.LiveEnvelope is not { } envelope)
        {
            return false;
        }

        var ttlMs = (long)timeToLive.TotalMilliseconds;
        var capMs = long.MaxValue;
        var changed = _context.Redis.RunOrThrow("expire", database =>
        {
            capMs = CacheContext.GroupLifetimeCap(database, _context.Keys, envelope);
            return EntryStore.Expire(database, keys.EntryKey, envelope, ttlMs, capMs);
        });
        if (changed)
        {
            _context.Writer.RecordExtendedMembership(keys.EntryKey, envelope, raw.PttlMs, EntryStore.CapLifetime(ttlMs, envelope.RetentionMs, capMs).PhysicalMs);
        }

        if (changed)
        {
            _context.LocalCache?.Remove(keys.EntryKey);
        }

        return changed;
    }
    /// <summary>The synchronous counterpart of <see cref="TouchAsync"/>, for <c>IDistributedCache.Refresh</c>.</summary>
    public bool Touch(EntryKeys keys)
    {
        var raw = _context.Redis.RunOrThrow("touch", database => _context.Reader.ReadRaw(database, keys));
        if (raw.LiveEnvelope is not { } envelope)
        {
            return false;
        }

        if (envelope.SlidingMs <= 0)
        {
            return true;
        }

        var capMs = long.MaxValue;
        var touched = _context.Redis.RunOrThrow("touch", database =>
        {
            capMs = CacheContext.GroupLifetimeCap(database, _context.Keys, envelope);
            return EntryStore.TouchNow(database, keys.EntryKey, envelope, capMs);
        });
        if (touched)
        {
            _context.Writer.RecordExtendedMembership(keys.EntryKey, envelope, raw.PttlMs, EntryStore.CapLifetime(envelope.SlidingMs, envelope.RetentionMs, capMs).PhysicalMs);
        }

        return touched;
    }

    /// <summary>Reads without side effects (no sliding touch, no L1 fill), so inspecting an entry does not change it.</summary>
    private ValueTask<RawEntryRead> ReadLiveAsync(string operation, EntryKeys keys, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _context.Redis.RunOrThrowAsync(operation, database => _context.Reader.ReadRawAsync(database, keys, s_noTags), cancellationToken);
    }
}
