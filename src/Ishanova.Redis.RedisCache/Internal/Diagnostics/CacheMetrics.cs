using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Ishanova.Redis.RedisCache.Internal.Diagnostics;

/// <summary>
/// Metrics of one named cache (§14). Every measurement carries only the bounded tags <c>cache.name</c> and
/// <c>cache.sharing</c> plus fixed-vocabulary tags; never keys, tenants, tags or prompts.
/// </summary>
internal sealed class CacheMetrics : IDisposable
{
    public const string MeterName = "Ishanova.Redis.RedisCache";

    private readonly Meter _meter;
    private readonly string _cacheName;
    private readonly string _sharing;
    private readonly Counter<long> _requests;
    private readonly Counter<long> _factoryCalls;
    private readonly Counter<long> _stampedeCoalesced;
    private readonly Counter<long> _writes;
    private readonly Counter<long> _invalidations;
    private readonly Counter<long> _tagValidationRejections;
    private readonly Counter<long> _payloadInvalid;
    private readonly Counter<long> _reclaimEntries;
    private readonly Counter<long> _reclaimEnqueueFailures;
    private readonly Counter<long> _membershipWriteFailures;
    private readonly Counter<long> _backgroundRefreshSkipped;
    private readonly Counter<long> _scheduledRefreshes;
    private readonly Counter<long> _lruEvictions;
    private readonly Counter<long> _semanticLookups;
    private readonly Counter<long> _embeddingFailures;
    private readonly Counter<long> _failoverReplays;
    private readonly Counter<long> _sourceRejected;
    private readonly Counter<long> _redisFailures;
    private readonly Counter<long> _factoryFailures;
    private readonly Counter<long> _retries;
    private readonly Counter<long> _backgroundFailures;
    private readonly Histogram<double> _operationDuration;
    private readonly Histogram<double> _factoryDuration;

    public CacheMetrics(string cacheName, CacheSharing sharing, Func<int> circuitState, Func<long> localCacheSize, Func<long> reclaimPending)
    {
        _cacheName = cacheName;
        _sharing = sharing == CacheSharing.Shared ? "shared" : "isolated";
        _meter = new Meter(MeterName, typeof(CacheMetrics).Assembly.GetName().Version?.ToString());

        _requests = _meter.CreateCounter<long>("cache.requests", description: "Cache operations by operation and result.");
        _factoryCalls = _meter.CreateCounter<long>("cache.factory.calls", description: "Factory invocations by trigger.");
        _stampedeCoalesced = _meter.CreateCounter<long>("cache.stampede.coalesced", description: "Callers that joined an in-flight load instead of calling the factory.");
        _writes = _meter.CreateCounter<long>("cache.writes", description: "Cache writes by status and reason.");
        _invalidations = _meter.CreateCounter<long>("cache.invalidations", description: "Removes and invalidations by result.");
        _tagValidationRejections = _meter.CreateCounter<long>("cache.tag.validation.rejections", description: "Entries rejected because a tag or epoch changed.");
        _payloadInvalid = _meter.CreateCounter<long>("cache.payload.invalid", description: "Entries that could not be decoded, by reason.");
        _reclaimEntries = _meter.CreateCounter<long>("cache.reclaim.entries", description: "Invalidated entries deleted by the reclaimer.");
        _reclaimEnqueueFailures = _meter.CreateCounter<long>("cache.reclaim.enqueue.failures", description: "Invalidations whose reclaim job could not be enqueued.");
        _membershipWriteFailures = _meter.CreateCounter<long>("cache.membership.write.failures", description: "Membership hints that could not be written.");
        _backgroundRefreshSkipped = _meter.CreateCounter<long>("cache.background_refresh.skipped", description: "Background refreshes skipped because the refresh limit was reached.");
        _scheduledRefreshes = _meter.CreateCounter<long>("cache.scheduled_refresh", description: "Scheduled refresh ticks by result (refreshed, skipped_recent, failed).");
        _lruEvictions = _meter.CreateCounter<long>("cache.lru.evictions", description: "Entries evicted by the exact LRU strategy.");
        _semanticLookups = _meter.CreateCounter<long>("cache.semantic.lookups", description: "Semantic cache lookups by match kind.");
        _embeddingFailures = _meter.CreateCounter<long>("cache.semantic.embedding.failures", description: "Embedding generator failures.");
        _failoverReplays = _meter.CreateCounter<long>("cache.failover.replays", description: "Failover journal replays by result.");
        _sourceRejected = _meter.CreateCounter<long>("cache.source.rejected", description: "Factory calls rejected by the source concurrency limit, by mode.");
        _redisFailures = _meter.CreateCounter<long>("cache.redis.failures", description: "Classified Redis command failures by operation and reason.");
        _factoryFailures = _meter.CreateCounter<long>("cache.factory.failures", description: "Factory failures and timeouts by trigger and handling (fail_safe or propagated).");
        _retries = _meter.CreateCounter<long>("cache.retries", description: "Retries of removes and invalidations.");
        _backgroundFailures = _meter.CreateCounter<long>("cache.background.failures", description: "Unexpected failures of background work by operation.");
        _operationDuration = _meter.CreateHistogram<double>("cache.operation.duration", unit: "s", description: "Duration of cache operations.");
        _factoryDuration = _meter.CreateHistogram<double>("cache.factory.duration", unit: "s", description: "Duration of factory calls.");

        _meter.CreateObservableGauge("cache.circuit.state", () => new Measurement<int>(circuitState(), BaseTags()), description: "0 closed, 1 open, 2 half-open.");
        _meter.CreateObservableGauge("cache.l1.size_bytes", () => new Measurement<long>(localCacheSize(), BaseTags()), unit: "By", description: "Approximate L1 cache size.");
        _meter.CreateObservableGauge("cache.reclaim.pending", () => new Measurement<long>(reclaimPending(), BaseTags()), description: "Reclaim jobs pending in the consumer group, as last observed.");
    }

    public void Request(string operation, string result) => _requests.Add(1, Tags("operation", operation, "result", result));

    public void FactoryCall(string trigger) => _factoryCalls.Add(1, Tags("trigger", trigger));

    public void StampedeCoalesced() => _stampedeCoalesced.Add(1, BaseTags());

    public void Write(CacheWriteResult result) =>
        _writes.Add(1, Tags("status", result.Status.ToString(), "reason", result.FailureReason.ToString()));

    public void Invalidation(string result) => _invalidations.Add(1, Tags("result", result));

    public void TagValidationRejected() => _tagValidationRejections.Add(1, BaseTags());

    public void PayloadInvalid(string reason) => _payloadInvalid.Add(1, Tags("reason", reason));

    public void EntriesReclaimed(int count) => _reclaimEntries.Add(count, BaseTags());

    public void ReclaimEnqueueFailed() => _reclaimEnqueueFailures.Add(1, BaseTags());

    public void MembershipWriteFailed() => _membershipWriteFailures.Add(1, BaseTags());

    public void BackgroundRefreshSkipped() => _backgroundRefreshSkipped.Add(1, BaseTags());

    public void ScheduledRefresh(string result) => _scheduledRefreshes.Add(1, Tags("result", result));

    public void LruEvicted(int count) => _lruEvictions.Add(count, BaseTags());

    public void SemanticLookup(string match) => _semanticLookups.Add(1, Tags("match", match));

    public void EmbeddingFailed() => _embeddingFailures.Add(1, BaseTags());

    public void FailoverReplay(string result) => _failoverReplays.Add(1, Tags("result", result));

    public void SourceRejected(string mode) => _sourceRejected.Add(1, Tags("mode", mode));

    public void OperationDuration(string operation, TimeSpan duration) =>
        _operationDuration.Record(duration.TotalSeconds, Tags("operation", operation));

    public void RedisFailure(string operation, CacheFailureReason reason) => _redisFailures.Add(1, Tags("operation", operation, "reason", reason.ToString()));

    public void Retry(string operation) => _retries.Add(1, Tags("operation", operation));

    public void BackgroundFailure(string operation) => _backgroundFailures.Add(1, Tags("operation", operation));

    public void FactoryFailure(string trigger, string handling) => _factoryFailures.Add(1, Tags("trigger", trigger, "handling", handling));

    public void FactoryDuration(TimeSpan duration) => _factoryDuration.Record(duration.TotalSeconds, BaseTags());

    public void Dispose() => _meter.Dispose();

    private TagList BaseTags() => new()
    {
        { "cache.name", _cacheName },
        { "cache.sharing", _sharing },
    };

    private TagList Tags(string name, string value)
    {
        var tags = BaseTags();
        tags.Add(name, value);
        return tags;
    }

    private TagList Tags(string firstName, string firstValue, string secondName, string secondValue)
    {
        var tags = Tags(firstName, firstValue);
        tags.Add(secondName, secondValue);
        return tags;
    }
}
