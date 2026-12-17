// Two assembly stations exchanging job data through Ishanova.Redis, with distributed write notifications.
//
//   demo [redis]       both stations in one process (separate connections), scripted run with a summary; exit code 0 = all processed
//   station3 [redis]   station 3 only: waits for results until Ctrl+C
//   station2 [redis]   station 2 only: tightens and publishes four concurrent jobs
//
// Run station3 and station2 in two terminals to see the notifications cross processes.
using System.Globalization;
using Ishanova.Redis.RedisCache.Samples.Manufacturing;

var mode = args.Length > 0 ? args[0] : "demo";
var redis = args.Length > 1 ? args[1] : "localhost:6379,abortConnect=false";
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};

switch (mode)
{
    case "demo":
        return await RunDemoAsync(redis);
    case "station2":
    {
        await using var runtime = Line.Create(redis);
        await runtime.GetMaintenance(string.Empty).CheckHealthAsync(stop.Token);
        var run = DateTime.UtcNow.ToString("HHmmss", CultureInfo.InvariantCulture);
        await new Station2(runtime.DefaultCache).PublishAsync(Enumerable.Range(1, 4).Select(i => run + "-" + i), attempt: 1, stop.Token);
        return 0;
    }

    case "station3":
    {
        await using var runtime = Line.Create(redis);
        await using var station = new Station3(runtime.DefaultCache, "station-3");
        await runtime.GetMaintenance(string.Empty).CheckHealthAsync(stop.Token);
        await station.CatchUpAsync("startup", stop.Token);
        Console.WriteLine("station 3: waiting for results (Ctrl+C to stop)");
        while (!stop.IsCancellationRequested)
        {
            // Periodic catch-up covers notifications that were lost; the notifications make the normal case immediate.
            await Task.Delay(TimeSpan.FromSeconds(30), stop.Token).ContinueWith(_ => { }, TaskScheduler.Default);
            if (!stop.IsCancellationRequested)
            {
                await station.CatchUpAsync("periodic", stop.Token);
            }
        }

        return 0;
    }

    default:
        Console.WriteLine("Usage: demo|station2|station3 [redis-connection-string]");
        return 2;
}

static async Task<int> RunDemoAsync(string redis)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    var token = timeout.Token;
    var run = DateTime.UtcNow.ToString("HHmmss", CultureInfo.InvariantCulture);
    string Job(int number) => "J" + run + "-" + number.ToString(CultureInfo.InvariantCulture);

    // Two runtimes = two instances, exactly as two station processes would be.
    await using var station2Runtime = Line.Create(redis, "m2m-demo-" + run);
    await using var station3Runtime = Line.Create(redis, "m2m-demo-" + run);
    var station2 = new Station2(station2Runtime.DefaultCache);
    await station2Runtime.GetMaintenance(string.Empty).CheckHealthAsync(token);

    Console.WriteLine("1. Station 2 finishes a job while station 3 is not running yet (its notification is lost):");
    await station2.TightenAndPublishAsync(Job(0), attempt: 1, token);

    Console.WriteLine("2. Station 3 starts and catches up from the ready list:");
    await using var station3 = new Station3(station3Runtime.DefaultCache, "station-3");
    await station3Runtime.GetMaintenance(string.Empty).CheckHealthAsync(token);
    await Task.Delay(500, token);                                     // let the pub/sub subscription settle
    await station3.CatchUpAsync("startup", token);

    Console.WriteLine("3. Four jobs run at the same time; station 3 reacts to the write notifications:");
    await station2.PublishAsync(Enumerable.Range(1, 4).Select(Job), attempt: 1, token);
    await WaitAsync(() => station3.Processed.Count >= 5, token);

    Console.WriteLine("4. The controller resends job 2's result (duplicate message):");
    var repeat = await station2.TightenAsync(Job(2), attempt: 1, token);
    await station2.PublishAsync(repeat, token);

    Console.WriteLine("5. Job 3 is reworked: attempt 2 gets its own key and its own notification:");
    await station2.TightenAndPublishAsync(Job(3), attempt: 2, token);
    await WaitAsync(() => station3.Processed.Count >= 6, token);

    Console.WriteLine("6. A periodic catch-up finds nothing new (everything is already processed):");
    var before = station3.Processed.Count;
    await station3.CatchUpAsync("periodic", token);

    var expected = 6;
    Console.WriteLine();
    Console.WriteLine($"Summary: processed {station3.Processed.Count} of {expected} job attempts; notifications received {station3.NotificationCount}; "
        + $"repeats or already-done results ignored {station3.IgnoredCount}; catch-up added {station3.Processed.Count - before}.");
    foreach (var record in station3.Processed.Values.OrderBy(r => r.JobId, StringComparer.Ordinal).ThenBy(r => r.Attempt))
    {
        Console.WriteLine($"  {record.JobId} attempt {record.Attempt}: {(record.Accepted ? "accepted" : "rejected")} ({record.Reason})");
    }

    return station3.Processed.Count == expected ? 0 : 1;
}

static async Task WaitAsync(Func<bool> condition, CancellationToken token)
{
    while (!condition())
    {
        await Task.Delay(50, token);
    }
}
