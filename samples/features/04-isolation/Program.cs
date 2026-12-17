// 04 Isolation: the same key in different applications, namespaces, shared scopes and tenants, without mixing data.
// Usage: dotnet run -- [redis-connection]
using Ishanova.Redis.RedisCache.Samples;
using StackExchange.Redis;

Demo.Title("04 Application, namespace and tenant isolation");
var run = Demo.RunId;
const string Key = "config:theme";

// Named caches in one runtime. Each resolves to its own key scope:
//   Isolated: ApplicationId + Namespace     Shared: SharedScopeName + Namespace (ApplicationId must be unset)
await using var runtime = IshanovaRedisCache.Create(builder =>
{
    builder.AddCache("orders", options => Isolated(options, "orders-" + run, "v1"));
    builder.AddCache("orders-v2", options => Isolated(options, "orders-" + run, "v2"));
    builder.AddCache("billing", options => Isolated(options, "billing-" + run, "v1"));
    builder.AddCache("catalog-web", options => Shared(options, "catalog-" + run, "v1"));
    builder.AddCache("catalog-mobile", options => Shared(options, "catalog-" + run, "v1"));
    builder.AddCache("catalog-next", options => Shared(options, "catalog-" + run, "v2"));
    builder.AddCache("private", options =>
    {
        Isolated(options, "private-" + run, "v1");
        options.HashKeys = true; // keys, tags and tenant IDs are stored as SHA-256 hashes, never as readable text
    });
    builder.AddCache("saas", options =>
    {
        Isolated(options, "saas-" + run, "v1");
        options.RequireTenant = true; // every call must name a tenant (ForTenant); the root view throws
    });
});

Demo.Step("The same key, written by every scope");
string[] names = { "orders", "orders-v2", "billing", "catalog-web", "catalog-next" };
foreach (var name in names)
{
    await runtime.GetCache(name).SetAsync(Key, "theme of " + name);
}

foreach (var name in names)
{
    var cache = runtime.GetCache(name);
    var value = (await cache.GetAsync<string>(Key)).Value;
    Demo.Info($"{name,-15} {cache.Scope.Sharing,-8} scope {cache.Scope.ScopeSegment,-40} -> {value}");
    Demo.Check(value == "theme of " + name, $"{name} reads only its own value");
}

Demo.Step("Intentional sharing: same SharedScopeName and Namespace");
var mobile = await runtime.GetCache("catalog-mobile").GetAsync<string>(Key);
Demo.Check(mobile.Value == "theme of catalog-web", "the mobile app reads what the web shop wrote (same shared scope, Namespace v1)");
Demo.Check((await runtime.GetCache("catalog-next").GetAsync<string>(Key)).Value == "theme of catalog-next", "Namespace v2 of the same shared scope is separate (e.g. a new data format)");

Demo.Step("Tenants inside one application");
var saas = runtime.GetCache("saas");
await saas.ForTenant("contoso").SetAsync(Key, "dark");
await saas.ForTenant("fabrikam").SetAsync(Key, "light");
Demo.Info($"contoso -> {(await saas.ForTenant("contoso").GetAsync<string>(Key)).Value}, fabrikam -> {(await saas.ForTenant("fabrikam").GetAsync<string>(Key)).Value}, scope of contoso view: tenant '{saas.ForTenant("contoso").Scope.TenantId}'");
Demo.Check((await saas.ForTenant("contoso").GetAsync<string>(Key)).Value == "dark" && (await saas.ForTenant("fabrikam").GetAsync<string>(Key)).Value == "light", "each tenant reads only its own value");
Demo.Check(!await saas.ForTenant("northwind").ExistsAsync(Key), "a third tenant sees nothing");
await saas.ForTenant("contoso").InvalidateAllAsync();
Demo.Check(!(await saas.ForTenant("contoso").GetAsync<string>(Key)).HasValue && (await saas.ForTenant("fabrikam").GetAsync<string>(Key)).HasValue, "invalidating one tenant leaves the others untouched");
try
{
    await saas.GetAsync<string>(Key);
    Demo.Check(false, "RequireTenant rejects calls without a tenant");
}
catch (InvalidOperationException)
{
    Demo.Check(true, "RequireTenant rejects calls without a tenant");
}

Demo.Step("Removing a tenant's data physically (offboarding)");
var purge = await runtime.GetMaintenance("saas").PurgeScopeAsync("fabrikam");
Demo.Info($"PurgeScopeAsync(\"fabrikam\"): {purge.KeysDeleted} keys deleted after scanning {purge.KeysScanned}, completed: {purge.Completed}");
Demo.Check(purge.Completed && !await saas.ForTenant("fabrikam").ExistsAsync(Key), "the tenant's keys are deleted from Redis");

await runtime.GetCache("private").ForTenant("contoso").SetAsync("customer:42:email", "ada@example.com");
Demo.Check((await runtime.GetCache("private").ForTenant("contoso").GetAsync<string>("customer:42:email")).Value == "ada@example.com", "with HashKeys the application uses the same readable keys");

Demo.Step("How the scopes look in Redis");
using (var redis = await ConnectionMultiplexer.ConnectAsync(Demo.Connection(args)))
{
    var server = redis.GetServer(redis.GetEndPoints()[0]);
    await foreach (var redisKey in server.KeysAsync(pattern: "*" + run + "*config:theme*"))
    {
        Demo.Info(redisKey.ToString());
    }

    await foreach (var redisKey in server.KeysAsync(pattern: "*private-" + run + "*:e:*"))
    {
        Demo.Info(redisKey.ToString() + "   (HashKeys: no customer id, key or tenant in the name)");
    }
}

Demo.Info("(contoso's key is still listed: InvalidateAllAsync is logical and O(1); the key is never served again and is removed");
Demo.Info(" by its TTL or the background cleanup. PurgeScopeAsync, as used for fabrikam, deletes keys immediately.)");
Demo.Info("");
Demo.Info("Isolation is logical: it prevents accidental mixing by correct code. It is not access control. Any client with");
Demo.Info("access to the Redis server can read every key. To enforce boundaries, give each application its own Redis user");
Demo.Info("restricted to its key prefix (Redis ACL), or its own Redis instance, and use TLS. HashKeys = true keeps keys,");
Demo.Info("tags and tenant IDs out of key names, but values are still readable.");

return Demo.Finish();

void Isolated(RedisCacheOptions options, string applicationId, string @namespace)
{
    options.ConnectionString = Demo.Connection(args);
    options.Sharing = CacheSharing.Isolated; // the default
    options.ApplicationId = applicationId;   // required in Isolated mode
    options.Namespace = @namespace;
}

void Shared(RedisCacheOptions options, string scopeName, string @namespace)
{
    options.ConnectionString = Demo.Connection(args);
    options.Sharing = CacheSharing.Shared;
    // No ApplicationId: a shared scope is identified only by SharedScopeName and Namespace, so every participant
    // (web shop, mobile back end, ...) uses the same keys.
    options.SharedScopeName = scopeName;
    options.Namespace = @namespace;
}
