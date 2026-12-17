using Ishanova.Redis.RedisCache.Internal.Cleanup;
using Ishanova.Redis.RedisCache.Internal.Connection;
using Ishanova.Redis.RedisCache.Internal.Diagnostics;
using Ishanova.Redis.RedisCache.Internal.Entries;
using Ishanova.Redis.RedisCache.Internal.Local;
using Ishanova.Redis.RedisCache.Internal.Resilience;
using Ishanova.Redis.RedisCache.Internal.Scripts;
using Ishanova.Redis.RedisCache.Internal.Tags;
using StackExchange.Redis;

namespace Ishanova.Redis.RedisCache.Internal;

/// <summary>A version key to advance, with the name reported to the caller if it fails (a tag name or a shard number).</summary>
internal readonly struct VersionTarget
{
    public VersionTarget(string displayName, string versionKey, string? reclaimTagId, bool isGroup = false)
    {
        DisplayName = displayName;
        VersionKey = versionKey;
        ReclaimTagId = reclaimTagId;
        IsGroup = isGroup;
    }

    public string DisplayName { get; }

    public string VersionKey { get; }

    /// <summary>Set for tags, whose members the reclaimer deletes; epoch shards are not tracked (§9.14).</summary>
    public string? ReclaimTagId { get; }

    /// <summary>A group context: invalidating it keeps its remaining lifetime, so a fixed-lifetime context is never extended.</summary>
    public bool IsGroup { get; }
}

/// <summary>
/// Removes and invalidations (§9.4, §9.5, §9.14). Their failures are never swallowed: callers get an exception. Every
/// acknowledged operation is journaled for failover replay (§12.3.1). Events and reclaim jobs are best-effort.
/// Removes and invalidations are retried after transient failures when <c>InvalidationRetry</c> allows it: repeating
/// them always produces a newer version and never restores data.
/// </summary>
internal sealed class Invalidator
{
    private const string ReclaimTagField = "tag";
    private const string ReclaimIncarnationField = "incarnation";
    private const string ReclaimCounterField = "counter";

    private readonly CacheContext _context;
    private int _replaying;

    public Invalidator(CacheContext context)
    {
        _context = context;
    }

    /// <summary>The version keys of tags, named by tag for error reporting; each tag also gets a reclaim job.</summary>
    public IReadOnlyList<VersionTarget> TagTargets(string? tenant, IReadOnlyCollection<string> tags)
    {
        var targets = new List<VersionTarget>(tags.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tag in tags)
        {
            if (string.IsNullOrEmpty(tag) || tag.Length > _context.Options.MaxTagLength)
            {
                throw new ArgumentException("Tags must be non-empty and not exceed MaxTagLength (" + _context.Options.MaxTagLength + ").", nameof(tags));
            }

            if (seen.Add(tag))
            {
                var tagId = _context.Keys.TagId(tenant, tag);
                targets.Add(new VersionTarget(tag, _context.Keys.TagKey(tagId), tagId));
            }
        }

        return targets;
    }

    /// <summary>The version keys of group contexts, named by group; each also gets a reclaim job for its members.</summary>
    public IReadOnlyList<VersionTarget> GroupTargets(string? tenant, IReadOnlyCollection<string> groups)
    {
        var targets = new List<VersionTarget>(groups.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            if (string.IsNullOrEmpty(group) || group.Length > _context.Options.MaxTagLength)
            {
                throw new ArgumentException("Groups must be non-empty and not exceed MaxTagLength (" + _context.Options.MaxTagLength + ").", nameof(groups));
            }

            if (seen.Add(group))
            {
                var groupId = _context.Keys.GroupId(tenant, group);
                targets.Add(new VersionTarget(group, _context.Keys.GroupKey(groupId), groupId, isGroup: true));
            }
        }

        return targets;
    }

    /// <summary>The epoch shards of the scope (root view) or of one tenant, named by shard number.</summary>
    /// <exception cref="InvalidOperationException">Scope invalidation is disabled (<c>EnableScopeInvalidation</c>).</exception>
    public IReadOnlyList<VersionTarget> EpochTargets(string? tenant)
    {
        if (!_context.Keys.ScopeInvalidationEnabled)
        {
            throw new InvalidOperationException(
                "InvalidateAllAsync is unavailable because cache '" + _context.Name + "' has EnableScopeInvalidation set to false. Use tags, or enable scope invalidation.");
        }

        var keys = _context.Keys.EpochKeysFor(tenant);
        var targets = new VersionTarget[keys.Length];
        for (var shard = 0; shard < keys.Length; shard++)
        {
            targets[shard] = new VersionTarget("epoch-shard-" + shard.ToString(System.Globalization.CultureInfo.InvariantCulture), keys[shard], null);
        }

        return targets;
    }

    public async ValueTask RemoveAsync(string entryKey, CancellationToken cancellationToken)
    {
        var token = await _context.Redis
            .RunOrThrowAsync("remove", database => EntryStore.RemoveAsync(database, entryKey, _context.TombstoneTtlMs), cancellationToken, isRetrySafe: true)
            .ConfigureAwait(false);
        AfterRemove(entryKey, token);
    }

    /// <summary>The synchronous counterpart of <see cref="RemoveAsync"/>, without retries.</summary>
    public void Remove(string entryKey)
    {
        var token = _context.Redis.RunOrThrow("remove", database => EntryStore.Remove(database, entryKey, _context.TombstoneTtlMs));
        AfterRemove(entryKey, token);
    }

    /// <summary>
    /// Removes several entries in one pipelined round trip. Each remove is atomic on its own; the batch is not. A partial
    /// failure throws <see cref="CacheInvalidationException"/> naming the keys by hash, never in plain text.
    /// </summary>
    public async ValueTask RemoveManyAsync(IReadOnlyList<string> entryKeys, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _context.Redis.ThrowIfUnsupported();
        var calls = new Task<RedisCall<VersionToken?>>[entryKeys.Count];
        for (var i = 0; i < calls.Length; i++)
        {
            var entryKey = entryKeys[i];
            calls[i] = _context.Redis
                .TryWithRetryAsync("remove", database => EntryStore.RemoveAsync(database, entryKey, _context.TombstoneTtlMs), cancellationToken)
                .AsTask();
        }

        var failed = new List<string>();
        var succeeded = new List<string>(calls.Length);
        RedisFailure? firstFailure = null;
        for (var i = 0; i < calls.Length; i++)
        {
            var call = await calls[i].ConfigureAwait(false);
            if (call.Succeeded)
            {
                AfterRemove(entryKeys[i], call.Value);
                succeeded.Add(LogKey.Hash(entryKeys[i]));
            }
            else
            {
                failed.Add(LogKey.Hash(entryKeys[i]));
                firstFailure ??= call.Failure;
            }
        }

        ThrowIfIncomplete("Remove", calls.Length, failed, succeeded, firstFailure);
    }

    /// <summary>
    /// Advances every target in one pipelined round trip. Each target is atomic on its own; the set is not (§11.2).
    /// A partial failure throws <see cref="CacheInvalidationException"/> listing what did and did not advance.
    /// </summary>
    /// <param name="targets">The tag or epoch keys to advance.</param>
    /// <param name="isEpoch">Whether the targets are epoch shards (no reclaim jobs, epoch events).</param>
    /// <param name="soft">Whether entries captured before stay servable as stale until refreshed (no reclaim jobs).</param>
    /// <param name="cancellationToken">Checked before sending and between retries.</param>
    public async ValueTask InvalidateAsync(IReadOnlyList<VersionTarget> targets, bool isEpoch, bool soft, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _context.Redis.ThrowIfUnsupported();
        if (targets.Count == 0)
        {
            return;
        }

        var calls = new Task<RedisCall<RedisResult>>[targets.Count];
        for (var i = 0; i < targets.Count; i++)
        {
            var versionKey = targets[i].VersionKey;
            var isGroup = targets[i].IsGroup;
            calls[i] = _context.Redis
                .TryWithRetryAsync("invalidate", database => Invalidate(database, versionKey, isGroup, soft), cancellationToken)
                .AsTask();
        }

        var advanced = new List<(VersionTarget Target, VersionToken Token)>(targets.Count);
        var failed = new List<string>();
        RedisFailure? firstFailure = null;
        for (var i = 0; i < calls.Length; i++)
        {
            var call = await calls[i].ConfigureAwait(false);
            if (call.Succeeded)
            {
                advanced.Add((targets[i], ScriptReplies.ParseToken(call.Value)));
            }
            else
            {
                failed.Add(targets[i].DisplayName);
                firstFailure ??= call.Failure;
            }
        }

        AfterInvalidation(advanced, isEpoch, soft);
        _context.Metrics.Invalidation(failed.Count == 0 ? (soft ? "soft_advanced" : "advanced") : "failed");
        ThrowIfIncomplete("Invalidation", targets.Count, failed, advanced.ConvertAll(item => item.Target.DisplayName), firstFailure);
    }

    /// <summary>
    /// Re-issues journaled removes and invalidations after a connection event (§12.3.1). Each replay creates a new token,
    /// so it can only delete or invalidate. Overlapping triggers coalesce into one replay. Never throws: failures are
    /// logged and counted, and the operations stay journaled for the next connection event inside the window.
    /// </summary>
    public async Task ReplayJournalAsync()
    {
        var journal = _context.Journal;
        if (journal is null || Interlocked.Exchange(ref _replaying, 1) != 0)
        {
            return;
        }

        try
        {
            var replay = journal.GetReplaySet();
            if (replay.Operations.Count == 0 && !replay.Overflowed)
            {
                return;
            }

            foreach (var operation in replay.Operations)
            {
                await ReplayAsync(operation).ConfigureAwait(false);
            }

            if (replay.Overflowed)
            {
                await ReplayOverflowAsync().ConfigureAwait(false);
            }

            _context.Metrics.FailoverReplay("completed");
            Log.FailoverReplayCompleted(_context.Logger, _context.Name, replay.Operations.Count, replay.Overflowed);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _context.Metrics.FailoverReplay("failed");
            Log.FailoverReplayFailed(_context.Logger, _context.Name, exception);
        }
        finally
        {
            Volatile.Write(ref _replaying, 0);
        }
    }

    /// <summary>
    /// Advances one version key. A group context keeps its remaining lifetime; one that no longer exists is created with
    /// the default group lifetime, so the invalidation still yields a token no entry has captured.
    /// </summary>
    private Task<RedisResult> Invalidate(IDatabase database, string versionKey, bool isGroup, bool soft) =>
        isGroup
            ? TagVersionStore.Invalidate(database, versionKey, _context.DefaultGroupLifetimeMs, soft, keepLifetime: true)
            : TagVersionStore.Invalidate(database, versionKey, _context.VersionKeyTtlMs, soft);

    /// <summary>Parses a reclaim job written by <see cref="PublishAndEnqueueAsync"/>.</summary>
    public static bool TryParseReclaimJob(StreamEntry entry, out string tagId, out VersionToken token)
    {
        tagId = (string?)entry[ReclaimTagField] ?? string.Empty;
        token = default;
        var incarnationText = (string?)entry[ReclaimIncarnationField];
        if (tagId.Length == 0
            || incarnationText is null
            || !Compatibility.TextEncoding.TryParseHex16(incarnationText, 0, out var incarnation)
            || !entry[ReclaimCounterField].TryParse(out long counter))
        {
            return false;
        }

        token = new VersionToken(incarnation, counter);
        return true;
    }

    /// <param name="entryKey">The removed entry.</param>
    /// <param name="token">The tombstone's token, or <see langword="null"/> when the key held a value written by another client.</param>
    private void AfterRemove(string entryKey, VersionToken? token)
    {
        if (token is not { } tombstone)
        {
            // Nothing of the cache's was there, so the remove is complete; the foreign value is reported, never deleted (I-17).
            _context.Metrics.Invalidation("foreign_value");
            Log.ForeignValueLeftUntouched(_context.Logger, _context.Name, LogKey.Hash(entryKey));
            return;
        }

        _context.Journal?.Record(new JournalOperation(JournalOperationKind.EntryRemove, new[] { entryKey }));
        _context.Metrics.Invalidation("removed");
        _context.LocalCache?.Remove(entryKey);

        var lru = _context.Lru;
        _context.Background.Run("remove-events", database => Task.WhenAll(
            _context.Bus.PublishAsync(database, _context.Bus.WithOrigin(InvalidationBus.EntryChanged(entryKey, tombstone), InvalidationBus.RemovedKind)),
            lru is null ? Task.CompletedTask : lru.RemoveAsync(database, entryKey)));
    }

    /// <summary>
    /// A single-part operation that failed throws <see cref="CacheUnavailableException"/>; a multi-part operation that
    /// failed in part or in full throws <see cref="CacheInvalidationException"/> listing both sides.
    /// </summary>
    private void ThrowIfIncomplete(string operation, int total, List<string> failed, List<string> succeeded, RedisFailure? firstFailure)
    {
        if (firstFailure is null)
        {
            return;
        }

        _context.Redis.ThrowIfUnsupported();
        if (total == 1)
        {
            throw RedisExecutor.ToUnavailableException(operation, firstFailure);
        }

        throw new CacheInvalidationException(
            operation + " was confirmed for " + succeeded.Count + " of " + total + " targets: " + firstFailure.Describe() + ".",
            failed,
            succeeded,
            firstFailure.Exception);
    }

    private async Task ReplayAsync(JournalOperation operation)
    {
        foreach (var key in operation.Keys)
        {
            switch (operation.Kind)
            {
                case JournalOperationKind.EntryRemove:
                    await _context.Redis
                        .RunOrThrowAsync("replay-remove", database => EntryStore.RemoveAsync(database, key, _context.TombstoneTtlMs), CancellationToken.None)
                        .ConfigureAwait(false);
                    break;
                case JournalOperationKind.SemanticRemove:
                    await _context.Semantic!.Store
                        .ReplayRemoveAsync(key)
                        .ConfigureAwait(false);
                    break;
                case JournalOperationKind.VersionInvalidation:
                case JournalOperationKind.SoftVersionInvalidation:
                    var soft = operation.Kind == JournalOperationKind.SoftVersionInvalidation;
                    await _context.Redis
                        .RunOrThrowAsync("replay-invalidate", database => Invalidate(database, key, _context.Keys.IsGroupKey(key), soft), CancellationToken.None)
                        .ConfigureAwait(false);
                    _context.Bus.ApplyLocally(InvalidationBus.EpochsAdvanced(new[] { key }));
                    break;
            }
        }
    }

    /// <summary>
    /// Operations were dropped from the journal, so their keys are unknown: invalidate the whole scope. Without scope
    /// epochs that is impossible; the loss is logged so operators can re-issue invalidations.
    /// </summary>
    private async Task ReplayOverflowAsync()
    {
        if (!_context.Keys.ScopeInvalidationEnabled)
        {
            Log.FailoverJournalOverflowUnrecoverable(_context.Logger, _context.Name);
            return;
        }

        await ReplayAsync(new JournalOperation(JournalOperationKind.VersionInvalidation, _context.Keys.EpochKeysFor(null))).ConfigureAwait(false);
    }

    private void AfterInvalidation(List<(VersionTarget Target, VersionToken Token)> advanced, bool isEpoch, bool soft)
    {
        if (advanced.Count == 0)
        {
            return;
        }

        var versionKeys = advanced.ConvertAll(item => item.Target.VersionKey);
        var kind = soft ? JournalOperationKind.SoftVersionInvalidation : JournalOperationKind.VersionInvalidation;
        _context.Journal?.Record(new JournalOperation(kind, versionKeys));

        var events = new List<string>(advanced.Count);
        if (isEpoch)
        {
            events.Add(_context.Bus.WithOrigin(InvalidationBus.EpochsAdvanced(versionKeys), soft ? InvalidationBus.SoftKind : InvalidationBus.HardKind));
        }
        else
        {
            foreach (var (target, token) in advanced)
            {
                events.Add(_context.Bus.WithOrigin(InvalidationBus.TagInvalidated(target.VersionKey, token), soft ? InvalidationBus.SoftKind : InvalidationBus.HardKind));
            }
        }

        foreach (var message in events)
        {
            _context.Bus.ApplyLocally(message);
        }

        // Softly invalidated entries stay servable until refreshed, so they are not reclaimed; they expire by TTL or are
        // replaced by their refresh.
        var reclaim = soft ? new List<(VersionTarget Target, VersionToken Token)>() : advanced;
        _context.Background.Run("invalidation-events", database => PublishAndEnqueueAsync(database, events, reclaim));
    }

    private async Task PublishAndEnqueueAsync(IDatabase database, List<string> events, List<(VersionTarget Target, VersionToken Token)> advanced)
    {
        var commands = new List<Task>(events.Count + advanced.Count + 1);
        foreach (var message in events)
        {
            commands.Add(_context.Bus.PublishAsync(database, message));
        }

        var reclaim = _context.Options.Reclaim;
        var enqueued = false;
        if (reclaim.Enabled)
        {
            foreach (var (target, token) in advanced)
            {
                if (target.ReclaimTagId is null)
                {
                    continue;
                }

                enqueued = true;
                commands.Add(database.StreamAddAsync(
                    _context.Keys.ReclaimStream,
                    new[]
                    {
                        new NameValueEntry(ReclaimTagField, target.ReclaimTagId),
                        new NameValueEntry(ReclaimIncarnationField, Compatibility.TextEncoding.ToHex16(token.Incarnation)),
                        new NameValueEntry(ReclaimCounterField, token.Counter),
                    },
                    maxLength: reclaim.StreamMaxLength,
                    useApproximateMaxLength: true));
            }

            if (enqueued)
            {
                commands.Add(database.KeyExpireAsync(_context.Keys.ReclaimStream, InvalidationReclaimer.StreamLifetime(_context.Options)));
            }
        }

        try
        {
            await Task.WhenAll(commands).ConfigureAwait(false);
        }
        catch (RedisException exception) when (enqueued)
        {
            // The invalidation itself succeeded; only cleanup is delayed until TTL (§9.5 step 3).
            _context.Metrics.ReclaimEnqueueFailed();
            Log.ReclaimEnqueueFailed(_context.Logger, _context.Name, exception);
        }
    }
}
