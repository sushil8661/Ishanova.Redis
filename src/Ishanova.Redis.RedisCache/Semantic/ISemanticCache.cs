namespace Ishanova.Redis.RedisCache.Semantic;

/// <summary>
/// Caches LLM responses by exact prompt and, when the configuration permits it and the call opts in, by semantic similarity.
/// Matches never cross tenant, model or parameter boundaries (G-S1), and response content is never shared across tenants (G-S2).
/// </summary>
/// <remarks>
/// <para>Thread-safe singleton per named cache. Similarity search requires an <c>IEmbeddingGenerator&lt;string, Embedding&lt;float&gt;&gt;</c>
/// and a Redis server with the search module; with <c>SemanticCacheOptions.AllowSemanticSearch = false</c> neither is needed. Whether a semantic match actually fits the new prompt depends on the embedding
/// model and the similarity threshold; tune <c>MinSimilarity</c> per model.</para>
/// <para>Failure behaviour matches <see cref="IRedisCache"/>: lookups never throw because Redis is unavailable (they
/// report a miss with <see cref="SemanticCacheResult{T}.Failure"/> set, unless <c>ThrowOnReadFailure</c> is enabled);
/// embedding failures fall back to exact matching; removes and invalidations throw when they cannot be confirmed. Soft
/// invalidation keeps answers as stale fallbacks that similarity matching ignores.</para>
/// <para>Cost: an exact lookup reads the document, validates its versions and reads its content (a few round trips, no
/// embedding call). A similarity lookup adds one embedding call, one vector search and the reads of its candidates.</para>
/// </remarks>
/// <example>
/// <code language="csharp">
/// var request = new SemanticCacheRequest("What is our refund policy?", "my-model-v1")
/// {
///     Parameters = new Dictionary&lt;string, string&gt; { ["temperature"] = "0" },
/// };
/// var answer = await semanticCache.GetOrCreateAsync(
///     request,
///     token =&gt; new ValueTask&lt;string&gt;(chat.AskAsync(request.Prompt, token)),
///     new SemanticCacheEntryOptions { AllowSemanticMatch = true });
/// </code>
/// </example>
public interface ISemanticCache
{
    /// <summary>
    /// Returns a cached response for the request (exact match first; similarity match if <see cref="SemanticCacheEntryOptions.AllowSemanticMatch"/>),
    /// or runs <paramref name="factory"/> once per prompt across concurrent callers and stores its response.
    /// </summary>
    /// <typeparam name="T">The response type.</typeparam>
    /// <param name="request">The prompt and the scope it must match exactly (model, parameters).</param>
    /// <param name="factory">Produces the response; receives a token cancelled at the factory timeout or at shutdown.</param>
    /// <param name="options">Per-call options: similarity opt-in and threshold, expiration, tags.</param>
    /// <param name="cancellationToken">Stops this caller's wait; a shared load continues for other callers.</param>
    /// <returns>The cached or produced response, how it was matched, and the write result when the factory ran.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> or <paramref name="factory"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The options break a validation rule.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheConfigurationException">The embedding dimensions do not match the configuration or index.</exception>
    /// <exception cref="CacheFactoryTimeoutException">The factory exceeded its timeout.</exception>
    /// <exception cref="CacheReentrancyException">The factory requested the same prompt re-entrantly.</exception>
    /// <exception cref="CacheSourceOverloadedException">The source concurrency limit's queue timed out.</exception>
    /// <exception cref="CacheUnavailableException">Redis could not be read and <c>ThrowOnReadFailure</c> is enabled.</exception>
    /// <exception cref="CacheWriteException">The write failed and <c>ThrowOnWriteFailure</c> is enabled.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <exception cref="Exception">Any exception thrown by <paramref name="factory"/>, rethrown with its original stack trace. Factory exceptions are never cached.</exception>
    ValueTask<SemanticCacheResult<T>> GetOrCreateAsync<T>(
        SemanticCacheRequest request,
        Func<CancellationToken, ValueTask<T>> factory,
        SemanticCacheEntryOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>Returns a cached response for the request without calling a factory.</summary>
    /// <typeparam name="T">The response type.</typeparam>
    /// <param name="request">The prompt and its scope.</param>
    /// <param name="options">Per-call options; <see cref="SemanticCacheEntryOptions.AllowSemanticMatch"/> enables similarity matching.</param>
    /// <param name="cancellationToken">Stops waiting for the lookup.</param>
    /// <returns>A hit with its match kind, or a miss (with <see cref="SemanticCacheResult{T}.Failure"/> set when Redis could not be read).</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheConfigurationException">The embedding dimensions do not match the configuration or index.</exception>
    /// <exception cref="CacheUnavailableException">Redis could not be read and <c>ThrowOnReadFailure</c> is enabled.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask<SemanticCacheResult<T>> GetAsync<T>(
        SemanticCacheRequest request,
        SemanticCacheEntryOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns zero, one or several cached responses for the request, so the caller can choose which to use: the exact
    /// request first, then (double opt-in: <see cref="SemanticSearchOptions.AllowSemanticMatch"/> and a configuration
    /// that permits it for the cache, tenant and group) responses to similar prompts, by descending similarity. Each
    /// match carries its prompt, response, similarity and group. Never calls a factory.
    /// </summary>
    /// <typeparam name="T">The response type.</typeparam>
    /// <param name="request">The prompt and the scope every match must share exactly (tenant view, model, parameters).</param>
    /// <param name="options">The similarity opt-in, threshold, result limit and group; <see langword="null"/> searches the exact request only, among responses without a group.</param>
    /// <param name="cancellationToken">Stops waiting for the search.</param>
    /// <returns>The matches (only current responses), whether similar prompts were searched, and a Redis failure if any.</returns>
    /// <remarks>
    /// <para>Boundaries: matches never cross the cache's scope (application or shared name, and namespace), the tenant,
    /// the model, the parameters or the group. Without <see cref="SemanticSearchOptions.Group"/>, only responses stored
    /// without a group are returned.</para>
    /// <para>Cost: an exact-only search costs what an exact lookup costs (no embedding call). A similarity search adds one embedding call, one vector
    /// search and one validation and content read per candidate, run concurrently.</para>
    /// </remarks>
    /// <example>
    /// <code language="csharp">
    /// var found = await semanticCache.SearchAsync&lt;string&gt;(
    ///     new SemanticCacheRequest("customer", "my-model-v1"),
    ///     new SemanticSearchOptions { AllowSemanticMatch = true, MinSimilarity = 0.8, MaxResults = 10, Group = "crm" });
    /// foreach (var match in found.Matches)
    /// {
    ///     Console.WriteLine(match.Prompt + " (" + match.Similarity.ToString("F2") + "): " + match.Value);
    /// }
    /// </code>
    /// </example>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">An option is invalid.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheConfigurationException">The embedding dimensions do not match the configuration or index.</exception>
    /// <exception cref="CacheUnavailableException">Redis could not be read and <c>ThrowOnReadFailure</c> is enabled.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask<SemanticSearchResult<T>> SearchAsync<T>(
        SemanticCacheRequest request,
        SemanticSearchOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Loads responses in bulk (warm-up), for example answers prepared offline. One instance loads per
    /// <see cref="SemanticInitializationOptions.Name"/> and tenant; the others wait and skip. Records are written in
    /// batches of <c>Bulk.MaxBatchSize</c>, at most <c>Bulk.MaxConcurrency</c> at a time, with the same expiration, tag
    /// and group rules as <see cref="SetAsync"/>. Each batch embeds, in one generator call, only the prompts whose
    /// tenant and group permit similarity search; the others are stored exact-only, without an embedding call.
    /// </summary>
    /// <typeparam name="T">The response type.</typeparam>
    /// <param name="records">The records, read once as a stream.</param>
    /// <param name="options">The load name, default options and duplicate policy; <see langword="null"/> uses the defaults.</param>
    /// <param name="progress">Receives a snapshot after every batch and at the end.</param>
    /// <param name="cancellationToken">Stops reading the records; the result is then <see cref="CacheInitializationStatus.Cancelled"/>.</param>
    /// <returns>The outcome, with counts and the first failed records. A failed load is reported, not thrown.</returns>
    /// <remarks>
    /// A response whose prompt could not be embedded (the generator failed) is still stored for exact matching, as with
    /// <c>SetManyAsync</c>; the failure is logged and counted. A generator returning the wrong dimensions stops the load.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="records"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">An option is invalid.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheUnavailableException">Redis could not be reached before the load started.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    ValueTask<CacheInitializationResult> InitializeAsync<T>(
        IAsyncEnumerable<SemanticInitializationRecord<T>> records,
        SemanticInitializationOptions? options = null,
        IProgress<CacheInitializationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>Loads responses in bulk from a collection; see the <see cref="IAsyncEnumerable{T}"/> overload.</summary>
    /// <typeparam name="T">The response type.</typeparam>
    /// <param name="records">The records.</param>
    /// <param name="options">The load name, default options and duplicate policy.</param>
    /// <param name="progress">Receives a snapshot after every batch and at the end.</param>
    /// <param name="cancellationToken">Stops the load.</param>
    /// <returns>The outcome.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="records"/> is <see langword="null"/>.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    ValueTask<CacheInitializationResult> InitializeAsync<T>(
        IEnumerable<SemanticInitializationRecord<T>> records,
        SemanticInitializationOptions? options = null,
        IProgress<CacheInitializationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns a cached response, or calls <paramref name="factory"/>, which may answer "not found": a not-found answer is
    /// cached for <see cref="SemanticCacheEntryOptions.NotFoundExpiration"/> (negative caching) and matched exactly only.
    /// </summary>
    /// <typeparam name="T">The response type.</typeparam>
    /// <param name="request">The prompt and its scope.</param>
    /// <param name="factory">Produces the response, or <see cref="CacheFactoryResult{T}.NotFound"/>. Per-result options:
    /// only <c>Expiration</c> and <c>NotFoundExpiration</c> are applied; <c>SourceVersion</c> is not supported.</param>
    /// <param name="options">Per-call options; <see langword="null"/> uses the defaults.</param>
    /// <param name="cancellationToken">Cancels this caller's wait; the shared load continues for other callers.</param>
    /// <returns>A Hit, a NotFound or (when the factory fails and a soft-invalidated response exists) a StaleHit.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> or <paramref name="factory"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">An option is invalid.</exception>
    /// <exception cref="CacheConfigurationException">The embedding generator or the Redis server is misconfigured.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    ValueTask<SemanticCacheResult<T>> GetOrCreateAsync<T>(
        SemanticCacheRequest request,
        Func<CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        SemanticCacheEntryOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>Looks up several requests concurrently (bounded by <c>Bulk.MaxConcurrency</c>), without calling a factory.</summary>
    /// <param name="requests">The requests; results are returned in the same order.</param>
    /// <param name="options">Options applied to every request.</param>
    /// <param name="cancellationToken">Cancels embedding calls.</param>
    /// <returns>One result per request.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="requests"/> or one of its items is <see langword="null"/>.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    ValueTask<IReadOnlyList<SemanticCacheResult<T>>> GetManyAsync<T>(
        IReadOnlyList<SemanticCacheRequest> requests,
        SemanticCacheEntryOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores a response for the request unconditionally (replacing any current one), for responses produced outside
    /// <c>GetOrCreateAsync</c>. The prompt is embedded and indexed for later semantic matches.
    /// </summary>
    /// <param name="request">The prompt and its scope.</param>
    /// <param name="value">The response.</param>
    /// <param name="options">Expiration, tags and group; <see langword="null"/> uses the defaults.</param>
    /// <param name="cancellationToken">Checked before sending.</param>
    /// <returns>The write outcome.</returns>
    /// <exception cref="CacheWriteException">The write failed and <c>ThrowOnWriteFailure</c> is set.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    ValueTask<CacheWriteResult> SetAsync<T>(SemanticCacheRequest request, T value, SemanticCacheEntryOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Stores several responses; all prompts are embedded in one generator call.</summary>
    /// <param name="items">The requests and their responses.</param>
    /// <param name="options">Options applied to every item.</param>
    /// <param name="cancellationToken">Checked before sending.</param>
    /// <returns>One write outcome per item, in order.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="items"/> is <see langword="null"/>.</exception>
    /// <exception cref="CacheWriteException">A write failed and <c>ThrowOnWriteFailure</c> is set.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    ValueTask<IReadOnlyList<CacheWriteResult>> SetManyAsync<T>(
        IReadOnlyList<KeyValuePair<SemanticCacheRequest, T>> items,
        SemanticCacheEntryOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>Removes the exact cached responses of several requests in one round trip.</summary>
    /// <param name="requests">The requests.</param>
    /// <param name="cancellationToken">Checked before sending.</param>
    /// <returns>A task that completes when Redis confirmed every remove.</returns>
    /// <exception cref="CacheUnavailableException">Redis could not confirm the removes.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    ValueTask RemoveManyAsync(IReadOnlyList<SemanticCacheRequest> requests, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether a current response is cached for exactly this request (no semantic match, no embedding call, nothing
    /// deserialized). Soft-invalidated and not-found answers do not count.
    /// </summary>
    /// <param name="request">The prompt and its scope.</param>
    /// <param name="cancellationToken">Checked before sending.</param>
    /// <returns><see langword="true"/> when a current response exists.</returns>
    /// <exception cref="CacheUnavailableException">Redis could not be reached; the answer is unknown.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    ValueTask<bool> ExistsAsync(SemanticCacheRequest request, CancellationToken cancellationToken = default);

    /// <summary>The remaining lifetime of the exact cached response, or <see langword="null"/> when there is none.</summary>
    /// <param name="request">The prompt and its scope.</param>
    /// <param name="cancellationToken">Checked before sending.</param>
    /// <returns>The remaining lifetime.</returns>
    /// <exception cref="CacheUnavailableException">Redis could not be reached.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    ValueTask<TimeSpan?> GetTimeToLiveAsync(SemanticCacheRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets the remaining lifetime of the exact cached response, capped by a fixed group lifetime. Its deduplicated
    /// content is extended when needed and never shortened.
    /// </summary>
    /// <param name="request">The prompt and its scope.</param>
    /// <param name="timeToLive">The new lifetime; greater than zero and at most <c>MaxEntryLifetime</c>.</param>
    /// <param name="cancellationToken">Checked before sending.</param>
    /// <returns><see langword="false"/> when no response is cached for the request.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeToLive"/> is out of range.</exception>
    /// <exception cref="CacheUnavailableException">Redis could not be reached.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    ValueTask<bool> SetTimeToLiveAsync(SemanticCacheRequest request, TimeSpan timeToLive, CancellationToken cancellationToken = default);

    /// <summary>Removes the cached response of this exact request. Protection against in-flight loads depends on Redis retaining the version fence.</summary>
    /// <param name="request">The exact request whose response is removed. Similar prompts are not affected.</param>
    /// <param name="cancellationToken">Checked before sending.</param>
    /// <returns>A task that completes when Redis confirmed the remove.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheUnavailableException">The remove could not be confirmed.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask RemoveAsync(SemanticCacheRequest request, CancellationToken cancellationToken = default);

    /// <summary>Logically invalidates every response (and every regular cache entry of this cache) carrying the tag, in O(1).</summary>
    /// <param name="tag">The tag.</param>
    /// <param name="cancellationToken">Checked before sending and between retries.</param>
    /// <returns>A task that completes when Redis confirmed the invalidation.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="tag"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="tag"/> is empty or too long.</exception>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view.</exception>
    /// <exception cref="CacheUnavailableException">The invalidation could not be confirmed.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask InvalidateTagAsync(string tag, CancellationToken cancellationToken = default);

    /// <summary>
    /// Invalidates every response stored with <paramref name="tag"/>. <see cref="CacheInvalidationMode.Soft"/> keeps them
    /// as stale fallbacks: <c>GetAsync</c> returns a StaleHit, <c>GetOrCreateAsync</c> calls the factory and serves the
    /// stale response only if the factory fails, and semantic matching ignores them.
    /// </summary>
    /// <param name="tag">The tag.</param>
    /// <param name="mode">Hard or soft.</param>
    /// <param name="cancellationToken">Checked before sending.</param>
    /// <returns>A task that completes when Redis confirmed the invalidation.</returns>
    /// <exception cref="CacheUnavailableException">Redis could not confirm the invalidation.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    ValueTask InvalidateTagAsync(string tag, CacheInvalidationMode mode, CancellationToken cancellationToken = default);

    /// <summary>
    /// Invalidates every response stored with <see cref="SemanticCacheEntryOptions.Group"/> = <paramref name="group"/>,
    /// and every regular entry of that group in the cache of the same name.
    /// </summary>
    /// <param name="group">The group.</param>
    /// <param name="mode">Hard (default) or soft; see <see cref="InvalidateTagAsync(string, CacheInvalidationMode, CancellationToken)"/>.</param>
    /// <param name="cancellationToken">Checked before sending.</param>
    /// <returns>A task that completes when Redis confirmed the invalidation.</returns>
    /// <exception cref="CacheUnavailableException">Redis could not confirm the invalidation.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    ValueTask InvalidateGroupAsync(string group, CacheInvalidationMode mode = CacheInvalidationMode.Hard, CancellationToken cancellationToken = default);

    /// <summary>Invalidates every response and entry of this view (root: the whole cache; tenant view: the tenant).</summary>
    /// <param name="mode">Hard or soft.</param>
    /// <param name="cancellationToken">Checked before sending.</param>
    /// <returns>A task that completes when Redis confirmed the invalidation.</returns>
    /// <exception cref="CacheUnavailableException">Redis could not confirm the invalidation.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    ValueTask InvalidateAllAsync(CacheInvalidationMode mode, CancellationToken cancellationToken = default);

    /// <summary>Logically invalidates every response and entry of this cache's scope (or tenant, on a tenant view).</summary>
    /// <param name="cancellationToken">Checked before sending and between retries.</param>
    /// <returns>A task that completes when every epoch shard advanced.</returns>
    /// <exception cref="InvalidOperationException">The cache requires a tenant and this is the root view, or <c>EnableScopeInvalidation</c> is <see langword="false"/>.</exception>
    /// <exception cref="CacheInvalidationException">Not every epoch shard could be advanced.</exception>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask InvalidateAllAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns a view isolated to <paramref name="tenantId"/>. Responses are never shared between tenants.</summary>
    /// <param name="tenantId">The tenant; any non-blank string.</param>
    /// <returns>A tenant view of this semantic cache.</returns>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is null, empty or whitespace.</exception>
    /// <exception cref="InvalidOperationException">This is already a tenant view.</exception>
    ISemanticCache ForTenant(string tenantId);
}
