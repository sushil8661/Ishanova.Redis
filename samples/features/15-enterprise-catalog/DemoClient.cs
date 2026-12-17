using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace Ishanova.Redis.RedisCache.Samples.EnterpriseCatalog;

/// <summary>Starts three API processes, sends the requests a shop front end would send, and checks the answers.</summary>
public static class DemoClient
{
    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web);

    public static async Task<int> RunAsync(string redis, int basePort)
    {
        Demo.Title("15 Combined enterprise application caching (product catalog, 3 API processes)");
        var databasePath = Path.Combine(Path.GetTempPath(), $"ishanova-catalog-{Demo.RunId}.json");
        CatalogDatabase.Create(databasePath);
        var applicationId = "sample-catalog-" + Demo.RunId;
        var ports = new[] { basePort, basePort + 1, basePort + 2 };
        var processes = ports.Select(port => StartApi(port, redis, applicationId, databasePath)).ToList();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        try
        {
            var api = ports.Select(port => $"http://127.0.0.1:{port}").ToArray();
            foreach (var url in api)
            {
                await WaitForHealthAsync(http, url);
            }

            Demo.Info($"api-{ports[0]}, api-{ports[1]} and api-{ports[2]} are running; database {Path.GetFileName(databasePath)}");
            await RunScenariosAsync(http, api);
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Kill(entireProcessTree: true);
                process.Dispose();
            }

            File.Delete(databasePath);
        }

        return Demo.Finish();
    }

    private static async Task RunScenariosAsync(HttpClient http, string[] api)
    {
        async Task<ProductResponse> GetAsync(int server, string path) =>
            (await http.GetFromJsonAsync<ProductResponse>(api[server] + path, s_json))!;
        async Task<int> QueriesAsync()
        {
            var total = 0;
            foreach (var url in api)
            {
                total += (await http.GetFromJsonAsync<JsonElement>(url + "/stats")).GetProperty("databaseQueries").GetInt32();
            }

            return total;
        }

        Demo.Step("L1/L2: memory, then Redis, then the database");
        var first = await GetAsync(0, "/products/1");
        var second = await GetAsync(0, "/products/1");
        var other = await GetAsync(1, "/products/1");
        Demo.Info($"api-1: {first.Source}, then {second.Source}; api-2: {other.Source}");
        Demo.Check(first.Source == "Factory" && second.Source == "LocalCache" && other.Source == "RedisCache", "loaded once; the same process then serves from L1, another process from Redis");

        Demo.Step("Cache-aside");
        var aside1 = await GetAsync(2, "/products/2/cache-aside");
        var aside2 = await GetAsync(2, "/products/2/cache-aside");
        Demo.Check(aside1.Source == "Database" && aside2.Source != "Database", $"the application loads and stores the row itself ({aside1.Source}, then {aside2.Source})");

        Demo.Step("Stampede: 60 concurrent requests for one product on three processes");
        var before = await QueriesAsync();
        var burst = await Task.WhenAll(Enumerable.Range(0, 60).Select(i => GetAsync(i % 3, "/products/77")));
        var queries = await QueriesAsync() - before;
        Demo.Check(burst.All(r => r.Product?.Id == 77) && queries == 1, $"{queries} database query for 60 requests on 3 processes");

        Demo.Step("Tenants: the same key, separate data");
        var contoso = await GetAsync(0, "/products/5?tenant=contoso");
        var fabrikam = await GetAsync(0, "/products/5?tenant=fabrikam");
        Demo.Info($"product 5: contoso pays {contoso.Product?.Price}, fabrikam pays {fabrikam.Product?.Price}");
        Demo.Check(fabrikam.Product?.Price == decimal.Round(contoso.Product!.Price * 0.80m, 2), "each tenant gets its own price list from its own cache entries");

        Demo.Step("Version-aware price update and cross-instance notifications");
        var update = await (await http.PutAsync(api[1] + "/products/1/price/99", null)).Content.ReadFromJsonAsync<Dictionary<string, string>>();
        Demo.Info($"PUT on api-2: {string.Join(", ", update!.Select(u => $"{u.Key} {u.Value}"))}");
        await Task.Delay(300);
        var seen1 = await GetAsync(0, "/products/1?tenant=contoso");
        var seen3 = await GetAsync(2, "/products/1?tenant=fabrikam");
        Demo.Check(seen1.Product?.Price == 99m && seen3.Product?.Price == 79.20m, "api-1 and api-3 serve the new prices at once (their L1 copies were evicted)");
        var stale = await (await http.PostAsync(api[2] + "/products/1/change-message?tenant=contoso&price=5&version=1", null)).Content.ReadFromJsonAsync<JsonElement>();
        Demo.Info($"a delayed change message with version 1 -> {stale.GetProperty("status").GetString()}");
        Demo.Check((await GetAsync(0, "/products/1?tenant=contoso")).Product?.Price == 99m, "the older version is refused; the cache keeps version 2");
        var notes = await http.GetFromJsonAsync<string[]>(api[0] + "/notifications");
        Demo.Info($"api-1 notifications: {string.Join(" | ", notes!.Take(3))}");
        Demo.Check(notes!.Any(n => n.StartsWith("Updated contoso/product:1", StringComparison.Ordinal)), "api-1 was told that api-2 updated product 1 (best effort)");

        Demo.Step("Group and tag invalidation");
        foreach (var id in new[] { 4, 8, 12 })
        {
            await GetAsync(0, $"/products/{id}");
        }

        var shoes = await http.GetFromJsonAsync<string[]>(api[0] + "/categories/shoes/cached");
        Demo.Info($"cached shoes: {string.Join(", ", shoes!)}");
        Demo.Check(shoes!.Length == 3, "the category group lists its cached products");
        await http.PostAsync(api[1] + "/categories/shoes/invalidate", null);
        await Task.Delay(1200); // within BoundedStaleness (1 s), every process sees the new group version
        Demo.Check((await GetAsync(0, "/products/4")).Source == "Factory" && (await GetAsync(0, "/products/5")).Source != "Factory", "invalidating 'shoes' on api-2 reloads shoes on api-1; other categories stay cached");
        await http.PostAsync(api[2] + "/brands/Contoso/invalidate", null);
        await Task.Delay(1200);
        Demo.Check((await GetAsync(0, "/products/2")).Source == "Factory" && (await GetAsync(0, "/products/5")).Source != "Factory", "invalidating the Contoso brand tag reloads Contoso products only");

        Demo.Step("Negative caching");
        var missing1 = await http.GetAsync(api[0] + "/products/9999");
        var missing2 = await http.GetAsync(api[1] + "/products/9999");
        Demo.Info($"product 9999 on api-1: {(int)missing1.StatusCode} {await missing1.Content.ReadAsStringAsync()}; on api-2: {(int)missing2.StatusCode} {await missing2.Content.ReadAsStringAsync()}");
        var negative2 = (await missing2.Content.ReadFromJsonAsync<ProductResponse>(s_json))!;
        Demo.Check(missing1.StatusCode == HttpStatusCode.NotFound && missing2.StatusCode == HttpStatusCode.NotFound && negative2.Source == "RedisCache", "an unknown product is a 404; the 'not found' answer is cached, so api-2 does not query the database again");

        Demo.Step("Semantic cache for similar searches");
        var ask1 = await http.GetFromJsonAsync<JsonElement>(api[0] + "/ask?q=" + Uri.EscapeDataString("show me red shoes"));
        var ask2 = await http.GetFromJsonAsync<JsonElement>(api[2] + "/ask?q=" + Uri.EscapeDataString("red shoes, show me"));
        Demo.Info($"'show me red shoes' -> {ask1.GetProperty("source")} {ask1.GetProperty("productIds")}; 'red shoes, show me' on api-3 -> {ask2.GetProperty("matchKind")} (similarity {ask2.GetProperty("similarity")})");
        Demo.Check(ask2.GetProperty("matchKind").GetString() == "Semantic" && ask2.GetProperty("source").GetString() != "Factory", "a similar question on another process reuses the earlier answer, without running the search");
        var ask3 = await http.GetFromJsonAsync<JsonElement>(api[1] + "/ask?q=" + Uri.EscapeDataString("blue laptops"));
        Demo.Check(ask3.GetProperty("source").GetString() == "Factory", "a different question runs the search");

        Demo.Step("Stale-while-revalidate and database failure");
        await GetAsync(2, "/products/30");
        await Task.Delay(3200); // older than FreshFor (3 s)
        await http.PostAsync(api[0] + "/admin/database/down", null);
        var watch = Stopwatch.StartNew();
        var degraded = await GetAsync(2, "/products/30");
        Demo.Info($"database down, cached product: {degraded.Status} in {watch.ElapsedMilliseconds} ms");
        Demo.Check(degraded.Product?.Id == 30, "a cached product is still served while the database is down");
        var uncached = await http.GetAsync(api[2] + "/products/150");
        Demo.Check(uncached.StatusCode == HttpStatusCode.ServiceUnavailable, "a product that was never cached reports the outage (503), it is not invented");
        await http.PostAsync(api[0] + "/admin/database/up", null);
        Demo.Check((await GetAsync(2, "/products/150")).Product?.Id == 150, "after the database recovers, everything loads again");

        Demo.Step("Database queries per process");
        foreach (var url in api)
        {
            Demo.Info((await http.GetFromJsonAsync<JsonElement>(url + "/stats")).ToString());
        }
    }

    private static Process StartApi(int port, string redis, string applicationId, string databasePath)
    {
        var self = Environment.ProcessPath!;
        var info = new ProcessStartInfo { FileName = self, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        if (Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            info.ArgumentList.Add(typeof(DemoClient).Assembly.Location);
        }

        foreach (var argument in new[] { "serve", $"--port={port}", $"--app={applicationId}", $"--db={databasePath}", redis })
        {
            info.ArgumentList.Add(argument);
        }

        var process = Process.Start(info)!;
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) Console.WriteLine($"   [api-{port}] {e.Data}"); }; // warnings and errors only
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Console.Error.WriteLine($"   [api-{port}] {e.Data}"); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static async Task WaitForHealthAsync(HttpClient http, string url)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(60))
        {
            try
            {
                if ((await http.GetAsync(url + "/health")).IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
                // not listening yet
            }

            await Task.Delay(250);
        }

        throw new TimeoutException(url + " did not become healthy.");
    }
}
