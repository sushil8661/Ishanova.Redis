using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using HdrHistogram;
using Ishanova.Redis.RedisCache.LoadTests;
using StackExchange.Redis;

// End-to-end load test (ARCHITECTURE.md §15). Open-loop: operations start on a fixed schedule from a dedicated thread,
// and latency is measured from each operation's intended start, so a slow server cannot hide its own delay
// (no coordinated omission). The target server is flushed between runs, so use a dedicated benchmark server only.
//
// Usage: LoadTests --scenario B0|B1|B1-GetOrCreate|B2|B3|B4 --records N --payload BYTES --distribution uniform|zipf
//                  [--zipf-s 0.99] [--read-percent 95] [--rate OPS] [--seconds S] [--warmup S] [--redis CONN] [--out DIR]

var settings = Settings.Parse(args);
if (settings.Redis is null)
{
    Console.WriteLine("Pending infrastructure: Benchmark (ISHANOVA_BENCH_REDIS). No results written.");
    return 0;
}

var admin = await ConnectionMultiplexer.ConnectAsync(settings.Redis + ",allowAdmin=true");
var server = admin.GetServer(admin.GetEndPoints()[0]);
await server.FlushDatabaseAsync();
await server.ExecuteAsync("CONFIG", "RESETSTAT");
var baselineMemory = await InfoLongAsync(server, "memory", "used_memory");

var multiplexer = await ConnectionMultiplexer.ConnectAsync(settings.Redis);
IWorkload workload = settings.Scenario == "B0"
    ? new RawWorkload(multiplexer)
    : new LibraryWorkload(settings.Redis, settings.Scenario, multiplexer);
var description = new string('d', Math.Max(0, settings.PayloadBytes - 40));
Product ProductFor(int key) => new(key, "product-" + key, description);

Console.WriteLine($"Populating {settings.Records:N0} records ({settings.Scenario}, {settings.PayloadBytes} B)...");
var populate = Stopwatch.StartNew();
await workload.PopulateAsync(settings.Records, ProductFor);
populate.Stop();
var populatedMemory = await InfoLongAsync(server, "memory", "used_memory");
var keyCount = await server.DatabaseSizeAsync();

var keys = settings.Distribution == "zipf" ? KeyChooser.Zipf(settings.Records, settings.ZipfS) : KeyChooser.Uniform(settings.Records);
Console.WriteLine($"Warm-up {settings.WarmupSeconds} s at {settings.Rate:N0} ops/s...");
await RunAsync(workload, settings, keys, settings.WarmupSeconds, histogram: null, ProductFor);

var commandsBefore = await TotalCommandsAsync(server);
var cpuBefore = await RedisCpuSecondsAsync(server);
var gcBefore = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
var histogram = new LongConcurrentHistogram(1, 60_000_000, 3);
Console.WriteLine($"Measuring {settings.Seconds} s...");
var sampling = new CancellationTokenSource();
var maxPending = 0L;
var maxThreads = 0;
var sampler = Task.Run(async () =>
{
    while (!sampling.IsCancellationRequested)
    {
        maxPending = Math.Max(maxPending, ThreadPool.PendingWorkItemCount);
        maxThreads = Math.Max(maxThreads, ThreadPool.ThreadCount);
        await Task.Delay(50);
    }
});
var run = await RunAsync(workload, settings, keys, settings.Seconds, histogram, ProductFor);
sampling.Cancel();
await sampler;
Console.WriteLine("thread pool during measurement: max pending work items " + maxPending + ", max threads " + maxThreads);
foreach (var entry in LibraryWorkload.Logs.Entries)
{
    Console.WriteLine("library log: " + entry);
}
var commands = await TotalCommandsAsync(server) - commandsBefore;
var cpu = await RedisCpuSecondsAsync(server) - cpuBefore;

var result = new Dictionary<string, object?>
{
    ["scenario"] = settings.Scenario,
    ["records"] = settings.Records,
    ["payloadBytes"] = settings.PayloadBytes,
    ["distribution"] = settings.Distribution == "zipf" ? "zipf(s=" + settings.ZipfS.ToString(CultureInfo.InvariantCulture) + ")" : "uniform",
    ["readPercent"] = settings.ReadPercent,
    ["targetRateOpsPerSecond"] = settings.Rate,
    ["writeNotifications"] = Environment.GetEnvironmentVariable("ISHANOVA_BENCH_WRITE_NOTIFICATIONS") == "1",
    ["measuredSeconds"] = settings.Seconds,
    ["operationsCompleted"] = run.Completed,
    ["operationsFailed"] = run.Failed,
    ["operationsFailedReportedByLibraryResult"] = run.ReportedFailures,
    ["operationsDropped"] = run.Dropped,
    ["achievedRateOpsPerSecond"] = Math.Round(run.Completed / run.Elapsed.TotalSeconds, 1),
    ["latencyMicroseconds"] = new Dictionary<string, long>
    {
        ["p50"] = histogram.GetValueAtPercentile(50),
        ["p95"] = histogram.GetValueAtPercentile(95),
        ["p99"] = histogram.GetValueAtPercentile(99),
        ["p99.9"] = histogram.GetValueAtPercentile(99.9),
        ["max"] = histogram.GetMaxValue(),
    },
    ["redisCommandsPerOperationIncludingInsideLuaScripts"] = Math.Round((double)commands / Math.Max(1, run.Completed), 2),
    ["redisCpuPercentOfOneCore"] = Math.Round(cpu / run.Elapsed.TotalSeconds * 100, 1),
    ["redisKeys"] = keyCount,
    ["redisMemoryBytesPerRecord"] = Math.Round((double)(populatedMemory - baselineMemory) / settings.Records, 1),
    ["populateSeconds"] = Math.Round(populate.Elapsed.TotalSeconds, 1),
    ["clientGcCollections"] = new[] { GC.CollectionCount(0) - gcBefore.Item1, GC.CollectionCount(1) - gcBefore.Item2, GC.CollectionCount(2) - gcBefore.Item3 },
};

var json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
Console.WriteLine(json);
if (settings.OutputDirectory is not null)
{
    Directory.CreateDirectory(settings.OutputDirectory);
    var name = string.Join("_", settings.Scenario, settings.Records, settings.PayloadBytes + "B", settings.Distribution, settings.ReadPercent + "r", settings.Rate + "ops");
    await File.WriteAllTextAsync(Path.Combine(settings.OutputDirectory, name + ".json"), json);
    using var writer = new StringWriter(CultureInfo.InvariantCulture);
    histogram.OutputPercentileDistribution(writer, outputValueUnitScalingRatio: 1.0);
    await File.WriteAllTextAsync(Path.Combine(settings.OutputDirectory, name + ".hgrm"), writer.ToString());
}

foreach (var reason in Program.FailureReasons.OrderByDescending(pair => pair.Value))
{
    Console.WriteLine("reported failure: " + reason.Key + " x" + reason.Value);
}

await workload.DisposeAsync();
await server.FlushDatabaseAsync();
await admin.DisposeAsync();
return 0;

static async Task<RunCounts> RunAsync(IWorkload workload, Settings settings, KeyChooser keys, int seconds, LongConcurrentHistogram? histogram, Func<int, Product> productFor)
{
    const int MaxInFlight = 50_000;
    var completed = 0L;
    var failed = 0L;
    var reported = 0L;
    var dropped = 0L;
    var inFlight = 0L;
    var total = (long)settings.Rate * seconds;
    var ticksPerOperation = (double)Stopwatch.Frequency / settings.Rate;
    var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var issued = 0L;
    var start = Stopwatch.GetTimestamp();

    async Task RunOneAsync(long intendedStart, int key, bool isRead)
    {
        try
        {
            if (isRead)
            {
                await workload.ReadAsync(key);
            }
            else
            {
                await workload.WriteAsync(key, productFor(key));
            }

            histogram?.RecordValue(Math.Max(1, (Stopwatch.GetTimestamp() - intendedStart) * 1_000_000 / Stopwatch.Frequency));
            Interlocked.Increment(ref completed);
        }
        catch (ReportedFailureException exception)
        {
            FailureReasons.AddOrUpdate(exception.Message, 1, (_, count) => count + 1);
            Interlocked.Increment(ref reported);
            Interlocked.Increment(ref failed);
        }
        catch (Exception)
        {
            Interlocked.Increment(ref failed);
        }
        finally
        {
            if (Interlocked.Decrement(ref inFlight) == 0 && Volatile.Read(ref issued) == total)
            {
                done.TrySetResult(true);
            }
        }
    }

    var dispatcher = new Thread(() =>
    {
        var random = new Random(12345);
        for (long i = 0; i < total; i++)
        {
            var intended = start + (long)(i * ticksPerOperation);
            while (Stopwatch.GetTimestamp() < intended)
            {
                Thread.SpinWait(10);
            }

            if (Interlocked.Read(ref inFlight) >= MaxInFlight)
            {
                Interlocked.Increment(ref dropped);
                continue;
            }

            var key = keys.Next(random);
            var isRead = random.Next(100) < settings.ReadPercent;
            Interlocked.Increment(ref inFlight);
            ThreadPool.UnsafeQueueUserWorkItem(_ => _ = RunOneAsync(intended, key, isRead), null);
        }

        Volatile.Write(ref issued, total);
        if (Interlocked.Read(ref inFlight) == 0)
        {
            done.TrySetResult(true);
        }
    })
    {
        IsBackground = true,
        Priority = ThreadPriority.Highest,
        Name = "open-loop dispatcher",
    };
    dispatcher.Start();
    await done.Task;
    return new RunCounts(completed, failed, reported, dropped, Stopwatch.GetElapsedTime(start));
}

static async Task<long> InfoLongAsync(IServer server, string section, string field)
{
    foreach (var pair in (await server.InfoAsync(section)).SelectMany(group => group))
    {
        if (pair.Key == field)
        {
            return long.Parse(pair.Value, CultureInfo.InvariantCulture);
        }
    }

    throw new InvalidOperationException("INFO " + section + " has no " + field);
}

static async Task<long> TotalCommandsAsync(IServer server) => await InfoLongAsync(server, "stats", "total_commands_processed");

static async Task<double> RedisCpuSecondsAsync(IServer server)
{
    double total = 0;
    foreach (var pair in (await server.InfoAsync("cpu")).SelectMany(group => group))
    {
        if (pair.Key is "used_cpu_sys" or "used_cpu_user")
        {
            total += double.Parse(pair.Value, CultureInfo.InvariantCulture);
        }
    }

    return total;
}

internal static partial class Program
{
    /// <summary>Reported failures by reason, printed after the run.</summary>
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> FailureReasons = new(StringComparer.Ordinal);
}

internal readonly record struct RunCounts(long Completed, long Failed, long ReportedFailures, long Dropped, TimeSpan Elapsed);

/// <summary>Chooses keys uniformly or by a Zipf distribution (rank 0 is the hottest key).</summary>
internal sealed class KeyChooser
{
    private readonly double[]? _cumulative;
    private readonly int _records;

    private KeyChooser(int records, double[]? cumulative)
    {
        _records = records;
        _cumulative = cumulative;
    }

    public static KeyChooser Uniform(int records) => new(records, null);

    public static KeyChooser Zipf(int records, double s)
    {
        var cumulative = new double[records];
        double sum = 0;
        for (var rank = 0; rank < records; rank++)
        {
            sum += 1.0 / Math.Pow(rank + 1, s);
            cumulative[rank] = sum;
        }

        for (var rank = 0; rank < records; rank++)
        {
            cumulative[rank] /= sum;
        }

        return new KeyChooser(records, cumulative);
    }

    public int Next(Random random)
    {
        if (_cumulative is null)
        {
            return random.Next(_records);
        }

        var index = Array.BinarySearch(_cumulative, random.NextDouble());
        return Math.Min(index < 0 ? ~index : index, _records - 1);
    }
}

internal sealed record Settings(
    string Scenario,
    int Records,
    int PayloadBytes,
    string Distribution,
    double ZipfS,
    int ReadPercent,
    int Rate,
    int Seconds,
    int WarmupSeconds,
    string? Redis,
    string? OutputDirectory)
{
    public static Settings Parse(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i + 1 < args.Length; i += 2)
        {
            values[args[i].TrimStart('-')] = args[i + 1];
        }

        string Get(string name, string fallback) => values.TryGetValue(name, out var value) ? value : fallback;
        int GetInt(string name, int fallback) => int.Parse(Get(name, fallback.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);
        return new Settings(
            Get("scenario", "B1"),
            GetInt("records", 100_000),
            GetInt("payload", 256),
            Get("distribution", "zipf"),
            double.Parse(Get("zipf-s", "0.99"), CultureInfo.InvariantCulture),
            GetInt("read-percent", 95),
            GetInt("rate", 5000),
            GetInt("seconds", 30),
            GetInt("warmup", 5),
            values.TryGetValue("redis", out var redis) ? redis : Environment.GetEnvironmentVariable("ISHANOVA_BENCH_REDIS"),
            values.TryGetValue("out", out var output) ? output : null);
    }
}
