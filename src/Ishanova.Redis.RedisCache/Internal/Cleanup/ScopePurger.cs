using Ishanova.Redis.RedisCache.Internal.Diagnostics;
using Ishanova.Redis.RedisCache.Internal.Keys;
using StackExchange.Redis;

namespace Ishanova.Redis.RedisCache.Internal.Cleanup;

/// <summary>
/// Operator-initiated memory reclamation for one scope or tenant (§9.15). It invalidates first, so correctness never
/// depends on the purge finishing; then it walks the keyspace with SCAN on every primary and unlinks matching keys at a
/// bounded rate. Never uses FLUSHDB, FLUSHALL or KEYS. Cost: O(keys in the database), maintenance only.
/// </summary>
internal sealed class ScopePurger
{
    private readonly CacheContext _context;

    public ScopePurger(CacheContext context)
    {
        _context = context;
    }

    public async ValueTask<CachePurgeResult> PurgeAsync(string? tenant, CancellationToken cancellationToken)
    {
        var started = _context.TimeProvider.GetTimestamp();
        if (_context.Keys.ScopeInvalidationEnabled)
        {
            // Readers stop seeing the scope before deletion starts. Without scope epochs, deletion is the only effect.
            await _context.Invalidator.InvalidateAsync(_context.Invalidator.EpochTargets(tenant), isEpoch: true, soft: false, cancellationToken).ConfigureAwait(false);
        }

        // Every Redis call goes through the executor, so failures are classified, feed the circuit breaker and reach the
        // caller as CacheUnavailableException, never as a raw StackExchange.Redis exception.
        var servers = await _context.Redis
            .RunOnConnectionOrThrowAsync("purge", multiplexer => Task.FromResult(multiplexer.GetServers()), cancellationToken)
            .ConfigureAwait(false);
        var progress = new PurgeProgress(_context, started);
        var completed = true;
        try
        {
            foreach (var server in servers)
            {
                if (server.IsReplica)
                {
                    continue;
                }

                if (!server.IsConnected)
                {
                    // Keys on an unreachable primary stay until their TTL; the result reports an incomplete purge.
                    completed = false;
                    continue;
                }

                foreach (var pattern in _context.Keys.PurgePatterns(tenant))
                {
                    await PurgeServerAsync(server, pattern, tenant, progress, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller stopped the deletion phase: the documented result is an incomplete purge with the progress made
            // so far, not an exception (P3-03). Redis failures still propagate.
            completed = false;
        }

        var duration = _context.TimeProvider.GetElapsedTime(started);
        Log.PurgeFinished(_context.Logger, _context.Name, progress.Scanned, progress.Deleted, duration, completed);
        return new CachePurgeResult(progress.Scanned, progress.Deleted, duration, completed);
    }

    private async Task PurgeServerAsync(IServer server, string pattern, string? tenant, PurgeProgress progress, CancellationToken cancellationToken)
    {
        var endpoint = server.EndPoint.ToString() ?? string.Empty;
        var cursor = "0";
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            var scanCursor = cursor;
            var reply = await _context.Redis
                .RunOnConnectionOrThrowAsync("purge-scan", _ => server.ExecuteAsync("SCAN", scanCursor, "MATCH", pattern, "COUNT", _context.Options.Maintenance.PurgeScanCount), cancellationToken)
                .ConfigureAwait(false);
            var parts = (RedisResult[])reply!;
            cursor = (string?)parts[0] ?? "0";
            var keys = (string[]?)parts[1] ?? Array.Empty<string>();

            var owned = Array.FindAll(keys, key => IsOwnedKey(key, tenant));
            if (owned.Length > 0)
            {
                // One UNLINK per key, pipelined: keys from one SCAN page can belong to different hash slots.
                await _context.Redis
                    .RunOrThrowAsync("purge-unlink", async database =>
                    {
                        await Task.WhenAll(Array.ConvertAll(owned, key => database.ExecuteAsync("UNLINK", (RedisKey)key))).ConfigureAwait(false);
                        return true;
                    }, cancellationToken)
                    .ConfigureAwait(false);
            }

            progress.Add(keys.Length, owned.Length);
            Log.PurgeProgress(_context.Logger, _context.Name, endpoint, progress.Scanned, progress.Deleted, cursor);
            await progress.ThrottleAsync(cancellationToken).ConfigureAwait(false);
        }
        while (cursor != "0");
    }

    /// <summary>
    /// SCAN patterns are a first filter. For tenant purges the identifier is confirmed by parsing, because a glob can also
    /// match text inside another tenant's key value.
    /// </summary>
    private bool IsOwnedKey(string key, string? tenant)
    {
        if (!_context.Keys.IsPurgeable(key, tenantPurge: tenant is not null))
        {
            return false;
        }

        if (tenant is null)
        {
            return true;
        }

        var open = key.IndexOf('{', _context.Keys.ScopePrefix.Length);
        if (open < 0)
        {
            return false;
        }

        foreach (var prefix in CacheKeyBuilder.TenantIdentifierPrefixes(tenant))
        {
            if (string.CompareOrdinal(key, open + 1, prefix, 0, prefix.Length) == 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Counts work and keeps deletions under <c>PurgeMaxKeysPerSecond</c>.</summary>
    private sealed class PurgeProgress
    {
        private readonly CacheContext _context;
        private readonly long _started;

        public PurgeProgress(CacheContext context, long started)
        {
            _context = context;
            _started = started;
        }

        public long Scanned { get; private set; }

        public long Deleted { get; private set; }

        public void Add(int scanned, int deleted)
        {
            Scanned += scanned;
            Deleted += deleted;
        }

        public Task ThrottleAsync(CancellationToken cancellationToken)
        {
            var earliest = TimeSpan.FromSeconds((double)Deleted / _context.Options.Maintenance.PurgeMaxKeysPerSecond);
            var ahead = earliest - _context.TimeProvider.GetElapsedTime(_started);
            return ahead > TimeSpan.Zero ? Task.Delay(ahead, cancellationToken) : Task.CompletedTask;
        }
    }
}
