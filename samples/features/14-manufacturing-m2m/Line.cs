using System.Globalization;

namespace Ishanova.Redis.RedisCache.Samples.Manufacturing;

/// <summary>One nut: the final torque and angle reported by the nutrunner.</summary>
internal sealed record NutMeasurement(int Nut, double TorqueNm, double AngleDeg, bool Ok);

/// <summary>Station 2's complete result for one job attempt: four torque and four angle values, published as one value.</summary>
internal sealed record TighteningResult(string JobId, int Attempt, string Controller, IReadOnlyList<NutMeasurement> Nuts, DateTimeOffset CompletedAt);

/// <summary>Station 3's record of a processed job attempt. Written once (IfNotExists), so a job is processed by one station 3.</summary>
internal sealed record Station3Record(string JobId, int Attempt, bool Accepted, string Reason, string ProcessedBy, DateTimeOffset ProcessedAt);

/// <summary>The shared settings and key layout of the assembly line.</summary>
internal static class Line
{
    /// <summary>One tenant per factory and line, so job IDs only need to be unique within a line.</summary>
    public const string Tenant = "plant-a.line-1";

    /// <summary>Results waiting for station 3. Station 3 lists it to catch up on notifications it missed.</summary>
    public const string ReadyForStation3 = "ready-for-station-3";

    public const int NutCount = 4;

    private const string ResultSuffix = ":station-2:tightening";

    /// <summary>
    /// Both stations are separate applications, so they share one scope (<see cref="CacheSharing.Shared"/>). Every station
    /// that writes or listens turns on write notifications.
    /// The demo mode passes its own namespace, so every scripted run starts with an empty line.
    /// </summary>
    public static RedisCacheRuntime Create(string redis, string @namespace = "m2m-demo") => IshanovaRedisCache.Create(builder => builder.AddCache(options =>
    {
        options.ConnectionString = redis;
        options.Sharing = CacheSharing.Shared;
        options.SharedScopeName = "assembly-line";
        options.Namespace = @namespace;
        options.RequireTenant = true;
        options.JitterRatio = 0;                                     // job data must not expire early at random
        options.DefaultEntryOptions = new CacheEntryOptions
        {
            Expiration = TimeSpan.FromHours(8),
            EnableFailSafe = false,                                  // never act on a stale job result
        };
        options.Events.EnableWriteNotifications = true;              // announce writes to the other station (best effort)
    }));

    public static string ResultKey(string jobId, int attempt) => "job:" + jobId + ":a" + attempt.ToString(CultureInfo.InvariantCulture) + ResultSuffix;

    public static string Station3Key(string jobId, int attempt) => "job:" + jobId + ":a" + attempt.ToString(CultureInfo.InvariantCulture) + ":station-3:done";

    /// <summary>Recognises station 2 result keys: <c>job:{jobId}:a{attempt}:station-2:tightening</c>.</summary>
    public static bool TryParseResultKey(string? key, out string jobId, out int attempt)
    {
        jobId = string.Empty;
        attempt = 0;
        if (key is null || !key.StartsWith("job:", StringComparison.Ordinal) || !key.EndsWith(ResultSuffix, StringComparison.Ordinal))
        {
            return false;
        }

        var middle = key.Substring(4, key.Length - 4 - ResultSuffix.Length);
        var separator = middle.LastIndexOf(":a", StringComparison.Ordinal);
        if (separator <= 0 || !int.TryParse(middle.AsSpan(separator + 2), NumberStyles.None, CultureInfo.InvariantCulture, out attempt))
        {
            return false;
        }

        jobId = middle.Substring(0, separator);
        return true;
    }

    public static CacheEntryOptions ResultOptions(string jobId) => new()
    {
        Expiration = TimeSpan.FromHours(8),
        Tags = new[] { "job:" + jobId },
        Group = ReadyForStation3,
        EnableFailSafe = false,
        WriteCondition = CacheWriteCondition.IfNotExists,            // one complete result per attempt; repeats are refused
    };
}
