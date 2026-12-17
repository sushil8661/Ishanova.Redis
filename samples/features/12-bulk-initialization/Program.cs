// 12 Bulk initialization and cache warming. Usage: dotnet run -- [redis-connection] [--records=200000]
using System.IO;
using System.Text.Json;
using Ishanova.Redis.RedisCache.Samples;

Demo.Title("12 Bulk initialization and cache warming");
var records = int.Parse(args.FirstOrDefault(a => a.StartsWith("--records=", StringComparison.Ordinal))?.Substring(10) ?? "10000", System.Globalization.CultureInfo.InvariantCulture);
var applicationId = "sample-bulk-" + Demo.RunId;
await using var serverA = CreateInstance();
await using var serverB = CreateInstance();
var cache = serverA.DefaultCache;
using var events = cache.Events.Subscribe(CacheEventTypes.Initializing | CacheEventTypes.Initialized | CacheEventTypes.InitializationFailed,
    e => Console.WriteLine($"   [event] {e.Type} '{e.Initialization?.Name}' {e.Status} ({e.Initialization?.RecordsWritten:N0} written)"));

Demo.Step($"Initial load of {records:N0} products, streamed in batches");
var memoryBefore = GC.GetTotalMemory(forceFullCollection: true);
var progress = new QuarterProgress(records);
var catalog = await cache.InitializeAsync(
    CacheInitializationSource.FromItems(GenerateProducts(records), p => "product:" + p.Id, p => new CacheEntryOptions { Group = "category:" + p.Category }),
    new CacheInitializationOptions { Name = "catalog" },
    progress);
var memoryAfter = GC.GetTotalMemory(forceFullCollection: true);
var rate = catalog.Progress.RecordsWritten / Math.Max(0.001, catalog.Progress.Elapsed.TotalSeconds);
Demo.Info($"{catalog.Status}: {catalog.Progress.RecordsWritten:N0} written in {catalog.Progress.Elapsed.TotalSeconds:F1} s ({rate:N0} records/s); managed memory {(memoryAfter - memoryBefore) / 1024.0 / 1024.0:+0.0;-0.0} MB");
Demo.Check(catalog.Status == CacheInitializationStatus.Completed && catalog.Progress.RecordsWritten == records, "every record was written");
var sample = await cache.GetManyAsync<Product>(new[] { "product:1", "product:" + (records / 2), "product:" + records });
Demo.Check(sample.Values.All(r => r.HasValue), "records from the start, middle and end are readable");
var shoes = await cache.GetGroupMembersAsync("category:shoes", maxKeys: 5);
Demo.Info($"group category:shoes, first 5 of {records / 4:N0}: {string.Join(", ", shoes.Keys)} (complete: {shoes.IsComplete})");
Demo.Check(shoes.Count == 5, "records keep their business group (not one group per batch, not one giant group)");

Demo.Step("Two instances start at the same time: one loads, the other skips");
var readA = new Counter();
var readB = new Counter();
var both = await Task.WhenAll(
    serverA.DefaultCache.InitializeAsync(CacheInitializationSource.FromItems(GenerateProducts(5_000, readA), p => "price:" + p.Id), new CacheInitializationOptions { Name = "prices" }).AsTask(),
    serverB.DefaultCache.InitializeAsync(CacheInitializationSource.FromItems(GenerateProducts(5_000, readB), p => "price:" + p.Id), new CacheInitializationOptions { Name = "prices" }).AsTask());
Demo.Info($"instance A: {both[0].Status} (read {readA.Value:N0}), instance B: {both[1].Status} (read {readB.Value:N0})");
Demo.Check(both.Count(r => r.Status == CacheInitializationStatus.Completed) == 1 && both.Count(r => r.Status == CacheInitializationStatus.Skipped) == 1, "a distributed lease lets exactly one instance load");
Demo.Check(readA.Value + readB.Value == 5_000, "the source was read once in total");
var again = await cache.InitializeAsync(CacheInitializationSource.FromItems(GenerateProducts(10), p => "price:" + p.Id), new CacheInitializationOptions { Name = "prices" });
var forced = await cache.InitializeAsync(CacheInitializationSource.FromItems(GenerateProducts(10), p => "price:" + p.Id), new CacheInitializationOptions { Name = "prices", Force = true });
Demo.Check(again.Status == CacheInitializationStatus.Skipped && forced.Status == CacheInitializationStatus.Completed, "a completed load is skipped later, unless Force = true");

Demo.Step("Duplicate keys in the source");
var duplicates = await cache.InitializeAsync(CacheInitializationSource.FromRecords(new[]
{
    new CacheInitializationRecord<string>("sku:1", "first"),
    new CacheInitializationRecord<string>("sku:2", "second"),
    new CacheInitializationRecord<string>("sku:1", "duplicate of sku:1"),
}), new CacheInitializationOptions { Name = "skus", DetectDuplicateKeys = true, DuplicateKeys = CacheDuplicateKeyHandling.Skip });
Demo.Info($"{duplicates.Status}: {duplicates.Progress.RecordsWritten} written, {duplicates.Progress.DuplicateKeys} duplicate skipped; sku:1 = '{(await cache.GetAsync<string>("sku:1")).Value}'");
Demo.Check(duplicates.Progress.DuplicateKeys == 1 && (await cache.GetAsync<string>("sku:1")).Value == "first", "DuplicateKeys = Skip keeps the first value (Overwrite and Fail are the alternatives)");

Demo.Step("Other sources: JSON, files, dictionaries, pages and callbacks");
var small = GenerateProducts(100).ToList();
var jsonArray = JsonSerializer.SerializeToUtf8Bytes(small);
var jsonFile = Path.Combine(Path.GetTempPath(), $"ishanova-sample-{Demo.RunId}.json");
await File.WriteAllBytesAsync(jsonFile, jsonArray);
var jsonObject = JsonSerializer.SerializeToUtf8Bytes(small.ToDictionary(p => "obj:" + p.Id, p => p));
var sources = new (string Name, CacheInitializationSource<Product> Source)[]
{
    ("json-stream", CacheInitializationSource.FromJson<Product>(new MemoryStream(jsonArray), p => "json:" + p.Id)),
    ("json-file", CacheInitializationSource.FromJsonFile<Product>(jsonFile, p => "file:" + p.Id)),
    ("json-object", CacheInitializationSource.FromJsonObject<Product>(new MemoryStream(jsonObject))),
    ("dictionary", CacheInitializationSource.FromDictionary(small.Select(p => new KeyValuePair<string, Product>("dict:" + p.Id, p)))),
    ("pages", CacheInitializationSource.FromPages<Product>((page, token) => new ValueTask<IReadOnlyCollection<Product>>(small.Skip(page * 30).Take(30).ToList()), p => "page:" + p.Id)),
    ("loader", CacheInitializationSource.FromLoader<Product>(token => LoadRecordsAsync(small))),
};
foreach (var (name, source) in sources)
{
    var result = await cache.InitializeAsync(source, new CacheInitializationOptions { Name = name });
    Demo.Check(result.Status == CacheInitializationStatus.Completed && result.Progress.RecordsWritten == 100, $"{name,-12} {result.Status}, {result.Progress.RecordsWritten} records");
}

File.Delete(jsonFile);

Demo.Step("Keeping hot data warm");
var refreshes = 0;
using (cache.ScheduleRefresh("bestsellers", token =>
{
    Interlocked.Increment(ref refreshes);
    return new ValueTask<int[]>(new[] { 7, 3, 42 });
}, TimeSpan.FromSeconds(1)))
{
    await Task.Delay(2600);
}

Demo.Info($"ScheduleRefresh: {refreshes} loads in 2.6 s at a 1 s interval; value {string.Join(",", (await cache.GetAsync<int[]>("bestsellers")).Value ?? Array.Empty<int>())}");
Demo.Check(refreshes >= 3, "ScheduleRefresh loads at once and then at every interval, until disposed");
var manual = await cache.RefreshAsync("product:1", (context, token) => new ValueTask<CacheFactoryResult<Product>>(CacheFactoryResult<Product>.Found(small[0] with { Price = 1m })));
Demo.Check(manual.Source == CacheValueSource.Factory && (await cache.GetAsync<Product>("product:1")).Value?.Price == 1m, "RefreshAsync reloads one key on demand (e.g. after a data import)");

return Demo.Finish();

static IEnumerable<Product> GenerateProducts(int count, Counter? read = null)
{
    string[] categories = { "shoes", "shirts", "laptops", "phones" };
    for (var id = 1; id <= count; id++)
    {
        read?.Increment();
        yield return new Product(id, "Product " + id, categories[id % 4], "Contoso", 10m + (id % 90), 1);
    }
}

static async IAsyncEnumerable<CacheInitializationRecord<Product>> LoadRecordsAsync(IEnumerable<Product> products)
{
    foreach (var product in products)
    {
        await Task.Yield();
        yield return new CacheInitializationRecord<Product>("loader:" + product.Id, product, new CacheEntryOptions { Expiration = TimeSpan.FromHours(1) });
    }
}

RedisCacheRuntime CreateInstance() => IshanovaRedisCache.Create(builder => builder.AddCache(options =>
{
    options.ConnectionString = Demo.Connection(args);
    options.ApplicationId = applicationId;
    options.DefaultEntryOptions = new CacheEntryOptions { Expiration = TimeSpan.FromMinutes(30) };
    options.Bulk.MaxBatchSize = 1_000;   // records per pipelined batch
    options.Bulk.MaxConcurrency = 4;     // batches in flight at once
}));

internal sealed class Counter
{
    private int _value;

    public int Value => Volatile.Read(ref _value);

    public void Increment() => Interlocked.Increment(ref _value);
}

/// <summary>Prints progress at 25 %, 50 %, 75 % and 100 %. Called synchronously by the cache.</summary>
internal sealed class QuarterProgress(int total) : IProgress<CacheInitializationProgress>
{
    private int _printed;

    public void Report(CacheInitializationProgress value)
    {
        var quarter = (int)(value.RecordsWritten * 4L / Math.Max(1, total));
        if (quarter > _printed && quarter <= 4)
        {
            _printed = quarter;
            Console.WriteLine($"   progress: {value.RecordsWritten:N0} of {total:N0} written ({quarter * 25} %), {value.Elapsed.TotalSeconds:F1} s");
        }
    }
}
