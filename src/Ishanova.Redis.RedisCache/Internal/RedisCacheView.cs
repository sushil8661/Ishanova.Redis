using Ishanova.Redis.RedisCache.Internal.Compatibility;
using Ishanova.Redis.RedisCache.Internal.Coordination;
using Ishanova.Redis.RedisCache.Internal.Entries;
using Ishanova.Redis.RedisCache.Internal.Keys;
using Ishanova.Redis.RedisCache.Internal.Tags;
using StackExchange.Redis;

namespace Ishanova.Redis.RedisCache.Internal;

/// <summary>
/// The <see cref="IRedisCache"/> implementation: a lightweight view of one named cache, either the root view or a tenant
/// view. Views are cheap and stateless; all state lives in the shared <see cref="CacheContext"/>. This class validates
/// arguments, records operation timings, and delegates to the components that own each behaviour.
/// </summary>
/// <remarks>Named <c>RedisCacheView</c> because <c>RedisCache</c> is also this package's namespace.</remarks>
internal sealed class RedisCacheView : IRedisCache
{
    private static readonly IReadOnlyList<string> s_noTags = Array.Empty<string>();

    /// <summary>Optimistic attempts of a functional update before it reports SupersededByNewerVersion.</summary>
    private const int MaxUpdateAttempts = 8;

    private readonly CacheContext _context;
    private readonly string? _tenant;

    public RedisCacheView(CacheContext context, string? tenant)
    {
        _context = context;
        _tenant = tenant;
        Scope = tenant is null ? context.ScopeInfo : context.ScopeInfo with { TenantId = tenant };
    }

    public CacheScopeInfo Scope { get; }

    public RedisCacheEvents Events => _context.Events;

    public ValueTask<CacheInitializationResult> InitializeAsync<T>(
        CacheInitializationSource<T> source,
        CacheInitializationOptions? options = null,
        IProgress<CacheInitializationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(source, nameof(source));
        options ??= new CacheInitializationOptions();
        if (string.IsNullOrEmpty(options.Name) || options.Name.Length > _context.Options.MaxTagLength)
        {
            throw new ArgumentException("CacheInitializationOptions.Name must be non-empty and not exceed MaxTagLength (" + _context.Options.MaxTagLength + ").", nameof(options));
        }

        if (options.MaxReportedFailures is < 0 or > 10_000)
        {
            throw new ArgumentException("CacheInitializationOptions.MaxReportedFailures must be from 0 to 10000.", nameof(options));
        }

        if (options.DuplicateKeys is not (CacheDuplicateKeyHandling.Overwrite or CacheDuplicateKeyHandling.Skip or CacheDuplicateKeyHandling.Fail))
        {
            throw new ArgumentException("CacheInitializationOptions.DuplicateKeys has an unknown value.", nameof(options));
        }

        EnsureUsable();
        return _context.Initializer.InitializeAsync(_tenant, source, options, progress, cancellationToken);
    }

    /// <summary>Identifies the cache and tenant a <see cref="CacheTagSnapshot"/> was captured for.</summary>
    private string SnapshotOwner => _context.Keys.ScopeSegment + "|" + _tenant;

    public async ValueTask<CacheResult<T>> GetAsync<T>(string key, CancellationToken cancellationToken = default)
    {
        var keys = EntryKeysFor(key);
        cancellationToken.ThrowIfCancellationRequested();
        var timer = _context.StartOperation("get");
        try
        {
            var read = await _context.Reader.ReadAsync<T>(keys, s_noTags, allowLocal: true).WaitAsync(cancellationToken).ConfigureAwait(false);
            _context.Metrics.Request("get", read.MetricResult);
            _context.RaiseReadEvents(keys, read);
            _context.ThrowIfReadFailed("get", read.Failure);
            return read.ToResult();
        }
        finally
        {
            timer.Stop();
        }
    }

    public CacheResult<T> Get<T>(string key)
    {
        var keys = EntryKeysFor(key);
        var timer = _context.StartOperation("get");
        try
        {
            var read = _context.Reader.Read<T>(keys);
            _context.Metrics.Request("get", read.MetricResult);
            _context.RaiseReadEvents(keys, read);
            _context.ThrowIfReadFailed("get", read.Failure);
            return read.ToResult();
        }
        finally
        {
            timer.Stop();
        }
    }

    public async ValueTask<IReadOnlyDictionary<string, CacheResult<T>>> GetManyAsync<T>(IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default)
    {
        var distinct = DistinctKeys(keys, nameof(keys));
        cancellationToken.ThrowIfCancellationRequested();
        var timer = _context.StartOperation("get_many");
        try
        {
            return await InBatchesAsync(distinct, batch => _context.Bulk.GetManyAsync<T>(_tenant, batch, cancellationToken).AsTask()).ConfigureAwait(false);
        }
        finally
        {
            timer.Stop();
        }
    }

    public ValueTask<CacheResult<T>> GetOrCreateAsync<T>(
        string key,
        Func<CancellationToken, ValueTask<T>> factory,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(factory, nameof(factory));

        return GetOrCreateAsync<T>(key, AsResultFactory(factory), options, cancellationToken);
    }

    public async ValueTask<CacheResult<T>> GetOrCreateAsync<T>(
        string key,
        Func<CacheFactoryContext, CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ValidateKey(key);
        Guard.NotNull(factory, nameof(factory));
        cancellationToken.ThrowIfCancellationRequested();
        var timer = _context.StartOperation("get_or_create");
        try
        {
            return await _context.Loader.GetOrCreateAsync(_tenant, key, factory, options, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            timer.Stop();
        }
    }

    public async ValueTask<IReadOnlyDictionary<string, CacheResult<T>>> GetOrCreateManyAsync<T>(
        IReadOnlyCollection<string> keys,
        Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyDictionary<string, T>>> factory,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var distinct = DistinctKeys(keys, nameof(keys));
        Guard.NotNull(factory, nameof(factory));
        cancellationToken.ThrowIfCancellationRequested();
        var resolved = _context.EntryOptions.Resolve(options, EntryOperation.Load);
        var timer = _context.StartOperation("get_or_create_many");
        try
        {
            return await InBatchesAsync(distinct, batch => _context.Bulk.GetOrCreateManyAsync(_tenant, batch, factory, resolved, cancellationToken).AsTask()).ConfigureAwait(false);
        }
        finally
        {
            timer.Stop();
        }
    }

    public async ValueTask<CacheResult<T>> RefreshAsync<T>(
        string key,
        Func<CacheFactoryContext, CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ValidateKey(key);
        Guard.NotNull(factory, nameof(factory));
        cancellationToken.ThrowIfCancellationRequested();
        var timer = _context.StartOperation("refresh");
        try
        {
            return await _context.Loader.RefreshAsync(_tenant, key, factory, options, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            timer.Stop();
        }
    }

    public async ValueTask<CacheWriteResult> SetAsync<T>(string key, T value, CacheEntryOptions? options = null, CancellationToken cancellationToken = default)
    {
        var keys = EntryKeysFor(key);
        cancellationToken.ThrowIfCancellationRequested();
        var resolved = _context.EntryOptions.Resolve(options, EntryOperation.Set);
        var timer = _context.StartOperation("set");
        try
        {
            var capture = await _context
                .CaptureForSetAsync(keys, _context.VersionKeysFor(_tenant, resolved), FromTagSnapshot(resolved, keys))
                .ConfigureAwait(false);
            if (!capture.Succeeded)
            {
                return CaptureFailed(capture);
            }

            var result = await _context.Writer.WriteAsync(EntryWriteRequest.ForSet(keys, resolved, capture.Value), value).ConfigureAwait(false);
            _context.ThrowIfWriteFailed(result);
            return result;
        }
        finally
        {
            timer.Stop();
        }
    }

    public CacheWriteResult Set<T>(string key, T value, CacheEntryOptions? options = null)
    {
        var keys = EntryKeysFor(key);
        var resolved = _context.EntryOptions.Resolve(options, EntryOperation.Set);
        var timer = _context.StartOperation("set");
        try
        {
            var capture = _context.CaptureForSet(keys, _context.VersionKeysFor(_tenant, resolved), FromTagSnapshot(resolved, keys));
            if (!capture.Succeeded)
            {
                return CaptureFailed(capture);
            }

            var result = _context.Writer.Write(EntryWriteRequest.ForSet(keys, resolved, capture.Value), value);
            _context.ThrowIfWriteFailed(result);
            return result;
        }
        finally
        {
            timer.Stop();
        }
    }

    public async ValueTask<IReadOnlyDictionary<string, CacheWriteResult>> SetManyAsync<T>(
        IReadOnlyCollection<KeyValuePair<string, T>> items,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(items, nameof(items));
        EnsureUsable();
        var distinct = new Dictionary<string, T>(items.Count, StringComparer.Ordinal);
        foreach (var item in items)
        {
            ValidateKeyValue(item.Key, nameof(items));
            distinct[item.Key] = item.Value;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var resolved = _context.EntryOptions.Resolve(options, EntryOperation.Set);
        Func<EntryKeys, VersionSnapshot>? fromSnapshot = resolved.TagSnapshot is { } captured ? keys => FromCapturedSnapshot(captured, keys) : null;
        var timer = _context.StartOperation("set_many");
        try
        {
            return await InBatchesAsync(new List<KeyValuePair<string, T>>(distinct), batch => _context.Bulk.SetManyAsync(_tenant, batch, resolved, fromSnapshot, cancellationToken).AsTask()).ConfigureAwait(false);
        }
        finally
        {
            timer.Stop();
        }
    }

    public async ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        var keys = EntryKeysFor(key);
        var timer = _context.StartOperation("remove");
        try
        {
            await _context.Invalidator.RemoveAsync(keys.EntryKey, cancellationToken).ConfigureAwait(false);
            _context.RaiseKeyEvent(CacheEventTypes.Removed, keys);
        }
        finally
        {
            timer.Stop();
        }
    }

    public void Remove(string key)
    {
        var keys = EntryKeysFor(key);
        var timer = _context.StartOperation("remove");
        try
        {
            _context.Invalidator.Remove(keys.EntryKey);
            _context.RaiseKeyEvent(CacheEventTypes.Removed, keys);
        }
        finally
        {
            timer.Stop();
        }
    }

    public async ValueTask RemoveManyAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default)
    {
        var distinct = DistinctKeys(keys, nameof(keys));
        var entryKeys = new List<string>(distinct.Count);
        var removed = new List<EntryKeys>(distinct.Count);
        foreach (var key in distinct)
        {
            var entry = _context.Keys.ForEntry(_tenant, key);
            removed.Add(entry);
            entryKeys.Add(entry.EntryKey);
        }

        var timer = _context.StartOperation("remove_many");
        try
        {
            await _context.Invalidator.RemoveManyAsync(entryKeys, cancellationToken).ConfigureAwait(false);
            foreach (var entry in removed)
            {
                _context.RaiseKeyEvent(CacheEventTypes.Removed, entry);
            }
        }
        finally
        {
            timer.Stop();
        }
    }


    public ValueTask<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) =>
        _context.Lifetime.ExistsAsync(EntryKeysFor(key), cancellationToken);

    public bool Exists(string key) => _context.Lifetime.Exists(EntryKeysFor(key));

    public TimeSpan? GetTimeToLive(string key) => _context.Lifetime.GetTimeToLive(EntryKeysFor(key));

    public bool SetTimeToLive(string key, TimeSpan timeToLive) => _context.Lifetime.SetTimeToLive(EntryKeysFor(key), timeToLive);

    public ValueTask<CacheWriteResult> UpdateAsync<T>(string key, T value, CacheEntryOptions? options = null, CancellationToken cancellationToken = default) =>
        SetAsync(key, value, AsUpdate(options), cancellationToken);

    public CacheWriteResult Update<T>(string key, T value, CacheEntryOptions? options = null) => Set(key, value, AsUpdate(options));

    public async ValueTask<CacheWriteResult> UpdateAsync<T>(string key, Func<T, T> update, CacheEntryOptions? options = null, CancellationToken cancellationToken = default)
    {
        var keys = EntryKeysFor(key);
        Guard.NotNull(update, nameof(update));
        RejectSourceVersion(options);
        var resolved = _context.EntryOptions.Resolve(options, EntryOperation.Set);
        var versions = _context.VersionKeysFor(_tenant, resolved);
        var timer = _context.StartOperation("update");
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var current = await _context.Reader.ReadAsync<T>(keys, s_noTags, allowLocal: false).WaitAsync(cancellationToken).ConfigureAwait(false);
                _context.ThrowIfReadFailed("update", current.Failure);
                if (current.Status is not (ReadStatus.Fresh or ReadStatus.Stale))
                {
                    return CacheWriteResult.ConditionNotMet;
                }

                // Keep the input's dependency tokens. A scope/tag invalidation does not change its entry token.
                var input = current.Envelope!.Snapshot;
                var capture = await _context.CaptureForSetAsync(keys, UpdateKeys(versions, input), FromTagSnapshot(resolved, keys)).ConfigureAwait(false);
                if (!capture.Succeeded)
                {
                    return CaptureFailed(capture);
                }

                var dependencies = UpdateSnapshot(input, capture.Value, options);
                var updated = update(current.Value!);
                var request = new EntryWriteRequest(keys, Entries.EntryKind.Value, resolved, dependencies, Entries.WriteMode.IfVersion, current.Observed, factoryDurationMs: 0);
                var result = await _context.Writer.WriteAsync(request, updated).ConfigureAwait(false);
                if (result.Status != CacheWriteStatus.SupersededByNewerVersion || attempt == MaxUpdateAttempts)
                {
                    _context.ThrowIfWriteFailed(result);
                    return result;
                }
            }
        }
        finally
        {
            timer.Stop();
        }
    }

    public CacheWriteResult Update<T>(string key, Func<T, T> update, CacheEntryOptions? options = null)
    {
        var keys = EntryKeysFor(key);
        Guard.NotNull(update, nameof(update));
        RejectSourceVersion(options);
        var resolved = _context.EntryOptions.Resolve(options, EntryOperation.Set);
        var versions = _context.VersionKeysFor(_tenant, resolved);
        var timer = _context.StartOperation("update");
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                var current = _context.Reader.Read<T>(keys);
                _context.ThrowIfReadFailed("update", current.Failure);
                if (current.Status is not (ReadStatus.Fresh or ReadStatus.Stale))
                {
                    return CacheWriteResult.ConditionNotMet;
                }

                // Keep the input's dependency tokens. A scope/tag invalidation does not change its entry token.
                var input = current.Envelope!.Snapshot;
                var capture = _context.CaptureForSet(keys, UpdateKeys(versions, input), FromTagSnapshot(resolved, keys));
                if (!capture.Succeeded)
                {
                    return CaptureFailed(capture);
                }

                var dependencies = UpdateSnapshot(input, capture.Value, options);
                var updated = update(current.Value!);
                var request = new EntryWriteRequest(keys, Entries.EntryKind.Value, resolved, dependencies, Entries.WriteMode.IfVersion, current.Observed, factoryDurationMs: 0);
                var result = _context.Writer.Write(request, updated);
                if (result.Status != CacheWriteStatus.SupersededByNewerVersion || attempt == MaxUpdateAttempts)
                {
                    _context.ThrowIfWriteFailed(result);
                    return result;
                }
            }
        }
        finally
        {
            timer.Stop();
        }
    }

    private VersionKeySet UpdateKeys(VersionKeySet requested, VersionSnapshot input) =>
        requested.GroupId is null && input.Group is { } group
            ? new VersionKeySet(requested.TagIds, requested.TagKeys, group.TagId, _context.Keys.GroupKey(group.TagId), _context.DefaultGroupLifetimeMs)
            : requested;

    private VersionSnapshot UpdateSnapshot(VersionSnapshot input, VersionSnapshot captured, CacheEntryOptions? options)
    {
        // Defaults add dependencies. Only an explicit non-empty tag list replaces the input's tags.
        // Keep the input token for every shared tag so an invalidation cannot revive the old value.
        var tags = new List<TagVersion>(captured.Tags);
        foreach (var previous in input.Tags)
        {
            var index = tags.FindIndex(tag => string.Equals(tag.TagId, previous.TagId, StringComparison.Ordinal));
            if (index >= 0)
            {
                tags[index] = previous;
            }
            else if (options?.Tags is not { Count: > 0 })
            {
                tags.Add(previous);
            }
        }

        if (tags.Count > _context.Options.MaxTagsPerEntry)
        {
            throw new ArgumentException("The combined entry and default tags exceed MaxTagsPerEntry.", nameof(options));
        }

        var group = input.Group is { } original && original.TagId == captured.Group?.TagId ? original : captured.Group;
        return new VersionSnapshot(input.ScopeEpoch, input.TenantEpoch, tags, group, captured.GroupRemainingMs);
    }

    /// <summary>
    /// A functional update must be a strict compare-and-set on the value it read: a source version would let it overwrite
    /// a concurrent writer's value (a higher version passes the version check) and lose that change silently.
    /// </summary>
    private static void RejectSourceVersion(CacheEntryOptions? options)
    {
        if (options?.SourceVersion is not null)
        {
            throw new ArgumentException("SourceVersion cannot be used with a functional update (Update or UpdateAsync with a function): it could overwrite a concurrent change. Use SetAsync with SourceVersion, or update without it.", nameof(options));
        }
    }

    private static CacheEntryOptions AsUpdate(CacheEntryOptions? options)
    {
        if (options?.WriteCondition is { } condition && condition != CacheWriteCondition.IfExists)
        {
            throw new ArgumentException("Update always writes with WriteCondition.IfExists; leave WriteCondition unset.", nameof(options));
        }

        return (options ?? new CacheEntryOptions()) with { WriteCondition = CacheWriteCondition.IfExists };
    }

    /// <summary>
    /// Runs a bulk operation in batches of <c>Bulk.MaxBatchSize</c>, at most <c>Bulk.MaxConcurrency</c> at a time, and
    /// merges the per-key results. A single batch runs directly.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, TResult>> InBatchesAsync<TItem, TResult>(List<TItem> items, Func<IReadOnlyList<TItem>, Task<IReadOnlyDictionary<string, TResult>>> run)
    {
        var size = _context.Options.Bulk.MaxBatchSize;
        if (items.Count <= size)
        {
            return await run(items).ConfigureAwait(false);
        }

        var batches = new List<IReadOnlyList<TItem>>((items.Count + size - 1) / size);
        for (var start = 0; start < items.Count; start += size)
        {
            batches.Add(items.GetRange(start, Math.Min(size, items.Count - start)));
        }

        var results = await Concurrency.ForEachAsync(batches, _context.Options.Bulk.MaxConcurrency, run).ConfigureAwait(false);
        var merged = new Dictionary<string, TResult>(items.Count, StringComparer.Ordinal);
        foreach (var result in results)
        {
            foreach (var pair in result)
            {
                merged[pair.Key] = pair.Value;
            }
        }

        return merged;
    }
    public ValueTask<TimeSpan?> GetTimeToLiveAsync(string key, CancellationToken cancellationToken = default) =>
        _context.Lifetime.GetTimeToLiveAsync(EntryKeysFor(key), cancellationToken);

    public ValueTask<bool> SetTimeToLiveAsync(string key, TimeSpan timeToLive, CancellationToken cancellationToken = default) =>
        _context.Lifetime.SetTimeToLiveAsync(EntryKeysFor(key), timeToLive, cancellationToken);

    /// <summary>Synchronous touch for <c>IDistributedCache.Refresh</c>; not part of <see cref="IRedisCache"/>.</summary>
    public bool Touch(string key) => _context.Lifetime.Touch(EntryKeysFor(key));

    public ValueTask<bool> TouchAsync(string key, CancellationToken cancellationToken = default) =>
        _context.Lifetime.TouchAsync(EntryKeysFor(key), cancellationToken);

    public ValueTask InvalidateTagAsync(string tag, CancellationToken cancellationToken = default) =>
        InvalidateTagAsync(tag, CacheInvalidationMode.Hard, cancellationToken);

    public ValueTask InvalidateTagAsync(string tag, CacheInvalidationMode mode, CancellationToken cancellationToken = default)
    {
        Guard.NotNull(tag, nameof(tag));
        return InvalidateTagsAsync(new[] { tag }, mode, cancellationToken);
    }

    public ValueTask InvalidateTagsAsync(IReadOnlyCollection<string> tags, CancellationToken cancellationToken = default) =>
        InvalidateTagsAsync(tags, CacheInvalidationMode.Hard, cancellationToken);

    public async ValueTask InvalidateTagsAsync(IReadOnlyCollection<string> tags, CacheInvalidationMode mode, CancellationToken cancellationToken = default)
    {
        Guard.NotNull(tags, nameof(tags));
        var soft = IsSoft(mode);
        EnsureUsable();
        var timer = _context.StartOperation("invalidate_tags");
        try
        {
            await _context.Invalidator.InvalidateAsync(_context.Invalidator.TagTargets(_tenant, tags), isEpoch: false, soft, cancellationToken).ConfigureAwait(false);
            _context.RaiseInvalidated(_tenant, "tag", tags, soft);
        }
        finally
        {
            timer.Stop();
        }
    }

    public ValueTask InvalidateGroupAsync(string group, CancellationToken cancellationToken = default) =>
        InvalidateGroupAsync(group, CacheInvalidationMode.Hard, cancellationToken);

    public async ValueTask InvalidateGroupAsync(string group, CacheInvalidationMode mode, CancellationToken cancellationToken = default)
    {
        Guard.NotNull(group, nameof(group));
        var soft = IsSoft(mode);
        EnsureUsable();
        var timer = _context.StartOperation("invalidate_group");
        try
        {
            await _context.Invalidator.InvalidateAsync(_context.Invalidator.GroupTargets(_tenant, new[] { group }), isEpoch: false, soft, cancellationToken).ConfigureAwait(false);
            _context.RaiseInvalidated(_tenant, "group", new[] { group }, soft);
        }
        finally
        {
            timer.Stop();
        }
    }

    public IDisposable ScheduleRefresh<T>(string key, Func<CancellationToken, ValueTask<T>> factory, TimeSpan interval, CacheEntryOptions? options = null)
    {
        Guard.NotNull(factory, nameof(factory));
        return ScheduleRefresh<T>(key, AsResultFactory(factory), interval, options);
    }

    public IDisposable ScheduleRefresh<T>(
        string key,
        Func<CacheFactoryContext, CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        TimeSpan interval,
        CacheEntryOptions? options = null)
    {
        ValidateKey(key);
        Guard.NotNull(factory, nameof(factory));
        return ScheduledRefresh<T>.Start(_context, _tenant, key, factory, options, interval);
    }

    public ValueTask<CacheTagSnapshot> CaptureTagVersionsAsync(IReadOnlyCollection<string> tags, CancellationToken cancellationToken = default)
    {
        Guard.NotNull(tags, nameof(tags));
        return CaptureTagVersionsAsync(new CacheEntryOptions { Tags = tags }, cancellationToken);
    }

    public async ValueTask<CacheTagSnapshot> CaptureTagVersionsAsync(CacheEntryOptions options, CancellationToken cancellationToken = default)
    {
        Guard.NotNull(options, nameof(options));
        EnsureUsable();
        cancellationToken.ThrowIfCancellationRequested();
        var resolved = _context.EntryOptions.Resolve(new CacheEntryOptions { Tags = options.Tags, Group = options.Group, GroupExpiration = options.GroupExpiration }, EntryOperation.Load);
        var versionKeys = _context.VersionKeysFor(_tenant, resolved);
        var tagIds = versionKeys.TagIds;
        var tagKeys = versionKeys.TagKeys;

        // Every epoch shard is captured, because the shard of the entry that will use the snapshot is not known yet.
        var scopeEnabled = _context.Keys.ScopeInvalidationEnabled;
        var scopeEpochKeys = scopeEnabled ? _context.Keys.EpochKeysFor(null) : Array.Empty<string>();
        var tenantEpochKeys = scopeEnabled && _tenant is not null ? _context.Keys.EpochKeysFor(_tenant) : Array.Empty<string>();
        var capturedAt = _context.TimeProvider.GetTimestamp();

        return await _context.Redis.RunOrThrowAsync("capture-tags", async database =>
        {
            var tagReads = Array.ConvertAll(tagKeys, tagKey => TagVersionStore.Capture(database, tagKey, _context.VersionKeyTtlMs));
            var scopeReads = Array.ConvertAll(scopeEpochKeys, epochKey => TagVersionStore.Capture(database, epochKey, _context.VersionKeyTtlMs));
            var tenantReads = Array.ConvertAll(tenantEpochKeys, epochKey => TagVersionStore.Capture(database, epochKey, _context.VersionKeyTtlMs));
            var groupRead = versionKeys.GroupKey is null
                ? null
                : TagVersionStore.CaptureSnapshotAsync(database, null, null, versionKeys.GroupOnly(), _context.VersionKeyLifetimes);

            var versions = new Dictionary<string, TagVersion>(StringComparer.Ordinal);
            for (var i = 0; i < tagReads.Length; i++)
            {
                versions[resolved.Tags[i]] = new TagVersion(tagIds[i], Scripts.ScriptReplies.ParseToken(await tagReads[i].ConfigureAwait(false)));
            }

            var scopeEpochs = await ParseAllAsync(scopeReads).ConfigureAwait(false);
            var tenantEpochs = await ParseAllAsync(tenantReads).ConfigureAwait(false);
            if (groupRead is null)
            {
                return new CacheTagSnapshot(SnapshotOwner, versions, scopeEpochs, tenantEpochs);
            }

            var group = await groupRead.ConfigureAwait(false);
            return new CacheTagSnapshot(SnapshotOwner, versions, scopeEpochs, tenantEpochs, resolved.Group, group.Group, group.GroupRemainingMs, capturedAt);
        }, cancellationToken).ConfigureAwait(false);
    }


    public ValueTask<CacheGroupMembers> GetGroupMembersAsync(string group, int maxKeys = 10_000, CancellationToken cancellationToken = default)
    {
        ValidateGroup(group);
        if (maxKeys < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxKeys), maxKeys, "maxKeys must be at least 1.");
        }

        return _context.Groups.ListAsync(_tenant, group, maxKeys, cancellationToken);
    }

    public ValueTask<TimeSpan?> GetGroupTimeToLiveAsync(string group, CancellationToken cancellationToken = default)
    {
        ValidateGroup(group);
        return _context.Groups.GetTimeToLiveAsync(_tenant, group, cancellationToken);
    }

    private void ValidateGroup(string group)
    {
        Guard.NotNull(group, nameof(group));
        if (group.Length == 0 || group.Length > _context.Options.MaxTagLength)
        {
            throw new ArgumentException("Groups must be non-empty and not exceed MaxTagLength (" + _context.Options.MaxTagLength + ").", nameof(group));
        }

        EnsureUsable();
    }
    public ValueTask InvalidateAllAsync(CancellationToken cancellationToken = default) =>
        InvalidateAllAsync(CacheInvalidationMode.Hard, cancellationToken);

    public async ValueTask InvalidateAllAsync(CacheInvalidationMode mode, CancellationToken cancellationToken = default)
    {
        var soft = IsSoft(mode);
        EnsureUsable();
        var timer = _context.StartOperation("invalidate_all");
        try
        {
            await _context.Invalidator.InvalidateAsync(_context.Invalidator.EpochTargets(_tenant), isEpoch: true, soft, cancellationToken).ConfigureAwait(false);
            _context.RaiseInvalidated(_tenant, _tenant is null ? "scope" : "tenant", null, soft);
        }
        finally
        {
            timer.Stop();
        }
    }

    public IRedisCache ForTenant(string tenantId)
    {
        Guard.Tenant(tenantId, nameof(tenantId));
        if (_tenant is not null)
        {
            throw new InvalidOperationException("ForTenant is only available on the root cache view; this view is already scoped to a tenant.");
        }

        return new RedisCacheView(_context, tenantId);
    }

    /// <summary>Adapts a plain factory: a null reference-type result means "not found" (negative caching); a value type is never null.</summary>
    private static Func<CacheFactoryContext, CancellationToken, ValueTask<CacheFactoryResult<T>>> AsResultFactory<T>(Func<CancellationToken, ValueTask<T>> factory) =>
        async (_, token) =>
        {
            var value = await factory(token).ConfigureAwait(false);
            return value is null ? CacheFactoryResult<T>.NotFound() : CacheFactoryResult<T>.Found(value);
        };

    private static bool IsSoft(CacheInvalidationMode mode) => mode switch
    {
        CacheInvalidationMode.Hard => false,
        CacheInvalidationMode.Soft => true,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown invalidation mode."),
    };

    private VersionSnapshot? FromTagSnapshot(ResolvedEntryOptions options, EntryKeys keys) =>
        options.TagSnapshot is { } captured ? FromCapturedSnapshot(captured, keys) : null;

    private CacheWriteResult CaptureFailed(Connection.RedisCall<VersionSnapshot> capture)
    {
        var failed = capture.Failure!.ToWriteResult();
        _context.Metrics.Write(failed);
        _context.ThrowIfWriteFailed(failed);
        return failed;
    }

    private EntryKeys EntryKeysFor(string key)
    {
        ValidateKey(key);
        return _context.Keys.ForEntry(_tenant, key);
    }

    private void ValidateKey(string key)
    {
        ValidateKeyValue(key, nameof(key));
        EnsureUsable();
    }

    private static void ValidateKeyValue(string key, string parameterName)
    {
        if (key is null)
        {
            throw new ArgumentNullException(parameterName, "Cache keys must not be null.");
        }

        if (key.Length == 0)
        {
            throw new ArgumentException("Cache keys must not be empty.", parameterName);
        }
    }

    /// <summary>Validates a key collection and removes duplicates, keeping the first occurrence's position.</summary>
    private List<string> DistinctKeys(IReadOnlyCollection<string> keys, string parameterName)
    {
        Guard.NotNull(keys, parameterName);
        EnsureUsable();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var distinct = new List<string>(keys.Count);
        foreach (var key in keys)
        {
            ValidateKeyValue(key, parameterName);
            if (seen.Add(key))
            {
                distinct.Add(key);
            }
        }

        return distinct;
    }

    /// <summary>Rejects calls on a disposed cache, and root-view calls on a cache that requires a tenant.</summary>
    private void EnsureUsable()
    {
        _context.ThrowIfDisposed();
        if (_tenant is null && _context.Options.RequireTenant)
        {
            throw new InvalidOperationException("Cache '" + _context.Name + "' requires a tenant: use ForTenant(tenantId) before this operation.");
        }
    }

    private VersionSnapshot FromCapturedSnapshot(CacheTagSnapshot captured, EntryKeys keys)
    {
        if (!string.Equals(captured.Owner, SnapshotOwner, StringComparison.Ordinal))
        {
            throw new ArgumentException("The TagSnapshot was captured by a different cache or tenant view.");
        }

        var tags = new TagVersion[captured.Tags.Count];
        var index = 0;
        foreach (var tag in captured.Tags.Values)
        {
            tags[index++] = tag;
        }

        var scopeEpoch = EpochAt(captured.ScopeEpochs, keys.ScopeEpochKey, keys.EpochShard);
        var tenantEpoch = EpochAt(captured.TenantEpochs, keys.TenantEpochKey, keys.EpochShard);
        if (captured.Group is not { } group)
        {
            return new VersionSnapshot(scopeEpoch, tenantEpoch, tags);
        }

        // The group context has aged since the capture; the entry must not be stored longer than it still lives.
        var elapsedMs = (long)_context.TimeProvider.GetElapsedTime(captured.CapturedAt).TotalMilliseconds;
        var remainingMs = captured.GroupRemainingMs is long captureRemaining ? Math.Max(1, captureRemaining - elapsedMs) : (long?)null;
        return new VersionSnapshot(scopeEpoch, tenantEpoch, tags, group, remainingMs);
    }

    /// <summary>The captured epoch of the entry's shard, or none when the entry has no such epoch key.</summary>
    private static VersionToken EpochAt(VersionToken[] epochs, string? epochKey, int shard)
    {
        if (epochKey is null)
        {
            return default;
        }

        if (shard >= epochs.Length)
        {
            throw new ArgumentException("The TagSnapshot was captured under a different scope invalidation configuration; capture it again.");
        }

        return epochs[shard];
    }

    private static async Task<VersionToken[]> ParseAllAsync(Task<RedisResult>[] reads)
    {
        var tokens = new VersionToken[reads.Length];
        for (var i = 0; i < reads.Length; i++)
        {
            tokens[i] = Scripts.ScriptReplies.ParseToken(await reads[i].ConfigureAwait(false));
        }

        return tokens;
    }
}
