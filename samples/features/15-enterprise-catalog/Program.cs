// 15 Combined enterprise application caching: a product catalog API, three processes, one Redis, one database.
//   dotnet run -- demo [redis-connection]           starts three API processes and checks every behaviour over HTTP
//   dotnet run -- serve --port=5101 --app=<id> --db=<file> [redis-connection]   one API process (used by demo mode)
using Ishanova.Redis.RedisCache.Samples;
using Ishanova.Redis.RedisCache.Samples.EnterpriseCatalog;

var mode = args.FirstOrDefault() ?? "demo";
var redis = Demo.Connection(args.Skip(1).ToArray());
string? Option(string name) => args.FirstOrDefault(a => a.StartsWith("--" + name + "=", StringComparison.Ordinal))?.Substring(name.Length + 3);

return mode switch
{
    "serve" => await CatalogApi.RunAsync(int.Parse(Option("port") ?? "5101", System.Globalization.CultureInfo.InvariantCulture), redis, Option("app")!, Option("db")!),
    "demo" => await DemoClient.RunAsync(redis, int.Parse(Option("base-port") ?? "5101", System.Globalization.CultureInfo.InvariantCulture)),
    _ => throw new ArgumentException("Usage: demo [redis] | serve --port=N --app=ID --db=FILE [redis]"),
};
