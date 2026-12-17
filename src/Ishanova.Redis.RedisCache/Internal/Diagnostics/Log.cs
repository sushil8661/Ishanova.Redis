using Microsoft.Extensions.Logging;

namespace Ishanova.Redis.RedisCache.Internal.Diagnostics;

/// <summary>
/// Source-generated log messages, with event IDs grouped by area. Keys appear only as hashed prefixes
/// (<see cref="LogKey"/>); payloads, prompts and tenant IDs are never logged (§9.13).
/// </summary>
internal static partial class Log
{
    // 1000–1099: startup and configuration
    [LoggerMessage(EventId = 1000, Level = LogLevel.Information, Message = "Redis cache '{CacheName}' uses scope segment '{ScopeSegment}' ({Sharing}).")]
    public static partial void ScopeResolved(ILogger logger, string cacheName, string scopeSegment, CacheSharing sharing);

    [LoggerMessage(EventId = 1001, Level = LogLevel.Information, Message = "Redis cache '{CacheName}' passed the server capability check (server version {ServerVersion}).")]
    public static partial void CapabilityCheckPassed(ILogger logger, string cacheName, string serverVersion);

    [LoggerMessage(EventId = 1002, Level = LogLevel.Error, Message = "Redis cache '{CacheName}' failed the server capability check and is in unsupported state: {Reason}")]
    public static partial void CapabilityCheckFailed(ILogger logger, string cacheName, string reason);

    [LoggerMessage(EventId = 1003, Level = LogLevel.Warning, Message = "Redis cache '{CacheName}' could not run the server capability check yet; it runs again on the next connection.")]
    public static partial void CapabilityCheckDeferred(ILogger logger, string cacheName, Exception exception);

    [LoggerMessage(EventId = 1004, Level = LogLevel.Error, Message = "Redis cache '{CacheName}' could not start a background service.")]
    public static partial void BackgroundServiceStartFailed(ILogger logger, string cacheName, Exception exception);

    [LoggerMessage(EventId = 1005, Level = LogLevel.Information, Message = "Redis cache '{CacheName}': changed options applied at runtime: {Settings}.")]
    public static partial void OptionsReloaded(ILogger logger, string cacheName, IEnumerable<string> settings);

    [LoggerMessage(EventId = 1006, Level = LogLevel.Warning, Message = "Redis cache '{CacheName}': changed options that cannot be applied while the application runs were ignored; restart the application to apply them: {Settings}.")]
    public static partial void OptionsReloadIgnored(ILogger logger, string cacheName, IEnumerable<string> settings);

    [LoggerMessage(EventId = 1007, Level = LogLevel.Warning, Message = "Redis cache '{CacheName}': changed options were rejected because they are invalid; the previous values stay in effect: {Reason}")]
    public static partial void OptionsReloadRejected(ILogger logger, string cacheName, string reason);

    // 1100–1199: Redis command failures and the circuit breaker
    [LoggerMessage(EventId = 1100, Level = LogLevel.Warning, Message = "Redis cache '{CacheName}': {Operation} failed ({Reason}).")]
    public static partial void RedisCommandFailed(ILogger logger, string cacheName, string operation, string reason, Exception exception);

    [LoggerMessage(EventId = 1101, Level = LogLevel.Error, Message = "Redis cache '{CacheName}': {Operation} was rejected by the server. This usually indicates a defect or an unsupported server configuration.")]
    public static partial void RedisServerError(ILogger logger, string cacheName, string operation, Exception exception);

    [LoggerMessage(EventId = 1102, Level = LogLevel.Warning, Message = "Redis cache '{CacheName}': Redis is out of memory; {Operation} was not applied.")]
    public static partial void RedisOutOfMemory(ILogger logger, string cacheName, string operation, Exception exception);

    [LoggerMessage(EventId = 1103, Level = LogLevel.Warning, Message = "Redis cache '{CacheName}': circuit opened for {BreakDuration} ({Reason}); reads fail open to the data source.")]
    public static partial void CircuitOpened(ILogger logger, string cacheName, TimeSpan breakDuration, string reason);

    [LoggerMessage(EventId = 1104, Level = LogLevel.Information, Message = "Redis cache '{CacheName}': circuit closed; Redis is healthy again.")]
    public static partial void CircuitClosed(ILogger logger, string cacheName);

    [LoggerMessage(EventId = 1105, Level = LogLevel.Warning, Message = "Redis cache '{CacheName}': {Operation} found a value of another Redis type at a library key. The library never deletes data it did not write.")]
    public static partial void ForeignValue(ILogger logger, string cacheName, string operation, Exception exception);

    [LoggerMessage(EventId = 1106, Level = LogLevel.Error, Message = "Redis cache '{CacheName}': background operation {Operation} failed unexpectedly.")]
    public static partial void BackgroundOperationFailed(ILogger logger, string cacheName, string operation, Exception exception);

    [LoggerMessage(EventId = 1107, Level = LogLevel.Error, Message = "Redis cache '{CacheName}': Redis refused the connection's credentials during {Operation} (wrong or missing user or password). The circuit is opened; check the connection configuration. Logged at most once per second.")]
    public static partial void RedisAuthenticationFailed(ILogger logger, string cacheName, string operation, Exception exception);

    [LoggerMessage(EventId = 1108, Level = LogLevel.Error, Message = "Redis cache '{CacheName}': the Redis ACL user lacks permission for {Operation} or the cache's keys (NOPERM). Grant the permissions in docs/OPERATIONS.md. Logged at most once per second.")]
    public static partial void RedisPermissionDenied(ILogger logger, string cacheName, string operation, Exception exception);

    [LoggerMessage(EventId = 1109, Level = LogLevel.Warning, Message = "Redis cache '{CacheName}': connection to {Endpoint} lost ({FailureType}).")]
    public static partial void ConnectionLost(ILogger logger, string cacheName, string endpoint, string failureType, Exception? exception);

    [LoggerMessage(EventId = 1110, Level = LogLevel.Information, Message = "Redis cache '{CacheName}': connection to {Endpoint} restored.")]
    public static partial void ConnectionRestored(ILogger logger, string cacheName, string endpoint);

    // 1200–1299: entries and factories
    [LoggerMessage(EventId = 1200, Level = LogLevel.Warning, Message = "Redis cache '{CacheName}': entry {KeyHash} could not be read ({Reason}) and was treated as a miss. It is not deleted, because it may belong to another application version. Repeated occurrences are counted in cache.payload.invalid and logged at most once per second.")]
    public static partial void InvalidPayload(ILogger logger, string cacheName, string keyHash, string reason, Exception? exception);

    [LoggerMessage(EventId = 1201, Level = LogLevel.Warning, Message = "Redis cache '{CacheName}': background refresh of entry {KeyHash} failed; the stale value is served until the backoff ends.")]
    public static partial void BackgroundRefreshFailed(ILogger logger, string cacheName, string keyHash, Exception exception);

    [LoggerMessage(EventId = 1207, Level = LogLevel.Warning, Message = "Redis cache '{CacheName}': scheduled refresh of entry {KeyHash} failed; the committed value is kept and the refresh runs again at the next interval.")]
    public static partial void ScheduledRefreshFailed(ILogger logger, string cacheName, string keyHash, Exception exception);

    [LoggerMessage(EventId = 1205, Level = LogLevel.Warning, Message = "Redis cache '{CacheName}': the factory for entry {KeyHash} failed ({FailureKind}); the stale value is served (fail-safe). Counted in cache.factory.failures.")]
    public static partial void FactoryFailedServingStale(ILogger logger, string cacheName, string keyHash, string failureKind, Exception? exception);

    [LoggerMessage(EventId = 1202, Level = LogLevel.Warning, Message = "Redis cache '{CacheName}': the factory for entry {KeyHash} exceeded {Timeout}; its late result will be discarded.")]
    public static partial void FactoryTimedOut(ILogger logger, string cacheName, string keyHash, TimeSpan timeout);

    [LoggerMessage(EventId = 1203, Level = LogLevel.Debug, Message = "Redis cache '{CacheName}': a factory that already timed out for entry {KeyHash} later failed.")]
    public static partial void LateFactoryFailure(ILogger logger, string cacheName, string keyHash, Exception exception);

    [LoggerMessage(EventId = 1204, Level = LogLevel.Warning, Message = "Redis cache '{CacheName}': storing entry {KeyHash} did not succeed ({WriteResult}).")]
    public static partial void WriteFailed(ILogger logger, string cacheName, string keyHash, string writeResult);

    [LoggerMessage(EventId = 1206, Level = LogLevel.Warning, Message = "Redis cache '{CacheName}': entry {KeyHash} holds a value written by another client; it was left untouched. Remove that key or change KeyPrefix.")]
    public static partial void ForeignValueLeftUntouched(ILogger logger, string cacheName, string keyHash);

    // 1300–1399: reclamation
    [LoggerMessage(EventId = 1300, Level = LogLevel.Warning, Message = "Redis cache '{CacheName}': a tag was invalidated, but its reclaim job or event could not be published. Memory is reclaimed by TTL instead.")]
    public static partial void ReclaimEnqueueFailed(ILogger logger, string cacheName, Exception exception);

    [LoggerMessage(EventId = 1301, Level = LogLevel.Warning, Message = "Redis cache '{CacheName}': a reclaim job failed and will be retried.")]
    public static partial void ReclaimJobFailed(ILogger logger, string cacheName, Exception exception);

    [LoggerMessage(EventId = 1302, Level = LogLevel.Debug, Message = "Redis cache '{CacheName}': reclaimed {Count} invalidated entries.")]
    public static partial void EntriesReclaimed(ILogger logger, string cacheName, int count);

    // 1400–1499: failover recovery
    [LoggerMessage(EventId = 1400, Level = LogLevel.Information, Message = "Redis cache '{CacheName}': replayed {Count} recent removes and invalidations after a connection event (journal overflowed: {Overflowed}).")]
    public static partial void FailoverReplayCompleted(ILogger logger, string cacheName, int count, bool overflowed);

    [LoggerMessage(EventId = 1402, Level = LogLevel.Warning, Message = "Redis cache '{CacheName}': the failover journal overflowed, and the operations it dropped cannot be replayed because scope invalidation is disabled. Re-issue critical invalidations, or enable EnableScopeInvalidation.")]
    public static partial void FailoverJournalOverflowUnrecoverable(ILogger logger, string cacheName);

    [LoggerMessage(EventId = 1401, Level = LogLevel.Warning, Message = "Redis cache '{CacheName}': replaying recent removes and invalidations failed; it is retried on the next connection event within the replay window.")]
    public static partial void FailoverReplayFailed(ILogger logger, string cacheName, Exception exception);

    // 1500–1599: pub/sub and local caches
    [LoggerMessage(EventId = 1500, Level = LogLevel.Warning, Message = "Redis cache '{CacheName}': subscribing to invalidation events failed; local caches rely on their time bounds until it succeeds.")]
    public static partial void SubscriptionFailed(ILogger logger, string cacheName, Exception exception);

    [LoggerMessage(EventId = 1501, Level = LogLevel.Information, Message = "Redis cache '{CacheName}': local caches cleared after a connection event.")]
    public static partial void LocalCachesCleared(ILogger logger, string cacheName);

    // 1600–1699: semantic caching
    [LoggerMessage(EventId = 1600, Level = LogLevel.Warning, Message = "Redis cache '{CacheName}': generating an embedding failed; the response is cached for exact matches only.")]
    public static partial void EmbeddingFailed(ILogger logger, string cacheName, Exception exception);

    [LoggerMessage(EventId = 1601, Level = LogLevel.Information, Message = "Redis cache '{CacheName}': semantic index '{IndexName}' is ready.")]
    public static partial void SemanticIndexReady(ILogger logger, string cacheName, string indexName);

    // 1700–1799: maintenance
    [LoggerMessage(EventId = 1700, Level = LogLevel.Information, Message = "Redis cache '{CacheName}': purge progress on {Endpoint}: {Scanned} keys scanned, {Deleted} deleted, cursor {Cursor}.")]
    public static partial void PurgeProgress(ILogger logger, string cacheName, string endpoint, long scanned, long deleted, string cursor);

    [LoggerMessage(EventId = 1701, Level = LogLevel.Information, Message = "Redis cache '{CacheName}': purge finished: {Scanned} keys scanned, {Deleted} deleted in {Duration} (completed: {Completed}).")]
    public static partial void PurgeFinished(ILogger logger, string cacheName, long scanned, long deleted, TimeSpan duration, bool completed);

    // 1800–1899: lifecycle events
    [LoggerMessage(EventId = 1800, Level = LogLevel.Warning, Message = "Redis cache '{CacheName}': a {EventType} event handler threw; the cache is unaffected and delivery continues.")]
    public static partial void EventHandlerFailed(ILogger logger, string cacheName, string eventType, Exception exception);

    [LoggerMessage(EventId = 1801, Level = LogLevel.Warning, Message = "Redis cache '{CacheName}': an event subscription's queue is full ({Capacity} events); {Dropped} events have been dropped so far. The handler is slower than the event rate. Logged at most once per second.")]
    public static partial void EventsDropped(ILogger logger, string cacheName, int capacity, long dropped);

    // 1900–1999: initial load
    [LoggerMessage(EventId = 1900, Level = LogLevel.Information, Message = "Redis cache '{CacheName}': initialization '{InitializationName}' started.")]
    public static partial void InitializationStarted(ILogger logger, string cacheName, string initializationName);

    [LoggerMessage(EventId = 1901, Level = LogLevel.Information, Message = "Redis cache '{CacheName}': initialization '{InitializationName}' finished ({Status}): {Read} records read, {Written} written, {Duplicates} duplicate keys, {Failed} failed, in {Duration}.")]
    public static partial void InitializationCompleted(ILogger logger, string cacheName, string initializationName, CacheInitializationStatus status, long read, long written, long duplicates, long failed, TimeSpan duration);

    [LoggerMessage(EventId = 1902, Level = LogLevel.Error, Message = "Redis cache '{CacheName}': initialization '{InitializationName}' failed after {Written} records were written.")]
    public static partial void InitializationFailed(ILogger logger, string cacheName, string initializationName, long written, Exception exception);

    [LoggerMessage(EventId = 1903, Level = LogLevel.Information, Message = "Redis cache '{CacheName}': initialization '{InitializationName}' was skipped: {Reason}.")]
    public static partial void InitializationSkipped(ILogger logger, string cacheName, string initializationName, string reason);
}
