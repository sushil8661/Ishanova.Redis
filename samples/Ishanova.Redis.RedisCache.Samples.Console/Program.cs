// Host-less sample: the same code runs on .NET 8+ and .NET Framework 4.8.1 (classic ASP.NET, WCF, Windows services,
// desktop and console applications). Usage: Ishanova.Redis.RedisCache.Samples.Console [redis-connection] [--semantic]
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Ishanova.Redis.RedisCache;
using Ishanova.Redis.RedisCache.Samples.ConsoleApp;
using Ishanova.Redis.RedisCache.Semantic;

var connectionString = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal)) ?? "localhost:6379";
var withSemantic = args.Contains("--semantic");

// Step 1: create the runtime once at startup (Main, Application_Start, OnStart) and keep it for the process lifetime.
using var runtime = IshanovaRedisCache.Create(builder =>
{
    var cacheBuilder = builder.AddCache(options =>
    {
        options.ConnectionString = connectionString;
        options.ApplicationId = "console-sample"; // required without a host: it isolates this application's keys
        options.DefaultEntryOptions = new CacheEntryOptions { Expiration = TimeSpan.FromMinutes(5) };
        options.CircuitBreaker.ConsecutiveFailureThreshold = 5;
        options.CircuitBreaker.BreakDuration = TimeSpan.FromSeconds(15);
    });

    if (withSemantic)
    {
        // Semantic caching needs an embedding provider (any Microsoft.Extensions.AI generator) and Redis 8 or Redis Stack.
        builder.UseEmbeddingGenerator(new DemoEmbeddingGenerator());
        cacheBuilder.AddSemanticCache(semantic =>
        {
            semantic.AllowSemanticSearch = true; // permission (1 of 2): the call must also ask for similarity matching
            semantic.Dimensions = DemoEmbeddingGenerator.Dimensions;
            semantic.MaxResults = 5;
            // Responses of the "internal" group are matched by exact prompt only: never embedded, never indexed.
            semantic.GroupPolicies["internal"] = new SemanticSearchPolicy { AllowSemanticSearch = false };
        });
    }
});

IRedisCache cache = runtime.DefaultCache;
var repository = new CustomerRepository();

// Optional: lifecycle events. Handlers run on a background queue per subscription; a failing handler is logged and
// never affects the cache. Dispose the subscription to stop receiving events.
using var events = cache.Events.Subscribe(
    CacheEventTypes.Initialized | CacheEventTypes.Invalidated | CacheEventTypes.CircuitStateChanged,
    e => Console.WriteLine($"  [event] {e.Type} {e.Status ?? e.Tag ?? e.Group}"));

// Step 2: plain key-value caching. Strings and byte arrays are stored raw; other types as JSON.
await cache.SetAsync("greeting", "hello");
var greeting = await cache.GetAsync<string>("greeting");
Console.WriteLine($"Get:            {greeting.Status}, value '{greeting.Value}'");

var write = await cache.SetAsync("customer:7", new Customer { Id = 7, Name = "Ada" }, new CacheEntryOptions { Expiration = TimeSpan.FromMinutes(1) });
Console.WriteLine($"Set object:     {write.Status}");
var customer = await cache.GetAsync<Customer>("customer:7");
Console.WriteLine($"Get object:     {customer.Status}, name '{customer.Value?.Name}'");

// Update changes only an existing value (ConditionNotMet when there is none); the function form is a safe
// read-modify-write that retries when another writer got there first.
var renamed = await cache.UpdateAsync<Customer>("customer:7", c => new Customer { Id = c.Id, Name = c.Name + " Lovelace" });
Console.WriteLine($"Update:         {renamed.Status}, exists: {await cache.ExistsAsync("customer:7")}");

await cache.RemoveAsync("greeting");

// Step 2b: initial load (warm-up). Streams any number of records in batches; runs once per name across all instances
// (a second call, here or in another process, is Skipped); records are grouped by business group, not by batch.
var catalog = Enumerable.Range(1, 2_000).Select(i => new Product(i, i % 2 == 0 ? "books" : "music", "Product " + i));
var load = await cache.InitializeAsync(
    CacheInitializationSource.FromItems(catalog, p => "product:" + p.Id, p => new CacheEntryOptions { Group = p.Category }),
    new CacheInitializationOptions { Name = "catalog" },
    new Progress<CacheInitializationProgress>(p => { /* p.RecordsWritten, p.RecordsRead, p.Status for a progress bar */ }));
Console.WriteLine($"Initial load:   {load.Status}, {load.Progress.RecordsWritten} records in {load.Progress.Elapsed.TotalMilliseconds:F0} ms");

var books = await cache.GetGroupMembersAsync("books", maxKeys: 5);
Console.WriteLine($"Group 'books':  first {books.Count} keys: {string.Join(", ", books.Keys)}{(books.IsComplete ? "" : ", ...")}");

// Step 3: read-through. The factory runs on a miss only; a missing record is cached as "not found".
for (var attempt = 1; attempt <= 2; attempt++)
{
    var found = await cache.GetOrCreateAsync(
        "customer:42",
        async (context, token) =>
        {
            var loaded = await repository.FindAsync(42);
            return loaded is null ? CacheFactoryResult<Customer>.NotFound() : CacheFactoryResult<Customer>.Found(loaded);
        });
    Console.WriteLine($"GetOrCreate #{attempt}: {found.Status} from {found.Source}");
}

// Step 4: one data-source query for all missing keys of a page.
var page = await cache.GetOrCreateManyAsync<Customer>(
    new[] { "customer:1", "customer:2", "customer:3" },
    async (missingKeys, token) => await repository.FindManyAsync(missingKeys));
Console.WriteLine($"Batch:          {string.Join(", ", page.Select(p => p.Key + "=" + (p.Value.Value?.Name ?? p.Value.Status.ToString())))}");

// Step 5: synchronous code paths (real synchronous implementations; no sync-over-async). They never wait for the first
// connection: an application that only uses them should await CheckHealthAsync once at startup (see Step 8).
cache.Set("counter", "1");
Console.WriteLine($"Sync Get:       '{cache.Get<string>("counter").Value}'");
cache.Remove("counter");

// Step 6: a value loaded outside GetOrCreate, stored only if its tags were not invalidated meanwhile.
var snapshot = await cache.CaptureTagVersionsAsync(new[] { "prices" });
var prices = new Dictionary<string, decimal> { ["basic"] = 9.99m, ["pro"] = 29.99m };
var stored = await cache.SetAsync("prices:current", prices, new CacheEntryOptions { Tags = new[] { "prices" }, TagSnapshot = snapshot });
Console.WriteLine($"Snapshot write: {stored.Status}");
await cache.InvalidateTagAsync("prices");
Console.WriteLine($"After invalidation: {(await cache.GetAsync<Dictionary<string, decimal>>("prices:current")).Status}");

// Group invalidation: every entry of the group at once, O(1), without enumerating keys.
await cache.InvalidateGroupAsync("music");
Console.WriteLine($"Group music:  product:1 after invalidation: {(await cache.GetAsync<Product>("product:1")).Status}");

// Step 7: failure handling. Reads never throw by default; check Failure. Removes and invalidations throw.
var read = await cache.GetAsync<Customer>("customer:7");
if (!read.IsCacheAvailable)
{
    Console.WriteLine($"Redis could not be read ({read.Failure}); falling back to the data source.");
}

try
{
    await cache.InvalidateAllAsync(); // this application's scope only; never FLUSHDB
    Console.WriteLine("InvalidateAll:  confirmed by Redis");
}
catch (RedisCacheException exception)
{
    Console.WriteLine($"InvalidateAll could not be confirmed: {exception.Message}");
}

// Step 8: health, for monitoring endpoints and startup checks.
var health = await runtime.GetMaintenance("default").CheckHealthAsync();
Console.WriteLine($"Health:         {health.Status} ({health.Description})");

// Step 9 (optional): semantic caching of LLM responses. Exact matches only unless AllowSemanticMatch is set.
if (withSemantic)
{
    var semanticCache = runtime.GetSemanticCache("default");
    var request = new SemanticCacheRequest("What is the capital of France?", "demo-model");
    var first = await semanticCache.GetOrCreateAsync(request, _ => new ValueTask<string>("Paris"));
    var second = await semanticCache.GetOrCreateAsync(request, _ => new ValueTask<string>("(model not called)"));
    Console.WriteLine($"Semantic:       first from {first.Source}, second from {second.Source} ({second.MatchKind}): {second.Value}");

    // Warm-up: load prepared answers in bulk. The prompt is the key; each batch is embedded in one generator call.
    var crm = new SemanticCacheEntryOptions { Group = "crm" };
    var warmup = await semanticCache.InitializeAsync(new[]
    {
        new SemanticInitializationRecord<string>(new SemanticCacheRequest("customer id", "demo-model"), "CustomerId", crm),
        new SemanticInitializationRecord<string>(new SemanticCacheRequest("customer name", "demo-model"), "CustomerName", crm),
        new SemanticInitializationRecord<string>(new SemanticCacheRequest("customer email", "demo-model"), "CustomerEmailId", crm),
        new SemanticInitializationRecord<string>(new SemanticCacheRequest("customer phone number", "demo-model"), "CustomerPhoneNumber", crm),
        new SemanticInitializationRecord<string>(new SemanticCacheRequest("invoice total", "demo-model"), "InvoiceTotal", crm),
    }, new SemanticInitializationOptions { Name = "crm-fields" });
    Console.WriteLine($"Semantic load:  {warmup.Status}, {warmup.Progress.RecordsWritten} responses");

    // Search (permission 2 of 2: AllowSemanticMatch). Zero, one or several matches, best first; the caller picks.
    var search = await semanticCache.SearchAsync<string>(
        new SemanticCacheRequest("customer", "demo-model"),
        new SemanticSearchOptions { AllowSemanticMatch = true, MinSimilarity = 0.8, MaxResults = 5, Group = "crm" });
    Console.WriteLine($"Semantic search: {search.Mode}, {search.Matches.Count} matches");
    foreach (var match in search.Matches)
    {
        Console.WriteLine($"                {match.Prompt} -> {match.Value} (similarity {match.Similarity:F3}, group {match.Group}, {match.MatchKind})");
    }

    // Without the caller's request, only the exact prompt is looked up (and nothing is embedded).
    var exactOnly = await semanticCache.SearchAsync<string>(new SemanticCacheRequest("customer", "demo-model"), new SemanticSearchOptions { Group = "crm" });
    Console.WriteLine($"Without opt-in: {exactOnly.Mode}, {exactOnly.Matches.Count} matches");
}

Console.WriteLine($"Repository calls: {repository.Calls}");
