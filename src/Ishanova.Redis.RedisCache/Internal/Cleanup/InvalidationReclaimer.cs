using Ishanova.Redis.RedisCache.Internal.Diagnostics;
using Ishanova.Redis.RedisCache.Internal.Entries;
using Ishanova.Redis.RedisCache.Internal.Semantic;
using Ishanova.Redis.RedisCache.Internal.Tags;
using StackExchange.Redis;

namespace Ishanova.Redis.RedisCache.Internal.Cleanup;

/// <summary>
/// Active cleanup after tag invalidations (§9.7). Reads only this scope's job stream and deletes only entries whose
/// recorded version is still stored, so it can never remove a newer value. Jobs are idempotent: duplicate or concurrent
/// workers (several processes, a shared scope) are wasteful but safe.
/// </summary>
internal sealed class InvalidationReclaimer : IDisposable
{
    private const string ConsumerGroup = "reclaimers";

    /// <summary>Jobs read per poll. Small, because the read is non-blocking and each job may touch many buckets.</summary>
    private const int JobsPerRead = 10;

    private const string BusyGroupError = "BUSYGROUP";
    private const string NoGroupError = "NOGROUP";

    private readonly CacheContext _context;
    private readonly string _consumer = Environment.MachineName + ":" + Guid.NewGuid().ToString("N");
    private CancellationTokenSource? _stopping;
    private Task? _loop;
    private bool _groupReady;
    private long _pendingJobs;

    public InvalidationReclaimer(CacheContext context)
    {
        _context = context;
    }

    /// <summary>Jobs read but not yet acknowledged across all consumers, as of the last poll.</summary>
    public long PendingJobs => Interlocked.Read(ref _pendingJobs);

    /// <summary>
    /// How long the job stream lives after its last job (§6.2). Jobs refer to entries that live at most
    /// <see cref="RedisCacheOptions.MaxEntryLifetime"/>, so an idle stream is useless after that.
    /// </summary>
    public static TimeSpan StreamLifetime(RedisCacheOptions options) => options.MaxEntryLifetime + TagVersionStore.VersionKeyLifetimeMargin;

    public void Start(CancellationToken cancellationToken)
    {
        if (_loop is not null)
        {
            return;
        }

        _stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _context.ShutdownToken);
        _loop = Task.Run(() => RunAsync(_stopping.Token), CancellationToken.None);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_loop is null || _stopping is null)
        {
            return;
        }

        _stopping.Cancel();
        var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (cancellationToken.Register(static state => ((TaskCompletionSource<bool>)state!).TrySetResult(true), stopped))
        {
            await Task.WhenAny(_loop, stopped.Task).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        _stopping?.Cancel();
        _stopping?.Dispose();
    }

    private async Task RunAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PollOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is RedisException or InvalidOperationException)
            {
                if (exception.Message.Contains(NoGroupError))
                {
                    // The stream expired with its group; recreate both on the next poll.
                    _groupReady = false;
                }

                Log.ReclaimJobFailed(_context.Logger, _context.Name, exception);
            }

            try
            {
                await Task.Delay(_context.Options.Reclaim.PollInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task PollOnceAsync(CancellationToken cancellationToken)
    {
        if (_context.Redis.IsDegraded)
        {
            return;
        }

        var multiplexer = await _context.Connection.GetAsync().ConfigureAwait(false);
        var database = multiplexer.GetDatabase();
        var stream = _context.Keys.ReclaimStream;
        await EnsureGroupAsync(database, stream).ConfigureAwait(false);

        // Crash recovery: jobs another consumer read but never acknowledged.
        var claimed = await database.StreamAutoClaimAsync(
            stream, ConsumerGroup, _consumer, (long)_context.Options.Reclaim.ClaimIdleTimeout.TotalMilliseconds, "0-0", JobsPerRead).ConfigureAwait(false);
        await ProcessAsync(database, stream, claimed.ClaimedEntries, cancellationToken).ConfigureAwait(false);

        // Non-blocking read: a blocking XREADGROUP would stall the shared multiplexer.
        var entries = await database.StreamReadGroupAsync(stream, ConsumerGroup, _consumer, StreamPosition.NewMessages, JobsPerRead).ConfigureAwait(false);
        await ProcessAsync(database, stream, entries, cancellationToken).ConfigureAwait(false);

        var pending = await database.StreamPendingAsync(stream, ConsumerGroup).ConfigureAwait(false);
        Interlocked.Exchange(ref _pendingJobs, pending.PendingMessageCount);
    }

    private async Task EnsureGroupAsync(IDatabase database, string stream)
    {
        if (_groupReady)
        {
            return;
        }

        // Creating the group can create the stream, which would then never expire: it gets the lifetime that enqueuing a
        // job also sets, in the same transaction, so no stream exists without one even if the process stops in between.
        // HasNoExpiry never shortens the lifetime of a stream that already has jobs.
        var transaction = database.CreateTransaction();
        var createGroup = transaction.StreamCreateConsumerGroupAsync(stream, ConsumerGroup, StreamPosition.Beginning, createStream: true);
        var setLifetime = transaction.KeyExpireAsync(stream, StreamLifetime(_context.Options), ExpireWhen.HasNoExpiry);
        await transaction.ExecuteAsync().ConfigureAwait(false);
        await setLifetime.ConfigureAwait(false);
        try
        {
            await createGroup.ConfigureAwait(false);
        }
        catch (RedisServerException exception) when (exception.Message.Contains(BusyGroupError))
        {
            // Another process created the group first.
        }

        _groupReady = true;
    }

    private async Task ProcessAsync(IDatabase database, string stream, StreamEntry[] entries, CancellationToken cancellationToken)
    {
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Invalidator.TryParseReclaimJob(entry, out var tagId, out var token))
            {
                var reclaimed = await ReclaimTagAsync(database, tagId, token, cancellationToken).ConfigureAwait(false);
                if (reclaimed > 0)
                {
                    _context.Metrics.EntriesReclaimed(reclaimed);
                    Log.EntriesReclaimed(_context.Logger, _context.Name, reclaimed);
                }
            }

            // Malformed jobs are acknowledged too, so they are not retried forever.
            await database.StreamAcknowledgeAsync(stream, ConsumerGroup, entry.Id).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Deletes members captured before the invalidation (score &lt; V). Members that match the tag's current token are
    /// still valid (the key was recreated with a new incarnation) and are skipped; offset paging moves past them.
    /// </summary>
    private async Task<int> ReclaimTagAsync(IDatabase database, string tagId, VersionToken invalidatedAt, CancellationToken cancellationToken)
    {
        var current = (string?)await database.StringGetAsync(_context.Keys.TagKey(tagId)).ConfigureAwait(false);
        var hasCurrent = VersionKeyValue.TryParse(current, out var currentValue);
        var currentToken = currentValue.Current;
        var batchSize = _context.Options.Reclaim.BatchSize;
        var reclaimed = 0;

        foreach (var bucketKey in _context.Membership.BucketKeysFor(tagId))
        {
            var skipped = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var members = await database.SortedSetRangeByScoreWithScoresAsync(
                    bucketKey, double.NegativeInfinity, invalidatedAt.Counter, Exclude.Stop, Order.Ascending, skipped, batchSize).ConfigureAwait(false);
                if (members.Length == 0)
                {
                    break;
                }

                var processed = new List<RedisValue>(members.Length);
                foreach (var member in members)
                {
                    if (!MembershipIndex.TryParse((string)member.Element!, out var parsed))
                    {
                        processed.Add(member.Element);
                        continue;
                    }

                    if (hasCurrent && parsed.TagIncarnation == currentToken.Incarnation && (long)member.Score == currentToken.Counter)
                    {
                        skipped++;
                        continue;
                    }

                    reclaimed += await DeleteIfVersionAsync(database, parsed).ConfigureAwait(false);
                    processed.Add(member.Element);
                }

                if (processed.Count > 0)
                {
                    await database.SortedSetRemoveAsync(bucketKey, processed.ToArray()).ConfigureAwait(false);
                }

                if (members.Length < batchSize)
                {
                    break;
                }
            }
        }

        return reclaimed;
    }

    /// <summary>
    /// Semantic documents are reclaimed even by a cache instance that never registered semantic caching: another instance
    /// (or an earlier configuration) may have written them, and their hints reach every instance (P2-09). The store needs
    /// only the context, never the engine, embedding generator or search module.
    /// </summary>
    private SemanticStore SemanticStore => _context.Semantic?.Store ?? (_semanticStore ??= new SemanticStore(_context));

    private SemanticStore? _semanticStore;

    private async Task<int> DeleteIfVersionAsync(IDatabase database, MembershipMember member)
    {
        var result = member.Kind == MembershipIndex.SemanticKind
            ? await SemanticStore.DeleteIfVersion(database, member.Key, member.Token).ConfigureAwait(false)
            : await EntryStore.DeleteIfVersion(database, member.Key, member.Token, _context.TombstoneTtlMs).ConfigureAwait(false);
        return (long)result == 1 ? 1 : 0;
    }
}
