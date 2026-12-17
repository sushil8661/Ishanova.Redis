using Ishanova.Redis.RedisCache.Internal.Diagnostics;
using Ishanova.Redis.RedisCache.Internal.Entries;
using Ishanova.Redis.RedisCache.Internal.Keys;
using Ishanova.Redis.RedisCache.Internal.Tags;

namespace Ishanova.Redis.RedisCache.Internal;

/// <summary>
/// Initial loads (<c>InitializeAsync</c>): streams records from a source into Redis in bounded batches, with at most
/// one loading instance per initialization name and a completion marker that makes later calls skip the load.
/// </summary>
/// <remarks>
/// <para>Coordination: a lease (<c>SET NX PX</c>, renewed every third of <c>Initialization.LeaseDuration</c>) elects one
/// loader per (cache, tenant, name); other instances wait until the marker appears or the lease disappears, then skip or
/// take over. The lease only prevents duplicate work: every write is idempotent, so two loaders never corrupt data.</para>
/// <para>The marker is a not-found entry (no payload, so no serializer involvement) stored under the load's default
/// options: it expires with the data's expiration and is invalidated with its tags, group, tenant or scope, after which
/// the next <c>InitializeAsync</c> loads again.</para>
/// <para>Memory: at most <c>Bulk.MaxBatchSize × Bulk.MaxConcurrency</c> records are buffered, plus one string per key
/// when duplicate detection is on.</para>
/// </remarks>
internal sealed class CacheInitializer
{
    private static readonly TimeSpan s_waitPollInterval = TimeSpan.FromMilliseconds(500);

    private readonly CacheContext _context;

    public CacheInitializer(CacheContext context)
    {
        _context = context;
    }

    public async ValueTask<CacheInitializationResult> InitializeAsync<T>(
        string? tenant,
        CacheInitializationSource<T> source,
        CacheInitializationOptions options,
        IProgress<CacheInitializationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var settings = new InitializationSettings(options.Name, options.DuplicateKeys, options.DetectDuplicateKeys, options.Force, options.StopOnRecordFailure, options.MaxReportedFailures);
        var target = new EntryTarget<T>(_context, tenant, options);
        var run = new InitializationRun<CacheInitializationRecord<T>>(_context, tenant, source.ReadAsync, settings, target, progress, cancellationToken);
        return await run.ExecuteAsync().ConfigureAwait(false);
    }

    /// <summary>Runs a load of any record kind (regular entries or semantic responses) through the shared coordination.</summary>
    public async ValueTask<CacheInitializationResult> InitializeAsync<TRecord>(
        string? tenant,
        Func<CancellationToken, IAsyncEnumerable<TRecord>> source,
        InitializationSettings settings,
        IInitializationTarget<TRecord> target,
        IProgress<CacheInitializationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var run = new InitializationRun<TRecord>(_context, tenant, source, settings, target, progress, cancellationToken);
        return await run.ExecuteAsync().ConfigureAwait(false);
    }

    /// <summary>Regular entries: one version capture and one write per record, pipelined within the batch.</summary>
    private sealed class EntryTarget<T> : IInitializationTarget<CacheInitializationRecord<T>>
    {
        private readonly CacheContext _context;
        private readonly string? _tenant;
        private readonly CacheInitializationOptions _options;

        public EntryTarget(CacheContext context, string? tenant, CacheInitializationOptions options)
        {
            _context = context;
            _tenant = tenant;
            _options = options;
            MarkerKeys = context.Keys.ForInitialization(tenant, options.Name);
            Defaults = context.EntryOptions.Resolve(WithWriteCondition(options.EntryOptions), EntryOperation.Set);
            DefaultVersions = context.VersionKeysFor(tenant, Defaults);
        }

        public EntryKeys MarkerKeys { get; }

        public ResolvedEntryOptions Defaults { get; }

        public VersionKeySet DefaultVersions { get; }

        public string? KeyOf(CacheInitializationRecord<T> record) => record.Key;

        public string? DisplayKeyOf(CacheInitializationRecord<T> record) => record.Key;

        public Task<Task<CacheWriteResult>?[]> StartBatchAsync(List<CacheInitializationRecord<T>> batch, Action<string?, string, Exception?> recordFailure)
        {
            var writes = new Task<CacheWriteResult>?[batch.Count];
            for (var i = 0; i < batch.Count; i++)
            {
                writes[i] = StartWrite(batch[i], recordFailure);
            }

            return Task.FromResult(writes);
        }

        private Task<CacheWriteResult>? StartWrite(CacheInitializationRecord<T> record, Action<string?, string, Exception?> recordFailure)
        {
            ResolvedEntryOptions resolved;
            VersionKeySet versions;
            try
            {
                if (record.Options is null)
                {
                    resolved = Defaults;
                    versions = DefaultVersions;
                }
                else
                {
                    resolved = _context.EntryOptions.Resolve(WithWriteCondition(record.Options), EntryOperation.Set);
                    versions = _context.VersionKeysFor(_tenant, resolved);
                }
            }
            catch (ArgumentException exception)
            {
                recordFailure(record.Key, "Invalid entry options: " + exception.Message, exception);
                return null;
            }

            var keys = _context.Keys.ForEntry(_tenant, record.Key);
            return WriteAsync(keys, resolved, versions, record.Value);
        }

        private async Task<CacheWriteResult> WriteAsync(EntryKeys keys, ResolvedEntryOptions resolved, VersionKeySet versions, T value)
        {
            var capture = await _context.CaptureForSetAsync(keys, versions, null).ConfigureAwait(false);
            if (!capture.Succeeded)
            {
                var failed = capture.Failure!.ToWriteResult();
                _context.Metrics.Write(failed);
                return failed;
            }

            return await _context.Writer.WriteAsync(EntryWriteRequest.ForSet(keys, resolved, capture.Value), value).ConfigureAwait(false);
        }

        /// <summary>The Skip policy keeps values already in Redis.</summary>
        private CacheEntryOptions? WithWriteCondition(CacheEntryOptions? options) =>
            _options.DuplicateKeys == CacheDuplicateKeyHandling.Skip
                ? (options ?? new CacheEntryOptions()) with { WriteCondition = CacheWriteCondition.IfNotExists }
                : options;
    }

    /// <summary>One call of <c>InitializeAsync</c>: its counters, lease and batches.</summary>
    private sealed class InitializationRun<TRecord>
    {
        private readonly CacheContext _context;
        private readonly string? _tenant;
        private readonly Func<CancellationToken, IAsyncEnumerable<TRecord>> _source;
        private readonly InitializationSettings _options;
        private readonly IInitializationTarget<TRecord> _target;
        private readonly IProgress<CacheInitializationProgress>? _progress;
        private readonly CancellationToken _cancellationToken;
        private readonly long _started;
        private readonly EntryKeys _markerKeys;
        private readonly ResolvedEntryOptions _defaults;
        private readonly VersionKeySet _defaultVersions;
        private readonly List<CacheInitializationFailure> _failures = new();
        private readonly HashSet<string>? _seen;
        private long _read;
        private long _written;
        private long _duplicates;
        private long _failed;
        private Exception? _abort;
        private VersionSnapshot? _dependencies;
        private string? _owner;

        public InitializationRun(
            CacheContext context,
            string? tenant,
            Func<CancellationToken, IAsyncEnumerable<TRecord>> source,
            InitializationSettings options,
            IInitializationTarget<TRecord> target,
            IProgress<CacheInitializationProgress>? progress,
            CancellationToken cancellationToken)
        {
            _context = context;
            _tenant = tenant;
            _source = source;
            _options = options;
            _target = target;
            _progress = progress;
            _cancellationToken = cancellationToken;
            _started = _context.TimeProvider.GetTimestamp();
            _markerKeys = target.MarkerKeys;
            _defaults = target.Defaults;
            _defaultVersions = target.DefaultVersions;
            _seen = options.DetectDuplicateKeys ? new HashSet<string>(StringComparer.Ordinal) : null;
        }

        private string Name => _options.Name;

        public async Task<CacheInitializationResult> ExecuteAsync()
        {
            if (!_options.Force && await IsCompletedAsync().ConfigureAwait(false))
            {
                return Skipped("already completed and still current");
            }

            var owner = Guid.NewGuid().ToString("N");
            _owner = owner;
            var acquired = await AcquireOrWaitAsync(owner).ConfigureAwait(false);
            if (acquired is { } waited)
            {
                return waited;
            }

            using var renewal = new CancellationTokenSource();
            var renewing = RenewLeaseAsync(owner, renewal.Token);
            try
            {
                // Another instance may have completed between the first check and the lease.
                if (!_options.Force && await IsCompletedAsync().ConfigureAwait(false))
                {
                    return Skipped("completed by another instance");
                }

                // The versions the marker will depend on are captured before the first record is written: an invalidation
                // during the load then leaves the marker not current, and the next call reloads (P2-03).
                var dependencies = await _context.CaptureForSetAsync(_markerKeys, _defaultVersions, null).ConfigureAwait(false);
                if (!dependencies.Succeeded)
                {
                    var failure = dependencies.Failure!;
                    throw new CacheUnavailableException("Initialization '" + Name + "' could not read the versions it depends on (" + failure.Reason + ").", isOutcomeUnknown: false, failure.Exception);
                }

                _dependencies = dependencies.Value;
                Log.InitializationStarted(_context.Logger, _context.Name, Name);
                Raise(CacheEventTypes.Initializing, Snapshot(CacheInitializationStatus.Running), null);
                await LoadAsync().ConfigureAwait(false);
                return await FinishAsync().ConfigureAwait(false);
            }
            finally
            {
                renewal.Cancel();
                await renewing.ConfigureAwait(false);
                _context.Background.Run("init-lease-release", database => EntryStore.ReleaseLease(database, _markerKeys.LeaseKey, owner));
            }
        }

        /// <summary>Streams the source into batches; at most <c>Bulk.MaxConcurrency</c> batches are written at once.</summary>
        private async Task LoadAsync()
        {
            var bulk = _context.Options.Bulk;
            var inFlight = new List<Task>(bulk.MaxConcurrency);
            var batch = new List<TRecord>(bulk.MaxBatchSize);
            try
            {
                await foreach (var record in _source(_cancellationToken).WithCancellation(_cancellationToken).ConfigureAwait(false))
                {
                    // A synchronous source never observes the token itself, and a lost lease stops the load: neither may
                    // let another record in (P2-08, P2-02).
                    _cancellationToken.ThrowIfCancellationRequested();
                    if (_abort is not null)
                    {
                        break;
                    }

                    _read++;
                    if (!Accept(record, out var flushFirst))
                    {
                        if (_abort is not null)
                        {
                            break;
                        }

                        continue;
                    }

                    if (flushFirst)
                    {
                        // A repeated key under Overwrite: earlier writes must land first, so the last record wins.
                        await DispatchAsync(batch, inFlight, waitForAll: true).ConfigureAwait(false);
                        batch = new List<TRecord>(bulk.MaxBatchSize);
                    }

                    batch.Add(record);
                    if (batch.Count >= bulk.MaxBatchSize)
                    {
                        await DispatchAsync(batch, inFlight, waitForAll: false).ConfigureAwait(false);
                        batch = new List<TRecord>(bulk.MaxBatchSize);
                    }

                    if (_abort is not null)
                    {
                        break;
                    }
                }

                _cancellationToken.ThrowIfCancellationRequested();
                if (_abort is null)
                {
                    await DispatchAsync(batch, inFlight, waitForAll: true).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (_abort is null)
            {
                // The source threw or the caller cancelled; batches already sent are still awaited below.
                _abort = exception;
            }

            await Task.WhenAll(inFlight).ConfigureAwait(false);
        }

        /// <summary>Validates a record and applies the duplicate-key policy. Sets <see cref="_abort"/> to stop the load.</summary>
        private bool Accept(TRecord record, out bool flushFirst)
        {
            flushFirst = false;
            var key = _target.KeyOf(record);
            if (string.IsNullOrEmpty(key))
            {
                RecordFailure(null, "The record has a null or empty key.", null);
                return false;
            }

            if (_seen is null || _seen.Add(key!))
            {
                return true;
            }

            switch (_options.DuplicateKeys)
            {
                case CacheDuplicateKeyHandling.Fail:
                    // The key itself is never put into the message: exceptions are logged, and keys and prompts can be sensitive.
                    _abort = new InvalidOperationException("Initialization '" + Name + "' found a duplicate key at record " + _read.ToString(System.Globalization.CultureInfo.InvariantCulture) + " and DuplicateKeys is Fail.");
                    return false;
                case CacheDuplicateKeyHandling.Skip:
                    Interlocked.Increment(ref _duplicates);
                    return false;
                default:
                    Interlocked.Increment(ref _duplicates);
                    flushFirst = true;
                    return true;
            }
        }

        private async Task DispatchAsync(List<TRecord> batch, List<Task> inFlight, bool waitForAll)
        {
            if (batch.Count > 0 && _abort is null)
            {
                if (inFlight.Count >= _context.Options.Bulk.MaxConcurrency)
                {
                    var finished = await Task.WhenAny(inFlight).ConfigureAwait(false);
                    inFlight.Remove(finished);
                }

                _cancellationToken.ThrowIfCancellationRequested();
                if (_abort is null)
                {
                    inFlight.Add(WriteBatchAsync(batch));
                }
            }

            if (waitForAll)
            {
                await Task.WhenAll(inFlight).ConfigureAwait(false);
                inFlight.Clear();
            }
        }

        /// <summary>Writes one batch: version captures and writes are pipelined; one record never fails another.</summary>
        private async Task WriteBatchAsync(List<TRecord> batch)
        {
            Task<CacheWriteResult>?[] writes;
            try
            {
                writes = await _target.StartBatchAsync(batch, RecordFailure).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // The batch could not be prepared at all (for example a misconfigured embedding generator): stop the load.
                Interlocked.CompareExchange(ref _abort, exception, null);
                return;
            }

            for (var i = 0; i < batch.Count; i++)
            {
                if (writes[i] is not { } write)
                {
                    continue;
                }

                CacheWriteResult result;
                try
                {
                    result = await write.ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    RecordFailure(_target.DisplayKeyOf(batch[i]), "The write threw: " + exception.Message, exception);
                    continue;
                }

                Tally(batch[i], result);
            }

            Report(CacheInitializationStatus.Running);
        }

        private void Tally(TRecord record, CacheWriteResult result)
        {
            switch (result.Status)
            {
                case CacheWriteStatus.Written:
                    Interlocked.Increment(ref _written);
                    return;
                case CacheWriteStatus.ConditionNotMet:
                    // Skip policy: the key already had a value in Redis, which is kept.
                    Interlocked.Increment(ref _duplicates);
                    return;
                case CacheWriteStatus.SupersededByNewerVersion:
                    // A concurrent writer stored a newer value; the cache holds current data, nothing failed.
                    return;
            }

            RecordFailure(_target.DisplayKeyOf(record), "The write failed: " + result.FailureReason, result.Exception);
            if (result.FailureReason is not (CacheWriteFailureReason.SerializationFailed or CacheWriteFailureReason.PayloadTooLarge or CacheWriteFailureReason.ForeignValue))
            {
                // Redis itself failed (unavailable, timeout, circuit open, credentials, permissions): stop the load.
                Interlocked.CompareExchange(
                    ref _abort,
                    new CacheUnavailableException(
                        "Initialization '" + Name + "' stopped because Redis failed (" + result.FailureReason + ").",
                        isOutcomeUnknown: result.Status == CacheWriteStatus.OutcomeUnknown,
                        result.Exception),
                    null);
            }
        }

        private void RecordFailure(string? key, string reason, Exception? exception)
        {
            Interlocked.Increment(ref _failed);
            lock (_failures)
            {
                if (_failures.Count < _options.MaxReportedFailures)
                {
                    _failures.Add(new CacheInitializationFailure(key, reason, exception));
                }
            }

            if (_options.StopOnRecordFailure)
            {
                Interlocked.CompareExchange(ref _abort, new InvalidOperationException("Initialization '" + Name + "' stopped at a failed record: " + reason, exception), null);
            }
        }

        private async Task<CacheInitializationResult> FinishAsync()
        {
            if (_cancellationToken.IsCancellationRequested)
            {
                Interlocked.CompareExchange(ref _abort, new OperationCanceledException(_cancellationToken), null);
            }

            if (_abort is { } abort)
            {
                var status = abort is OperationCanceledException && _cancellationToken.IsCancellationRequested
                    ? CacheInitializationStatus.Cancelled
                    : CacheInitializationStatus.Failed;
                var result = Result(status, abort);
                Log.InitializationFailed(_context.Logger, _context.Name, Name, _written, abort);
                Raise(CacheEventTypes.InitializationFailed, result.Progress, abort);
                return result;
            }

            var completed = Interlocked.Read(ref _failed) == 0 ? CacheInitializationStatus.Completed : CacheInitializationStatus.CompletedWithErrors;
            if (completed == CacheInitializationStatus.Completed)
            {
                // Only a complete load is marked, and only by the lease's owner: a load with failed records runs again next
                // time, and an owner that lost its lease must not mark the successor's work (P2-02).
                var marked = await WriteMarkerAsync().ConfigureAwait(false);
                if (marked.Status == CacheWriteStatus.ConditionNotMet)
                {
                    var lost = LeaseLost();
                    var failedLease = Result(CacheInitializationStatus.Failed, lost);
                    Log.InitializationFailed(_context.Logger, _context.Name, Name, _written, lost);
                    Raise(CacheEventTypes.InitializationFailed, failedLease.Progress, lost);
                    return failedLease;
                }

                if (marked.Status != CacheWriteStatus.Written)
                {
                    var exception = new CacheUnavailableException("Initialization '" + Name + "' loaded every record but could not store its completion marker (" + marked.FailureReason + ").", isOutcomeUnknown: true, marked.Exception);
                    var failed = Result(CacheInitializationStatus.Failed, exception);
                    Log.InitializationFailed(_context.Logger, _context.Name, Name, _written, exception);
                    Raise(CacheEventTypes.InitializationFailed, failed.Progress, exception);
                    return failed;
                }
            }

            var finished = Result(completed, null);
            var final = finished.Progress;
            Log.InitializationCompleted(_context.Logger, _context.Name, Name, final.Status, final.RecordsRead, final.RecordsWritten, final.DuplicateKeys, final.RecordsFailed, final.Elapsed);
            Raise(CacheEventTypes.Initialized, finished.Progress, null);
            return finished;
        }

        /// <summary>The marker: a not-found entry under the default options, living as long as the data's expiration.</summary>
        private async Task<CacheWriteResult> WriteMarkerAsync()
        {
            var markerOptions = _defaults with
            {
                NotFoundExpiration = _defaults.Expiration,
                WriteCondition = CacheWriteCondition.Always,
            };
            var request = new EntryWriteRequest(_markerKeys, EntryKind.NotFound, markerOptions, _dependencies!, WriteMode.Unconditional, EntryState.Absent, factoryDurationMs: 0);
            return await _context.Writer.WriteAsync<object>(request, default!, _owner).ConfigureAwait(false);
        }

        /// <summary>Whether a current marker exists: the load completed and nothing it depends on was invalidated since.</summary>
        private async Task<bool> IsCompletedAsync()
        {
            var read = await _context.Redis
                .RunOrThrowAsync("init-check", database => _context.Reader.ReadRawAsync(database, _markerKeys, _defaultVersions.ValidationKeys), _cancellationToken)
                .ConfigureAwait(false);
            return read.LiveEnvelope is { Kind: EntryKind.NotFound } && read.Validity == SnapshotValidity.Current;
        }

        /// <summary>Acquires the lease, or waits for the instance holding it. Returns a result when this call should not load.</summary>
        private async Task<CacheInitializationResult?> AcquireOrWaitAsync(string owner)
        {
            var leaseDuration = _context.Options.Initialization.LeaseDuration;
            var waitStarted = _context.TimeProvider.GetTimestamp();
            while (true)
            {
                var acquired = await _context.Redis
                    .RunOrThrowAsync("init-lease", database => EntryStore.TryAcquireLease(database, _markerKeys.LeaseKey, owner, leaseDuration), _cancellationToken)
                    .ConfigureAwait(false);
                if (acquired)
                {
                    return null;
                }

                // Another instance is loading: wait for its marker, or for its lease to end (it failed or died).
                while (await _context.IsLeaseHeldAsync(_markerKeys.LeaseKey).ConfigureAwait(false))
                {
                    if (_context.TimeProvider.GetElapsedTime(waitStarted) >= _context.Options.Initialization.WaitTimeout)
                    {
                        var timeout = new TimeoutException("Initialization '" + Name + "' waited " + _context.Options.Initialization.WaitTimeout + " for another instance to finish loading.");
                        var result = Result(CacheInitializationStatus.Failed, timeout);
                        Log.InitializationFailed(_context.Logger, _context.Name, Name, 0, timeout);
                        Raise(CacheEventTypes.InitializationFailed, result.Progress, timeout);
                        return result;
                    }

                    await Task.Delay(s_waitPollInterval, _cancellationToken).ConfigureAwait(false);
                }

                if (!_options.Force && await IsCompletedAsync().ConfigureAwait(false))
                {
                    return Skipped("completed by another instance");
                }
            }
        }

        /// <summary>
        /// Renews the lease every third of its duration. When Redis reports another owner, or no renewal succeeds within a
        /// lease duration (the lease may have expired and been taken), the load stops dispatching batches; batches already
        /// sent are still awaited (P2-02).
        /// </summary>
        private async Task RenewLeaseAsync(string owner, CancellationToken stopping)
        {
            var leaseDuration = _context.Options.Initialization.LeaseDuration;
            var interval = TimeSpan.FromTicks(leaseDuration.Ticks / 3);
            var failedRenewals = 0;
            try
            {
                while (true)
                {
                    await Task.Delay(interval, stopping).ConfigureAwait(false);
                    var renewed = await _context.Redis
                        .TryAsync("init-lease-renew", database => EntryStore.ExtendLease(database, _markerKeys.LeaseKey, owner, leaseDuration))
                        .ConfigureAwait(false);
                    if (renewed.Succeeded && renewed.Value)
                    {
                        failedRenewals = 0;
                        continue;
                    }

                    // Renewals run every third of the lease: three failures in a row mean it may have expired.
                    if (renewed.Succeeded || ++failedRenewals >= 3)
                    {
                        Interlocked.CompareExchange(ref _abort, LeaseLost(), null);
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // The load finished.
            }
        }

        private InvalidOperationException LeaseLost() =>
            new("Initialization '" + Name + "' lost its lease to another instance (or could not renew it in time) and stopped without marking the load complete.");

        private CacheInitializationResult Skipped(string reason)
        {
            Log.InitializationSkipped(_context.Logger, _context.Name, Name, reason);
            var result = Result(CacheInitializationStatus.Skipped, null);
            Raise(CacheEventTypes.Initialized, result.Progress, null, "skipped");
            return result;
        }

        private CacheInitializationResult Result(CacheInitializationStatus status, Exception? exception)
        {
            var snapshot = Snapshot(status);
            _progress?.Report(snapshot);
            List<CacheInitializationFailure> failures;
            lock (_failures)
            {
                failures = new List<CacheInitializationFailure>(_failures);
            }

            return new CacheInitializationResult(snapshot, failures, exception);
        }

        private void Report(CacheInitializationStatus status) => _progress?.Report(Snapshot(status));

        private CacheInitializationProgress Snapshot(CacheInitializationStatus status) => new(
            Name,
            status,
            Interlocked.Read(ref _read),
            Interlocked.Read(ref _written),
            Interlocked.Read(ref _duplicates),
            Interlocked.Read(ref _failed),
            _context.TimeProvider.GetElapsedTime(_started));

        private void Raise(CacheEventTypes type, CacheInitializationProgress progress, Exception? exception, string? status = null)
        {
            if (_context.Events.IsEnabled(type))
            {
                _context.Events.Raise(new CacheEvent(_context.Events, type, _tenant)
                {
                    Initialization = progress,
                    Exception = exception,
                    Status = status ?? progress.Status.ToString(),
                    Group = _defaults.Group,
                });
            }
        }

    }
}

/// <summary>The settings of one load that do not depend on the record kind.</summary>
internal sealed record InitializationSettings(
    string Name,
    CacheDuplicateKeyHandling DuplicateKeys,
    bool DetectDuplicateKeys,
    bool Force,
    bool StopOnRecordFailure,
    int MaxReportedFailures);

/// <summary>What a load writes: the marker's keys and options, the identity of a record, and how a batch is written.</summary>
/// <typeparam name="TRecord">The record kind.</typeparam>
internal interface IInitializationTarget<TRecord>
{
    /// <summary>The completion marker and lease keys of the load.</summary>
    EntryKeys MarkerKeys { get; }

    /// <summary>The load's default options; the marker lives and is invalidated with them.</summary>
    ResolvedEntryOptions Defaults { get; }

    /// <summary>The version keys of <see cref="Defaults"/>.</summary>
    VersionKeySet DefaultVersions { get; }

    /// <summary>The record's identity for duplicate detection and failure reports; null or empty for an invalid record.</summary>
    string? KeyOf(TRecord record);

    /// <summary>How a record is named in failure reports.</summary>
    string? DisplayKeyOf(TRecord record);

    /// <summary>
    /// Starts the writes of one batch: one task per record, or <see langword="null"/> for a record reported through
    /// <paramref name="recordFailure"/>. Throws only when the whole batch cannot be written (the load then stops).
    /// </summary>
    Task<Task<CacheWriteResult>?[]> StartBatchAsync(List<TRecord> batch, Action<string?, string, Exception?> recordFailure);
}
