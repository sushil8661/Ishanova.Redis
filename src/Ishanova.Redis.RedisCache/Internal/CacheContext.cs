using Ishanova.Redis.RedisCache.Configuration;
using Ishanova.Redis.RedisCache.Internal.Cleanup;
using Ishanova.Redis.RedisCache.Internal.Compatibility;
using Ishanova.Redis.RedisCache.Internal.Connection;
using Ishanova.Redis.RedisCache.Internal.Coordination;
using Ishanova.Redis.RedisCache.Internal.Diagnostics;
using Ishanova.Redis.RedisCache.Internal.Entries;
using Ishanova.Redis.RedisCache.Internal.Eviction;
using Ishanova.Redis.RedisCache.Internal.Keys;
using Ishanova.Redis.RedisCache.Internal.Local;
using Ishanova.Redis.RedisCache.Internal.Resilience;
using Ishanova.Redis.RedisCache.Internal.Semantic;
using Ishanova.Redis.RedisCache.Internal.Tags;
using Ishanova.Redis.RedisCache.Serialization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Ishanova.Redis.RedisCache.Internal;

/// <summary>
/// The composition root of one named cache: owns its connection, policies, local state and background work, and is
/// shared by every view of the cache (root and tenant views, semantic and maintenance). One instance per named cache per
/// process; created by <see cref="CacheRegistry"/>.
/// </summary>
internal sealed class CacheContext : IDisposable, IAsyncDisposable
{
    /// <summary>Invalid payloads are logged at most this often per cache; every occurrence is still counted.</summary>
    private static readonly TimeSpan s_invalidPayloadLogInterval = TimeSpan.FromSeconds(1);

    private readonly CancellationTokenSource _shutdown = new();
    private readonly TagVersionCache? _tagCache;
    private readonly RedisCircuitBreaker _breaker;
    private readonly LogThrottle _invalidPayloadLogThrottle;
    private IConnectionMultiplexer? _wiredMultiplexer;
    private int _disposed;
    private readonly object _reloadGate = new();
    private readonly List<IDisposable> _reloadSubscriptions = new();
    private readonly bool _remoteNotifications;

    public CacheContext(
        string name,
        RedisCacheOptions options,
        ICacheSerializer serializer,
        SemanticCacheOptions? semanticOptions,
        IEmbeddingGenerator<string, Embedding<float>>? embeddingGenerator,
        IServiceProvider services,
        ILoggerFactory loggerFactory,
        TimeProvider timeProvider)
    {
        Name = name;
        Options = options;
        TimeProvider = timeProvider;
        Logger = loggerFactory.CreateLogger("Ishanova.Redis.RedisCache");
        Events = new RedisCacheEvents(name, options.KeyPrefix, options.Events.QueueCapacity, Logger, timeProvider);
        _breaker = new RedisCircuitBreaker(options.CircuitBreaker, timeProvider, Logger, name) { StateChanged = OnCircuitStateChanged };
        Metrics = new CacheMetrics(name, options.Sharing, () => (int)_breaker.State, () => LocalCache?.SizeBytes ?? 0, () => Reclaimer?.PendingJobs ?? 0);
        Work = new BackgroundWork(Logger, name, Metrics.BackgroundFailure);
        _invalidPayloadLogThrottle = new LogThrottle(timeProvider, s_invalidPayloadLogInterval);

        var scopeSegment = KeySegmentEncoder.BuildScopeSegment(options.Sharing, options.ApplicationId, options.Namespace, options.SharedScopeName);
        Keys = new CacheKeyBuilder(
            options.KeyPrefix,
            scopeSegment,
            options.SchemaVersion,
            options.ScopeEpochShards,
            options.ExactLru.Partitions,
            options.EnableScopeInvalidation,
            options.HashKeys);
        Log.ScopeResolved(Logger, name, scopeSegment, options.Sharing);

        EntryOptions = new EntryOptionsResolver(options);
        EntryOptions.ValidateDefaults();
        VersionKeyTtlMs = (long)(options.MaxEntryLifetime + TagVersionStore.VersionKeyLifetimeMargin).TotalMilliseconds;
        VersionKeyLifetimes = new VersionKeyLifetimes(VersionKeyTtlMs, (long)options.MaxEntryLifetime.TotalMilliseconds);
        LoadWindow = EntryOptions.MaxFactoryTimeout + options.SourceConcurrency.QueueTimeout + options.LeaseSafetyMargin;
        TombstoneTtlMs = (long)(LoadWindow + RedisCacheDefaults.TombstoneExtraMargin).TotalMilliseconds;
        LockWaitTimeout = options.LockWaitTimeout ?? LoadWindow;
        DefaultGroupLifetimeMs = options.DefaultEntryOptions?.GroupExpiration is TimeSpan groupLifetime ? (long)groupLifetime.TotalMilliseconds : VersionKeyTtlMs;

        Connection = new RedisConnectionProvider(options, services);
        Capabilities = new ServerCapabilityCheck(name, Connection, Work, Logger) { RequiresSearch = semanticOptions is { AllowSemanticSearch: true } };
        Redis = new RedisExecutor(name, Connection, _breaker, Capabilities, options.InvalidationRetry, Metrics, timeProvider, Logger);

        LocalCache = options.LocalCache.Enabled ? new LocalCache(options.LocalCache, timeProvider) { Evicted = entryKey => RaiseEvicted(entryKey, "l1") } : null;
        _tagCache = options.TagValidation == TagValidationMode.Bounded ? new TagVersionCache(options.BoundedStaleness) : null;
        Validator = new TagValidator(Keys, _tagCache);
        _remoteNotifications = options.Events.EnableRemoteNotifications;
        WriteNotifications = options.Events.EnableWriteNotifications;
        Bus = new InvalidationBus(Keys.EventsChannel, LocalCache, _tagCache, Logger, name, _remoteNotifications || WriteNotifications ? OnRemoteEvent : null);

        Payloads = new PayloadCodec(serializer, options.MaxPayloadBytes, options.CompressionThresholdBytes);
        Background = new BackgroundCommands(Redis, Work);
        Flights = new SingleFlight();
        Factories = new FactoryRunner(this);
        Refreshes = new BackgroundRefreshQueue(options.MaxConcurrentBackgroundRefreshes, options.RefreshFailureBackoff, Metrics, Logger, name, _shutdown.Token);
        SourceLimiter = new SourceConcurrencyLimiter(options.SourceConcurrency, Metrics);
        Journal = options.FailoverRecovery.Enabled
            ? new FailoverRecoveryJournal(options.FailoverRecovery.ReplayWindow, options.FailoverRecovery.JournalCapacity, timeProvider)
            : null;
        Membership = new MembershipIndex(Keys, options.MaxEntryLifetime, options.Reclaim.BucketCount, timeProvider);
        Lru = options.ExactLru.Enabled
            ? new ExactLruTracker(Keys, options.ExactLru.Capacity!.Value, options.ExactLru.Partitions, options.MaxEntryLifetime)
            : null;

        Reader = new EntryReader(this);
        Writer = new EntryWriter(this);
        Loader = new EntryLoader(this);
        Bulk = new BulkOperations(this);
        Lifetime = new EntryLifetime(this);
        Invalidator = new Invalidator(this);
        Reclaimer = options.Reclaim.Enabled ? new InvalidationReclaimer(this) : null;
        Purger = new ScopePurger(this);
        Groups = new GroupMembership(this);
        Initializer = new CacheInitializer(this);
        Semantic = semanticOptions is null ? null : new SemanticEngine(this, semanticOptions, embeddingGenerator);
        ScopeInfo = new CacheScopeInfo(name, options.Sharing, scopeSegment, null);

        Work.Observe(WireConnectionAsync(), "connection-wiring");
    }

    /// <summary>Observes fire-and-forget work, so its unexpected failures are logged and counted.</summary>
    public BackgroundWork Work { get; }

    public string Name { get; }

    /// <summary>The lifecycle notifications of this cache, shared by all views.</summary>
    public RedisCacheEvents Events { get; }

    public RedisCacheOptions Options { get; }

    public CacheScopeInfo ScopeInfo { get; }

    public TimeProvider TimeProvider { get; }

    public ILogger Logger { get; }

    public CacheKeyBuilder Keys { get; }

    public EntryOptionsResolver EntryOptions { get; }

    public RedisConnectionProvider Connection { get; }

    public ServerCapabilityCheck Capabilities { get; }

    public RedisExecutor Redis { get; }

    public LocalCache? LocalCache { get; }

    /// <summary>The circuit breaker state, for health reporting.</summary>
    public CircuitState CircuitState => _breaker.State;

    public TagValidator Validator { get; }

    public InvalidationBus Bus { get; }

    /// <summary>Whether successful writes are announced to other instances (<c>Events.EnableWriteNotifications</c>).</summary>
    public bool WriteNotifications { get; }

    public CacheMetrics Metrics { get; }

    public PayloadCodec Payloads { get; }

    public BackgroundCommands Background { get; }

    public SingleFlight Flights { get; }

    public FactoryRunner Factories { get; }

    public BackgroundRefreshQueue Refreshes { get; }

    public SourceConcurrencyLimiter SourceLimiter { get; }

    public FailoverRecoveryJournal? Journal { get; }

    public MembershipIndex Membership { get; }

    public ExactLruTracker? Lru { get; }

    public EntryReader Reader { get; }

    public EntryWriter Writer { get; }

    public EntryLoader Loader { get; }

    public BulkOperations Bulk { get; }

    public EntryLifetime Lifetime { get; }

    public Invalidator Invalidator { get; }

    public InvalidationReclaimer? Reclaimer { get; }

    public ScopePurger Purger { get; }

    public GroupMembership Groups { get; }

    public CacheInitializer Initializer { get; }

    /// <summary>Set when semantic caching was added to this cache.</summary>
    public SemanticEngine? Semantic { get; }

    /// <summary>TTL of tag, epoch and renewing group-context keys: longer than any entry that can reference them.</summary>
    public long VersionKeyTtlMs { get; }

    public VersionKeyLifetimes VersionKeyLifetimes { get; }

    /// <summary>The lifetime of a group context created without a per-call <c>GroupExpiration</c> (for example by an invalidation).</summary>
    public long DefaultGroupLifetimeMs { get; }

    /// <summary>
    /// The longest time a load can take from taking its lease to writing: queueing for a source slot, the longest
    /// factory timeout, and the lease safety margin. Leases live this long, so a waiter never sees a lease expire while
    /// its holder can still write.
    /// </summary>
    public TimeSpan LoadWindow { get; }

    /// <summary>
    /// TTL of remove tombstones, and the minimum time every entry is kept after its logical expiry: longer than any
    /// in-flight load, so a load that observed an earlier state can never write over a later remove, write or expiry
    /// (G-E4, G-E5).
    /// </summary>
    public long TombstoneTtlMs { get; }

    /// <summary>How long a caller waits for another process's load: <c>LockWaitTimeout</c>, or the load window when unset.</summary>
    public TimeSpan LockWaitTimeout { get; }

    /// <summary>The lease TTL of a load with this factory timeout: it covers queueing for a source slot as well (§10.6).</summary>
    public TimeSpan LeaseTtl(TimeSpan factoryTimeout) => factoryTimeout + Options.SourceConcurrency.QueueTimeout + Options.LeaseSafetyMargin;

    /// <summary>Whether a lease still exists. A failed check reports it as held, so waiters keep waiting rather than pile onto the source.</summary>
    public async Task<bool> IsLeaseHeldAsync(string leaseKey)
    {
        var call = await Redis.TryAsync("lease-check", database => database.KeyExistsAsync(leaseKey)).ConfigureAwait(false);
        return !call.Succeeded || call.Value;
    }

    public CancellationToken ShutdownToken => _shutdown.Token;

    /// <summary>Entry keys with an active <c>ScheduleRefresh</c> registration in this process, to reject duplicates.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, object> ScheduledKeys { get; } = new(StringComparer.Ordinal);

    public OperationTimer StartOperation(string operation) => new(Metrics, TimeProvider, operation);

    /// <summary>Throws <see cref="ObjectDisposedException"/> once the cache (or the runtime that owns it) was disposed.</summary>
    public void ThrowIfDisposed() => Guard.NotDisposed(Volatile.Read(ref _disposed) != 0, this);

    /// <summary>The tag and group-context version keys of an entry with these options.</summary>
    public VersionKeySet VersionKeysFor(string? tenant, ResolvedEntryOptions options) =>
        VersionKeysFor(tenant, options.Tags, options.Group, options.GroupExpiration);

    /// <summary>The tag IDs and tag keys of an entry's tags, in the same order, and its group context.</summary>
    public VersionKeySet VersionKeysFor(string? tenant, IReadOnlyList<string> tags, string? group = null, TimeSpan? groupExpiration = null)
    {
        if (tags.Count == 0 && group is null)
        {
            return VersionKeySet.None;
        }

        var tagIds = new string[tags.Count];
        var tagKeys = new string[tags.Count];
        for (var i = 0; i < tags.Count; i++)
        {
            tagIds[i] = Keys.TagId(tenant, tags[i]);
            tagKeys[i] = Keys.TagKey(tagIds[i]);
        }

        if (group is null)
        {
            return new VersionKeySet(tagIds, tagKeys, null, null, 0);
        }

        var groupId = Keys.GroupId(tenant, group);
        var groupLifetimeMs = groupExpiration is TimeSpan lifetime ? (long)lifetime.TotalMilliseconds : VersionKeyTtlMs;
        return new VersionKeySet(tagIds, tagKeys, groupId, Keys.GroupKey(groupId), groupLifetimeMs);
    }

    /// <summary>Applies <c>ThrowOnWriteFailure</c> (D6): failed writes are always reported, and optionally thrown.</summary>
    public CacheResult<T> ApplyWritePolicy<T>(CacheResult<T> result)
    {
        ThrowIfWriteFailed(result.WriteResult);
        return result;
    }

    /// <summary>Applies <c>ThrowOnReadFailure</c> (E-8): by default a failed read is reported in the result; optionally it throws.</summary>
    public void ThrowIfReadFailed(string operation, CacheFailureReason failure)
    {
        if (failure != CacheFailureReason.None && Options.ThrowOnReadFailure)
        {
            throw RedisExecutor.ToReadException(operation, failure);
        }
    }

    public void ThrowIfWriteFailed(CacheWriteResult? writeResult)
    {
        if (Options.ThrowOnWriteFailure && writeResult is { IsSuccess: false })
        {
            throw new CacheWriteException(writeResult);
        }
    }

    /// <summary>Counts an entry that could not be decoded and logs it (throttled), with the decoder's exception when there is one.</summary>
    public void ReportInvalidPayload(string key, string reason, Exception? exception = null)
    {
        Metrics.PayloadInvalid(reason);
        if (_invalidPayloadLogThrottle.TryEnter())
        {
            Log.InvalidPayload(Logger, Name, LogKey.Hash(key), reason, exception);
        }
    }

    /// <summary>
    /// Captures the versions an entry is written under (§9.2 step 2). Skips Redis entirely when there is nothing to
    /// capture (scope invalidation disabled and no tags), and in Bounded mode uses locally cached tokens when every one is
    /// cached: an older token can only make the entry invalid sooner, never valid for longer (G-T2).
    /// </summary>
    public async ValueTask<RedisCall<VersionSnapshot>> CaptureSnapshotAsync(EntryKeys keys, VersionKeySet versions)
    {
        if (TryCaptureLocally(keys, versions, out var local))
        {
            return RedisCall<VersionSnapshot>.Success(local);
        }

        return await Redis.TryAsync(
            "capture",
            database => TagVersionStore.CaptureSnapshotAsync(database, keys.ScopeEpochKey, keys.TenantEpochKey, versions, VersionKeyLifetimes)).ConfigureAwait(false);
    }

    /// <summary>The synchronous counterpart of <see cref="CaptureSnapshotAsync"/>.</summary>
    public RedisCall<VersionSnapshot> CaptureSnapshot(EntryKeys keys, VersionKeySet versions)
    {
        if (TryCaptureLocally(keys, versions, out var local))
        {
            return RedisCall<VersionSnapshot>.Success(local);
        }

        return Redis.Try(
            "capture",
            database => TagVersionStore.CaptureSnapshot(database, keys.ScopeEpochKey, keys.TenantEpochKey, versions, VersionKeyLifetimes));
    }

    /// <summary>
    /// The snapshot of a <c>SetAsync</c> write: the caller's <c>TagSnapshot</c> when one was supplied, plus the group
    /// context (which a <c>TagSnapshot</c> does not cover), or a fresh capture otherwise.
    /// </summary>
    public async Task<RedisCall<VersionSnapshot>> CaptureForSetAsync(EntryKeys keys, VersionKeySet versions, VersionSnapshot? fromTagSnapshot)
    {
        if (fromTagSnapshot is null)
        {
            return await CaptureSnapshotAsync(keys, versions).ConfigureAwait(false);
        }

        if (versions.GroupId is null || fromTagSnapshot.Group is not null)
        {
            // A snapshot captured with the group covers it (limitation 4); one captured without it needs a fresh capture.
            return RedisCall<VersionSnapshot>.Success(fromTagSnapshot);
        }

        var group = await CaptureSnapshotAsync(keys, versions.GroupOnly()).ConfigureAwait(false);
        return group.Succeeded ? RedisCall<VersionSnapshot>.Success(fromTagSnapshot.WithGroupOf(group.Value)) : group;
    }

    /// <summary>The synchronous counterpart of <see cref="CaptureForSetAsync"/>.</summary>
    public RedisCall<VersionSnapshot> CaptureForSet(EntryKeys keys, VersionKeySet versions, VersionSnapshot? fromTagSnapshot)
    {
        if (fromTagSnapshot is null)
        {
            return CaptureSnapshot(keys, versions);
        }

        if (versions.GroupId is null || fromTagSnapshot.Group is not null)
        {
            // A snapshot captured with the group covers it (limitation 4); one captured without it needs a fresh capture.
            return RedisCall<VersionSnapshot>.Success(fromTagSnapshot);
        }

        var group = CaptureSnapshot(keys, versions.GroupOnly());
        return group.Succeeded ? RedisCall<VersionSnapshot>.Success(fromTagSnapshot.WithGroupOf(group.Value)) : group;
    }

    /// <summary>
    /// A group context is always captured in Redis: its capture creates it when missing and reports its remaining
    /// lifetime, which bounds the entry's TTL.
    /// </summary>
    private bool TryCaptureLocally(EntryKeys keys, VersionKeySet versions, out VersionSnapshot snapshot)
    {
        snapshot = null!;
        if (versions.GroupId is not null)
        {
            return false;
        }

        var tagIds = versions.TagIds;
        if (keys.ScopeEpochKey is null && tagIds.Length == 0)
        {
            snapshot = VersionSnapshot.Empty;
            return true;
        }

        if (_tagCache is null)
        {
            return false;
        }

        var versionKeys = new List<string>(tagIds.Length + 2);
        if (keys.ScopeEpochKey is not null)
        {
            versionKeys.Add(keys.ScopeEpochKey);
        }

        if (keys.TenantEpochKey is not null)
        {
            versionKeys.Add(keys.TenantEpochKey);
        }

        versionKeys.AddRange(versions.TagKeys);
        if (!_tagCache.TryGetCurrentTokens(versionKeys, out var tokens))
        {
            return false;
        }

        var index = 0;
        var scopeEpoch = keys.ScopeEpochKey is null ? default : tokens[index++];
        var tenantEpoch = keys.TenantEpochKey is null ? default : tokens[index++];
        var tags = tagIds.Length == 0 ? VersionSnapshot.NoTags : new TagVersion[tagIds.Length];
        for (var i = 0; i < tagIds.Length; i++)
        {
            ((TagVersion[])tags)[i] = new TagVersion(tagIds[i], tokens[index++]);
        }

        snapshot = new VersionSnapshot(scopeEpoch, tenantEpoch, tags);
        return true;
    }

    /// <summary>
    /// The longest physical TTL an entry may be given: the remaining lifetime of its group context, so extending an entry
    /// (SetTimeToLive, touch, sliding renewal) never keeps it beyond a fixed-lifetime group (limitation 5). Entries without
    /// a group are not capped. A renewing group context always outlives its entries, so the cap only binds fixed ones.
    /// </summary>
    public static async Task<long> GroupLifetimeCapAsync(IDatabaseAsync database, CacheKeyBuilder keys, EntryEnvelope envelope) =>
        envelope.Snapshot.Group is { } group
            ? ToCap((long)await database.ExecuteAsync("PTTL", (RedisKey)keys.GroupKey(group.TagId)).ConfigureAwait(false))
            : long.MaxValue;

    /// <summary>The synchronous counterpart of <see cref="GroupLifetimeCapAsync"/>.</summary>
    public static long GroupLifetimeCap(IDatabase database, CacheKeyBuilder keys, EntryEnvelope envelope) =>
        envelope.Snapshot.Group is { } group
            ? ToCap((long)database.Execute("PTTL", (RedisKey)keys.GroupKey(group.TagId)))
            : long.MaxValue;

    /// <summary>PTTL replies: -1 no expiry (no cap); -2 the context is gone, so the entry is already invalid (expire it).</summary>
    private static long ToCap(long pttlMs) => pttlMs switch
    {
        -1 => long.MaxValue,
        <= 0 => 1,
        _ => pttlMs,
    };

    /// <summary>Deletes entries evicted by the exact-LRU tracker. Fire-and-forget: a missed delete only leaves the entry to its TTL.</summary>
    public void UnlinkEvicted(IDatabaseAsync database, string[] evicted)
    {
        if (evicted.Length == 0)
        {
            return;
        }

        Metrics.LruEvicted(evicted.Length);
        foreach (var entryKey in evicted)
        {
            RaiseEvicted(entryKey, "lru");
            // One UNLINK per key: evicted keys live in different hash slots in Cluster.
            database.ExecuteAsync("UNLINK", new object[] { (RedisKey)entryKey }, CommandFlags.FireAndForget);
            LocalCache?.Remove(entryKey);
        }
    }

    /// <summary>Starts background work: the capability check, the semantic index and the reclaimer. Called by the hosted service or the host-less runtime.</summary>
    /// <remarks>
    /// Returns without waiting for Redis: the application must start even when Redis is down (§12.4). The checks run in
    /// the background and again on first use and on reconnect.
    /// </remarks>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        Work.Run(RunStartupChecksAsync, "startup-checks");
        Reclaimer?.Start(cancellationToken);
        return Task.CompletedTask;
    }

    private async Task RunStartupChecksAsync()
    {
        try
        {
            await Capabilities.RunAsync().ConfigureAwait(false);
            if (Semantic is { SearchEnabled: true })
            {
                await Semantic.Index.EnsureReadyAsync().ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Log.BackgroundServiceStartFailed(Logger, Name, exception);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _shutdown.Cancel();
        return Reclaimer is null ? Task.CompletedTask : Reclaimer.StopAsync(cancellationToken);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _shutdown.Cancel();
        UnwireConnection();
        Bus.Close();
        lock (_reloadGate)
        {
            foreach (var subscription in _reloadSubscriptions)
            {
                subscription.Dispose();
            }

            _reloadSubscriptions.Clear();
        }

        Events.Close();
        Reclaimer?.Dispose();

        // The refresh and source-limit semaphores are deliberately not disposed: loads still in flight release their
        // slots when they finish, and releasing a disposed semaphore would throw into those callers (E-6). They hold no
        // unmanaged resources, because their wait handles are never requested.
        Refreshes.Dispose();
        LocalCache?.Dispose();
        _tagCache?.Dispose();
        Metrics.Dispose();
        Connection.Dispose();
        _shutdown.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            await StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            Dispose();
        }
    }

    /// <summary>
    /// Subscribes to connection events and to the invalidation channel once the connection exists. Runs in the
    /// background so that creating a cache never waits for Redis.
    /// </summary>
    private async Task WireConnectionAsync()
    {
        try
        {
            var multiplexer = await Connection.GetAsync().ConfigureAwait(false);
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            multiplexer.ConnectionFailed += OnConnectionFailed;
            multiplexer.ConnectionRestored += OnConnectionRestored;
            multiplexer.ConfigurationChanged += OnConfigurationChanged;
            multiplexer.ConfigurationChangedBroadcast += OnConfigurationChanged;
            multiplexer.ServerMaintenanceEvent += OnServerMaintenance;
            _wiredMultiplexer = multiplexer;
            await Bus.SubscribeAsync(multiplexer).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is RedisException or ObjectDisposedException)
        {
            Log.SubscriptionFailed(Logger, Name, exception);
        }
    }

    private void UnwireConnection()
    {
        var multiplexer = _wiredMultiplexer;
        if (multiplexer is null)
        {
            return;
        }

        multiplexer.ConnectionFailed -= OnConnectionFailed;
        multiplexer.ConnectionRestored -= OnConnectionRestored;
        multiplexer.ConfigurationChanged -= OnConfigurationChanged;
        multiplexer.ConfigurationChangedBroadcast -= OnConfigurationChanged;
        multiplexer.ServerMaintenanceEvent -= OnServerMaintenance;
    }

    private void OnConnectionFailed(object? sender, ConnectionFailedEventArgs e)
    {
        Bus.ClearLocalState();
        var endpoint = EndpointText(e.EndPoint);
        Log.ConnectionLost(Logger, Name, endpoint, e.FailureType.ToString(), e.Exception);
        if (Events.IsEnabled(CacheEventTypes.ConnectionLost))
        {
            Events.Raise(new CacheEvent(Events, CacheEventTypes.ConnectionLost, null) { Status = endpoint, Exception = e.Exception, Failure = CacheFailureReason.RedisUnavailable });
        }
    }

    private void OnConnectionRestored(object? sender, ConnectionFailedEventArgs e)
    {
        var endpoint = EndpointText(e.EndPoint);
        Log.ConnectionRestored(Logger, Name, endpoint);
        RaiseCacheWide(CacheEventTypes.ConnectionRestored, endpoint);

        // Events may have been missed while disconnected, and the server may have changed (failover, upgrade).
        Bus.ClearLocalState();
        Work.Observe(Capabilities.RecheckAsync(), "capability-recheck");
        ReplayJournal();
    }

    private void OnConfigurationChanged(object? sender, EndPointEventArgs e)
    {
        RaiseCacheWide(CacheEventTypes.Failover, "configuration_changed:" + EndpointText(e.EndPoint));
        ReplayJournal();
    }

    private void OnServerMaintenance(object? sender, StackExchange.Redis.Maintenance.ServerMaintenanceEvent e)
    {
        RaiseCacheWide(CacheEventTypes.Failover, "server_maintenance");
        ReplayJournal();
    }

    private void OnCircuitStateChanged(CircuitState previous, CircuitState current, CircuitTripReason reason)
    {
        if (Events.IsEnabled(CacheEventTypes.CircuitStateChanged))
        {
            Events.Raise(new CacheEvent(Events, CacheEventTypes.CircuitStateChanged, null)
            {
                PreviousCircuitState = ToPublic(previous),
                CircuitState = ToPublic(current),
                Status = reason == CircuitTripReason.None ? null : reason.ToString(),
            });
        }
    }

    /// <summary>Raises a per-key event if any handler wants it; allocates nothing otherwise.</summary>
    public void RaiseKeyEvent(CacheEventTypes type, in EntryKeys keys, string? status = null, string? group = null, Exception? exception = null, string? version = null)
    {
        if (Events.IsEnabled(type))
        {
            Events.Raise(new CacheEvent(Events, type, keys.Tenant)
            {
                Key = keys.UserKey.Length == 0 ? null : keys.UserKey,
                Status = status,
                Group = group,
                Exception = exception,
                Version = version,
            });
        }
    }

    /// <summary>
    /// Turns another instance's bus message into a remote lifecycle event. With <c>Events.EnableRemoteNotifications</c>,
    /// removes become Removed and tag/group/epoch advances become Invalidated; with <c>Events.EnableWriteNotifications</c>,
    /// announced writes become Added or Updated.
    /// </summary>
    private void OnRemoteEvent(string messageKind, char senderKind, string body)
    {
        if (messageKind == "k" && senderKind is InvalidationBus.AddedKind or InvalidationBus.UpdatedKind)
        {
            RaiseRemoteWrite(senderKind == InvalidationBus.AddedKind ? CacheEventTypes.Added : CacheEventTypes.Updated, body);
            return;
        }

        if (!_remoteNotifications)
        {
            return;
        }

        var soft = senderKind == InvalidationBus.SoftKind;
        switch (messageKind)
        {
            case "k" when senderKind == InvalidationBus.RemovedKind && Events.IsEnabled(CacheEventTypes.Removed):
                var separator = body.LastIndexOf('|');
                if (separator > 0 && Keys.TryParseEntryKey(body.Substring(0, separator), out var keys))
                {
                    Events.Raise(new CacheEvent(Events, CacheEventTypes.Removed, keys.Tenant)
                    {
                        Key = keys.UserKey.Length == 0 ? null : keys.UserKey,
                        Origin = CacheEventOrigin.Remote,
                    });
                }

                break;
            case "t" when Events.IsEnabled(CacheEventTypes.Invalidated):
                var tokenSeparator = body.LastIndexOf('|');
                if (tokenSeparator > 0 && Keys.TryParseVersionKey(body.Substring(0, tokenSeparator), out var tenant, out var name, out var isGroup))
                {
                    Events.Raise(new CacheEvent(Events, CacheEventTypes.Invalidated, tenant)
                    {
                        Status = (soft ? "soft:" : "hard:") + (isGroup ? "group" : "tag"),
                        Tag = isGroup ? null : name,
                        Group = isGroup ? name : null,
                        Origin = CacheEventOrigin.Remote,
                    });
                }

                break;
            case "e" when Events.IsEnabled(CacheEventTypes.Invalidated):
                var firstKey = body.Split('\n')[0];
                var isScope = Array.IndexOf(Keys.EpochKeysFor(null), firstKey) >= 0;
                Events.Raise(new CacheEvent(Events, CacheEventTypes.Invalidated, null)
                {
                    Status = (soft ? "soft:" : "hard:") + (isScope ? "scope" : "tenant"),
                    Origin = CacheEventOrigin.Remote,
                });
                break;
        }
    }

    /// <summary>An announced write of another instance (<c>k|&lt;entryKey&gt;|&lt;token&gt;</c>), as a remote Added or Updated event.</summary>
    private void RaiseRemoteWrite(CacheEventTypes type, string body)
    {
        var separator = body.LastIndexOf('|');
        if (!WriteNotifications || !Events.IsEnabled(type) || separator <= 0 || !Keys.TryParseEntryKey(body.Substring(0, separator), out var keys))
        {
            return;
        }

        Events.Raise(new CacheEvent(Events, type, keys.Tenant)
        {
            Key = keys.UserKey.Length == 0 ? null : keys.UserKey,
            Version = body.Substring(separator + 1),
            Origin = CacheEventOrigin.Remote,
        });
    }

    /// <summary>
    /// Applies reloaded options (configuration change). Invalid options are rejected and logged (1007); the settings
    /// that can change at runtime are applied (1005); changed settings that need a restart are logged (1006).
    /// Never throws: it runs on the configuration reload thread.
    /// </summary>
    public void Reload(Func<RedisCacheOptions> create)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        RedisCacheOptions next;
        try
        {
            next = create();
        }
        catch (Exception exception) when (exception is Microsoft.Extensions.Options.OptionsValidationException or InvalidOperationException or FormatException or ArgumentException)
        {
            Log.OptionsReloadRejected(Logger, Name, exception.Message);
            return;
        }

        lock (_reloadGate)
        {
            var (applied, ignored) = OptionsReload.Apply(Options, next);
            if (applied.Count > 0)
            {
                _breaker.Reconfigure(Options.CircuitBreaker);
                Events.Reconfigure(Options.Events.QueueCapacity);
                Log.OptionsReloaded(Logger, Name, applied);
            }

            if (ignored.Count > 0)
            {
                Log.OptionsReloadIgnored(Logger, Name, ignored);
            }
        }
    }

    /// <summary>Keeps a configuration change subscription alive until the cache is disposed.</summary>
    public void TrackReloadSubscription(IDisposable subscription)
    {
        lock (_reloadGate)
        {
            _reloadSubscriptions.Add(subscription);
        }
    }

    /// <summary>Raises Evicted for an entry known only by its Redis key.</summary>
    public void RaiseEvicted(string entryKey, string reason)
    {
        if (Events.IsEnabled(CacheEventTypes.Evicted) && Keys.TryParseEntryKey(entryKey, out var keys))
        {
            RaiseKeyEvent(CacheEventTypes.Evicted, keys, reason);
        }
    }

    /// <summary>Raises Invalidated after an invalidation Redis confirmed.</summary>
    /// <param name="tenant">The tenant of the calling view.</param>
    /// <param name="target"><c>tag</c>, <c>group</c>, <c>tenant</c> or <c>scope</c>.</param>
    /// <param name="names">The tags or groups; <see langword="null"/> for epochs.</param>
    /// <param name="soft">Whether the invalidation was soft.</param>
    public void RaiseInvalidated(string? tenant, string target, IEnumerable<string>? names, bool soft)
    {
        if (!Events.IsEnabled(CacheEventTypes.Invalidated))
        {
            return;
        }

        var status = (soft ? "soft:" : "hard:") + target;
        if (names is null)
        {
            Events.Raise(new CacheEvent(Events, CacheEventTypes.Invalidated, tenant) { Status = status });
            return;
        }

        foreach (var name in names)
        {
            Events.Raise(new CacheEvent(Events, CacheEventTypes.Invalidated, tenant)
            {
                Status = status,
                Tag = target == "tag" ? name : null,
                Group = target == "group" ? name : null,
            });
        }
    }

    /// <summary>Raises CacheHit or CacheMiss for a completed read (and Expired when the read found an expired entry).</summary>
    public void RaiseReadEvents<T>(in EntryKeys keys, EntryRead<T> read)
    {
        if (read.Status == ReadStatus.Expired)
        {
            RaiseKeyEvent(CacheEventTypes.Expired, keys);
        }

        var type = read.Status is ReadStatus.Fresh or ReadStatus.Stale or ReadStatus.NotFound ? CacheEventTypes.CacheHit : CacheEventTypes.CacheMiss;
        if (Events.IsEnabled(type))
        {
            // A read that could not reach Redis is a miss that carries its failure reason.
            Events.Raise(new CacheEvent(Events, type, keys.Tenant) { Key = keys.UserKey, Status = read.MetricResult, Failure = read.Failure });
        }
    }

    private static CacheCircuitState ToPublic(CircuitState state) => state switch
    {
        CircuitState.Open => CacheCircuitState.Open,
        CircuitState.HalfOpen => CacheCircuitState.HalfOpen,
        _ => CacheCircuitState.Closed,
    };

    private void RaiseCacheWide(CacheEventTypes type, string? status)
    {
        if (Events.IsEnabled(type))
        {
            Events.Raise(new CacheEvent(Events, type, null) { Status = status });
        }
    }

    private static string EndpointText(System.Net.EndPoint? endpoint) => endpoint is null ? "unknown" : EndPointCollection.ToString(endpoint);

    private void ReplayJournal() => Work.Observe(Invalidator.ReplayJournalAsync(), "failover-replay");
}
