using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Ishanova.Redis.RedisCache.Worker;

/// <summary>
/// One worker process. The first argument is the mode; the result is one line starting with <c>RESULT</c> on standard
/// output, as space-separated <c>name=value</c> pairs. Exit code 0 means the mode ran to the end, not that the cache
/// behaved correctly: the calling test decides that.
/// </summary>
public static class Program
{
    private static readonly string[] s_bulkTag = { "bulk" };
    private static readonly string[] s_interopTag = { "interop" };
    private static readonly double[] s_scores = { 1.5, 2.5 };

    private static int CurrentProcessId =>
#if NETFRAMEWORK
        Process.GetCurrentProcess().Id;
#else
        Environment.ProcessId;
#endif

    public static async Task<int> Main(string[] args)
    {
        try
        {
            var mode = args[0];
            var connection = args[1];
            var applicationId = args[2];
            var rest = args.Skip(3).ToArray();
            switch (mode)
            {
                case "stampede":
                    await StampedeAsync(connection, applicationId, rest);
                    break;
                case "history":
                    await HistoryAsync(connection, applicationId, rest);
                    break;
                case "reclaim-seed":
                    await ReclaimSeedAsync(connection, applicationId, rest);
                    break;
                case "reclaim":
                    await ReclaimAsync(connection, applicationId, rest);
                    break;
                case "init":
                    await InitializeAsync(connection, applicationId, rest);
                    break;
                case "init-scale":
                    await InitializeAtScaleAsync(connection, applicationId, rest);
                    break;
                case "interop-write":
                    await InteropWriteAsync(connection, applicationId);
                    break;
                case "interop-read":
                    await InteropReadAsync(connection, applicationId);
                    break;
                case "interop-invalidate":
                    await InteropInvalidateAsync(connection, applicationId);
                    break;
                default:
                    Console.Error.WriteLine("Unknown mode " + mode);
                    return 2;
            }

            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    private static RedisCacheRuntime CreateRuntime(string connection, string applicationId, Action<RedisCacheOptions>? configure = null) =>
        IshanovaRedisCache.Create(builder => builder.AddCache(options =>
        {
            options.ConnectionString = connection;
            options.ApplicationId = applicationId;
            configure?.Invoke(options);
        }));

    private static void Result(params (string Name, object Value)[] fields) =>
        Console.WriteLine("RESULT " + string.Join(" ", fields.Select(f => f.Name + "=" + Convert.ToString(f.Value, CultureInfo.InvariantCulture))));

    private static long Arg(string[] args, int index) => long.Parse(args[index], CultureInfo.InvariantCulture);

    /// <summary>Waits until a wall-clock instant shared by every process, so they start together.</summary>
    private static async Task StartAtAsync(long unixMilliseconds)
    {
        var delay = unixMilliseconds - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (delay > 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(delay));
        }
    }

    /// <summary>M-01 and X-04: <c>callers</c> concurrent GetOrCreate calls on one cold key; reports factory calls.</summary>
    private static async Task StampedeAsync(string connection, string applicationId, string[] args)
    {
        var key = args[0];
        var callers = (int)Arg(args, 1);
        var startAt = Arg(args, 2);
        var factoryDelay = (int)Arg(args, 3);
        await using var runtime = CreateRuntime(connection, applicationId);
        var cache = runtime.DefaultCache;
        await cache.GetAsync<string>("warm-up");
        var factoryCalls = 0;
        async ValueTask<string> Factory(CancellationToken token)
        {
            Interlocked.Increment(ref factoryCalls);
            await Task.Delay(factoryDelay, token);
            return "value-from-" + CurrentProcessId;
        }

        await StartAtAsync(startAt);
        var results = await Task.WhenAll(Enumerable.Range(0, callers).Select(_ =>
            Task.Run(async () => await cache.GetOrCreateAsync(key, Factory, new CacheEntryOptions { Expiration = TimeSpan.FromMinutes(5) }))));
        Result(
            ("factoryCalls", factoryCalls),
            ("values", string.Join(",", results.Select(r => r.Value).Distinct())),
            ("failures", results.Count(r => !r.HasValue)),
            ("framework", Framework()));
    }

    /// <summary>
    /// M-02: random Set / Remove / Invalidate / Get / GetOrCreate on a few keys for a fixed time, recording every operation
    /// with its start and end timestamps (one host, so one clock). The test checks the merged histories.
    /// </summary>
    private static async Task HistoryAsync(string connection, string applicationId, string[] args)
    {
        var durationMs = Arg(args, 0);
        var seed = (int)Arg(args, 1);
        var output = args[2];
        var startAt = Arg(args, 3);
        var concurrency = (int)Arg(args, 4);
        await using var runtime = CreateRuntime(connection, applicationId);
        var cache = runtime.DefaultCache;
        await cache.GetAsync<string>("warm-up");
        var lines = new List<string>();
        var sequence = 0;
        var worker = CurrentProcessId.ToString(CultureInfo.InvariantCulture);

        await StartAtAsync(startAt);
        var stopwatch = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, concurrency).Select(lane => Task.Run(async () =>
        {
            var random = new Random(seed * 100 + lane);
            while (stopwatch.ElapsedMilliseconds < durationMs)
            {
                var index = random.Next(4);
                var key = "k" + index;
                var tag = "t" + (index % 2);
                var options = new CacheEntryOptions { Tags = new[] { tag }, Expiration = TimeSpan.FromMinutes(5) };
                var roll = random.Next(100);
                var start = Now();
                string line;
                try
                {
                    if (roll < 40)
                    {
                        var read = await cache.GetAsync<string>(key);
                        line = read.IsCacheAvailable ? Line("read", key, start, Now(), read.Status + "/get/" + read.Source + "/" + worker, read.Value ?? "-") : Line("error", key, start, Now(), read.Failure.ToString(), "-");
                    }
                    else if (roll < 60)
                    {
                        var value = worker + ":" + Interlocked.Increment(ref sequence);
                        long factoryStart = 0;
                        var result = await cache.GetOrCreateAsync(key, async token =>
                        {
                            factoryStart = Now();
                            await Task.Delay(random.Next(3), token);
                            return value;
                        }, options);
                        line = result.Source == CacheValueSource.Factory
                            ? Line("load", key, factoryStart, Now(), result.WriteResult?.Status.ToString() ?? "none", value)
                            : Line("read", key, start, Now(), result.Status + "/get-or-create/" + result.Source + "/" + worker, result.Value ?? "-");
                    }
                    else if (roll < 80)
                    {
                        var value = worker + ":" + Interlocked.Increment(ref sequence);
                        var write = await cache.SetAsync(key, value, options);
                        line = Line("set", key, start, Now(), write.Status.ToString(), value);
                    }
                    else if (roll < 90)
                    {
                        await cache.RemoveAsync(key);
                        line = Line("remove", key, start, Now(), "ok", "-");
                    }
                    else
                    {
                        await cache.InvalidateTagAsync(tag);
                        line = Line("invalidate", tag, start, Now(), "ok/" + worker, "-");
                    }
                }
                catch (Exception exception)
                {
                    line = Line("error", key, start, Now(), exception.GetType().Name, "-");
                }

                lock (lines)
                {
                    lines.Add(line);
                }
            }
        })));

        File.WriteAllLines(output, lines, Encoding.UTF8);
        Result(("operations", lines.Count), ("errors", lines.Count(l => l.StartsWith("error", StringComparison.Ordinal))));
    }

    private static long Now() => DateTime.UtcNow.Ticks;

    private static string Line(string op, string target, long start, long end, string outcome, string value) =>
        string.Join("\t", op, target, start.ToString(CultureInfo.InvariantCulture), end.ToString(CultureInfo.InvariantCulture), outcome, value);

    private static void FastReclaim(RedisCacheOptions options) =>
        options.Reclaim = new ReclaimOptions { Enabled = true, PollInterval = TimeSpan.FromMilliseconds(50), BatchSize = 50, ClaimIdleTimeout = TimeSpan.FromSeconds(1) };

    /// <summary>M-03 setup: writes tagged entries with membership hints, then invalidates the tag (queues reclaim jobs).</summary>
    private static async Task ReclaimSeedAsync(string connection, string applicationId, string[] args)
    {
        var count = (int)Arg(args, 0);
        await using var runtime = CreateRuntime(connection, applicationId, options =>
        {
            FastReclaim(options);
            options.Reclaim.PollInterval = TimeSpan.FromHours(1);
        });
        var cache = runtime.DefaultCache;
        var items = Enumerable.Range(0, count).ToDictionary(i => "r" + i.ToString(CultureInfo.InvariantCulture), i => i);
        var writes = await cache.SetManyAsync(items, new CacheEntryOptions { Tags = s_bulkTag, Expiration = TimeSpan.FromHours(1) });
        await cache.InvalidateTagAsync("bulk");
        Result(("written", writes.Count(w => w.Value.Status == CacheWriteStatus.Written)));
    }

    /// <summary>M-03: a reclaimer that runs until it is killed or its time is up.</summary>
    private static async Task ReclaimAsync(string connection, string applicationId, string[] args)
    {
        var durationMs = (int)Arg(args, 0);
        await using var runtime = CreateRuntime(connection, applicationId, FastReclaim);
        await runtime.DefaultCache.GetAsync<string>("start-the-reclaimer");
        Console.WriteLine("READY");
        await Task.Delay(durationMs);
        Result(("ran", durationMs));
    }

    /// <summary>Cross-process initial load: every process tries to initialize the same named load.</summary>
    private static async Task InitializeAsync(string connection, string applicationId, string[] args)
    {
        var records = (int)Arg(args, 0);
        var startAt = Arg(args, 1);
        await using var runtime = CreateRuntime(connection, applicationId);
        var cache = runtime.DefaultCache;
        await cache.GetAsync<string>("warm-up");
        var sourceCalls = 0;
        IEnumerable<CacheInitializationRecord<string>> Source()
        {
            Interlocked.Increment(ref sourceCalls);
            for (var i = 0; i < records; i++)
            {
                yield return new CacheInitializationRecord<string>("item:" + i.ToString(CultureInfo.InvariantCulture), "v" + i.ToString(CultureInfo.InvariantCulture));
            }
        }

        await StartAtAsync(startAt);
        var result = await cache.InitializeAsync(
            CacheInitializationSource.FromRecords(Source()),
            new CacheInitializationOptions { Name = "multi-process" });
        Result(("status", result.Status), ("written", result.Progress.RecordsWritten), ("sourceCalls", sourceCalls), ("framework", Framework()));
    }

    /// <summary>
    /// Initial load at scale: streams <c>records</c> generated records (never held in memory at once) and reports time,
    /// throughput, memory, source enumerations, a spot check of 1 000 keys, and whether a second run is skipped.
    /// </summary>
    private static async Task InitializeAtScaleAsync(string connection, string applicationId, string[] args)
    {
        var records = (int)Arg(args, 0);
        var batchSize = (int)Arg(args, 1);
        var concurrency = (int)Arg(args, 2);
        await using var runtime = CreateRuntime(connection, applicationId, options =>
            options.Bulk = new BulkOptions { MaxBatchSize = batchSize, MaxConcurrency = concurrency });
        var cache = runtime.DefaultCache;
        await cache.GetAsync<string>("warm-up");
        using var admin = await StackExchange.Redis.ConnectionMultiplexer.ConnectAsync(connection + ",allowAdmin=true");
        var server = admin.GetServer(admin.GetEndPoints()[0]);
        var redisBefore = await UsedMemoryAsync(server);
        var enumerations = 0;
        IEnumerable<CacheInitializationRecord<ScaleItem>> Source()
        {
            Interlocked.Increment(ref enumerations);
            for (var i = 0; i < records; i++)
            {
                yield return new CacheInitializationRecord<ScaleItem>(
                    "product:" + i.ToString(CultureInfo.InvariantCulture),
                    new ScaleItem(i, "Product " + i.ToString(CultureInfo.InvariantCulture), "category-" + (i % 50).ToString(CultureInfo.InvariantCulture), i * 0.01m));
            }
        }

        var reports = 0;
        var progress = new InlineProgress(() => Interlocked.Increment(ref reports));
        GC.Collect();
        var allocatedBefore = AllocatedBytes();
        var stopwatch = Stopwatch.StartNew();
        var result = await cache.InitializeAsync(
            CacheInitializationSource.FromRecords(Source()),
            new CacheInitializationOptions { Name = "scale", EntryOptions = new CacheEntryOptions { Expiration = TimeSpan.FromHours(1) } },
            progress);
        var elapsed = stopwatch.Elapsed;
        var allocated = AllocatedBytes() - allocatedBefore;
        var peakWorkingSet = Process.GetCurrentProcess().PeakWorkingSet64;
        var redisAfter = await UsedMemoryAsync(server);

        var random = new Random(7);
        var sample = Enumerable.Range(0, 1_000).Select(_ => "product:" + random.Next(records).ToString(CultureInfo.InvariantCulture)).Distinct().ToList();
        var found = (await cache.GetManyAsync<ScaleItem>(sample)).Count(r => r.Value.HasValue);
        var second = await cache.InitializeAsync(
            CacheInitializationSource.FromRecords(Source()),
            new CacheInitializationOptions { Name = "scale", EntryOptions = new CacheEntryOptions { Expiration = TimeSpan.FromHours(1) } });

        Result(
            ("records", records),
            ("status", result.Status),
            ("written", result.Progress.RecordsWritten),
            ("failed", result.Progress.RecordsFailed),
            ("elapsedMs", (long)elapsed.TotalMilliseconds),
            ("recordsPerSecond", (long)(records / elapsed.TotalSeconds)),
            ("allocatedMB", allocatedBefore < 0 ? "n/a" : (allocated / 1_048_576).ToString(CultureInfo.InvariantCulture)),
            ("peakWorkingSetMB", peakWorkingSet / 1_048_576),
            ("redisMemoryMB", ((redisAfter - redisBefore) / 1_048_576).ToString(CultureInfo.InvariantCulture)),
            ("progressReports", reports),
            ("sampleFound", found + "/" + sample.Count),
            ("secondRun", second.Status),
            ("sourceEnumerations", enumerations),
            ("framework", Framework()));
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync();
    }

    private static long AllocatedBytes() =>
#if NETFRAMEWORK
        -1;
#else
        GC.GetTotalAllocatedBytes(precise: true);
#endif

    private static async Task<long> UsedMemoryAsync(StackExchange.Redis.IServer server)
    {
        var info = await server.InfoAsync("memory");
        return long.Parse(info.SelectMany(g => g).First(p => p.Key == "used_memory").Value, CultureInfo.InvariantCulture);
    }

    public sealed class ScaleItem
    {
        public ScaleItem(int id, string name, string category, decimal price)
        {
            Id = id;
            Name = name;
            Category = category;
            Price = price;
        }

        public int Id { get; }

        public string Name { get; }

        public string Category { get; }

        public decimal Price { get; }
    }

    private sealed class InlineProgress : IProgress<CacheInitializationProgress>
    {
        private readonly Action _report;

        public InlineProgress(Action report) => _report = report;

        public void Report(CacheInitializationProgress value) => _report();
    }

    /// <summary>X-04: one entry of every stored form.</summary>
    private static async Task InteropWriteAsync(string connection, string applicationId)
    {
        await using var runtime = CreateRuntime(connection, applicationId, options => options.CompressionThresholdBytes = 1_024);
        var cache = runtime.DefaultCache;
        var tagged = new CacheEntryOptions { Tags = s_interopTag, Group = "interop-group" };
        var statuses = new List<CacheWriteStatus>
        {
            (await cache.SetAsync("plain", "plain-" + Framework())).Status,
            (await cache.SetAsync("compressed", new string('c', 20_000) + Framework())).Status,
            (await cache.SetAsync("object", new InteropRecord(42, "answer", s_scores, new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc)))).Status,
            (await cache.SetAsync("tagged", "tagged-" + Framework(), tagged)).Status,
            (await cache.SetAsync("bytes", new byte[] { 0, 1, 2, 255 })).Status,
        };
        var negative = await cache.GetOrCreateAsync<string>(
            "negative",
            (_, _) => new ValueTask<CacheFactoryResult<string>>(CacheFactoryResult<string>.NotFound()),
            new CacheEntryOptions { NotFoundExpiration = TimeSpan.FromMinutes(5) });
        Result(("written", statuses.Count(s => s == CacheWriteStatus.Written)), ("negative", negative.Status), ("framework", Framework()));
    }

    /// <summary>X-04: reads what the other framework wrote.</summary>
    private static async Task InteropReadAsync(string connection, string applicationId)
    {
        await using var runtime = CreateRuntime(connection, applicationId, options => options.CompressionThresholdBytes = 1_024);
        var cache = runtime.DefaultCache;
        var plain = await cache.GetAsync<string>("plain");
        var compressed = await cache.GetAsync<string>("compressed");
        var record = await cache.GetAsync<InteropRecord>("object");
        var tagged = await cache.GetAsync<string>("tagged");
        var bytes = await cache.GetAsync<byte[]>("bytes");
        var negative = await cache.GetAsync<string>("negative");
        var members = await cache.GetGroupMembersAsync("interop-group");
        Result(
            ("plain", plain.Value ?? "-"),
            ("compressedLength", compressed.Value?.Length ?? -1),
            ("object", record.HasValue ? record.Value!.Id + "/" + record.Value.Name + "/" + record.Value.Scores.Sum().ToString(CultureInfo.InvariantCulture) + "/" + record.Value.At.ToString("O", CultureInfo.InvariantCulture) : "-"),
            ("tagged", tagged.Value ?? "-"),
            ("bytes", bytes.HasValue ? string.Join(".", bytes.Value!) : "-"),
            ("negative", negative.Status),
            ("groupMembers", members.Count),
            ("framework", Framework()));
    }

    private static async Task InteropInvalidateAsync(string connection, string applicationId)
    {
        await using var runtime = CreateRuntime(connection, applicationId);
        await runtime.DefaultCache.InvalidateTagAsync("interop");
        Result(("invalidated", "interop"), ("framework", Framework()));
    }

    private static string Framework() =>
#if NETFRAMEWORK
        "net481";
#else
        "net10.0";
#endif

    public sealed class InteropRecord
    {
        public InteropRecord(int id, string name, double[] scores, DateTime at)
        {
            Id = id;
            Name = name;
            Scores = scores;
            At = at;
        }

        public int Id { get; }

        public string Name { get; }

        public double[] Scores { get; }

        public DateTime At { get; }
    }
}
