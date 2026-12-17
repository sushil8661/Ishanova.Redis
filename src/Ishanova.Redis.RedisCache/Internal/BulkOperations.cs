using Ishanova.Redis.RedisCache.Internal.Coordination;
using Ishanova.Redis.RedisCache.Internal.Diagnostics;
using Ishanova.Redis.RedisCache.Internal.Entries;
using Ishanova.Redis.RedisCache.Internal.Keys;
using Ishanova.Redis.RedisCache.Internal.Tags;

namespace Ishanova.Redis.RedisCache.Internal;

/// <summary>
/// Multi-key reads, writes and read-through loads (§9.17). Every per-key command is issued before any reply is awaited,
/// so a batch of any size costs one round trip per phase. Each key keeps every single-key guarantee: version-checked
/// writes, snapshots captured before the factory, tombstones; only atomicity across keys is not offered.
/// </summary>
internal sealed class BulkOperations
{
    /// <summary>Distinguishes batch refresh backoff markers from single-key ones.</summary>
    private const string BatchRefreshPrefix = "\u0002batch:";

    private readonly CacheContext _context;

    public BulkOperations(CacheContext context)
    {
        _context = context;
    }

    public async ValueTask<IReadOnlyDictionary<string, CacheResult<T>>> GetManyAsync<T>(string? tenant, IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        var entryKeys = KeysFor(tenant, keys);
        var reads = StartReads<T>(entryKeys, Array.Empty<string>());
        await Task.WhenAll(reads).WaitAsync(cancellationToken).ConfigureAwait(false);

        var results = new Dictionary<string, CacheResult<T>>(keys.Count, StringComparer.Ordinal);
        for (var i = 0; i < keys.Count; i++)
        {
            var read = await reads[i].ConfigureAwait(false);
            _context.ThrowIfReadFailed("get_many", read.Failure);
            _context.Metrics.Request("get_many", read.MetricResult);
            _context.RaiseReadEvents(entryKeys[i], read);
            results[keys[i]] = read.ToResult();
        }

        return results;
    }

    /// <param name="tenant">The tenant of the calling view.</param>
    /// <param name="items">Distinct keys with their values.</param>
    /// <param name="options">The resolved options shared by every entry.</param>
    /// <param name="capturedSnapshot">Converts a caller-supplied <c>TagSnapshot</c> to an entry snapshot, or <see langword="null"/> to capture now.</param>
    /// <param name="cancellationToken">Checked before sending.</param>
    public async ValueTask<IReadOnlyDictionary<string, CacheWriteResult>> SetManyAsync<T>(
        string? tenant,
        IReadOnlyList<KeyValuePair<string, T>> items,
        ResolvedEntryOptions options,
        Func<EntryKeys, VersionSnapshot>? capturedSnapshot,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var versions = _context.VersionKeysFor(tenant, options);
        var entryKeys = new EntryKeys[items.Count];
        var captures = new Task<Connection.RedisCall<VersionSnapshot>>[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            entryKeys[i] = _context.Keys.ForEntry(tenant, items[i].Key);
            captures[i] = _context.CaptureForSetAsync(entryKeys[i], versions, capturedSnapshot?.Invoke(entryKeys[i]));
        }

        var writes = new Task<CacheWriteResult>[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            var capture = await captures[i].ConfigureAwait(false);
            if (!capture.Succeeded)
            {
                var failed = capture.Failure!.ToWriteResult();
                _context.Metrics.Write(failed);
                writes[i] = Task.FromResult(failed);
                continue;
            }

            var request = EntryWriteRequest.ForSet(entryKeys[i], options, capture.Value);
            writes[i] = _context.Writer.WriteAsync(request, items[i].Value).AsTask();
        }

        var results = new Dictionary<string, CacheWriteResult>(items.Count, StringComparer.Ordinal);
        for (var i = 0; i < items.Count; i++)
        {
            results[items[i].Key] = await writes[i].ConfigureAwait(false);
        }

        foreach (var result in results.Values)
        {
            _context.ThrowIfWriteFailed(result);
        }

        return results;
    }

    public async ValueTask<IReadOnlyDictionary<string, CacheResult<T>>> GetOrCreateManyAsync<T>(
        string? tenant,
        IReadOnlyList<string> keys,
        Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyDictionary<string, T>>> factory,
        ResolvedEntryOptions options,
        CancellationToken cancellationToken)
    {
        var entryKeys = KeysFor(tenant, keys);
        foreach (var entry in entryKeys)
        {
            ReentrancyGuard.ThrowIfLoading(entry.EntryKey, entry.UserKey);
        }

        var versions = _context.VersionKeysFor(tenant, options);
        var reads = StartReads<T>(entryKeys, versions.ValidationKeys);
        await Task.WhenAll(reads).WaitAsync(cancellationToken).ConfigureAwait(false);

        var results = new Dictionary<string, CacheResult<T>>(keys.Count, StringComparer.Ordinal);
        var missing = new List<BatchItem<T>>();
        var stale = new List<BatchItem<T>>();
        for (var i = 0; i < keys.Count; i++)
        {
            var read = await reads[i].ConfigureAwait(false);
            _context.ThrowIfReadFailed("get_or_create_many", read.Failure);
            _context.Metrics.Request("get_or_create_many", read.MetricResult);
            _context.RaiseReadEvents(entryKeys[i], read);
            switch (read.Status)
            {
                case ReadStatus.Miss:
                case ReadStatus.Expired:
                    missing.Add(new BatchItem<T>(entryKeys[i], read, read.Observed));
                    break;
                case ReadStatus.Stale:
                    stale.Add(new BatchItem<T>(entryKeys[i], read, read.Observed));
                    results[keys[i]] = read.ToResult();
                    break;
                default:
                    results[keys[i]] = read.ToResult();
                    break;
            }
        }

        if (stale.Count > 0)
        {
            ScheduleBatchRefresh(stale, factory, options, versions);
        }

        if (missing.Count > 0)
        {
            var loaded = await LoadCoordinatedAsync(missing, factory, options, versions).WaitAsync(cancellationToken).ConfigureAwait(false);
            foreach (var pair in loaded)
            {
                results[pair.Key] = _context.ApplyWritePolicy(pair.Value);
            }
        }

        return results;
    }

    private EntryKeys[] KeysFor(string? tenant, IReadOnlyList<string> keys)
    {
        var entryKeys = new EntryKeys[keys.Count];
        for (var i = 0; i < keys.Count; i++)
        {
            entryKeys[i] = _context.Keys.ForEntry(tenant, keys[i]);
        }

        return entryKeys;
    }

    private Task<EntryRead<T>>[] StartReads<T>(EntryKeys[] entryKeys, IReadOnlyList<string> tagKeys)
    {
        var reads = new Task<EntryRead<T>>[entryKeys.Length];
        for (var i = 0; i < reads.Length; i++)
        {
            reads[i] = _context.Reader.ReadAsync<T>(entryKeys[i], tagKeys, allowLocal: true).AsTask();
        }

        return reads;
    }

    private void ScheduleBatchRefresh<T>(
        List<BatchItem<T>> stale,
        Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyDictionary<string, T>>> factory,
        ResolvedEntryOptions options,
        VersionKeySet versions)
    {
        var keyList = new List<string>(stale.Count);
        foreach (var item in stale)
        {
            keyList.Add(item.Keys.EntryKey);
        }

        var batchKey = BatchRefreshPrefix + LogKey.Hash(string.Join("\n", keyList));
        _context.Refreshes.TrySchedule(batchKey, async () =>
        {
            try
            {
                await LoadBatchAsync(stale, factory, options, versions, LoadTrigger.Background).ConfigureAwait(false);
                return true;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The stale values were already returned: this is fail-safe behaviour, reported so it is never silent (E-1).
                _context.Metrics.FactoryFailure("background", "fail_safe");
                Log.FactoryFailedServingStale(_context.Logger, _context.Name, batchKey, "exception", exception);
                return false;
            }
        });
    }

    /// <summary>
    /// Loads the missing keys of a batch so that, across every process, each key is loaded by one caller at a time
    /// (§9.17, §10.6). Leases for all keys are taken in one pipelined round trip, together with a re-read of each key.
    /// Keys whose lease this call holds are loaded with one factory call. Keys leased by another load (a single-key load
    /// or another batch, in any process) are waited for; when that load publishes a value it is used, and when it gives
    /// its lease up without a value the key is retried. Keys still unresolved at <c>LockWaitTimeout</c> are loaded
    /// without a lease, which is still safe because every write is version-checked (§10.2).
    /// </summary>
    private async Task<Dictionary<string, CacheResult<T>>> LoadCoordinatedAsync<T>(
        List<BatchItem<T>> missing,
        Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyDictionary<string, T>>> factory,
        ResolvedEntryOptions options,
        VersionKeySet versions)
    {
        var results = new Dictionary<string, CacheResult<T>>(missing.Count, StringComparer.Ordinal);
        var started = _context.TimeProvider.GetTimestamp();
        var pending = missing;
        while (pending.Count > 0)
        {
            var timedOut = _context.TimeProvider.GetElapsedTime(started) >= _context.LockWaitTimeout;
            if (!options.UseDistributedLock || _context.Redis.IsDegraded || timedOut)
            {
                AddAll(results, await LoadBatchAsync(pending, factory, options, versions, LoadTrigger.Foreground).ConfigureAwait(false));
                break;
            }

            var round = await AcquireLeasesAsync(pending, options, versions).ConfigureAwait(false);
            if (round is null)
            {
                // Redis could not be reached for the leases: load without them, as a single-key load does.
                AddAll(results, await LoadBatchAsync(pending, factory, options, versions, LoadTrigger.Foreground).ConfigureAwait(false));
                break;
            }

            foreach (var usable in round.Usable)
            {
                results[usable.Key] = usable.Value;
            }

            var ownedLoad = round.Owned.Count == 0 ? null : LoadOwnedAsync(round, factory, options, versions);
            var remaining = _context.LockWaitTimeout - _context.TimeProvider.GetElapsedTime(started);
            var retry = await WaitForOthersAsync(round.Contended, remaining, versions, results).ConfigureAwait(false);
            if (ownedLoad is not null)
            {
                AddAll(results, await ownedLoad.ConfigureAwait(false));
            }

            pending = retry;
        }

        return results;
    }

    /// <summary>Takes a lease and re-reads every key, all in one pipelined round trip. Returns <see langword="null"/> when Redis failed.</summary>
    private async Task<LeaseRound<T>?> AcquireLeasesAsync<T>(List<BatchItem<T>> items, ResolvedEntryOptions options, VersionKeySet versions)
    {
        var owner = Guid.NewGuid().ToString("N");
        var leaseTtl = _context.LeaseTtl(options.FactoryTimeout);
        var call = await _context.Redis.TryAsync("lease", async database =>
        {
            var leases = new Task<bool>[items.Count];
            var rereads = new Task<RawEntryRead>[items.Count];
            for (var i = 0; i < items.Count; i++)
            {
                leases[i] = EntryStore.TryAcquireLease(database, items[i].Keys.LeaseKey, owner, leaseTtl);
                rereads[i] = _context.Reader.ReadRawAsync(database, items[i].Keys, versions.ValidationKeys);
            }

            await Task.WhenAll(Task.WhenAll(leases), Task.WhenAll(rereads)).ConfigureAwait(false);
            var acquired = new bool[items.Count];
            var raw = new RawEntryRead[items.Count];
            for (var i = 0; i < items.Count; i++)
            {
                acquired[i] = await leases[i].ConfigureAwait(false);
                raw[i] = await rereads[i].ConfigureAwait(false);
            }

            return (acquired, raw);
        }).ConfigureAwait(false);

        if (!call.Succeeded)
        {
            return null;
        }

        var round = new LeaseRound<T>(owner);
        var (acquiredLeases, rawReads) = call.Value;
        for (var i = 0; i < items.Count; i++)
        {
            var reread = _context.Reader.Complete<T>(items[i].Keys, rawReads[i]);
            if (reread.IsServable && reread.Status != ReadStatus.Stale)
            {
                // Another load filled the key just before the lease round trip.
                round.Usable.Add(new KeyValuePair<string, CacheResult<T>>(items[i].Keys.UserKey, reread.ToResult()));
                if (acquiredLeases[i])
                {
                    ReleaseLease(items[i].Keys.LeaseKey, owner);
                }
            }
            else if (acquiredLeases[i])
            {
                round.Owned.Add(items[i].WithObserved(reread.Observed));
            }
            else
            {
                round.Contended.Add(items[i].WithObserved(reread.Observed));
            }
        }

        return round;
    }

    /// <summary>Loads the keys whose leases this call holds, and releases the leases afterwards, whatever the outcome.</summary>
    private async Task<Dictionary<string, CacheResult<T>>> LoadOwnedAsync<T>(
        LeaseRound<T> round,
        Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyDictionary<string, T>>> factory,
        ResolvedEntryOptions options,
        VersionKeySet versions)
    {
        try
        {
            return await LoadBatchAsync(round.Owned, factory, options, versions, LoadTrigger.Foreground).ConfigureAwait(false);
        }
        finally
        {
            foreach (var item in round.Owned)
            {
                ReleaseLease(item.Keys.LeaseKey, round.Owner);
            }
        }
    }

    /// <summary>
    /// Waits, concurrently, for the loads that hold the other keys' leases. Published values go into
    /// <paramref name="results"/>; the keys to retry (their lease was given up, or the wait timed out) are returned.
    /// </summary>
    private async Task<List<BatchItem<T>>> WaitForOthersAsync<T>(
        List<BatchItem<T>> contended,
        TimeSpan timeout,
        VersionKeySet versions,
        Dictionary<string, CacheResult<T>> results)
    {
        var retry = new List<BatchItem<T>>();
        if (contended.Count == 0)
        {
            return retry;
        }

        var waits = new Task<(BatchItem<T> Item, LeaseWait<EntryRead<T>> Wait)>[contended.Count];
        for (var i = 0; i < waits.Length; i++)
        {
            waits[i] = WaitForOtherAsync(contended[i], timeout, versions);
        }

        foreach (var (item, wait) in await Task.WhenAll(waits).ConfigureAwait(false))
        {
            if (wait.Outcome == LeaseWaitOutcome.Published)
            {
                results[item.Keys.UserKey] = wait.Read!.ToResult();
            }
            else
            {
                retry.Add(item);
            }
        }

        return retry;
    }

    private async Task<(BatchItem<T> Item, LeaseWait<EntryRead<T>> Wait)> WaitForOtherAsync<T>(BatchItem<T> item, TimeSpan timeout, VersionKeySet versions)
    {
        var observed = item.Observed;
        var wait = await LeasePolling.WaitAsync(
            () => _context.Reader.ReadAsync<T>(item.Keys, versions.ValidationKeys, allowLocal: false).AsTask(),
            () => _context.IsLeaseHeldAsync(item.Keys.LeaseKey),
            read => read.Status is ReadStatus.Fresh or ReadStatus.NotFound,
            read =>
            {
                if (read.RedisAvailable)
                {
                    observed = read.Observed;
                }
            },
            timeout,
            _context.TimeProvider,
            _context.ShutdownToken).ConfigureAwait(false);
        return (item.WithObserved(observed), wait);
    }

    private void ReleaseLease(string leaseKey, string owner) =>
        _context.Background.Run("lease-release", database => EntryStore.ReleaseLease(database, leaseKey, owner));

    private static void AddAll<T>(Dictionary<string, CacheResult<T>> results, Dictionary<string, CacheResult<T>> loaded)
    {
        foreach (var pair in loaded)
        {
            results[pair.Key] = pair.Value;
        }
    }

    /// <summary>
    /// Loads a batch with one factory call: versions are captured for every key first (G-T4), then the factory runs, then
    /// every result is written version-checked against the state observed by the read (G-E3). Keys the factory did not
    /// return, or returned as <see langword="null"/>, become not-found entries.
    /// </summary>
    private async Task<Dictionary<string, CacheResult<T>>> LoadBatchAsync<T>(
        List<BatchItem<T>> batch,
        Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyDictionary<string, T>>> factory,
        ResolvedEntryOptions options,
        VersionKeySet versions,
        LoadTrigger trigger)
    {
        var deadline = new LoadDeadline(_context, options.FactoryTimeout);
        var userKeys = new List<string>(batch.Count);
        var captures = new Task<Connection.RedisCall<VersionSnapshot>>[batch.Count];
        for (var i = 0; i < batch.Count; i++)
        {
            // Marked inside this async method, so a factory that requests one of these keys is detected as a cycle (§10.4).
            ReentrancyGuard.MarkLoading(batch[i].Keys.EntryKey);
            userKeys.Add(batch[i].Keys.UserKey);
            captures[i] = _context.CaptureSnapshotAsync(batch[i].Keys, versions).AsTask();
        }

        await Task.WhenAll(captures).ConfigureAwait(false);
        var triggerName = trigger == LoadTrigger.Background ? "background" : "foreground";
        var run = await _context.Factories.RunAsync(token => factory(userKeys, token), options.FactoryTimeout, triggerName, batch[0].Keys.EntryKey).ConfigureAwait(false);
        if (!run.Succeeded)
        {
            _context.Metrics.FactoryFailure(triggerName, "propagated");
            throw run.ThrowFailure(options.FactoryTimeout);
        }

        var loaded = run.Result ?? new Dictionary<string, T>();
        var writes = new Task<CacheWriteResult>[batch.Count];
        var found = new bool[batch.Count];
        var values = new T?[batch.Count];
        for (var i = 0; i < batch.Count; i++)
        {
            found[i] = loaded.TryGetValue(userKeys[i], out values[i]) && values[i] is not null;
            var capture = await captures[i].ConfigureAwait(false);
            if (!capture.Succeeded)
            {
                var failed = capture.Failure!.ToWriteResult();
                _context.Metrics.Write(failed);
                writes[i] = Task.FromResult(failed);
                continue;
            }

            var kind = found[i] ? EntryKind.Value : EntryKind.NotFound;
            var request = new EntryWriteRequest(batch[i].Keys, kind, options, capture.Value, WriteMode.IfVersion, batch[i].Observed, run.DurationMs);
            writes[i] = _context.Writer.WriteAsync(request, values[i], deadline: deadline).AsTask();
        }

        var results = new Dictionary<string, CacheResult<T>>(batch.Count, StringComparer.Ordinal);
        for (var i = 0; i < batch.Count; i++)
        {
            var status = found[i] ? CacheResultStatus.Hit : CacheResultStatus.NotFound;
            var writeResult = await writes[i].ConfigureAwait(false);
            results[userKeys[i]] = new CacheResult<T>(status, CacheValueSource.Factory, found[i] ? values[i] : default, writeResult: writeResult, failure: batch[i].Read.Failure);
        }

        return results;
    }

    /// <summary>The outcome of one lease round trip over a batch.</summary>
    private sealed class LeaseRound<T>
    {
        public LeaseRound(string owner)
        {
            Owner = owner;
        }

        /// <summary>The lease owner token of this call.</summary>
        public string Owner { get; }

        /// <summary>Keys another load filled meanwhile.</summary>
        public List<KeyValuePair<string, CacheResult<T>>> Usable { get; } = new();

        /// <summary>Keys whose lease this call took.</summary>
        public List<BatchItem<T>> Owned { get; } = new();

        /// <summary>Keys whose lease another load holds.</summary>
        public List<BatchItem<T>> Contended { get; } = new();
    }

    private readonly struct BatchItem<T>
    {
        public BatchItem(EntryKeys keys, EntryRead<T> read, EntryState observed)
        {
            Keys = keys;
            Read = read;
            Observed = observed;
        }

        public EntryKeys Keys { get; }

        /// <summary>The read that found the key missing or stale.</summary>
        public EntryRead<T> Read { get; }

        /// <summary>The latest state observed for the key; the version-checked write expects it (§10.2).</summary>
        public EntryState Observed { get; }

        public BatchItem<T> WithObserved(EntryState observed) => new(Keys, Read, observed);
    }
}
