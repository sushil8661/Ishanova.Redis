using System.Diagnostics;
using Ishanova.Redis.RedisCache.Internal.Connection;
using Ishanova.Redis.RedisCache.Internal.Compatibility;
using Ishanova.Redis.RedisCache.Internal.Coordination;
using Ishanova.Redis.RedisCache.Internal.Diagnostics;
using Ishanova.Redis.RedisCache.Internal.Entries;
using Ishanova.Redis.RedisCache.Internal.Keys;
using Ishanova.Redis.RedisCache.Internal.Tags;

namespace Ishanova.Redis.RedisCache.Internal;

/// <summary>Why a factory runs; reported in the <c>cache.factory.calls</c> metric.</summary>
internal enum LoadTrigger
{
    Foreground,
    Background,
    Early,
}

/// <summary>Everything a load needs. Immutable, so a background refresh can run it later.</summary>
internal sealed class LoadRequest<T>
{
    public LoadRequest(
        EntryKeys keys,
        Func<CacheFactoryContext, CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        ResolvedEntryOptions options,
        VersionKeySet versions,
        EntryRead<T> current,
        LoadTrigger trigger,
        bool force,
        long readTimestamp)
    {
        ReadTimestamp = readTimestamp;
        Keys = keys;
        Factory = factory;
        Options = options;
        Versions = versions;
        Current = current;
        Trigger = trigger;
        Force = force;
    }

    public EntryKeys Keys { get; }

    public Func<CacheFactoryContext, CancellationToken, ValueTask<CacheFactoryResult<T>>> Factory { get; }

    public ResolvedEntryOptions Options { get; }

    /// <summary>The tag and group-context version keys captured before the factory runs.</summary>
    public VersionKeySet Versions { get; }

    /// <summary>The read that led to this load: its observed state and, for refreshes, the stale value for fail-safe.</summary>
    public EntryRead<T> Current { get; }

    public LoadTrigger Trigger { get; }

    /// <summary>RefreshAsync: reload even when a fresh entry exists.</summary>
    public bool Force { get; }

    /// <summary>The refresh kind reported in Refreshing/Refreshed/RefreshFailed events, or <see langword="null"/> for a load after a miss.</summary>
    public string? RefreshKind => Force ? (ScheduledRefreshKind ?? "manual") : Trigger switch
    {
        LoadTrigger.Background => "background",
        LoadTrigger.Early => "early",
        _ => null,
    };

    /// <summary>Set by <c>ScheduleRefresh</c> so its forced refreshes are reported as "scheduled".</summary>
    public string? ScheduledRefreshKind { get; init; }

    /// <summary>When <see cref="Current"/> was read (a <see cref="TimeProvider"/> timestamp), to age a retained fallback value.</summary>
    public long ReadTimestamp { get; }

    /// <summary>The single-flight key. Forced refreshes use their own flight, so they never return the value they replace.</summary>
    public string FlightKey => Force ? Keys.EntryKey + ForcedFlightSuffix : Keys.EntryKey;

    private const string ForcedFlightSuffix = "\u0001refresh";
}

/// <summary>The shared result of one load, handed to every caller of the flight.</summary>
internal sealed class LoadOutcome<T>
{
    public LoadOutcome(CacheResultStatus status, CacheValueSource source, T? value, bool isFailSafe, CacheWriteResult? writeResult, bool factoryFailed, CacheFailureReason failure, long observedFrom)
    {
        ObservedFrom = observedFrom;
        Status = status;
        Source = source;
        Value = value;
        IsFailSafe = isFailSafe;
        WriteResult = writeResult;
        FactoryFailed = factoryFailed;
        Failure = failure;
    }

    public CacheResultStatus Status { get; }

    public CacheValueSource Source { get; }

    public T? Value { get; }

    public bool IsFailSafe { get; }

    public CacheWriteResult? WriteResult { get; }

    public bool FactoryFailed { get; }

    /// <summary>Why Redis could not be read before the load, or <see cref="CacheFailureReason.None"/>.</summary>
    public CacheFailureReason Failure { get; }

    /// <summary>
    /// A <see cref="System.Diagnostics.Stopwatch"/> timestamp no later than every Redis observation the outcome is based on
    /// (its reads, and the snapshot captured before its factory ran). A caller that joined the flight after this instant
    /// must not take the outcome as is: an invalidation or remove may have completed in between (G-T1, G-T4).
    /// <see cref="long.MinValue"/> for a fail-safe value, which comes from a read made before the flight started.
    /// </summary>
    public long ObservedFrom { get; }

    /// <summary>For a fail-safe outcome: throws what the flight would have thrown without a stale value.</summary>
    public Action? RethrowFactoryFailure { get; init; }

    public CacheResult<T> ToResult() => new(Status, Source, Value, IsFailSafe, WriteResult, Failure);

    public static LoadOutcome<T> FromRead(EntryRead<T> read, long observedFrom)
    {
        var result = read.ToResult();
        return new LoadOutcome<T>(result.Status, result.Source, result.Value, false, null, false, result.Failure, observedFrom);
    }
}

/// <summary>
/// Read-through loading (ARCHITECTURE.md §9.2): single-flight per process, optional distributed lease across processes,
/// tag snapshot captured before the factory (G-T4), factory timeout with late results discarded, fail-safe, and a
/// version-conditional write that can never overwrite a version it did not observe (G-E3, G-E4).
/// </summary>
/// <remarks>
/// Round trips of a miss: the read, then (with the distributed lock) one pipelined round trip for the lease, the
/// re-read and the version capture, then the write. Without the lock: read, capture, write.
/// </remarks>
internal sealed class EntryLoader
{
    private readonly CacheContext _context;

    public EntryLoader(CacheContext context)
    {
        _context = context;
    }

    public async ValueTask<CacheResult<T>> GetOrCreateAsync<T>(
        string? tenant,
        string key,
        Func<CacheFactoryContext, CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        CacheEntryOptions? options,
        CancellationToken cancellationToken,
        string? refreshKind = null)
    {
        var keys = _context.Keys.ForEntry(tenant, key);
        ReentrancyGuard.ThrowIfLoading(keys.EntryKey, key);
        var resolved = _context.EntryOptions.Resolve(options, EntryOperation.Load);
        var versions = _context.VersionKeysFor(tenant, resolved);

        var read = await _context.Reader.ReadAsync<T>(keys, versions.ValidationKeys, allowLocal: true).WaitAsync(cancellationToken).ConfigureAwait(false);
        _context.RaiseReadEvents(keys, read);
        _context.ThrowIfReadFailed("get_or_create", read.Failure);
        switch (read.Status)
        {
            case ReadStatus.Fresh:
                if (resolved.EnableEarlyRefresh && read.Envelope is { } envelope
                    && EarlyRefreshPolicy.ShouldRefresh(EntryFreshness.RemainingUntilRefreshBoundaryMs(envelope, read.PttlMs), envelope.LastFactoryDurationMs, _context.Options.EarlyRefreshBeta))
                {
                    ScheduleRefresh(new LoadRequest<T>(keys, factory, resolved, versions, read, LoadTrigger.Early, force: false, _context.TimeProvider.GetTimestamp()));
                }

                _context.Metrics.Request("get_or_create", "hit");
                return read.ToResult();
            case ReadStatus.Stale:
                ScheduleRefresh(new LoadRequest<T>(keys, factory, resolved, versions, read, LoadTrigger.Background, force: false, _context.TimeProvider.GetTimestamp()));
                _context.Metrics.Request("get_or_create", "stale_hit");
                return read.ToResult();
            case ReadStatus.NotFound:
                _context.Metrics.Request("get_or_create", "not_found");
                return read.ToResult();
        }

        _context.Metrics.Request("get_or_create", "miss");
        var request = new LoadRequest<T>(keys, factory, resolved, versions, read, LoadTrigger.Foreground, force: false, _context.TimeProvider.GetTimestamp());
        var outcome = await RunFlightAsync(request, cancellationToken).ConfigureAwait(false);
        return _context.ApplyWritePolicy(outcome.ToResult());
    }

    public async ValueTask<CacheResult<T>> RefreshAsync<T>(
        string? tenant,
        string key,
        Func<CacheFactoryContext, CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        CacheEntryOptions? options,
        CancellationToken cancellationToken,
        string? refreshKind = null)
    {
        var keys = _context.Keys.ForEntry(tenant, key);
        ReentrancyGuard.ThrowIfLoading(keys.EntryKey, key);
        var resolved = _context.EntryOptions.Resolve(options, EntryOperation.Load);
        var versions = _context.VersionKeysFor(tenant, resolved);

        var current = await _context.Reader.ReadAsync<T>(keys, versions.ValidationKeys, allowLocal: false).WaitAsync(cancellationToken).ConfigureAwait(false);
        _context.ThrowIfReadFailed("refresh", current.Failure);
        var request = new LoadRequest<T>(keys, factory, resolved, versions, current, LoadTrigger.Foreground, force: true, _context.TimeProvider.GetTimestamp())
        {
            ScheduledRefreshKind = refreshKind,
        };
        _context.Metrics.Request("refresh", "forced");
        var outcome = await RunFlightAsync(request, cancellationToken).ConfigureAwait(false);
        return _context.ApplyWritePolicy(outcome.ToResult());
    }

    /// <summary>
    /// Runs or joins the in-process flight for the key. A caller that joined after the flight made its observations
    /// does not take a cached value from it unverified: an invalidation or remove may have completed between the
    /// flight's read and this call, and G-T1 forbids returning data that predates it. Such a late joiner re-reads once
    /// (a servable entry is returned), otherwise joins or starts a newer flight, and after
    /// <see cref="MaxFlightAttempts"/> loads on its own. Found by the M-02 multi-process history checker.
    /// </summary>
    private async Task<LoadOutcome<T>> RunFlightAsync<T>(LoadRequest<T> request, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var joinedAt = Stopwatch.GetTimestamp();
            var outcome = await _context.Flights
                .RunAsync(request.FlightKey, () => LoadAsync(request), _context.Metrics.StampedeCoalesced, cancellationToken)
                .ConfigureAwait(false);
            if (outcome.ObservedFrom >= joinedAt)
            {
                return outcome;
            }

            if (outcome.FactoryFailed)
            {
                // Fail-safe applies to this caller's own read, which started after any invalidation it must respect.
                if (CanServeFallback(request))
                {
                    var current = request.Current;
                    return new LoadOutcome<T>(CacheResultStatus.StaleHit, current.Source, current.Value, isFailSafe: true, writeResult: null, factoryFailed: true, current.Failure, joinedAt);
                }

                outcome.RethrowFactoryFailure?.Invoke();
                return outcome;
            }

            var reread = await _context.Reader.ReadAsync<T>(request.Keys, request.Versions.ValidationKeys, allowLocal: false)
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            if (reread.IsServable)
            {
                return LoadOutcome<T>.FromRead(reread, joinedAt);
            }

            if (reread.Failure != CacheFailureReason.None)
            {
                // Redis cannot be read, so no invalidation can be observed either: the flight's result is the best answer.
                return outcome;
            }

            if (attempt == MaxFlightAttempts)
            {
                return await LoadAsync(request).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>How many flights a late joiner tries before it loads on its own (bounds the work after repeated races).</summary>
    private const int MaxFlightAttempts = 2;

    private void ScheduleRefresh<T>(LoadRequest<T> request)
    {
        _context.Refreshes.TrySchedule(request.Keys.EntryKey, async () =>
        {
            var outcome = await _context.Flights
                .RunAsync(request.FlightKey, () => LoadAsync(request), _context.Metrics.StampedeCoalesced, CancellationToken.None)
                .ConfigureAwait(false);
            return !outcome.FactoryFailed;
        });
    }

    private async Task<LoadOutcome<T>> LoadAsync<T>(LoadRequest<T> request)
    {
        // Runs inside the flight. Marking the key here lets a nested GetOrCreate from the factory detect a cycle (§10.4).
        ReentrancyGuard.MarkLoading(request.Keys.EntryKey);
        using var activity = CacheActivitySource.Start("cache.load", _context.Name);
        var flightStarted = Stopwatch.GetTimestamp();
        var observed = request.Current.Observed;
        VersionSnapshot? snapshot = null;
        string? leaseOwner = null;
        try
        {
            if (request.Options.UseDistributedLock && request.Current.RedisAvailable && !_context.Redis.IsDegraded)
            {
                var lease = await AcquireLeaseOrWaitAsync(request).ConfigureAwait(false);
                if (lease.UsableRead is not null)
                {
                    return LoadOutcome<T>.FromRead(lease.UsableRead, flightStarted);
                }

                leaseOwner = lease.Owner;
                observed = lease.Observed;
                snapshot = lease.Snapshot;
            }

            return await LoadWithFactoryAsync(request, observed, snapshot, flightStarted).ConfigureAwait(false);
        }
        finally
        {
            if (leaseOwner is not null)
            {
                ReleaseLease(request.Keys.LeaseKey, leaseOwner);
            }
        }
    }

    /// <param name="request">The load.</param>
    /// <param name="observed">The entry state the conditional write expects.</param>
    /// <param name="snapshot">Versions already captured in the lease round trip, or <see langword="null"/> to capture now.</param>
    /// <param name="flightStarted">When the flight started: before the snapshot capture, so before anything the factory saw.</param>
    private async Task<LoadOutcome<T>> LoadWithFactoryAsync<T>(LoadRequest<T> request, EntryState observed, VersionSnapshot? snapshot, long flightStarted)
    {
        // G-T4: versions are captured before the factory runs, so data that may predate an invalidation is stored with
        // an older snapshot and is never served to later readers.
        var keys = request.Keys;
        var deadline = new LoadDeadline(_context, request.Options.FactoryTimeout);
        var snapshotCall = snapshot is null
            ? await _context.CaptureSnapshotAsync(keys, request.Versions).ConfigureAwait(false)
            : RedisCall<VersionSnapshot>.Success(snapshot);

        var refreshKind = request.RefreshKind;
        if (refreshKind is not null)
        {
            _context.RaiseKeyEvent(CacheEventTypes.Refreshing, keys, refreshKind, request.Options.Group);
        }

        var factory = await RunFactoryAsync(request).ConfigureAwait(false);
        if (!factory.Succeeded)
        {
            if (refreshKind is not null)
            {
                _context.RaiseKeyEvent(CacheEventTypes.RefreshFailed, keys, refreshKind, request.Options.Group, factory.Error?.SourceException ?? new TimeoutException("The factory timed out."));
            }

            return HandleFactoryFailure(request, factory);
        }

        var result = factory.Result;
        var kind = result.IsFound ? EntryKind.Value : EntryKind.NotFound;
        var status = result.IsFound ? CacheResultStatus.Hit : CacheResultStatus.NotFound;
        CacheWriteResult writeResult;
        if (!snapshotCall.Succeeded)
        {
            writeResult = snapshotCall.Failure!.ToWriteResult();
            _context.Metrics.Write(writeResult);
        }
        else
        {
            var writeOptions = ResolveResultOptions(request, result.Options);
            var write = new EntryWriteRequest(keys, kind, writeOptions, snapshotCall.Value, WriteMode.IfVersion, observed, factory.DurationMs, result.SourceVersion);
            writeResult = await _context.Writer.WriteAsync(write, result.Value, deadline: deadline).ConfigureAwait(false);
        }

        if (refreshKind is not null)
        {
            RaiseRefreshOutcome(keys, refreshKind, request.Options.Group, writeResult);
        }

        return new LoadOutcome<T>(status, CacheValueSource.Factory, result.Value, isFailSafe: false, writeResult, factoryFailed: false, request.Current.Failure, flightStarted);
    }

    /// <summary>A refresh whose value could not be stored is a failed refresh: readers keep the old value.</summary>
    private void RaiseRefreshOutcome(in EntryKeys keys, string refreshKind, string? group, CacheWriteResult writeResult)
    {
        if (writeResult.Status is CacheWriteStatus.Failed or CacheWriteStatus.OutcomeUnknown)
        {
            _context.RaiseKeyEvent(CacheEventTypes.RefreshFailed, keys, refreshKind + ":write_" + writeResult.FailureReason, group, writeResult.Exception);
        }
        else
        {
            _context.RaiseKeyEvent(CacheEventTypes.Refreshed, keys, refreshKind + ":" + writeResult.Status, group);
        }
    }

    private ResolvedEntryOptions ResolveResultOptions<T>(LoadRequest<T> request, CacheEntryOptions? resultOptions)
    {
        if (resultOptions is null)
        {
            return request.Options;
        }

        var resolved = _context.EntryOptions.Resolve(
            resultOptions with { Tags = resultOptions.Tags ?? request.Options.Tags, Group = resultOptions.Group ?? request.Options.Group },
            EntryOperation.Load);
        if (!SameTags(resolved.Tags, request.Options.Tags) || !string.Equals(resolved.Group, request.Options.Group, StringComparison.Ordinal))
        {
            throw new ArgumentException("Per-result options cannot change tags or the group, because their versions are captured before the factory runs (G-T4).");
        }

        return resolved;
    }

    /// <summary>
    /// Serves the stale value when fail-safe allows it, otherwise rethrows. A failure handled by fail-safe is logged and
    /// counted, so a failing source can never hide behind stale data (E-1); a rethrown failure is the caller's to observe.
    /// </summary>
    private LoadOutcome<T> HandleFactoryFailure<T>(LoadRequest<T> request, FactoryRun<CacheFactoryResult<T>> factory)
    {
        var current = request.Current;
        var trigger = TriggerName(request.Trigger);
        if (CanServeFallback(request))
        {
            _context.Metrics.FactoryFailure(trigger, "fail_safe");
            Log.FactoryFailedServingStale(_context.Logger, _context.Name, LogKey.Hash(request.Keys.EntryKey), factory.TimedOut ? "timeout" : "exception", factory.Error?.SourceException);
            return new LoadOutcome<T>(CacheResultStatus.StaleHit, current.Source, current.Value, isFailSafe: true, writeResult: null, factoryFailed: true, current.Failure, long.MinValue)
            {
                RethrowFactoryFailure = () => throw factory.ThrowFailure(request.Options.FactoryTimeout),
            };
        }

        _context.Metrics.FactoryFailure(trigger, "propagated");
        throw factory.ThrowFailure(request.Options.FactoryTimeout);
    }

    /// <summary>
    /// Takes the lease or waits for the process that holds it (§10.6). When the holder publishes a value, that value is
    /// returned. When the holder gives up its lease without a value (its factory failed or timed out, or it crashed and
    /// the lease expired), the waiters compete for the lease again, so exactly one of them calls the source next. Only a
    /// waiter that reaches <c>LockWaitTimeout</c> loads without the lease, which is still safe because the write is
    /// version-checked (§10.2).
    /// </summary>
    private async Task<LeaseResult<T>> AcquireLeaseOrWaitAsync<T>(LoadRequest<T> request)
    {
        var started = _context.TimeProvider.GetTimestamp();
        var observed = request.Current.Observed;
        while (true)
        {
            var attempt = await TryAcquireLeaseAsync(request).ConfigureAwait(false);
            if (!attempt.Contended)
            {
                return attempt.Result;
            }

            observed = attempt.Result.Observed;
            var remaining = _context.LockWaitTimeout - _context.TimeProvider.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                return new LeaseResult<T>(null, null, observed, null);
            }

            var wait = await WaitForOtherLoaderAsync(request, observed, remaining).ConfigureAwait(false);
            if (wait.Outcome != LeaseWaitOutcome.Released)
            {
                return wait.Result;
            }

            observed = wait.Result.Observed;
        }
    }

    /// <summary>
    /// Takes the lease, re-reads the entry and captures versions in one pipelined round trip (§9.2 step 5.1).
    /// </summary>
    private async Task<(LeaseResult<T> Result, bool Contended)> TryAcquireLeaseAsync<T>(LoadRequest<T> request)
    {
        var keys = request.Keys;
        var owner = Guid.NewGuid().ToString("N");
        var leaseTtl = _context.LeaseTtl(request.Options.FactoryTimeout);
        var call = await _context.Redis.TryAsync("lease", async database =>
        {
            // Sent in this order on one connection: the re-read is in the lease's slot, so it observes the state after the
            // lease was taken. The capture runs before the factory either way, as G-T4 requires.
            var leaseTask = EntryStore.TryAcquireLease(database, keys.LeaseKey, owner, leaseTtl);
            var readTask = _context.Reader.ReadRawAsync(database, keys, request.Versions.ValidationKeys);
            var captureTask = keys.ScopeEpochKey is null && request.Versions.IsEmpty
                ? Task.FromResult(VersionSnapshot.Empty)
                : TagVersionStore.CaptureSnapshotAsync(database, keys.ScopeEpochKey, keys.TenantEpochKey, request.Versions, _context.VersionKeyLifetimes);
            await Task.WhenAll(leaseTask, readTask, captureTask).ConfigureAwait(false);
            return new LeaseRoundTrip(await leaseTask.ConfigureAwait(false), await readTask.ConfigureAwait(false), await captureTask.ConfigureAwait(false));
        }).ConfigureAwait(false);

        if (!call.Succeeded)
        {
            return (new LeaseResult<T>(null, null, request.Current.Observed, null), false);
        }

        // Another process may have filled the entry just before the lease was taken.
        var roundTrip = call.Value;
        var reread = _context.Reader.Complete<T>(keys, roundTrip.Reread);
        if (!roundTrip.Acquired)
        {
            return IsUsable(request, reread)
                ? (new LeaseResult<T>(null, reread, reread.Observed, null), false)
                : (new LeaseResult<T>(null, null, reread.Observed, null), true);
        }

        if (IsUsable(request, reread))
        {
            ReleaseLease(keys.LeaseKey, owner);
            return (new LeaseResult<T>(null, reread, reread.Observed, null), false);
        }

        return (new LeaseResult<T>(owner, null, reread.Observed, roundTrip.Snapshot), false);
    }

    private async Task<(LeaseResult<T> Result, LeaseWaitOutcome Outcome)> WaitForOtherLoaderAsync<T>(LoadRequest<T> request, EntryState observed, TimeSpan timeout)
    {
        var wait = await LeasePolling.WaitAsync(
            () => _context.Reader.ReadAsync<T>(request.Keys, request.Versions.ValidationKeys, allowLocal: false).AsTask(),
            () => _context.IsLeaseHeldAsync(request.Keys.LeaseKey),
            read => IsUsable(request, read),
            read =>
            {
                if (read.RedisAvailable)
                {
                    // The most recent observation narrows the window between observation and write (§10.2).
                    observed = read.Observed;
                }
            },
            timeout,
            _context.TimeProvider,
            _context.ShutdownToken).ConfigureAwait(false);

        // A waiter that loads by itself captures fresh versions: the lease-time capture may predate invalidations made
        // while it waited, which would make its write needlessly invalid.
        return (new LeaseResult<T>(null, wait.Read, wait.Read?.Observed ?? observed, null), wait.Outcome);
    }

    private void ReleaseLease(string leaseKey, string owner) =>
        _context.Background.Run("lease-release", database => EntryStore.ReleaseLease(database, leaseKey, owner));

    /// <summary>
    /// A read can replace the load when it is fresh (or a fresh not-found), and, for a forced or early refresh, newer than
    /// what was replaced: an early refresh starts from a fresh entry, so seeing that same entry again proves nothing (P2-01).
    /// </summary>
    private static bool IsUsable<T>(LoadRequest<T> request, EntryRead<T> read) =>
        read.Status is ReadStatus.Fresh or ReadStatus.NotFound
        && (!(request.Force || request.Trigger == LoadTrigger.Early) || read.Observed != request.Current.Observed);

    private Task<FactoryRun<CacheFactoryResult<T>>> RunFactoryAsync<T>(LoadRequest<T> request)
    {
        var factoryContext = new CacheFactoryContext(request.Keys.UserKey, CanServeFallback(request), request.Trigger != LoadTrigger.Foreground);
        return _context.Factories.RunAsync(
            cancellationToken => request.Factory(factoryContext, cancellationToken),
            request.Options.FactoryTimeout,
            TriggerName(request.Trigger),
            request.Keys.EntryKey);
    }

    /// <summary>
    /// Whether fail-safe can answer if this load fails: a stale value (within its fresh-for/expiration window), or a
    /// value past its expiration that is still within <c>FailSafeRetention</c> of its expiry.
    /// </summary>
    private bool CanServeFallback<T>(LoadRequest<T> request) =>
        request.Options.EnableFailSafe
        && (request.Current.Status == ReadStatus.Stale
            || (request.Current.Status == ReadStatus.Expired && IsWithinFailSafeRetention(request)));

    /// <summary>
    /// An expired value is stored for the consistency window plus <c>FailSafeRetention</c>, but only the latter may be
    /// served (limitation 2: the value was served for up to the whole retention, about 42 s longer than configured).
    /// The bound is the smaller of the retention it was written with and the one this call allows, and the value's
    /// age is measured at the moment it would be served, including the time the failed factory took.
    /// </summary>
    private bool IsWithinFailSafeRetention<T>(LoadRequest<T> request)
    {
        if (request.Current.Envelope is not { } envelope || request.Options.FailSafeRetention <= TimeSpan.Zero)
        {
            return false;
        }

        var writtenFailSafeMs = envelope.RetentionMs - _context.TombstoneTtlMs;
        var allowedMs = Math.Min(writtenFailSafeMs, (long)request.Options.FailSafeRetention.TotalMilliseconds);
        var expiredForMs = -EntryFreshness.LogicalRemainingMs(envelope, request.Current.PttlMs)
            + (long)_context.TimeProvider.GetElapsedTime(request.ReadTimestamp).TotalMilliseconds;
        return allowedMs > 0 && expiredForMs <= allowedMs;
    }

    private static string TriggerName(LoadTrigger trigger) => trigger switch
    {
        LoadTrigger.Background => "background",
        LoadTrigger.Early => "early",
        _ => "foreground",
    };

    private static bool SameTags(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        var set = new HashSet<string>(left, StringComparer.Ordinal);
        foreach (var tag in right)
        {
            if (!set.Contains(tag))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The replies of the pipelined lease round trip.</summary>
    private sealed class LeaseRoundTrip
    {
        public LeaseRoundTrip(bool acquired, RawEntryRead reread, VersionSnapshot snapshot)
        {
            Acquired = acquired;
            Reread = reread;
            Snapshot = snapshot;
        }

        public bool Acquired { get; }

        public RawEntryRead Reread { get; }

        public VersionSnapshot Snapshot { get; }
    }

    private readonly struct LeaseResult<T>
    {
        public LeaseResult(string? owner, EntryRead<T>? usableRead, EntryState observed, VersionSnapshot? snapshot)
        {
            Owner = owner;
            UsableRead = usableRead;
            Observed = observed;
            Snapshot = snapshot;
        }

        /// <summary>Set when this load holds the lease and must release it.</summary>
        public string? Owner { get; }

        /// <summary>Set when another loader's result can be returned instead of running the factory.</summary>
        public EntryRead<T>? UsableRead { get; }

        public EntryState Observed { get; }

        /// <summary>Versions captured in the lease round trip, when this load holds the lease.</summary>
        public VersionSnapshot? Snapshot { get; }
    }
}
