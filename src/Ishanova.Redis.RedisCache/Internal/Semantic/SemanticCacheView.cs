using Ishanova.Redis.RedisCache.Internal.Compatibility;
using Ishanova.Redis.RedisCache.Semantic;

namespace Ishanova.Redis.RedisCache.Internal.Semantic;

/// <summary>The <see cref="ISemanticCache"/> implementation: a root or tenant view of one named cache's semantic engine.</summary>
internal sealed class SemanticCacheView : ISemanticCache
{
    private readonly CacheContext _context;
    private readonly SemanticEngine _engine;
    private readonly string? _tenant;

    public SemanticCacheView(CacheContext context, SemanticEngine engine, string? tenant)
    {
        _context = context;
        _engine = engine;
        _tenant = tenant;
    }

    public ValueTask<SemanticCacheResult<T>> GetOrCreateAsync<T>(
        SemanticCacheRequest request,
        Func<CancellationToken, ValueTask<T>> factory,
        SemanticCacheEntryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(factory, nameof(factory));
        return GetOrCreateAsync<T>(request, async token => CacheFactoryResult<T>.Found(await factory(token).ConfigureAwait(false)), options, cancellationToken);
    }

    public ValueTask<SemanticCacheResult<T>> GetOrCreateAsync<T>(
        SemanticCacheRequest request,
        Func<CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        SemanticCacheEntryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(factory, nameof(factory));
        cancellationToken.ThrowIfCancellationRequested();
        return _engine.GetOrCreateAsync(Prepare(request, options), factory, cancellationToken);
    }

    public ValueTask<SemanticCacheResult<T>> GetAsync<T>(
        SemanticCacheRequest request,
        SemanticCacheEntryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _engine.GetAsync<T>(Prepare(request, options), cancellationToken);
    }

    public ValueTask<SemanticSearchResult<T>> SearchAsync<T>(
        SemanticCacheRequest request,
        SemanticSearchOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entryOptions = options is null
            ? null
            : new SemanticCacheEntryOptions { AllowSemanticMatch = options.AllowSemanticMatch, MinSimilarity = options.MinSimilarity, Group = options.Group };
        EnsureUsable();
        return _engine.SearchAsync<T>(_engine.Prepare(_tenant, request, entryOptions, options?.MaxResults), cancellationToken);
    }

    public ValueTask<CacheInitializationResult> InitializeAsync<T>(
        IAsyncEnumerable<SemanticInitializationRecord<T>> records,
        SemanticInitializationOptions? options = null,
        IProgress<CacheInitializationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(records, nameof(records));
        options ??= new SemanticInitializationOptions();
        if (string.IsNullOrEmpty(options.Name) || options.Name.Length > _context.Options.MaxTagLength)
        {
            throw new ArgumentException("SemanticInitializationOptions.Name must be non-empty and not exceed MaxTagLength (" + _context.Options.MaxTagLength + ").", nameof(options));
        }

        if (options.MaxReportedFailures is < 0 or > 10_000)
        {
            throw new ArgumentException("SemanticInitializationOptions.MaxReportedFailures must be from 0 to 10000.", nameof(options));
        }

        if (options.DuplicateKeys is not (CacheDuplicateKeyHandling.Overwrite or CacheDuplicateKeyHandling.Skip or CacheDuplicateKeyHandling.Fail))
        {
            throw new ArgumentException("SemanticInitializationOptions.DuplicateKeys has an unknown value.", nameof(options));
        }

        EnsureUsable();
        return _engine.InitializeAsync(_tenant, records, options, progress, cancellationToken);
    }

    public ValueTask<CacheInitializationResult> InitializeAsync<T>(
        IEnumerable<SemanticInitializationRecord<T>> records,
        SemanticInitializationOptions? options = null,
        IProgress<CacheInitializationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(records, nameof(records));
        return InitializeAsync(ToAsync(records, cancellationToken), options, progress, cancellationToken);
    }

    public ValueTask<IReadOnlyList<SemanticCacheResult<T>>> GetManyAsync<T>(
        IReadOnlyList<SemanticCacheRequest> requests,
        SemanticCacheEntryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _engine.GetManyAsync<T>(PrepareAll(requests, options), cancellationToken);
    }

    public ValueTask<CacheWriteResult> SetAsync<T>(SemanticCacheRequest request, T value, SemanticCacheEntryOptions? options = null, CancellationToken cancellationToken = default) =>
        _engine.SetAsync(Prepare(request, options), value, null, cancellationToken);

    public ValueTask<IReadOnlyList<CacheWriteResult>> SetManyAsync<T>(
        IReadOnlyList<KeyValuePair<SemanticCacheRequest, T>> items,
        SemanticCacheEntryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(items, nameof(items));
        var lookups = new SemanticLookup[items.Count];
        var values = new T[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            lookups[i] = Prepare(items[i].Key, options);
            values[i] = items[i].Value;
        }

        return _engine.SetManyAsync(lookups, values, cancellationToken);
    }

    public async ValueTask RemoveAsync(SemanticCacheRequest request, CancellationToken cancellationToken = default) =>
        await _engine.RemoveManyAsync(new[] { Prepare(request, null) }, cancellationToken).ConfigureAwait(false);

    public ValueTask RemoveManyAsync(IReadOnlyList<SemanticCacheRequest> requests, CancellationToken cancellationToken = default) =>
        _engine.RemoveManyAsync(PrepareAll(requests, null), cancellationToken);

    public ValueTask<bool> ExistsAsync(SemanticCacheRequest request, CancellationToken cancellationToken = default) =>
        _engine.ExistsAsync(Prepare(request, null), cancellationToken);

    public ValueTask<TimeSpan?> GetTimeToLiveAsync(SemanticCacheRequest request, CancellationToken cancellationToken = default) =>
        _engine.GetTimeToLiveAsync(Prepare(request, null), cancellationToken);

    public ValueTask<bool> SetTimeToLiveAsync(SemanticCacheRequest request, TimeSpan timeToLive, CancellationToken cancellationToken = default)
    {
        if (timeToLive <= TimeSpan.Zero || timeToLive > _context.Options.MaxEntryLifetime)
        {
            throw new ArgumentOutOfRangeException(nameof(timeToLive), timeToLive, "The time-to-live must be greater than zero and not exceed MaxEntryLifetime.");
        }

        return _engine.SetTimeToLiveAsync(Prepare(request, null), timeToLive, cancellationToken);
    }

    public ValueTask InvalidateTagAsync(string tag, CancellationToken cancellationToken = default) =>
        InvalidateTagAsync(tag, CacheInvalidationMode.Hard, cancellationToken);

    public async ValueTask InvalidateTagAsync(string tag, CacheInvalidationMode mode, CancellationToken cancellationToken = default)
    {
        Guard.NotNull(tag, nameof(tag));
        var soft = IsSoft(mode);
        EnsureUsable();
        await _context.Invalidator.InvalidateAsync(_context.Invalidator.TagTargets(_tenant, new[] { tag }), isEpoch: false, soft, cancellationToken).ConfigureAwait(false);
        _context.RaiseInvalidated(_tenant, "tag", new[] { tag }, soft);
    }

    public async ValueTask InvalidateGroupAsync(string group, CacheInvalidationMode mode = CacheInvalidationMode.Hard, CancellationToken cancellationToken = default)
    {
        Guard.NotNull(group, nameof(group));
        var soft = IsSoft(mode);
        EnsureUsable();
        await _context.Invalidator.InvalidateAsync(_context.Invalidator.GroupTargets(_tenant, new[] { group }), isEpoch: false, soft, cancellationToken).ConfigureAwait(false);
        _context.RaiseInvalidated(_tenant, "group", new[] { group }, soft);
    }

    public ValueTask InvalidateAllAsync(CancellationToken cancellationToken = default) =>
        InvalidateAllAsync(CacheInvalidationMode.Hard, cancellationToken);

    public async ValueTask InvalidateAllAsync(CacheInvalidationMode mode, CancellationToken cancellationToken = default)
    {
        var soft = IsSoft(mode);
        EnsureUsable();
        await _context.Invalidator.InvalidateAsync(_context.Invalidator.EpochTargets(_tenant), isEpoch: true, soft, cancellationToken).ConfigureAwait(false);
        _context.RaiseInvalidated(_tenant, _tenant is null ? "scope" : "tenant", null, soft);
    }

    public ISemanticCache ForTenant(string tenantId)
    {
        Guard.Tenant(tenantId, nameof(tenantId));
        if (_tenant is not null)
        {
            throw new InvalidOperationException("ForTenant is only available on the root semantic cache view; this view is already scoped to a tenant.");
        }

        return new SemanticCacheView(_context, _engine, tenantId);
    }

    private static async IAsyncEnumerable<SemanticInitializationRecord<T>> ToAsync<T>(
        IEnumerable<SemanticInitializationRecord<T>> records,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var record in records)
        {
            // A synchronous sequence never sees the token: it is checked before each record is handed on (P2-08).
            cancellationToken.ThrowIfCancellationRequested();
            yield return record;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    private static bool IsSoft(CacheInvalidationMode mode) => mode switch
    {
        CacheInvalidationMode.Hard => false,
        CacheInvalidationMode.Soft => true,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown invalidation mode."),
    };

    private SemanticLookup Prepare(SemanticCacheRequest request, SemanticCacheEntryOptions? options)
    {
        EnsureUsable();
        return _engine.Prepare(_tenant, request, options);
    }

    private SemanticLookup[] PrepareAll(IReadOnlyList<SemanticCacheRequest> requests, SemanticCacheEntryOptions? options)
    {
        Guard.NotNull(requests, nameof(requests));
        var lookups = new SemanticLookup[requests.Count];
        for (var i = 0; i < lookups.Length; i++)
        {
            lookups[i] = Prepare(requests[i], options);
        }

        return lookups;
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
}
