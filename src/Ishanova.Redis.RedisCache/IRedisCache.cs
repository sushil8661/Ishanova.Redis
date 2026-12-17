namespace Ishanova.Redis.RedisCache;

/// <summary>
/// A distributed Redis cache with stampede protection, negative caching, stale-while-revalidate, fail-safe,
/// O(1) tag and scope invalidation, and application/tenant isolation.
/// </summary>
/// <remarks>
/// <para><b>Lifetime and thread safety.</b> Implementations are thread-safe singletons. Inject <see cref="IRedisCache"/>
/// for the default cache, or <c>[FromKeyedServices("name")] IRedisCache</c> / <see cref="IRedisCacheProvider"/> for named
/// caches. In applications without dependency injection, use <c>IshanovaRedisCache.Create</c>.</para>
/// <para><b>Isolation.</b> Every operation is limited to this cache's scope (and tenant, for a <see cref="ForTenant"/>
/// view). No operation reads, writes or invalidates keys of another application's isolated cache.</para>
/// <para><b>Failure behaviour.</b> Reads never throw because Redis is unavailable: they report a miss with
/// <see cref="CacheResult{T}.Failure"/> set, unless <c>RedisCacheOptions.ThrowOnReadFailure</c> is enabled. Writes report
/// failures in <see cref="CacheWriteResult"/>, and also throw <see cref="CacheWriteException"/> when
/// <c>ThrowOnWriteFailure</c> is enabled. Removes, invalidations and TTL changes always throw when they cannot be
/// confirmed, because silently losing them would serve stale data. Every failure is also logged and counted in metrics.
/// See <c>docs/ERROR-HANDLING.md</c>.</para>
/// <para><b>Cancellation.</b> A cancelled read stops waiting and throws <see cref="OperationCanceledException"/>. A
/// command already sent to Redis cannot be recalled, so a cancelled write, remove or invalidation may already have been
/// applied; all of them are safe to retry. A caller's cancellation never cancels a factory shared with other callers.</para>
/// <para><b>Round trips.</b> Costs per operation are listed in <c>docs/PERFORMANCE.md</c>. With
/// <c>EnableScopeInvalidation = false</c> and untagged entries, <see cref="GetAsync{T}"/> and <see cref="SetAsync{T}"/>
/// each cost one round trip, like plain Redis.</para>
/// </remarks>
/// <example>
/// <code language="csharp">
/// public sealed class ProductService(IRedisCache cache, IProductRepository repository)
/// {
///     public async Task&lt;Product?&gt; GetAsync(int id, CancellationToken cancellationToken)
///     {
///         var result = await cache.GetOrCreateAsync(
///             "product:" + id,
///             token =&gt; new ValueTask&lt;Product?&gt;(repository.FindAsync(id, token)),
///             new CacheEntryOptions { Expiration = TimeSpan.FromMinutes(10), Tags = new[] { "products" } },
///             cancellationToken);
///         return result.Value;
///     }
/// }
/// </code>
/// </example>
public interface IRedisCache
{
    /// <summary>The resolved scope of this cache or view.</summary>
    CacheScopeInfo Scope { get; }

    /// <summary>
    /// The lifecycle notifications of this named cache (shared by the root view and every tenant view; each event names
    /// its tenant). Subscribing is optional and costs nothing until a handler is subscribed.
    /// </summary>
    /// <example>
    /// <code language="csharp">
    /// using var subscription = cache.Events.Subscribe(CacheEventTypes.CacheMiss, e =&gt; logger.LogDebug("miss {Key}", e.Key));
    /// </code>
    /// </example>
    RedisCacheEvents Events { get; }

    /// <summary>
    /// Loads a data set into the cache (initial load, warm-up): records are streamed from <paramref name="source"/>
    /// and written in batches of <c>Bulk.MaxBatchSize</c>, at most <c>Bulk.MaxConcurrency</c> batches at a time, with
    /// the same expiration, jitter, group and consistency rules as <c>SetAsync</c>.
    /// </summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="source">The records; see <see cref="CacheInitializationSource"/> for collections, dictionaries, streams, JSON, files and callbacks.</param>
    /// <param name="options">The initialization name, entry options and duplicate-key policy; <see langword="null"/> uses the defaults.</param>
    /// <param name="progress">Receives a snapshot after every batch and at the end; <see langword="null"/> for none.</param>
    /// <param name="cancellationToken">Stops reading the source; batches already sent complete, and the result is <see cref="CacheInitializationStatus.Cancelled"/>.</param>
    /// <returns>The outcome, with counts and the first failed records. A failed load is reported, not thrown.</returns>
    /// <remarks>
    /// <para>Across instances, one instance loads and the others wait for it, then return <see cref="CacheInitializationStatus.Skipped"/>;
    /// a completed initialization is skipped until its completion marker expires (with the default expiration of the
    /// load) or is invalidated (scope, tenant, or the load's default tags and group). Use <see cref="CacheInitializationOptions.Force"/> to reload.</para>
    /// <para>There is no synchronous counterpart: a load performs many round trips and would block a thread for its whole duration.</para>
    /// </remarks>
    /// <example>
    /// <code language="csharp">
    /// var result = await cache.InitializeAsync(
    ///     CacheInitializationSource.FromJsonFile&lt;Product&gt;("products.json", p =&gt; "product:" + p.Id),
    ///     new CacheInitializationOptions { Name = "products" },
    ///     new Progress&lt;CacheInitializationProgress&gt;(p =&gt; Console.WriteLine(p)));
    /// if (!result.Succeeded) { /* inspect result.Failures and result.Exception */ }
    /// </code>
    /// </example>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">An option is invalid.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheUnavailableException">Redis could not be reached before the load started.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled while waiting for another instance.</exception>
    ValueTask<CacheInitializationResult> InitializeAsync<T>(
        CacheInitializationSource<T> source,
        CacheInitializationOptions? options = null,
        IProgress<CacheInitializationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>Reads an entry. Never calls a factory.</summary>
    /// <typeparam name="T">The cached value type. Must match the type the entry was stored with; otherwise the read is a miss.</typeparam>
    /// <param name="key">The cache key; any non-empty string. Keys are scoped to this cache (and tenant view).</param>
    /// <param name="cancellationToken">Stops waiting for the read.</param>
    /// <returns>
    /// <see cref="CacheResultStatus.Hit"/>, <see cref="CacheResultStatus.StaleHit"/> (past its fresh period, or
    /// soft-invalidated), <see cref="CacheResultStatus.NotFound"/> (a cached negative entry) or
    /// <see cref="CacheResultStatus.Miss"/>. A miss with <see cref="CacheResult{T}.Failure"/> set means Redis could not be read.
    /// </returns>
    /// <remarks>
    /// Cost: one round trip (one script plus pipelined version reads); Strict tag validation of a tagged entry adds one
    /// more. With the L1 cache enabled, a local hit costs no round trip.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheUnavailableException">Redis could not be read and <c>ThrowOnReadFailure</c> is enabled.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <seealso cref="GetOrCreateAsync{T}(string, Func{CancellationToken, ValueTask{T}}, CacheEntryOptions?, CancellationToken)"/>
    /// <seealso cref="GetManyAsync{T}"/>
    ValueTask<CacheResult<T>> GetAsync<T>(string key, CancellationToken cancellationToken = default);

    /// <summary>The synchronous counterpart of <see cref="GetAsync{T}"/>, for code that cannot be asynchronous.</summary>
    /// <remarks>
    /// Uses StackExchange.Redis's synchronous commands; it never blocks on asynchronous work. Until the connection is
    /// established, synchronous calls report <see cref="CacheFailureReason.RedisUnavailable"/> instead of waiting for it.
    /// Prefer <see cref="GetAsync{T}"/> wherever possible: a synchronous call holds its thread for the whole round trip.
    /// </remarks>
    /// <inheritdoc cref="GetAsync{T}" path="/typeparam"/>
    /// <param name="key">The cache key.</param>
    /// <returns>The same result as <see cref="GetAsync{T}"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheUnavailableException">Redis could not be read and <c>ThrowOnReadFailure</c> is enabled.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "Get, Set and Remove match IDistributedCache and IMemoryCache, which .NET developers already know; the interface is not meant to be implemented from Visual Basic.")]
    CacheResult<T> Get<T>(string key);

    /// <summary>Reads several entries in one pipelined round trip. Never calls a factory.</summary>
    /// <typeparam name="T">The cached value type of every entry.</typeparam>
    /// <param name="keys">The keys to read. Duplicates are read once.</param>
    /// <param name="cancellationToken">Stops waiting for the reads.</param>
    /// <returns>One result per distinct key, with the same meaning as <see cref="GetAsync{T}"/>.</returns>
    /// <remarks>Cost: one round trip for any number of keys (Strict tag validation of tagged entries adds one). In Redis Cluster, commands go to each key's own node.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="keys"/> or one of its keys is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A key is empty.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheUnavailableException">Redis could not be read and <c>ThrowOnReadFailure</c> is enabled.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask<IReadOnlyDictionary<string, CacheResult<T>>> GetManyAsync<T>(IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads an entry, or loads it with <paramref name="factory"/> once per key across concurrent callers (and across
    /// processes when the distributed lock is enabled) and stores it.
    /// </summary>
    /// <typeparam name="T">The cached value type.</typeparam>
    /// <param name="key">The cache key.</param>
    /// <param name="factory">
    /// Loads the value from the data source. It receives a token that is cancelled at the factory timeout or at
    /// shutdown, not when this caller cancels. A <see langword="null"/> result for a reference type is cached as
    /// not-found (negative caching); use the <see cref="CacheFactoryResult{T}"/> overload to control that explicitly.
    /// </param>
    /// <param name="options">Per-call entry options; unset values fall back to <c>DefaultEntryOptions</c>.</param>
    /// <param name="cancellationToken">Stops this caller's wait; a shared load continues for other callers.</param>
    /// <returns>The cached or loaded value. <see cref="CacheResult{T}.WriteResult"/> reports whether a loaded value was stored.</returns>
    /// <remarks>
    /// <para>Tag versions are captured before the factory runs, so a value whose source data may predate an invalidation is
    /// never served to later readers. Factory exceptions are never cached.</para>
    /// <para>A stale entry is returned immediately and refreshed once in the background. If the refresh fails and
    /// <c>EnableFailSafe</c> is set, the stale value keeps being served; the failure is logged and counted.</para>
    /// <para>Cost of a miss: the read, one round trip for the lease, re-read and version capture, and the write.</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> or <paramref name="factory"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty, or <paramref name="options"/> breaks a validation rule (the message names the rule).</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheReentrancyException">The factory requested its own key, directly or through a cycle.</exception>
    /// <exception cref="CacheFactoryTimeoutException">The factory exceeded its timeout and no stale value was available.</exception>
    /// <exception cref="CacheSourceOverloadedException">The source concurrency limit's queue timed out.</exception>
    /// <exception cref="CacheUnavailableException">Redis could not be read and <c>ThrowOnReadFailure</c> is enabled.</exception>
    /// <exception cref="CacheWriteException">The write failed and <c>ThrowOnWriteFailure</c> is enabled.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <exception cref="Exception">Any exception thrown by <paramref name="factory"/>, rethrown with its original stack trace when no stale value can be served.</exception>
    ValueTask<CacheResult<T>> GetOrCreateAsync<T>(
        string key,
        Func<CancellationToken, ValueTask<T>> factory,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads an entry, or loads it with a factory that can report "not found" (negative caching) and adjust
    /// entry options per result. Coordination is the same as the other overload.
    /// </summary>
    /// <typeparam name="T">The cached value type.</typeparam>
    /// <param name="key">The cache key.</param>
    /// <param name="factory">
    /// Loads the value. Return <see cref="CacheFactoryResult{T}.Found"/> or <see cref="CacheFactoryResult{T}.NotFound"/>,
    /// optionally with <see cref="CacheFactoryResult{T}.WithOptions"/>. <see cref="CacheFactoryContext"/> tells the
    /// factory whether a stale value exists and whether it runs as a background refresh.
    /// </param>
    /// <param name="options">Per-call entry options.</param>
    /// <param name="cancellationToken">Stops this caller's wait.</param>
    /// <returns>The cached or loaded value or not-found answer.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> or <paramref name="factory"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty, or the options break a validation rule (including per-result options that change tags).</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheReentrancyException">The factory requested its own key, directly or through a cycle.</exception>
    /// <exception cref="CacheFactoryTimeoutException">The factory exceeded its timeout and no stale value was available.</exception>
    /// <exception cref="CacheSourceOverloadedException">The source concurrency limit's queue timed out.</exception>
    /// <exception cref="CacheUnavailableException">Redis could not be read and <c>ThrowOnReadFailure</c> is enabled.</exception>
    /// <exception cref="CacheWriteException">The write failed and <c>ThrowOnWriteFailure</c> is enabled.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask<CacheResult<T>> GetOrCreateAsync<T>(
        string key,
        Func<CacheFactoryContext, CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads several entries and loads all missing ones with a single call to <paramref name="factory"/>, so a page of
    /// results costs one source query instead of one per key.
    /// </summary>
    /// <typeparam name="T">The cached value type.</typeparam>
    /// <param name="keys">The keys to read or load. Duplicates are handled once.</param>
    /// <param name="factory">
    /// Receives the keys that were missing and returns the values it found, keyed by the same strings. Keys it does not
    /// return are cached as not-found (negative caching).
    /// </param>
    /// <param name="options">Entry options applied to every loaded entry.</param>
    /// <param name="cancellationToken">Stops this caller's wait. The factory receives a token cancelled at its timeout or at shutdown.</param>
    /// <returns>One result per distinct key.</returns>
    /// <remarks>
    /// <para>Cost: one round trip for the reads, one for the version captures of the missing keys, one for the leases
    /// (with <c>UseDistributedLock</c>), the factory call, and one for the writes.</para>
    /// <para>With <c>UseDistributedLock</c> (the default), the batch takes a distributed lease per missing key, in one
    /// pipelined round trip, and calls the factory only for the keys whose lease it won. Keys leased by another process
    /// (a batch or a single-key load) are waited for until <c>LockWaitTimeout</c> and then read; keys still missing after
    /// that are loaded without a lease. Without the lock, when the circuit is open or Redis is degraded, or when the leases
    /// cannot be taken, the missing keys are loaded without leases, so two processes may both call the source.
    /// Batch loads are not coalesced in-process with concurrent single-key loads. Correctness never depends on the
    /// leases, because every write is version-checked. Stale entries are returned as stale and refreshed together in one
    /// background batch.</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="keys"/>, a key or <paramref name="factory"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A key is empty, or the options break a validation rule.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheReentrancyException">The factory requested one of the keys it is loading.</exception>
    /// <exception cref="CacheFactoryTimeoutException">The factory exceeded its timeout.</exception>
    /// <exception cref="CacheSourceOverloadedException">The source concurrency limit's queue timed out.</exception>
    /// <exception cref="CacheUnavailableException">Redis could not be read and <c>ThrowOnReadFailure</c> is enabled.</exception>
    /// <exception cref="CacheWriteException">A write failed and <c>ThrowOnWriteFailure</c> is enabled.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask<IReadOnlyDictionary<string, CacheResult<T>>> GetOrCreateManyAsync<T>(
        IReadOnlyCollection<string> keys,
        Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyDictionary<string, T>>> factory,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Forces a reload through <paramref name="factory"/>, coordinated like <c>GetOrCreateAsync</c>, and stores the result.
    /// If the factory fails and a stale value exists with fail-safe enabled, the stale value is returned.
    /// </summary>
    /// <typeparam name="T">The cached value type.</typeparam>
    /// <param name="key">The cache key.</param>
    /// <param name="factory">Loads the value.</param>
    /// <param name="options">Per-call entry options.</param>
    /// <param name="cancellationToken">Stops this caller's wait.</param>
    /// <returns>The reloaded value, or the stale value under fail-safe.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> or <paramref name="factory"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty, or the options break a validation rule.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheReentrancyException">The factory requested its own key, directly or through a cycle.</exception>
    /// <exception cref="CacheFactoryTimeoutException">The factory exceeded its timeout and no stale value was available.</exception>
    /// <exception cref="CacheSourceOverloadedException">The source concurrency limit's queue timed out.</exception>
    /// <exception cref="CacheUnavailableException">Redis could not be read and <c>ThrowOnReadFailure</c> is enabled.</exception>
    /// <exception cref="CacheWriteException">The write failed and <c>ThrowOnWriteFailure</c> is enabled.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask<CacheResult<T>> RefreshAsync<T>(
        string key,
        Func<CacheFactoryContext, CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores a value unconditionally (last writer wins in Redis arrival order). Failures are reported in the result and,
    /// when <c>ThrowOnWriteFailure</c> is enabled, thrown as <see cref="CacheWriteException"/>.
    /// </summary>
    /// <typeparam name="T">The value type. Byte arrays and <see cref="string"/> values are stored raw, without JSON.</typeparam>
    /// <param name="key">The cache key.</param>
    /// <param name="value">The value to store. <see langword="null"/> byte arrays and strings are rejected.</param>
    /// <param name="options">Per-call entry options, including <see cref="CacheEntryOptions.TagSnapshot"/>.</param>
    /// <param name="cancellationToken">Checked before sending; a sent write cannot be recalled.</param>
    /// <returns>
    /// <see cref="CacheWriteStatus.Written"/>, or a failure with its reason. A failed write leaves any previous value in place.
    /// </returns>
    /// <remarks>
    /// <para>Without <see cref="CacheEntryOptions.TagSnapshot"/>, tag versions are captured at the moment of the call, so a
    /// value loaded before an invalidation and stored after it can survive. Use <see cref="CaptureTagVersionsAsync(CacheEntryOptions, CancellationToken)"/> to
    /// prevent that.</para>
    /// <para>Cost: one round trip to capture versions and one to write. The capture is skipped for untagged entries when
    /// <c>EnableScopeInvalidation</c> is <see langword="false"/>, and in Bounded mode when all versions are cached locally.</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty, the options break a validation rule, or the snapshot belongs to another view.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheWriteException">The write failed and <c>ThrowOnWriteFailure</c> is enabled.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before sending.</exception>
    ValueTask<CacheWriteResult> SetAsync<T>(string key, T value, CacheEntryOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>The synchronous counterpart of <see cref="SetAsync{T}"/>.</summary>
    /// <remarks>Never blocks on asynchronous work; until the connection exists, the write fails fast with <see cref="CacheWriteFailureReason.RedisUnavailable"/>.</remarks>
    /// <inheritdoc cref="SetAsync{T}" path="/typeparam"/>
    /// <param name="key">The cache key.</param>
    /// <param name="value">The value to store.</param>
    /// <param name="options">Per-call entry options.</param>
    /// <returns>The same result as <see cref="SetAsync{T}"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty, or the options break a validation rule.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheWriteException">The write failed and <c>ThrowOnWriteFailure</c> is enabled.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "Get, Set and Remove match IDistributedCache and IMemoryCache, which .NET developers already know; the interface is not meant to be implemented from Visual Basic.")]
    CacheWriteResult Set<T>(string key, T value, CacheEntryOptions? options = null);

    /// <summary>Stores several values with the same options, in two pipelined round trips for any number of entries.</summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="items">The keys and values. A key that appears more than once is written with its last value.</param>
    /// <param name="options">Entry options applied to every entry. <see cref="CacheEntryOptions.TagSnapshot"/> is supported.</param>
    /// <param name="cancellationToken">Checked before sending.</param>
    /// <returns>One write result per distinct key. Each write succeeds or fails on its own; the batch is not atomic.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="items"/> or a key is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A key is empty, or the options break a validation rule.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheWriteException">A write failed and <c>ThrowOnWriteFailure</c> is enabled (the first failure is thrown after all writes completed).</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before sending.</exception>
    ValueTask<IReadOnlyDictionary<string, CacheWriteResult>> SetManyAsync<T>(
        IReadOnlyCollection<KeyValuePair<string, T>> items,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes an entry. The tombstone blocks older loads while Redis retains it.
    /// Early eviction can let an earlier load that observed a miss restore stale data.
    /// </summary>
    /// <param name="key">The cache key.</param>
    /// <param name="cancellationToken">Checked before sending and between retries.</param>
    /// <returns>A task that completes when Redis confirmed the remove.</returns>
    /// <remarks>Removing an absent key succeeds. Safe to retry. Transient failures are retried when <c>InvalidationRetry.MaxRetries</c> is above zero.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheUnavailableException">The remove could not be confirmed. Failures are never swallowed.</exception>
    /// <exception cref="CacheConfigurationException">The Redis server failed the capability check.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>The synchronous counterpart of <see cref="RemoveAsync"/>, without retries.</summary>
    /// <param name="key">The cache key.</param>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheUnavailableException">The remove could not be confirmed, including before the connection exists.</exception>
    /// <exception cref="CacheConfigurationException">The Redis server failed the capability check.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    void Remove(string key);

    /// <summary>Removes several entries in one pipelined round trip. Each remove is atomic; the batch is not.</summary>
    /// <param name="keys">The keys to remove. Duplicates are removed once.</param>
    /// <param name="cancellationToken">Checked before sending and between retries.</param>
    /// <returns>A task that completes when every remove was confirmed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="keys"/> or a key is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A key is empty.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheUnavailableException">A single-key remove could not be confirmed.</exception>
    /// <exception cref="CacheInvalidationException">Some removes were not confirmed; the exception lists both sides by key hash. Retrying all keys is safe.</exception>
    /// <exception cref="CacheConfigurationException">The Redis server failed the capability check.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask RemoveManyAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default);

    /// <summary>Returns the remaining time-to-live of an entry, or <see langword="null"/> when no valid entry exists.</summary>
    /// <param name="key">The cache key.</param>
    /// <param name="cancellationToken">Stops waiting for the read.</param>
    /// <returns>The remaining lifetime of a stored value or not-found entry; <see langword="null"/> for absent, removed or hard-invalidated entries.</returns>
    /// <remarks>Throws instead of returning <see langword="null"/> when Redis cannot be read, so an outage is never mistaken for an absent entry.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheUnavailableException">Redis could not be read.</exception>
    /// <exception cref="CacheConfigurationException">The Redis server failed the capability check.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask<TimeSpan?> GetTimeToLiveAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes the remaining time-to-live of an entry, and restarts its freshness clock so <c>FreshFor</c> counts from now.
    /// For a sliding entry, the new lifetime never extends past its maximum lifetime.
    /// </summary>
    /// <param name="key">The cache key.</param>
    /// <param name="timeToLive">The new remaining lifetime; greater than zero and at most <c>MaxEntryLifetime</c>.</param>
    /// <param name="cancellationToken">Checked before each round trip.</param>
    /// <returns><see langword="true"/> when the entry existed and was changed; <see langword="false"/> when no valid entry existed or it was replaced concurrently.</returns>
    /// <remarks>Cost: two round trips (read, then a version-checked change). A concurrent write always wins.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeToLive"/> is not positive or exceeds <c>MaxEntryLifetime</c>.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheUnavailableException">The change could not be confirmed.</exception>
    /// <exception cref="CacheConfigurationException">The Redis server failed the capability check.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask<bool> SetTimeToLiveAsync(string key, TimeSpan timeToLive, CancellationToken cancellationToken = default);

    /// <summary>
    /// Restarts the sliding-expiration window of an entry without reading its value, capped at its maximum lifetime.
    /// Entries without sliding expiration are left unchanged.
    /// </summary>
    /// <param name="key">The cache key.</param>
    /// <param name="cancellationToken">Checked before each round trip.</param>
    /// <returns><see langword="true"/> when a valid entry exists (and, for a sliding entry, its window was restarted).</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheUnavailableException">The touch could not be confirmed.</exception>
    /// <exception cref="CacheConfigurationException">The Redis server failed the capability check.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask<bool> TouchAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>The synchronous counterpart of <see cref="TouchAsync"/>, using synchronous Redis calls (no blocking on asynchronous work).</summary>
    /// <param name="key">The cache key.</param>
    /// <returns><see langword="true"/> when a live entry exists.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="CacheUnavailableException">Redis could not be reached.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    bool Touch(string key);

    /// <summary>
    /// Whether a servable value is cached for <paramref name="key"/>: fresh, or stale within its lifetime (a read would
    /// return Hit or StaleHit). A cached not-found answer does not count. Nothing is deserialized and the entry is not
    /// touched (no sliding renewal, no L1 fill).
    /// </summary>
    /// <param name="key">The cache key.</param>
    /// <param name="cancellationToken">Checked before sending.</param>
    /// <returns><see langword="true"/> when a value exists.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty.</exception>
    /// <exception cref="CacheUnavailableException">Redis could not be reached: the answer is unknown, so it is not reported as <see langword="false"/>.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    ValueTask<bool> ExistsAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>The synchronous counterpart of <see cref="ExistsAsync"/>.</summary>
    /// <param name="key">The cache key.</param>
    /// <returns><see langword="true"/> when a value exists.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="CacheUnavailableException">Redis could not be reached.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    bool Exists(string key);

    /// <summary>The synchronous counterpart of <see cref="GetTimeToLiveAsync"/>.</summary>
    /// <param name="key">The cache key.</param>
    /// <returns>The remaining logical lifetime, or <see langword="null"/> when no live entry exists.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="CacheUnavailableException">Redis could not be reached.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    TimeSpan? GetTimeToLive(string key);

    /// <summary>The synchronous counterpart of <see cref="SetTimeToLiveAsync"/>; capped by a fixed group lifetime in the same way.</summary>
    /// <param name="key">The cache key.</param>
    /// <param name="timeToLive">The new logical lifetime; greater than zero and at most <c>MaxEntryLifetime</c>.</param>
    /// <returns><see langword="false"/> when no live entry exists.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeToLive"/> is out of range.</exception>
    /// <exception cref="CacheUnavailableException">Redis could not be reached.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    bool SetTimeToLive(string key, TimeSpan timeToLive);

    /// <summary>
    /// Replaces the value of an existing entry; does nothing when the key has no value (<see cref="CacheWriteStatus.ConditionNotMet"/>).
    /// Equivalent to <c>SetAsync</c> with <see cref="CacheWriteCondition.IfExists"/>.
    /// </summary>
    /// <param name="key">The cache key.</param>
    /// <param name="value">The new value.</param>
    /// <param name="options">Entry options of the new value; <c>WriteCondition</c> must be left unset.</param>
    /// <param name="cancellationToken">Checked before sending.</param>
    /// <returns>Written, or ConditionNotMet when there was no value.</returns>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty or an option is invalid.</exception>
    /// <exception cref="CacheWriteException">The write failed and <c>ThrowOnWriteFailure</c> is set.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    ValueTask<CacheWriteResult> UpdateAsync<T>(string key, T value, CacheEntryOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>The synchronous counterpart of <see cref="UpdateAsync{T}(string, T, CacheEntryOptions?, CancellationToken)"/>.</summary>
    /// <param name="key">The cache key.</param>
    /// <param name="value">The new value.</param>
    /// <param name="options">Entry options of the new value; <c>WriteCondition</c> must be left unset.</param>
    /// <returns>Written, or ConditionNotMet when there was no value.</returns>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty or an option is invalid.</exception>
    /// <exception cref="CacheWriteException">The write failed and <c>ThrowOnWriteFailure</c> is set.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    CacheWriteResult Update<T>(string key, T value, CacheEntryOptions? options = null);

    /// <summary>
    /// Updates an existing value from its current value (read-modify-write) with optimistic concurrency: the write
    /// succeeds only if no other writer changed the entry since it was read, and is retried up to 8 times otherwise.
    /// </summary>
    /// <param name="key">The cache key.</param>
    /// <param name="update">Computes the new value from the current one. May run more than once; must not have side effects.</param>
    /// <param name="options">Default tags are added to the input tags. An explicit non-empty tag list replaces them.</param>
    /// <param name="cancellationToken">Checked between attempts.</param>
    /// <returns>Written; ConditionNotMet when there was no value; SupersededByNewerVersion when every attempt lost a race.</returns>
    /// <example>
    /// <code language="csharp">
    /// await cache.UpdateAsync&lt;Cart&gt;("cart:42", cart =&gt; cart with { Items = cart.Items.Add(item) });
    /// </code>
    /// </example>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> or <paramref name="update"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="options"/> sets <c>SourceVersion</c> or the merged tag count exceeds <c>MaxTagsPerEntry</c>.</exception>
    /// <exception cref="CacheUnavailableException">Redis could not be read and <c>ThrowOnReadFailure</c> is set.</exception>
    /// <exception cref="CacheWriteException">The write failed and <c>ThrowOnWriteFailure</c> is set.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    ValueTask<CacheWriteResult> UpdateAsync<T>(string key, Func<T, T> update, CacheEntryOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>The synchronous counterpart of <see cref="UpdateAsync{T}(string, Func{T, T}, CacheEntryOptions?, CancellationToken)"/>.</summary>
    /// <param name="key">The cache key.</param>
    /// <param name="update">Computes the new value from the current one. May run more than once; must not have side effects.</param>
    /// <param name="options">Default tags are added to the input tags. An explicit non-empty tag list replaces them.</param>
    /// <returns>Written; ConditionNotMet when there was no value; SupersededByNewerVersion when every attempt lost a race.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> or <paramref name="update"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="options"/> sets <c>SourceVersion</c> or the merged tag count exceeds <c>MaxTagsPerEntry</c>.</exception>
    /// <exception cref="CacheWriteException">The write failed and <c>ThrowOnWriteFailure</c> is set.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    CacheWriteResult Update<T>(string key, Func<T, T> update, CacheEntryOptions? options = null);

    /// <summary>Hard-invalidates every entry carrying <paramref name="tag"/>, in O(1) regardless of how many entries carry it.</summary>
    /// <param name="tag">The tag; non-empty and at most <c>MaxTagLength</c> characters.</param>
    /// <param name="cancellationToken">Checked before sending and between retries.</param>
    /// <returns>A task that completes when Redis confirmed the invalidation.</returns>
    /// <remarks>In Strict mode, reads that start after this call returns never return an invalidated entry. In Bounded mode, other processes may serve them for up to <c>BoundedStaleness</c>.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="tag"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="tag"/> is empty or too long.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheUnavailableException">The invalidation could not be confirmed. Failures are never swallowed.</exception>
    /// <exception cref="CacheConfigurationException">The Redis server failed the capability check.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask InvalidateTagAsync(string tag, CancellationToken cancellationToken = default);

    /// <summary>Invalidates every entry carrying <paramref name="tag"/>, hard or soft.</summary>
    /// <param name="tag">The tag.</param>
    /// <param name="mode">Whether affected entries are discarded (<see cref="CacheInvalidationMode.Hard"/>) or served stale while refreshed (<see cref="CacheInvalidationMode.Soft"/>).</param>
    /// <param name="cancellationToken">Checked before sending and between retries.</param>
    /// <returns>A task that completes when Redis confirmed the invalidation.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="tag"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="tag"/> is empty or too long.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheUnavailableException">The invalidation could not be confirmed.</exception>
    /// <exception cref="CacheConfigurationException">The Redis server failed the capability check.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask InvalidateTagAsync(string tag, CacheInvalidationMode mode, CancellationToken cancellationToken = default);

    /// <summary>Hard-invalidates several tags. Each tag is invalidated atomically; the batch is not.</summary>
    /// <param name="tags">The tags. Duplicates are invalidated once.</param>
    /// <param name="cancellationToken">Checked before sending and between retries.</param>
    /// <returns>A task that completes when every tag was invalidated.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="tags"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A tag is empty or too long.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheUnavailableException">A single tag could not be invalidated.</exception>
    /// <exception cref="CacheInvalidationException">
    /// One or more of several tags could not be invalidated. Tags that succeeded stay invalidated; see
    /// <see cref="CacheInvalidationException.FailedTags"/> and <see cref="CacheInvalidationException.SucceededTags"/>.
    /// </exception>
    /// <exception cref="CacheConfigurationException">The Redis server failed the capability check.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask InvalidateTagsAsync(IReadOnlyCollection<string> tags, CancellationToken cancellationToken = default);

    /// <summary>Invalidates several tags, hard or soft. Each tag is invalidated atomically; the batch is not.</summary>
    /// <param name="tags">The tags.</param>
    /// <param name="mode">Hard or soft invalidation.</param>
    /// <param name="cancellationToken">Checked before sending and between retries.</param>
    /// <returns>A task that completes when every tag was invalidated.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="tags"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A tag is empty or too long.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheUnavailableException">A single tag could not be invalidated.</exception>
    /// <exception cref="CacheInvalidationException">One or more of several tags could not be invalidated.</exception>
    /// <exception cref="CacheConfigurationException">The Redis server failed the capability check.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask InvalidateTagsAsync(IReadOnlyCollection<string> tags, CacheInvalidationMode mode, CancellationToken cancellationToken = default);

    /// <summary>
    /// Hard-invalidates every entry of the group context <paramref name="group"/>, in O(1) regardless of how many entries
    /// it has (§9.5a). The next write to the group starts a new context; entries written before this call are never
    /// served again.
    /// </summary>
    /// <param name="group">The group name, as passed in <see cref="CacheEntryOptions.Group"/>; non-empty and at most <c>MaxTagLength</c> characters.</param>
    /// <param name="cancellationToken">Checked before sending and between retries.</param>
    /// <returns>A task that completes when Redis confirmed the invalidation.</returns>
    /// <remarks>
    /// A group context with a fixed <see cref="CacheEntryOptions.GroupExpiration"/> keeps its remaining lifetime. In
    /// Strict mode, reads that start after this call returns never return an invalidated entry; in Bounded mode, other
    /// processes may serve them for up to <c>BoundedStaleness</c>. Entries are deleted from Redis in the background by
    /// the reclaimer, or at the latest when their TTL ends.
    /// </remarks>
    /// <example>
    /// <code>
    /// await cache.SetAsync("order:42", order, new CacheEntryOptions { Group = "customer:7" });
    /// await cache.InvalidateGroupAsync("customer:7"); // every entry of customer 7 is now a miss
    /// </code>
    /// </example>
    /// <exception cref="ArgumentNullException"><paramref name="group"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="group"/> is empty or too long.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheUnavailableException">The invalidation could not be confirmed. Failures are never swallowed.</exception>
    /// <exception cref="CacheConfigurationException">The Redis server failed the capability check.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask InvalidateGroupAsync(string group, CancellationToken cancellationToken = default);

    /// <summary>Invalidates every entry of the group context <paramref name="group"/>, hard or soft.</summary>
    /// <param name="group">The group name.</param>
    /// <param name="mode">Whether the group's entries are discarded (<see cref="CacheInvalidationMode.Hard"/>) or served stale while refreshed (<see cref="CacheInvalidationMode.Soft"/>).</param>
    /// <param name="cancellationToken">Checked before sending and between retries.</param>
    /// <returns>A task that completes when Redis confirmed the invalidation.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="group"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="group"/> is empty or too long.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheUnavailableException">The invalidation could not be confirmed.</exception>
    /// <exception cref="CacheConfigurationException">The Redis server failed the capability check.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask InvalidateGroupAsync(string group, CacheInvalidationMode mode, CancellationToken cancellationToken = default);

    /// <summary>
    /// Registers active refresh of <paramref name="key"/>: <paramref name="factory"/> reloads it now and then every
    /// <paramref name="interval"/>, so readers keep getting fresh values without waiting for a load (§9.9a). A
    /// <see langword="null"/> result is cached as "not found".
    /// </summary>
    /// <typeparam name="T">The cached value type.</typeparam>
    /// <param name="key">The cache key.</param>
    /// <param name="factory">Loads the current value from the source of truth.</param>
    /// <param name="interval">Time between reloads; must be shorter than the entry's <see cref="CacheEntryOptions.Expiration"/>.</param>
    /// <param name="options">Entry options of the reloaded value; <see langword="null"/> uses the cache defaults.</param>
    /// <returns>A registration; dispose it to stop refreshing. Refreshing also stops when the cache is disposed.</returns>
    /// <remarks>
    /// Each reload runs the <c>RefreshAsync</c> path: one load per key at a time in the process, coordinated across
    /// processes by the distributed lease, version-checked when written, and covered by fail-safe. Until a reload has
    /// succeeded and been written, readers keep getting the committed value. A failed reload is logged and counted
    /// (<c>cache.scheduled_refresh</c>) and retried at the next interval. Several processes may register the same key: a
    /// tick is skipped when the entry was written within the last half interval, so the source is normally called about
    /// once per interval in total.
    /// </remarks>
    /// <example>
    /// <code>
    /// // At startup: keep the exchange rates fresh every minute.
    /// var registration = cache.ScheduleRefresh("rates", token => ratesClient.GetAsync(token), TimeSpan.FromMinutes(1),
    ///     new CacheEntryOptions { Expiration = TimeSpan.FromMinutes(10) });
    /// </code>
    /// </example>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> or <paramref name="factory"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty, or <paramref name="options"/> violates a validation rule.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="interval"/> is not positive or not shorter than the expiration.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    IDisposable ScheduleRefresh<T>(string key, Func<CancellationToken, ValueTask<T>> factory, TimeSpan interval, CacheEntryOptions? options = null);

    /// <summary>
    /// Registers active refresh of <paramref name="key"/> with a factory that can report "not found", return per-result
    /// options or a source version (see <see cref="CacheFactoryResult{T}"/>).
    /// </summary>
    /// <typeparam name="T">The cached value type.</typeparam>
    /// <param name="key">The cache key.</param>
    /// <param name="factory">Loads the current value from the source of truth.</param>
    /// <param name="interval">Time between reloads; must be shorter than the entry's <see cref="CacheEntryOptions.Expiration"/>.</param>
    /// <param name="options">Entry options of the reloaded value; <see langword="null"/> uses the cache defaults.</param>
    /// <returns>A registration; dispose it to stop refreshing.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> or <paramref name="factory"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty, or <paramref name="options"/> violates a validation rule.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="interval"/> is not positive or not shorter than the expiration.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    IDisposable ScheduleRefresh<T>(
        string key,
        Func<CacheFactoryContext, CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        TimeSpan interval,
        CacheEntryOptions? options = null);

    /// <summary>
    /// Captures current tag and scope versions so that a value loaded outside <c>GetOrCreateAsync</c> can be stored with
    /// <c>SetAsync</c> without surviving an invalidation that happened during the load.
    /// </summary>
    /// <param name="tags">The tags the value will be stored with.</param>
    /// <param name="cancellationToken">Checked before sending.</param>
    /// <returns>An opaque snapshot to pass in <see cref="CacheEntryOptions.TagSnapshot"/>.</returns>
    /// <example>
    /// <code language="csharp">
    /// var snapshot = await cache.CaptureTagVersionsAsync(new[] { "orders" });
    /// var orders = await repository.LoadOrdersAsync();
    /// await cache.SetAsync("orders:recent", orders, new CacheEntryOptions { Tags = new[] { "orders" }, TagSnapshot = snapshot });
    /// </code>
    /// </example>
    /// <exception cref="ArgumentNullException"><paramref name="tags"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A tag is empty, too long, or there are more than <c>MaxTagsPerEntry</c>.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheUnavailableException">Redis could not be reached.</exception>
    /// <exception cref="CacheConfigurationException">The Redis server failed the capability check.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask<CacheTagSnapshot> CaptureTagVersionsAsync(IReadOnlyCollection<string> tags, CancellationToken cancellationToken = default);

    /// <summary>
    /// Captures every version an entry written with <paramref name="options"/> depends on: its tags, the scope and, unlike
    /// the tag-only overload, its group context. A value stored with the snapshot is invalid to readers if any of them
    /// was invalidated after the capture.
    /// </summary>
    /// <param name="options">The options the value will be stored with; only <c>Tags</c>, <c>Group</c> and <c>GroupExpiration</c> are used.</param>
    /// <param name="cancellationToken">Checked before sending.</param>
    /// <returns>An opaque snapshot to pass in <see cref="CacheEntryOptions.TagSnapshot"/>.</returns>
    /// <example>
    /// <code language="csharp">
    /// var options = new CacheEntryOptions { Tags = new[] { "orders" }, Group = "customer:42" };
    /// var snapshot = await cache.CaptureTagVersionsAsync(options);
    /// var orders = await repository.LoadOrdersAsync(42);
    /// await cache.SetAsync("orders:42", orders, options with { TagSnapshot = snapshot });
    /// </code>
    /// </example>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A tag or the group is empty or too long, or there are more than <c>MaxTagsPerEntry</c> tags.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheUnavailableException">Redis could not be reached.</exception>
    /// <exception cref="CacheConfigurationException">The Redis server failed the capability check.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask<CacheTagSnapshot> CaptureTagVersionsAsync(CacheEntryOptions options, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the current members of a group context: the keys of the values that a read would currently return and
    /// that were written with <see cref="CacheEntryOptions.Group"/> = <paramref name="group"/> under its current version.
    /// </summary>
    /// <param name="group">The group name.</param>
    /// <param name="maxKeys">The most members to return; <see cref="CacheGroupMembers.IsComplete"/> reports whether more exist. Default 10 000.</param>
    /// <param name="cancellationToken">Cancels the listing between round trips.</param>
    /// <returns>The members; keys stored only as hashes are counted, not returned.</returns>
    /// <remarks>
    /// Cost: one round trip for the group version, one pipelined round trip for the membership buckets, and one per 256
    /// candidates to verify them, each with a full validated read. Intended for management and diagnostics, not for
    /// request paths. Group membership is recorded for every grouped write, at the cost of three pipelined commands.
    /// </remarks>
    /// <example>
    /// <code language="csharp">
    /// var members = await cache.GetGroupMembersAsync("customer:42");
    /// foreach (var key in members.Keys) { Console.WriteLine(key); }
    /// </code>
    /// </example>
    /// <exception cref="ArgumentNullException"><paramref name="group"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="group"/> is empty or longer than <c>MaxTagLength</c>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxKeys"/> is less than 1.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheUnavailableException">Redis could not be reached.</exception>
    /// <exception cref="CacheConfigurationException">The Redis server failed the capability check.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask<CacheGroupMembers> GetGroupMembersAsync(string group, int maxKeys = 10_000, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the remaining lifetime of a group context: for a group with a fixed <see cref="CacheEntryOptions.GroupExpiration"/>,
    /// the time until it and every member expire; for a renewing group, the time until it would lapse if no entry used it.
    /// </summary>
    /// <param name="group">The group name.</param>
    /// <param name="cancellationToken">Checked before sending.</param>
    /// <returns>The remaining lifetime, or <see langword="null"/> when the group context does not exist.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="group"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="group"/> is empty or longer than <c>MaxTagLength</c>.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheUnavailableException">Redis could not be reached.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    ValueTask<TimeSpan?> GetGroupTimeToLiveAsync(string group, CancellationToken cancellationToken = default);

    /// <summary>
    /// Hard-invalidates every entry in this cache's scope in O(<c>ScopeEpochShards</c>), independent of the number of
    /// entries. On a tenant view, only that tenant's entries. Never affects other scopes. The safe replacement for FLUSHDB.
    /// </summary>
    /// <param name="cancellationToken">Checked before sending and between retries.</param>
    /// <returns>A task that completes when every epoch shard advanced.</returns>
    /// <remarks>Not atomic across epoch shards; retrying after a failure is safe. Memory is reclaimed as entries expire; use <see cref="IRedisCacheMaintenance.PurgeScopeAsync"/> to reclaim it immediately.</remarks>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view, or <c>EnableScopeInvalidation</c> is <see langword="false"/>.</exception>
    /// <exception cref="CacheInvalidationException">Not every epoch shard could be advanced; the exception lists those that were.</exception>
    /// <exception cref="CacheConfigurationException">The Redis server failed the capability check.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask InvalidateAllAsync(CancellationToken cancellationToken = default);

    /// <summary>Invalidates every entry in this cache's scope (or tenant), hard or soft.</summary>
    /// <param name="mode">Hard or soft invalidation.</param>
    /// <param name="cancellationToken">Checked before sending and between retries.</param>
    /// <returns>A task that completes when every epoch shard advanced.</returns>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view, or <c>EnableScopeInvalidation</c> is <see langword="false"/>.</exception>
    /// <exception cref="CacheInvalidationException">Not every epoch shard could be advanced.</exception>
    /// <exception cref="CacheConfigurationException">The Redis server failed the capability check.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask InvalidateAllAsync(CacheInvalidationMode mode, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns a view whose keys, tags, epochs, leases and semantic scope are isolated to <paramref name="tenantId"/>.
    /// Cheap to create; callers may cache it.
    /// </summary>
    /// <param name="tenantId">The tenant; any non-blank string. With <c>HashKeys</c> it never appears in Redis key names.</param>
    /// <returns>A tenant view sharing this cache's connection, policies and background services.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="tenantId"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is empty or whitespace.</exception>
    /// <exception cref="InvalidOperationException">This is already a tenant view.</exception>
    IRedisCache ForTenant(string tenantId);
}
