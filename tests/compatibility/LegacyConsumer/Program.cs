using Ishanova.Redis.RedisCache;

using var runtime = IshanovaRedisCache.Create(builder => builder.AddCache(options =>
{
    options.ConnectionString = "127.0.0.1:6379";
    options.ApplicationId = "legacy-consumer";
}));
var result = await runtime.DefaultCache.GetOrCreateAsync("k", _ => new System.Threading.Tasks.ValueTask<string>("v"));
System.Console.WriteLine(result.Value);
