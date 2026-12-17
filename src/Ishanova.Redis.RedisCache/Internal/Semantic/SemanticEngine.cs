using Ishanova.Redis.RedisCache.Configuration;
using Ishanova.Redis.RedisCache.Internal.Cleanup;
using Ishanova.Redis.RedisCache.Internal.Compatibility;
using Ishanova.Redis.RedisCache.Internal.Coordination;
using Ishanova.Redis.RedisCache.Internal.Diagnostics;
using Ishanova.Redis.RedisCache.Internal.Resilience;
using Ishanova.Redis.RedisCache.Internal.Entries;
using Ishanova.Redis.RedisCache.Internal.Keys;
using Ishanova.Redis.RedisCache.Internal.Tags;
using Ishanova.Redis.RedisCache.Semantic;
using Ishanova.Redis.RedisCache.Serialization;
using Microsoft.Extensions.AI;
using StackExchange.Redis;

namespace Ishanova.Redis.RedisCache.Internal.Semantic;

/// <summary>
/// Semantic caching (ARCHITECTURE.md §9.12): an exact lookup by document ID first (no embedding call), then, only when
/// the caller opts in and the configuration permits it (double opt-in), a KNN search restricted to the exact scope
/// fingerprint and the caller's group. Where similarity search is not permitted, nothing is embedded or indexed. Writes use the same protections as
/// entries: single-flight, lease, snapshot before the factory, and a version-conditional write.
/// </summary>
internal sealed class SemanticEngine
{
    private readonly CacheContext _context;
    private readonly SemanticCacheOptions _options;
    private readonly IEmbeddingGenerator<string, Embedding<float>>? _embeddings;
    private readonly Dictionary<string, PolicySettings> _tenantPolicies;
    private readonly Dictionary<string, PolicySettings> _groupPolicies;

    public SemanticEngine(CacheContext context, SemanticCacheOptions options, IEmbeddingGenerator<string, Embedding<float>>? embeddings)
    {
        _context = context;
        _options = options;
        SearchEnabled = options.AllowSemanticSearch;
        if (SearchEnabled && embeddings is null)
        {
            throw new CacheConfigurationException("Semantic caching for cache '" + context.Name + "' permits similarity search and requires an IEmbeddingGenerator<string, Embedding<float>>.");
        }

        _embeddings = SearchEnabled ? embeddings : null;

        // Copied once: the options object stays mutable, but the cache's policies are fixed for its lifetime.
        _tenantPolicies = CopyPolicies(options.TenantPolicies);
        _groupPolicies = CopyPolicies(options.GroupPolicies);
        Index = new SemanticIndex(context, options);
        Store = new SemanticStore(context);
    }

    /// <summary>Whether the cache permits similarity search at all; when not, no index is created and nothing is embedded.</summary>
    public bool SearchEnabled { get; }

    /// <summary>The default lifetime of stored responses.</summary>
    public TimeSpan DefaultExpiration => _options.DefaultExpiration;

    public SemanticIndex Index { get; }

    public SemanticStore Store { get; }

    public SemanticLookup Prepare(string? tenant, SemanticCacheRequest request, SemanticCacheEntryOptions? options, int? maxResults = null)
    {
        Guard.NotNull(request, nameof(request));
        Guard.NotNull(request.Prompt, nameof(request) + "." + nameof(request.Prompt));
        Guard.NotNullOrWhiteSpace(request.ModelId, nameof(request) + "." + nameof(request.ModelId));

        var expiration = options?.Expiration ?? _options.DefaultExpiration;
        ThrowIfInvalidLifetime(expiration, "Expiration", nameof(options));

        // Tags and the group are validated and resolved exactly as for entries, so both APIs share one version space.
        var resolved = _context.EntryOptions.Resolve(
            new CacheEntryOptions { Tags = options?.Tags, Group = options?.Group, GroupExpiration = options?.GroupExpiration },
            EntryOperation.Load);
        var policy = ResolvePolicy(tenant, resolved.Group);
        var minSimilarity = options?.MinSimilarity ?? policy.MinSimilarity;
        if (!SemanticCacheOptionsValidator.IsValidSimilarity(minSimilarity))
        {
            throw new ArgumentException("MinSimilarity must be greater than 0 and at most 1.", nameof(options));
        }

        var effectiveMaxResults = maxResults ?? policy.MaxResults;
        if (!SemanticCacheOptionsValidator.IsValidMaxResults(effectiveMaxResults))
        {
            throw new ArgumentException("MaxResults must be between 1 and " + RedisCacheDefaults.SemanticMaxResultsLimit + ".", nameof(maxResults));
        }

        var versionKeys = _context.VersionKeysFor(tenant, resolved);
        var notFoundExpiration = options?.NotFoundExpiration ?? resolved.NotFoundExpiration;
        ThrowIfInvalidLifetime(notFoundExpiration, "NotFoundExpiration", nameof(options));

        var prompt = PromptNormalizer.Normalize(request.Prompt);
        var fingerprint = SemanticScope.Fingerprint(tenant, request);
        var documentId = SemanticScope.DocumentId(tenant, fingerprint, prompt);
        var shard = _context.Keys.EpochShard(documentId);
        return new SemanticLookup(
            tenant,
            prompt,
            fingerprint,
            documentId,
            _context.Keys.SemanticDocumentKey(documentId),
            _context.Keys.EntryScopeEpochKey(shard),
            _context.Keys.EntryTenantEpochKey(tenant, shard),
            options?.AllowSemanticMatch ?? false,
            minSimilarity,
            expiration,
            notFoundExpiration,
            versionKeys,
            resolved.Group,
            policy.Permitted,
            effectiveMaxResults,
            _context.Options.HashKeys ? null : prompt);
    }

    public async ValueTask<SemanticCacheResult<T>> GetAsync<T>(SemanticLookup lookup, CancellationToken cancellationToken)
    {
        var outcome = await LookupAsync<T>(lookup, cancellationToken).ConfigureAwait(false);
        _context.ThrowIfReadFailed("semantic_get", outcome.Failure);
        return outcome.ToResult();
    }

    public async ValueTask<IReadOnlyList<SemanticCacheResult<T>>> GetManyAsync<T>(IReadOnlyList<SemanticLookup> lookups, CancellationToken cancellationToken)
    {
        // Each lookup is one or two round trips; they run concurrently, bounded by the bulk concurrency limit.
        var outcomes = await Concurrency.ForEachAsync(lookups, _context.Options.Bulk.MaxConcurrency, lookup => LookupAsync<T>(lookup, cancellationToken)).ConfigureAwait(false);
        var results = new SemanticCacheResult<T>[outcomes.Length];
        for (var i = 0; i < outcomes.Length; i++)
        {
            _context.ThrowIfReadFailed("semantic_get_many", outcomes[i].Failure);
            results[i] = outcomes[i].ToResult();
        }

        return results;
    }

    public async ValueTask<SemanticCacheResult<T>> GetOrCreateAsync<T>(
        SemanticLookup lookup,
        Func<CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        CancellationToken cancellationToken)
    {
        ReentrancyGuard.ThrowIfLoading(lookup.DocumentKey, LogKey.Hash(lookup.DocumentKey));
        var found = await LookupAsync<T>(lookup, cancellationToken).ConfigureAwait(false);
        _context.ThrowIfReadFailed("semantic_get_or_create", found.Failure);
        if (found.IsHit)
        {
            return found.ToResult();
        }

        for (var attempt = 1; ; attempt++)
        {
            var joinedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            var observedBeforeJoin = found;
            var outcome = await _context.Flights
                .RunAsync(lookup.DocumentKey, () => LoadAsync(lookup, factory, observedBeforeJoin), _context.Metrics.StampedeCoalesced, cancellationToken)
                .ConfigureAwait(false);
            if (outcome.ObservedFrom >= joinedAt)
            {
                _context.ThrowIfWriteFailed(outcome.WriteResult);
                return outcome.ToResult(found.Failure);
            }

            // This caller joined a flight that had already made its observations: an invalidation or remove may have
            // completed in between, and its result must not be served unverified (P1-02, as EntryLoader.RunFlightAsync).
            var reread = await LookupAsync<T>(lookup, cancellationToken).ConfigureAwait(false);
            if (reread.IsHit)
            {
                return reread.ToResult();
            }

            if (!reread.RedisAvailable)
            {
                // Redis cannot be read, so no invalidation can be observed either: the flight's result is the best answer.
                _context.ThrowIfWriteFailed(outcome.WriteResult);
                return outcome.ToResult(reread.Failure);
            }

            found = reread;
            if (attempt == MaxFlightAttempts)
            {
                var own = await LoadAsync(lookup, factory, found).WaitAsync(cancellationToken).ConfigureAwait(false);
                _context.ThrowIfWriteFailed(own.WriteResult);
                return own.ToResult(found.Failure);
            }
        }
    }

    /// <summary>How many flights a late joiner tries before it loads on its own (bounds the work after repeated races).</summary>
    private const int MaxFlightAttempts = 2;

    /// <summary>Stores a response unconditionally, replacing any current document for the request (SetAsync).</summary>
    public async ValueTask<CacheWriteResult> SetAsync<T>(SemanticLookup lookup, T value, byte[]? embedding, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = await _context.Redis.TryAsync("semantic-capture", database => CaptureAsync(database, lookup)).ConfigureAwait(false);
        var result = snapshot.Succeeded
            ? await WriteAsync(lookup, CacheFactoryResult<T>.Found(value), EntryState.Unconditional, embedding, snapshot.Value).ConfigureAwait(false)
            : snapshot.Failure!.ToWriteResult();
        _context.Metrics.Write(result);
        _context.ThrowIfWriteFailed(result);
        return result;
    }

    /// <summary>Stores several responses; the prompts permitted for similarity search are embedded in one generator call.</summary>
    public async ValueTask<IReadOnlyList<CacheWriteResult>> SetManyAsync<T>(IReadOnlyList<SemanticLookup> lookups, IReadOnlyList<T> values, CancellationToken cancellationToken)
    {
        var embeddings = await EmbedPermittedAsync(lookups, cancellationToken).ConfigureAwait(false);
        var indexes = new int[lookups.Count];
        for (var i = 0; i < indexes.Length; i++)
        {
            indexes[i] = i;
        }

        return await Concurrency.ForEachAsync(
            indexes,
            _context.Options.Bulk.MaxConcurrency,
            i => SetAsync(lookups[i], values[i], embeddings[i], cancellationToken).AsTask()).ConfigureAwait(false);
    }

    /// <summary>Removes the exact documents of several requests in one pipelined round trip.</summary>
    public async ValueTask RemoveManyAsync(IReadOnlyList<SemanticLookup> lookups, CancellationToken cancellationToken)
    {
        var documentIds = new string[lookups.Count];
        for (var i = 0; i < documentIds.Length; i++)
        {
            documentIds[i] = lookups[i].DocumentId;
        }

        var removed = await _context.Redis.RunOrThrowAsync("semantic-remove", async database =>
        {
            var removes = Array.ConvertAll(documentIds, documentId => Store.RemoveAsync(database, documentId));
            return await Task.WhenAll(removes).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        for (var i = 0; i < removed.Length; i++)
        {
            if (removed[i] is null)
            {
                // Nothing of the cache's was there; the foreign data is reported, never deleted (P1-08, G-E8).
                _context.Metrics.Invalidation("foreign_value");
                Log.ForeignValueLeftUntouched(_context.Logger, _context.Name, LogKey.Hash(lookups[i].DocumentKey));
            }
        }
        _context.Journal?.Record(new JournalOperation(JournalOperationKind.SemanticRemove, documentIds));
        _context.Metrics.Invalidation("removed");
    }

    /// <summary>Whether a current (not stale, not not-found) response is stored for exactly this request.</summary>
    public async ValueTask<bool> ExistsAsync(SemanticLookup lookup, CancellationToken cancellationToken) =>
        await _context.Redis.RunOrThrowAsync("semantic-exists", async database =>
        {
            var document = await Store.ReadAsync(database, lookup.DocumentId).ConfigureAwait(false);
            var envelope = document.Exists ? EntryEnvelopeCodec.Read(document.Metadata!).Envelope : null;
            if (envelope is not { Kind: EntryKind.Value })
            {
                return false;
            }

            var validity = await _context.Validator.ValidateAsync(database, envelope.Snapshot, lookup.ScopeEpochKey, lookup.TenantEpochKey, null).ConfigureAwait(false);
            return validity == SnapshotValidity.Current && await database.KeyExistsAsync(document.ContentKey).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

    /// <summary>The remaining lifetime of the exact document, or <see langword="null"/> when there is none.</summary>
    public async ValueTask<TimeSpan?> GetTimeToLiveAsync(SemanticLookup lookup, CancellationToken cancellationToken)
    {
        var pttl = await _context.Redis
            .RunOrThrowAsync("semantic-ttl", async database =>
            {
                // Same visibility as the regular cache: a hard-invalidated document, or one whose content is gone, has no
                // lifetime to report even while it is still physically stored (P2-07).
                var live = await ReadLiveDocumentAsync(database, lookup).ConfigureAwait(false);
                return live is null ? -2 : (long)await database.ExecuteAsync("PTTL", (RedisKey)lookup.DocumentKey).ConfigureAwait(false);
            }, cancellationToken)
            .ConfigureAwait(false);
        return pttl > 0 ? TimeSpan.FromMilliseconds(pttl) : null;
    }

    /// <summary>
    /// The exact document when it is logically live: stored, not hard-invalidated (soft-invalidated documents stay live as
    /// stale fallbacks), and, for a response, with its content. Not-found answers count, as in the regular cache.
    /// </summary>
    private async Task<(SemanticDocument Document, EntryEnvelope Envelope)?> ReadLiveDocumentAsync(IDatabaseAsync database, SemanticLookup lookup)
    {
        var document = await Store.ReadAsync(database, lookup.DocumentId).ConfigureAwait(false);
        var envelope = document.Exists ? EntryEnvelopeCodec.Read(document.Metadata!).Envelope : null;
        if (envelope is not { Kind: EntryKind.Value or EntryKind.NotFound })
        {
            return null;
        }

        var validity = await _context.Validator.ValidateAsync(database, envelope.Snapshot, lookup.ScopeEpochKey, lookup.TenantEpochKey, null).ConfigureAwait(false);
        if (validity == SnapshotValidity.Invalid)
        {
            return null;
        }

        if (envelope.Kind == EntryKind.Value && !await database.KeyExistsAsync(document.ContentKey).ConfigureAwait(false))
        {
            return null;
        }

        return (document, envelope);
    }

    /// <summary>
    /// Sets the exact document's remaining lifetime, capped by a fixed group lifetime. The shared content is extended
    /// first (never shortened), so the document cannot outlive it. Returns <see langword="false"/> when there is no document.
    /// </summary>
    public async ValueTask<bool> SetTimeToLiveAsync(SemanticLookup lookup, TimeSpan timeToLive, CancellationToken cancellationToken) =>
        await _context.Redis.RunOrThrowAsync("semantic-expire", async database =>
        {
            // An invalidated document is never extended: it would only keep dead data in memory (P2-07).
            var live = await ReadLiveDocumentAsync(database, lookup).ConfigureAwait(false);
            if (live is null)
            {
                return false;
            }

            var (document, envelope) = live.Value;

            var capMs = await CacheContext.GroupLifetimeCapAsync(database, _context.Keys, envelope).ConfigureAwait(false);
            var ttlMs = Math.Min((long)timeToLive.TotalMilliseconds, capMs);
            return await Store.ExpireAsync(database, lookup.DocumentKey, document.Version, document.ContentKey!, ttlMs).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

    private Task<VersionSnapshot> CaptureAsync(IDatabaseAsync database, SemanticLookup lookup) =>
        TagVersionStore.CaptureSnapshotAsync(database, lookup.ScopeEpochKey, lookup.TenantEpochKey, lookup.VersionKeys, _context.VersionKeyLifetimes);

    private async Task<SemanticOutcome<T>> LookupAsync<T>(SemanticLookup lookup, CancellationToken cancellationToken)
    {
        // The caller stops waiting when its token is cancelled; the Redis reply is then discarded (P2-08).
        var exact = await ReadExactAsync<T>(lookup).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (exact.IsHit || !exact.RedisAvailable || !lookup.SemanticSearchEnabled)
        {
            _context.Metrics.SemanticLookup(exact.IsHit ? "exact" : "none");
            return exact;
        }

        Index.ThrowIfMisconfigured();
        var embedding = await TryEmbedAsync(lookup.Prompt, cancellationToken).ConfigureAwait(false);
        if (embedding is null)
        {
            _context.Metrics.SemanticLookup("none");
            return exact;
        }

        var search = await _context.Redis.TryAsync("semantic-search", database => FindSimilarAsync<T>(database, lookup, embedding)).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!search.Succeeded)
        {
            // The exact read worked but the similarity search did not: the caller learns that Redis failed (and the read
            // policy applies), instead of an ordinary miss; the exact outcome stays the stale fallback (P2-05).
            _context.Metrics.SemanticLookup("none");
            return exact.WithEmbedding(embedding).WithFailure(search.Failure!.ReadFailure);
        }

        var match = search.Value;
        _context.Metrics.SemanticLookup(match is null ? "none" : "semantic");

        // A soft-stale exact document is kept as the stale fallback when no current similar response exists.
        return match is null
            ? exact.WithEmbedding(embedding)
            : new SemanticOutcome<T>(CacheResultStatus.Hit, CacheValueSource.RedisCache, SemanticMatchKind.Semantic, match.Value.Similarity, match.Value.Value, exact.Observed, embedding, null);
    }

    private async Task<SemanticOutcome<T>> ReadExactAsync<T>(SemanticLookup lookup)
    {
        var call = await _context.Redis.TryAsync("semantic-read", async database =>
        {
            var document = await Store.ReadAsync(database, lookup.DocumentId).ConfigureAwait(false);
            if (!document.Exists)
            {
                return SemanticOutcome<T>.Miss(document.Observed, null);
            }

            var read = await TryReadDocumentAsync<T>(database, lookup.DocumentKey, lookup.ScopeEpochKey, lookup.TenantEpochKey, document.Version, document.ContentKey!, document.Metadata!).ConfigureAwait(false);
            return read.Status == CacheResultStatus.Miss
                ? SemanticOutcome<T>.Miss(document.Observed, null)
                : new SemanticOutcome<T>(read.Status, CacheValueSource.RedisCache, SemanticMatchKind.Exact, null, read.Value, document.Observed, null, null);
        }).ConfigureAwait(false);
        return call.Succeeded ? call.Value : SemanticOutcome<T>.Unavailable(call.Failure!.ReadFailure);
    }

    private async Task<(T? Value, double Similarity)?> FindSimilarAsync<T>(IDatabase database, SemanticLookup lookup, byte[] embedding)
    {
        await Index.EnsureReadyAsync().ConfigureAwait(false);
        Index.ThrowIfMisconfigured();
        var candidates = await Index.SearchAsync(database, lookup.ScopeFingerprint, lookup.GroupTag, embedding, _options.CandidateCount).ConfigureAwait(false);
        foreach (var candidate in candidates)
        {
            var documentId = SemanticStore.DocumentIdOf(candidate.DocumentKey);
            if (candidate.Similarity < lookup.MinSimilarity
                || documentId is null
                || candidate.ContentKey is null
                || candidate.Metadata is null
                || !VersionToken.TryParse(candidate.Version, out var version))
            {
                continue;
            }

            var shard = _context.Keys.EpochShard(documentId);
            var tenantEpochKey = _context.Keys.EntryTenantEpochKey(lookup.Tenant, shard);
            var read = await TryReadDocumentAsync<T>(database, candidate.DocumentKey, _context.Keys.EntryScopeEpochKey(shard), tenantEpochKey, version, candidate.ContentKey, candidate.Metadata).ConfigureAwait(false);

            // Only current values answer a similar prompt: a soft-stale or not-found answer for another prompt is no answer.
            if (read.Status == CacheResultStatus.Hit)
            {
                return (read.Value, candidate.Similarity);
            }
        }

        return null;
    }

    /// <summary>
    /// Validates a document like an entry (fingerprints, tags, group and epoch shards) and reads its content.
    /// Returns Hit, StaleHit (soft-invalidated: kept, not deleted), NotFound (a cached negative answer) or Miss.
    /// Invalid documents and documents whose content expired are deleted lazily, only at the version that was read.
    /// </summary>
    private async Task<(CacheResultStatus Status, T? Value)> TryReadDocumentAsync<T>(
        IDatabase database,
        string documentKey,
        string? scopeEpochKey,
        string? tenantEpochKey,
        VersionToken version,
        string contentKey,
        byte[] metadata)
    {
        var envelope = EntryEnvelopeCodec.Read(metadata).Envelope;
        if (envelope is null
            || envelope.TypeFingerprint != TypeFingerprint<T>.Value
            || envelope.SerializerFingerprint != _context.Payloads.FingerprintFor<T>())
        {
            _context.ReportInvalidPayload(documentKey, "semantic_metadata_mismatch");
            return (CacheResultStatus.Miss, default);
        }

        var validity = await _context.Validator.ValidateAsync(database, envelope.Snapshot, scopeEpochKey, tenantEpochKey, null).ConfigureAwait(false);
        if (validity == SnapshotValidity.Invalid)
        {
            _context.Metrics.TagValidationRejected();
            _context.Background.Run("semantic-lazy-delete", db => Store.DeleteIfVersion(db, documentKey, version));
            return (CacheResultStatus.Miss, default);
        }

        if (envelope.Kind == EntryKind.NotFound)
        {
            // A soft-invalidated negative answer is no longer an answer; there is no stale value to fall back to.
            return validity == SnapshotValidity.Current ? (CacheResultStatus.NotFound, default) : (CacheResultStatus.Miss, default);
        }

        var content = (byte[]?)await SemanticStore.GetContentAsync(database, contentKey).ConfigureAwait(false);
        if (content is null)
        {
            _context.Background.Run("semantic-lazy-delete", db => Store.DeleteIfVersion(db, documentKey, version));
            return (CacheResultStatus.Miss, default);
        }

        if (!_context.Payloads.TryDecode<T>(content, envelope.IsCompressed, out var value, out _))
        {
            _context.ReportInvalidPayload(documentKey, "deserialization_failed");
            return (CacheResultStatus.Miss, default);
        }

        return (validity == SnapshotValidity.Current ? CacheResultStatus.Hit : CacheResultStatus.StaleHit, value);
    }

    private async Task<SemanticOutcome<T>> LoadAsync<T>(SemanticLookup lookup, Func<CancellationToken, ValueTask<CacheFactoryResult<T>>> factory, SemanticOutcome<T> found)
    {
        ReentrancyGuard.MarkLoading(lookup.DocumentKey);
        var flightStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        var outcome = await LoadCoreAsync(lookup, factory, found).ConfigureAwait(false);
        outcome.ObservedFrom = flightStarted;
        return outcome;
    }

    private async Task<SemanticOutcome<T>> LoadCoreAsync<T>(SemanticLookup lookup, Func<CancellationToken, ValueTask<CacheFactoryResult<T>>> factory, SemanticOutcome<T> found)
    {
        var observed = found.Observed;
        var defaults = _context.EntryOptions.Resolve(null, EntryOperation.Load);
        string? leaseOwner = null;
        var leaseKey = _context.Keys.SemanticLeaseKey(lookup.DocumentId);
        try
        {
            if (defaults.UseDistributedLock && found.RedisAvailable && !_context.Redis.IsDegraded)
            {
                var owner = Guid.NewGuid().ToString("N");
                var leaseTtl = _context.LeaseTtl(defaults.FactoryTimeout);
                var waitStarted = _context.TimeProvider.GetTimestamp();
                while (true)
                {
                    var acquired = await _context.Redis.TryAsync("semantic-lease", database => EntryStore.TryAcquireLease(database, leaseKey, owner, leaseTtl)).ConfigureAwait(false);
                    if (!acquired.Succeeded)
                    {
                        break;
                    }

                    if (acquired.Value)
                    {
                        leaseOwner = owner;
                        // A previous holder may have published and released between our miss and SET NX.
                        var latest = await ReadExactAsync<T>(lookup).ConfigureAwait(false);
                        if (latest.IsHit)
                        {
                            return latest;
                        }

                        if (latest.RedisAvailable)
                        {
                            observed = latest.Observed;
                        }

                        break;
                    }

                    var remaining = _context.LockWaitTimeout - _context.TimeProvider.GetElapsedTime(waitStarted);
                    if (remaining <= TimeSpan.Zero)
                    {
                        break;
                    }

                    var wait = await LeasePolling.WaitAsync(
                        () => ReadExactAsync<T>(lookup),
                        () => _context.IsLeaseHeldAsync(leaseKey),
                        read => read.IsHit,
                        read =>
                        {
                            if (read.RedisAvailable)
                            {
                                observed = read.Observed;
                            }
                        },
                        remaining,
                        _context.TimeProvider,
                        _context.ShutdownToken).ConfigureAwait(false);
                    if (wait.Read is { } ready)
                    {
                        return ready;
                    }

                    if (wait.Outcome != LeaseWaitOutcome.Released)
                    {
                        break;
                    }
                }
            }

            return await LoadWithFactoryAsync(lookup, factory, observed, found, defaults).ConfigureAwait(false);
        }
        finally
        {
            if (leaseOwner is not null)
            {
                var owner = leaseOwner;
                _context.Background.Run("semantic-lease-release", database => EntryStore.ReleaseLease(database, leaseKey, owner));
            }
        }
    }

    private async Task<SemanticOutcome<T>> LoadWithFactoryAsync<T>(
        SemanticLookup lookup,
        Func<CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        EntryState observed,
        SemanticOutcome<T> found,
        ResolvedEntryOptions defaults)
    {
        var deadline = new LoadDeadline(_context, defaults.FactoryTimeout);
        // G-T4: versions are captured before the factory runs.
        var snapshotCall = await _context.Redis.TryAsync("semantic-capture", database => CaptureAsync(database, lookup)).ConfigureAwait(false);

        var run = await _context.Factories.RunAsync(factory, defaults.FactoryTimeout, "foreground", lookup.DocumentKey).ConfigureAwait(false);
        if (!run.Succeeded)
        {
            if (found.IsStale)
            {
                // Fail-safe: a soft-invalidated response is served while its source is failing (it is still within its TTL).
                _context.Metrics.FactoryFailure("foreground", "fail_safe");
                return found;
            }

            _context.Metrics.FactoryFailure("foreground", "propagated");
            throw run.ThrowFailure(defaults.FactoryTimeout);
        }

        var result = run.Result;
        var writeResult = snapshotCall.Succeeded
            ? await WriteAsync(lookup, result, observed, found.Embedding, snapshotCall.Value, deadline).ConfigureAwait(false)
            : snapshotCall.Failure!.ToWriteResult();
        _context.Metrics.Write(writeResult);
        return result.IsFound
            ? new SemanticOutcome<T>(CacheResultStatus.Hit, CacheValueSource.Factory, SemanticMatchKind.None, null, result.Value, observed, found.Embedding, writeResult)
            : new SemanticOutcome<T>(CacheResultStatus.NotFound, CacheValueSource.Factory, SemanticMatchKind.None, null, default, observed, found.Embedding, writeResult);
    }

    /// <summary>A lifetime must be at least one millisecond (Redis TTLs are whole milliseconds) and at most MaxEntryLifetime.</summary>
    private void ThrowIfInvalidLifetime(TimeSpan lifetime, string name, string parameterName)
    {
        if (lifetime.TotalMilliseconds < 1 || lifetime > _context.Options.MaxEntryLifetime)
        {
            throw new ArgumentException(name + " must be at least 1 ms and must not exceed MaxEntryLifetime.", parameterName);
        }
    }

    private async Task<CacheWriteResult> WriteAsync<T>(SemanticLookup lookup, CacheFactoryResult<T> result, EntryState observed, byte[]? embedding, VersionSnapshot snapshot, LoadDeadline deadline = default)
    {
        byte[] bytes;
        var isCompressed = false;
        if (result.IsFound)
        {
            var payload = _context.Payloads.Encode(result.Value);
            if (!payload.Succeeded)
            {
                return CacheWriteResult.Failed(payload.Failure, payload.Exception);
            }

            bytes = payload.Bytes;
            isCompressed = payload.IsCompressed;
        }
        else
        {
            bytes = Array.Empty<byte>();
        }

        var expiration = result.IsFound
            ? result.Options?.Expiration ?? lookup.Expiration
            : result.Options?.NotFoundExpiration ?? lookup.NotFoundExpiration;

        // A factory's own expiration is held to the same rules as the request's, before anything is written (P2-06).
        ThrowIfInvalidLifetime(expiration, result.IsFound ? "The factory result's Expiration" : "The factory result's NotFoundExpiration", "factory");
        var ttlMs = (long)expiration.TotalMilliseconds;
        if (snapshot.GroupRemainingMs is long groupRemainingMs)
        {
            // A fixed-lifetime group bounds the response like any entry of the group.
            ttlMs = Math.Min(ttlMs, groupRemainingMs);
        }

        var metadata = EntryEnvelopeCodec.Write(new EntryEnvelope
        {
            Kind = result.IsFound ? EntryKind.Value : EntryKind.NotFound,
            OriginalTtlMs = ttlMs,
            TypeFingerprint = TypeFingerprint<T>.Value,
            SerializerFingerprint = _context.Payloads.FingerprintFor<T>(),
            IsCompressed = isCompressed,
            Snapshot = snapshot,
        });

        // Where similarity search is permitted, every stored value is indexed for later semantic lookups, even when this
        // call only asked for exact matching. Where it is not permitted, nothing is embedded. A not-found answer is
        // matched exactly only, so it has no vector.
        byte[]? vector = null;
        if (result.IsFound && lookup.SearchPermitted)
        {
            var remaining = deadline.Remaining;
            if (remaining <= TimeSpan.Zero)
            {
                return CacheWriteResult.Failed(CacheWriteFailureReason.Timeout);
            }

            using var timeout = deadline.IsActive ? CancellationTokenSource.CreateLinkedTokenSource(_context.ShutdownToken) : null;
            timeout?.CancelAfter(remaining);
            var token = timeout?.Token ?? _context.ShutdownToken;
            try
            {
                vector = embedding ?? await TryEmbedAsync(lookup.Prompt, token).WaitAsync(token).ConfigureAwait(false);
                if (vector is not null && !deadline.Expired)
                {
                    await EnsureIndexBeforeWriteAsync().WaitAsync(token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested && !_context.ShutdownToken.IsCancellationRequested)
            {
                return CacheWriteResult.Failed(CacheWriteFailureReason.Timeout);
            }

            if (token.IsCancellationRequested)
            {
                return CacheWriteResult.Failed(CacheWriteFailureReason.Timeout);
            }
        }

        var contentKey = _context.Keys.ContentKey(SemanticScope.ContentId(lookup.Tenant, bytes));
        var call = await _context.Redis.TryAsync(
            "semantic-write",
            database => Store.WriteAsync(database, lookup.DocumentId, observed, ttlMs, lookup.ScopeFingerprint, contentKey, bytes, metadata, vector, lookup.GroupTag, lookup.StoredPrompt, deadline)).ConfigureAwait(false);
        if (!call.Succeeded)
        {
            return call.Failure!.ToWriteResult();
        }

        if (call.Value.TimedOut)
        {
            return CacheWriteResult.Failed(CacheWriteFailureReason.Timeout);
        }

        if (call.Value.Foreign)
        {
            // Another client's data occupies the document key: it is reported and never overwritten (P1-08, G-E8).
            return CacheWriteResult.Failed(CacheWriteFailureReason.ForeignValue);
        }

        if (!call.Value.Written)
        {
            return CacheWriteResult.Superseded;
        }

        var membership = MembershipOf(snapshot);
        if (membership.Count > 0)
        {
            var token = call.Value.Token;
            _context.Background.Run("semantic-membership", database =>
                _context.Membership.RecordAsync(database, MembershipIndex.SemanticKind, lookup.DocumentKey, token, membership, ttlMs));
        }

        return CacheWriteResult.Written;
    }

    /// <summary>
    /// A document written while the index exists is indexed as part of the write; one written before is only found by
    /// the index's background scan, which a search right after its creation can overtake. A failure here (Redis down,
    /// module missing) does not stop the write: the response stays exact-addressable and is indexed once the index exists.
    /// </summary>
    private async Task EnsureIndexBeforeWriteAsync()
    {
        try
        {
            await Index.EnsureReadyAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException or CacheConfigurationException)
        {
            Log.CapabilityCheckFailed(_context.Logger, _context.Name, "The semantic index could not be ensured before a write; the response stays exact-addressable until the index exists: " + exception.Message);
        }
    }

    /// <summary>The tags and the group context a document is recorded under, for reclaiming and group listing.</summary>
    private static IReadOnlyList<TagVersion> MembershipOf(VersionSnapshot snapshot)
    {
        if (snapshot.Group is not { } group)
        {
            return snapshot.Tags;
        }

        var all = new List<TagVersion>(snapshot.Tags) { group };
        return all;
    }

    /// <summary>
    /// Returns the current responses for the request: the exact request first (if it belongs to the searched group),
    /// then, when the caller requested it and the configuration permits it, similar prompts of the same tenant, model,
    /// parameters and group, by descending similarity, at most <see cref="SemanticLookup.MaxResults"/> in all.
    /// </summary>
    public async ValueTask<SemanticSearchResult<T>> SearchAsync<T>(SemanticLookup lookup, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var matches = new List<SemanticSearchMatch<T>>();
        var exact = await _context.Redis.TryAsync("semantic-read", database => ReadExactMatchAsync<T>(database, lookup)).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!exact.Succeeded)
        {
            var failure = exact.Failure!.ReadFailure;
            _context.ThrowIfReadFailed("semantic_search", failure);
            return new SemanticSearchResult<T>(matches, ModeWithoutSearch(lookup), failure);
        }

        if (exact.Value is { } exactMatch)
        {
            matches.Add(exactMatch);
        }

        if (!lookup.SemanticSearchEnabled)
        {
            _context.Metrics.SemanticLookup(matches.Count > 0 ? "exact" : "none");
            return new SemanticSearchResult<T>(Limit(matches, lookup.MaxResults), ModeWithoutSearch(lookup), CacheFailureReason.None);
        }

        Index.ThrowIfMisconfigured();
        var embedding = await TryEmbedAsync(lookup.Prompt, cancellationToken).ConfigureAwait(false);
        if (embedding is null)
        {
            _context.Metrics.SemanticLookup(matches.Count > 0 ? "exact" : "none");
            return new SemanticSearchResult<T>(Limit(matches, lookup.MaxResults), SemanticSearchMode.ExactOnlyEmbeddingFailed, CacheFailureReason.None);
        }

        var needed = lookup.MaxResults - matches.Count;
        var searchFailure = CacheFailureReason.None;
        if (needed > 0)
        {
            var similar = await _context.Redis.TryAsync("semantic-search", database => FindAllSimilarAsync<T>(database, lookup, embedding, needed)).WaitAsync(cancellationToken).ConfigureAwait(false);
            if (similar.Succeeded)
            {
                matches.AddRange(similar.Value);
            }
            else
            {
                searchFailure = similar.Failure!.ReadFailure;
                _context.ThrowIfReadFailed("semantic_search", searchFailure);
            }
        }

        _context.Metrics.SemanticLookup(matches.Count == 0 ? "none" : matches[matches.Count - 1].MatchKind == SemanticMatchKind.Semantic ? "semantic" : "exact");
        return new SemanticSearchResult<T>(matches, SemanticSearchMode.Similarity, searchFailure);
    }

    /// <summary>
    /// Initial load of responses: one instance loads per name and tenant, in batches of <c>Bulk.MaxBatchSize</c>. Each
    /// batch embeds the prompts permitted for similarity search in one generator call; other prompts are not embedded.
    /// </summary>
    public ValueTask<CacheInitializationResult> InitializeAsync<T>(
        string? tenant,
        IAsyncEnumerable<SemanticInitializationRecord<T>> records,
        SemanticInitializationOptions options,
        IProgress<CacheInitializationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var settings = new InitializationSettings(options.Name, options.DuplicateKeys, DetectDuplicateKeys: true, options.Force, options.StopOnRecordFailure, options.MaxReportedFailures);
        var target = new InitializationTarget<T>(this, tenant, options);
        return _context.Initializer.InitializeAsync(tenant, _ => records, settings, target, progress, cancellationToken);
    }

    /// <summary>Embeds, in one generator call, the prompts of the lookups permitted for similarity search; the others get no vector.</summary>
    private async Task<byte[]?[]> EmbedPermittedAsync(IReadOnlyList<SemanticLookup?> lookups, CancellationToken cancellationToken)
    {
        var vectors = new byte[]?[lookups.Count];
        var positions = new List<int>(lookups.Count);
        for (var i = 0; i < lookups.Count; i++)
        {
            if (lookups[i] is { SearchPermitted: true })
            {
                positions.Add(i);
            }
        }

        if (positions.Count == 0)
        {
            return vectors;
        }

        var prompts = positions.ConvertAll(i => lookups[i]!.Prompt).ToArray();
        var embedded = await TryEmbedManyAsync(prompts, cancellationToken).ConfigureAwait(false);
        if (embedded is not null)
        {
            for (var p = 0; p < positions.Count; p++)
            {
                vectors[positions[p]] = embedded[p];
            }
        }

        return vectors;
    }

    /// <summary>
    /// A write of the initial load. Under the Skip policy an existing response is kept (one extra read, only then);
    /// otherwise the response replaces any current one, like <c>SetAsync</c>. Never throws for Redis failures.
    /// </summary>
    private async Task<CacheWriteResult> WriteForInitializationAsync<T>(SemanticLookup lookup, T value, byte[]? embedding, bool keepExisting)
    {
        var expected = EntryState.Unconditional;
        if (keepExisting)
        {
            var current = await _context.Redis.TryAsync("semantic-read", database => Store.ReadAsync(database, lookup.DocumentId)).ConfigureAwait(false);
            if (!current.Succeeded)
            {
                return Count(current.Failure!.ToWriteResult());
            }

            if (current.Value.Exists)
            {
                return CacheWriteResult.ConditionNotMet;
            }

            expected = current.Value.Observed;
        }

        var snapshot = await _context.Redis.TryAsync("semantic-capture", database => CaptureAsync(database, lookup)).ConfigureAwait(false);
        var result = snapshot.Succeeded
            ? await WriteAsync(lookup, CacheFactoryResult<T>.Found(value), expected, embedding, snapshot.Value).ConfigureAwait(false)
            : snapshot.Failure!.ToWriteResult();
        return Count(keepExisting && result.Status == CacheWriteStatus.SupersededByNewerVersion ? CacheWriteResult.ConditionNotMet : result);
    }

    private CacheWriteResult Count(CacheWriteResult result)
    {
        _context.Metrics.Write(result);
        return result;
    }

    /// <summary>The exact request's response as a search match, when it is current and belongs to the searched group.</summary>
    private async Task<SemanticSearchMatch<T>?> ReadExactMatchAsync<T>(IDatabase database, SemanticLookup lookup)
    {
        var document = await Store.ReadAsync(database, lookup.DocumentId).ConfigureAwait(false);
        if (!document.Exists || !string.Equals(document.GroupTag, lookup.GroupTag, StringComparison.Ordinal))
        {
            return null;
        }

        var read = await TryReadDocumentAsync<T>(database, lookup.DocumentKey, lookup.ScopeEpochKey, lookup.TenantEpochKey, document.Version, document.ContentKey!, document.Metadata!).ConfigureAwait(false);
        return read.Status == CacheResultStatus.Hit
            ? new SemanticSearchMatch<T>(lookup.StoredPrompt, read.Value!, 1.0, SemanticMatchKind.Exact, lookup.Group)
            : null;
    }

    /// <summary>
    /// Up to <paramref name="needed"/> current responses for similar prompts, nearest first. The KNN query is restricted
    /// to the scope fingerprint and the group tag, so other tenants, models, parameters and groups are never candidates.
    /// </summary>
    private async Task<List<SemanticSearchMatch<T>>> FindAllSimilarAsync<T>(IDatabase database, SemanticLookup lookup, byte[] embedding, int needed)
    {
        await Index.EnsureReadyAsync().ConfigureAwait(false);
        Index.ThrowIfMisconfigured();
        var candidates = await Index.SearchAsync(database, lookup.ScopeFingerprint, lookup.GroupTag, embedding, needed + _options.CandidateCount).ConfigureAwait(false);
        var eligible = new List<(SemanticCandidate Candidate, Task<(CacheResultStatus Status, T? Value)> Read)>(candidates.Count);
        foreach (var candidate in candidates)
        {
            var documentId = SemanticStore.DocumentIdOf(candidate.DocumentKey);
            if (candidate.Similarity < lookup.MinSimilarity
                || documentId is null
                || string.Equals(candidate.DocumentKey, lookup.DocumentKey, StringComparison.Ordinal)
                || candidate.ContentKey is null
                || candidate.Metadata is null
                || !VersionToken.TryParse(candidate.Version, out var version))
            {
                continue;
            }

            var shard = _context.Keys.EpochShard(documentId);
            var tenantEpochKey = _context.Keys.EntryTenantEpochKey(lookup.Tenant, shard);
            eligible.Add((candidate, TryReadDocumentAsync<T>(database, candidate.DocumentKey, _context.Keys.EntryScopeEpochKey(shard), tenantEpochKey, version, candidate.ContentKey, candidate.Metadata)));
        }

        // The candidate reads are independent: they run concurrently and are collected in similarity order.
        var matches = new List<SemanticSearchMatch<T>>(Math.Min(needed, eligible.Count));
        foreach (var (candidate, read) in eligible)
        {
            var outcome = await read.ConfigureAwait(false);
            if (outcome.Status == CacheResultStatus.Hit && matches.Count < needed)
            {
                matches.Add(new SemanticSearchMatch<T>(_context.Options.HashKeys ? null : candidate.Prompt, outcome.Value!, candidate.Similarity, SemanticMatchKind.Semantic, lookup.Group));
            }
        }

        return matches;
    }

    private static SemanticSearchMode ModeWithoutSearch(SemanticLookup lookup) =>
        !lookup.AllowSemanticMatch ? SemanticSearchMode.ExactOnlyNotRequested : SemanticSearchMode.ExactOnlyNotPermitted;

    private static List<SemanticSearchMatch<T>> Limit<T>(List<SemanticSearchMatch<T>> matches, int maxResults)
    {
        if (matches.Count > maxResults)
        {
            matches.RemoveRange(maxResults, matches.Count - maxResults);
        }

        return matches;
    }

    /// <summary>
    /// The effective permission, threshold and result limit for a tenant and group. Permission requires the cache, the
    /// tenant policy and the group policy to allow it; the threshold and limit come from the group, then the tenant,
    /// then the cache.
    /// </summary>
    private PolicyResolution ResolvePolicy(string? tenant, string? group)
    {
        PolicySettings? tenantPolicy = null;
        PolicySettings? groupPolicy = null;
        if (tenant is not null && _tenantPolicies.TryGetValue(tenant, out var forTenant))
        {
            tenantPolicy = forTenant;
        }

        if (group is not null && _groupPolicies.TryGetValue(group, out var forGroup))
        {
            groupPolicy = forGroup;
        }

        return new PolicyResolution(
            SearchEnabled && (tenantPolicy?.Allow ?? true) && (groupPolicy?.Allow ?? true),
            groupPolicy?.MinSimilarity ?? tenantPolicy?.MinSimilarity ?? _options.MinSimilarity,
            groupPolicy?.MaxResults ?? tenantPolicy?.MaxResults ?? _options.MaxResults);
    }

    private static Dictionary<string, PolicySettings> CopyPolicies(IDictionary<string, SemanticSearchPolicy> policies)
    {
        var copy = new Dictionary<string, PolicySettings>(policies.Count, StringComparer.Ordinal);
        foreach (var policy in policies)
        {
            copy[policy.Key] = new PolicySettings(policy.Value.AllowSemanticSearch, policy.Value.MinSimilarity, policy.Value.MaxResults);
        }

        return copy;
    }

    /// <summary>A configured policy, copied at startup.</summary>
    private sealed record PolicySettings(bool Allow, double? MinSimilarity, int? MaxResults);

    /// <summary>The policy that applies to one request.</summary>
    private readonly record struct PolicyResolution(bool Permitted, double MinSimilarity, int MaxResults);

    /// <summary>Semantic initial loads: records are prepared like <c>SetAsync</c> and their prompts embedded per batch.</summary>
    private sealed class InitializationTarget<T> : IInitializationTarget<SemanticInitializationRecord<T>>
    {
        private readonly SemanticEngine _engine;
        private readonly string? _tenant;
        private readonly SemanticInitializationOptions _options;

        public InitializationTarget(SemanticEngine engine, string? tenant, SemanticInitializationOptions options)
        {
            _engine = engine;
            _tenant = tenant;
            _options = options;
            var context = engine._context;

            // The prefix keeps semantic load names apart from regular-cache load names.
            MarkerKeys = context.Keys.ForInitialization(tenant, options.Name, semantic: true);
            var defaults = options.EntryOptions;
            Defaults = context.EntryOptions.Resolve(
                new CacheEntryOptions
                {
                    Expiration = defaults?.Expiration ?? engine._options.DefaultExpiration,
                    Tags = defaults?.Tags,
                    Group = defaults?.Group,
                    GroupExpiration = defaults?.GroupExpiration,
                },
                EntryOperation.Set);
            DefaultVersions = context.VersionKeysFor(tenant, Defaults);
        }

        public EntryKeys MarkerKeys { get; }

        public ResolvedEntryOptions Defaults { get; }

        public VersionKeySet DefaultVersions { get; }

        /// <summary>The request's identity: scope fingerprint and normalized prompt, as the document ID uses them.</summary>
        public string? KeyOf(SemanticInitializationRecord<T> record) =>
            record.Request is { Prompt: not null } request && !string.IsNullOrWhiteSpace(request.ModelId)
                ? SemanticScope.Fingerprint(_tenant, request) + "|" + PromptNormalizer.Normalize(request.Prompt)
                : null;

        public string? DisplayKeyOf(SemanticInitializationRecord<T> record) => record.Request?.Prompt;

        public async Task<Task<CacheWriteResult>?[]> StartBatchAsync(List<SemanticInitializationRecord<T>> batch, Action<string?, string, Exception?> recordFailure)
        {
            var lookups = new SemanticLookup?[batch.Count];
            for (var i = 0; i < batch.Count; i++)
            {
                try
                {
                    lookups[i] = _engine.Prepare(_tenant, batch[i].Request, batch[i].Options ?? _options.EntryOptions);
                }
                catch (ArgumentException exception)
                {
                    recordFailure(batch[i].Request?.Prompt, "Invalid record: " + exception.Message, exception);
                }
            }

            // A misconfigured generator (wrong dimensions) throws here and stops the load; a failing one leaves the
            // responses exact-only, as SetManyAsync does.
            var embeddings = await _engine.EmbedPermittedAsync(lookups, _engine._context.ShutdownToken).ConfigureAwait(false);
            var keepExisting = _options.DuplicateKeys == CacheDuplicateKeyHandling.Skip;
            var writes = new Task<CacheWriteResult>?[batch.Count];
            for (var i = 0; i < batch.Count; i++)
            {
                if (lookups[i] is { } lookup)
                {
                    writes[i] = _engine.WriteForInitializationAsync(lookup, batch[i].Value, embeddings[i], keepExisting);
                }
            }

            return writes;
        }
    }

    /// <summary>Embeds several prompts in one generator call; <see langword="null"/> when embedding failed (exact matching still works).</summary>
    private async Task<byte[]?[]?> TryEmbedManyAsync(string[] prompts, CancellationToken cancellationToken)
    {
        if (prompts.Length == 0)
        {
            return Array.Empty<byte[]?>();
        }

        try
        {
            var embeddings = await _embeddings!.GenerateAsync(prompts, null, cancellationToken).ConfigureAwait(false);
            if (embeddings.Count != prompts.Length)
            {
                throw new CacheConfigurationException("The embedding generator returned " + embeddings.Count + " embeddings for " + prompts.Length + " prompts.");
            }

            var vectors = new byte[]?[prompts.Length];
            for (var i = 0; i < vectors.Length; i++)
            {
                vectors[i] = ToVector(embeddings[i].Vector);
            }

            return vectors;
        }
        catch (Exception exception) when (exception is not CacheConfigurationException
            && (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
        {
            _context.Metrics.EmbeddingFailed();
            Log.EmbeddingFailed(_context.Logger, _context.Name, exception);
            return null;
        }
    }

    private byte[] ToVector(ReadOnlyMemory<float> vector)
    {
        if (vector.Length != _options.Dimensions)
        {
            // A configuration error, not a transient failure: surfaced to the caller (§5.2).
            throw new CacheConfigurationException(
                "The embedding generator returned " + vector.Length + " dimensions, but SemanticCacheOptions.Dimensions is " + _options.Dimensions + ".");
        }

        return SemanticIndex.ToBlob(vector.Span);
    }

    /// <summary>Embeds a prompt. Failures never fail the caller: the response is still cached for exact matching (§9.12).</summary>
    private async Task<byte[]?> TryEmbedAsync(string prompt, CancellationToken cancellationToken)
    {
        try
        {
            var embeddings = await _embeddings!.GenerateAsync(new[] { prompt }, null, cancellationToken).ConfigureAwait(false);
            return ToVector(embeddings.Count == 1 ? embeddings[0].Vector : ReadOnlyMemory<float>.Empty);
        }
        catch (Exception exception) when (exception is not CacheConfigurationException
            && (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
        {
            _context.Metrics.EmbeddingFailed();
            Log.EmbeddingFailed(_context.Logger, _context.Name, exception);
            return null;
        }
    }
}
