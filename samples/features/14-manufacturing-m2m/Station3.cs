using System.Collections.Concurrent;

namespace Ishanova.Redis.RedisCache.Samples.Manufacturing;

/// <summary>
/// Station 3: reacts to station 2's results. A write notification is only a hint that a result was written, so station 3
/// always reads the current value from the cache and validates it. Notifications can be lost (for example while
/// disconnected), so it also catches up from the ready list at startup, after a reconnect and periodically. A result is
/// processed once per station 3 role: the completion record is written with IfNotExists.
/// </summary>
internal sealed class Station3 : IAsyncDisposable
{
    private readonly IRedisCache _line;
    private readonly string _name;
    private readonly ConcurrentDictionary<string, Station3Record> _processed = new(StringComparer.Ordinal);
    private readonly IDisposable _notifications;
    private readonly IDisposable _reconnects;
    private int _notificationCount;
    private int _ignoredCount;

    public Station3(IRedisCache cache, string name)
    {
        _line = cache.ForTenant(Line.Tenant);
        _name = name;

        // Added and Updated events with Origin Remote are other instances' writes (Events.EnableWriteNotifications).
        _notifications = cache.Events.Subscribe(CacheEventTypes.Added | CacheEventTypes.Updated, OnWriteAsync);

        // Notifications sent while this station was disconnected are lost for good: catch up once the connection is back.
        _reconnects = cache.Events.Subscribe(CacheEventTypes.ConnectionRestored, (_, token) => new ValueTask(CatchUpAsync("reconnect", token)));
    }

    /// <summary>Results this station processed, by result key.</summary>
    public IReadOnlyDictionary<string, Station3Record> Processed => _processed;

    public int NotificationCount => Volatile.Read(ref _notificationCount);

    /// <summary>Notifications that did not lead to processing: repeats, other keys, or results that were already done.</summary>
    public int IgnoredCount => Volatile.Read(ref _ignoredCount);

    /// <summary>Processes everything on the ready list that is not done yet.</summary>
    public async Task CatchUpAsync(string reason, CancellationToken cancellationToken)
    {
        var ready = await _line.GetGroupMembersAsync(Line.ReadyForStation3, maxKeys: 1_000, cancellationToken);
        foreach (var key in ready.Keys)
        {
            if (Line.TryParseResultKey(key, out var jobId, out var attempt))
            {
                await ProcessAsync(key, jobId, attempt, "catch-up (" + reason + ")", cancellationToken);
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        _notifications.Dispose();
        _reconnects.Dispose();
        return default;
    }

    private async ValueTask OnWriteAsync(CacheEvent notification, CancellationToken cancellationToken)
    {
        if (notification.Origin != CacheEventOrigin.Remote || notification.Tenant != Line.Tenant
            || !Line.TryParseResultKey(notification.Key, out var jobId, out var attempt))
        {
            return;
        }

        Interlocked.Increment(ref _notificationCount);
        await ProcessAsync(notification.Key!, jobId, attempt, "notification " + notification.Type + " v" + notification.Version, cancellationToken);
    }

    private async Task ProcessAsync(string key, string jobId, int attempt, string trigger, CancellationToken cancellationToken)
    {
        if (_processed.ContainsKey(key))
        {
            Interlocked.Increment(ref _ignoredCount);
            return;
        }

        // The notification says only that a value was written. Read the current value and check it before acting on it.
        var read = await _line.GetAsync<TighteningResult>(key, cancellationToken);
        if (!read.IsCacheAvailable)
        {
            Console.WriteLine($"  {_name}: cannot read {jobId} ({read.Failure}); it stays on the ready list for the next catch-up");
            return;
        }

        if (!read.HasValue || read.Value!.JobId != jobId || read.Value.Attempt != attempt || read.Value.Nuts.Count != Line.NutCount)
        {
            Interlocked.Increment(ref _ignoredCount);
            Console.WriteLine($"  {_name}: {key} is gone or incomplete; nothing to do");
            return;
        }

        var result = read.Value;
        var failed = result.Nuts.Where(n => !n.Ok).Select(n => n.Nut).ToList();
        var record = new Station3Record(jobId, attempt, failed.Count == 0,
            failed.Count == 0 ? "all 4 nuts in tolerance" : "nut(s) out of tolerance: " + string.Join(", ", failed),
            _name, DateTimeOffset.UtcNow);

        // Write the completion once. If another station 3 instance (or an earlier run) already did, keep its decision.
        var done = await _line.SetAsync(Line.Station3Key(jobId, attempt), record, new CacheEntryOptions
        {
            Expiration = TimeSpan.FromHours(8),
            Tags = new[] { "job:" + jobId },
            WriteCondition = CacheWriteCondition.IfNotExists,
        }, cancellationToken);

        if (done.Status == CacheWriteStatus.Written)
        {
            _processed[key] = record;
            Console.WriteLine($"  {_name}: processed {jobId} attempt {attempt} after {trigger}: {(record.Accepted ? "accepted" : "rejected")}, {record.Reason}");
        }
        else if (done.Status == CacheWriteStatus.ConditionNotMet)
        {
            var existing = await _line.GetAsync<Station3Record>(Line.Station3Key(jobId, attempt), cancellationToken);
            if (existing.HasValue)
            {
                _processed[key] = existing.Value!;
            }

            Interlocked.Increment(ref _ignoredCount);
        }
        else
        {
            Console.WriteLine($"  {_name}: could not record {jobId} ({done.Status}); the next catch-up retries it");
        }
    }
}
