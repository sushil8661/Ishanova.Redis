namespace Ishanova.Redis.RedisCache.Samples.Manufacturing;

/// <summary>
/// Station 2: tightens four nuts per job with a simulated nutrunner and publishes the complete result (four torque and
/// four angle values) as one value, so station 3 never sees a partial set.
/// </summary>
internal sealed class Station2
{
    private readonly IRedisCache _line;
    private readonly Random _random = new();

    public Station2(IRedisCache cache)
    {
        _line = cache.ForTenant(Line.Tenant);
    }

    /// <summary>Tightens and publishes several jobs at the same time (several fixtures on the station).</summary>
    public Task PublishAsync(IEnumerable<string> jobIds, int attempt, CancellationToken cancellationToken) =>
        Task.WhenAll(jobIds.Select(jobId => TightenAndPublishAsync(jobId, attempt, cancellationToken)));

    public async Task<CacheWriteStatus> TightenAndPublishAsync(string jobId, int attempt, CancellationToken cancellationToken)
    {
        var result = await TightenAsync(jobId, attempt, cancellationToken);
        return await PublishAsync(result, cancellationToken);
    }

    /// <summary>Publishes a result again, as a controller does when it resends a message.</summary>
    public async Task<CacheWriteStatus> PublishAsync(TighteningResult result, CancellationToken cancellationToken)
    {
        var key = Line.ResultKey(result.JobId, result.Attempt);
        for (var attempt = 1; ; attempt++)
        {
            var written = await _line.SetAsync(key, result, Line.ResultOptions(result.JobId), cancellationToken);
            switch (written.Status)
            {
                case CacheWriteStatus.Written:
                    Console.WriteLine($"  station 2: published {result.JobId} attempt {result.Attempt} ({Describe(result)})");
                    return written.Status;
                case CacheWriteStatus.ConditionNotMet:
                    // A result for this attempt exists already: a repeated message. No second write, no second notification.
                    Console.WriteLine($"  station 2: {result.JobId} attempt {result.Attempt} was already published; repeat ignored");
                    return written.Status;
                default:
                    // Failed or OutcomeUnknown: Redis could not confirm the write. A real adapter keeps the result in a local
                    // durable buffer; this demo retries a few times. A retry after OutcomeUnknown is safe: it is IfNotExists.
                    Console.WriteLine($"  station 2: publishing {result.JobId} failed ({written.Status}, {written.FailureReason}); attempt {attempt}");
                    if (attempt == 3)
                    {
                        return written.Status;
                    }

                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                    break;
            }
        }
    }

    public async Task<TighteningResult> TightenAsync(string jobId, int attempt, CancellationToken cancellationToken)
    {
        // The nutrunner tightens the four nuts one after the other; the adapter collects them and publishes once.
        var nuts = new List<NutMeasurement>(Line.NutCount);
        for (var nut = 1; nut <= Line.NutCount; nut++)
        {
            await Task.Delay(_random.Next(20, 80), cancellationToken);
            var torque = Math.Round(25.0 + ((_random.NextDouble() - 0.5) * 3.0), 2);
            var angle = Math.Round(180.0 + ((_random.NextDouble() - 0.5) * 30.0), 1);
            nuts.Add(new NutMeasurement(nut, torque, angle, torque is >= 23.5 and <= 26.5 && angle is >= 165 and <= 195));
        }

        return new TighteningResult(jobId, attempt, "nutrunner-st2", nuts, DateTimeOffset.UtcNow);
    }

    private static string Describe(TighteningResult result) =>
        string.Join(", ", result.Nuts.Select(n => FormattableString.Invariant($"nut {n.Nut}: {n.TorqueNm} Nm/{n.AngleDeg} deg")));
}
