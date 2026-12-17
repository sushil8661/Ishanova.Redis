using System.Net.Http;
using System.Text;

namespace Ishanova.Redis.RedisCache.Tests.Infrastructure;

/// <summary>
/// A proxy in front of the standalone server, created through the Toxiproxy HTTP API for one test and deleted afterwards.
/// Each proxy gets its own listen port, so fault-injection tests can run in parallel.
/// </summary>
public sealed class Toxiproxy : IAsyncDisposable
{
    private static int s_nextPort = 16400;

    private readonly HttpClient _http;
    private readonly string _name;

    private Toxiproxy(HttpClient http, string name, int port)
    {
        _http = http;
        _name = name;
        ConnectionString = "127.0.0.1:" + port + ",abortConnect=false,connectTimeout=1000,syncTimeout=500,asyncTimeout=500,connectRetry=1";
    }

    /// <summary>Connects through the proxy, with short timeouts so faults surface quickly.</summary>
    public string ConnectionString { get; }

    public static async Task<Toxiproxy> CreateAsync()
    {
        var api = TestEnvironment.RequireToxiproxy();
        var upstream = TestEnvironment.RequireRedis().Split(',')[0];
        var port = Interlocked.Increment(ref s_nextPort);
        var name = "redis-" + port;
        var http = new HttpClient { BaseAddress = new Uri(api) };
        await http.DeleteAsync("/proxies/" + name);
        await SendAsync(http, HttpMethod.Post, "/proxies", "{\"name\":\"" + name + "\",\"listen\":\"127.0.0.1:" + port + "\",\"upstream\":\"" + upstream + "\",\"enabled\":true}");
        await WaitForWindowsForwardingAsync(port);
        return new Toxiproxy(http, name, port);
    }

    public Task AddLatencyAsync(int milliseconds) =>
        SendAsync(_http, HttpMethod.Post, "/proxies/" + _name + "/toxics", "{\"name\":\"latency\",\"type\":\"latency\",\"stream\":\"downstream\",\"attributes\":{\"latency\":" + milliseconds + "}}");

    public Task AddResetPeerAsync(int afterMilliseconds) =>
        SendAsync(_http, HttpMethod.Post, "/proxies/" + _name + "/toxics", "{\"name\":\"reset\",\"type\":\"reset_peer\",\"stream\":\"upstream\",\"attributes\":{\"timeout\":" + afterMilliseconds + "}}");

    public Task RemoveToxicAsync(string toxic) => SendAsync(_http, HttpMethod.Delete, "/proxies/" + _name + "/toxics/" + toxic, null);

    public Task SetEnabledAsync(bool enabled) =>
        SendAsync(_http, HttpMethod.Post, "/proxies/" + _name, "{\"enabled\":" + (enabled ? "true" : "false") + "}");

    public async ValueTask DisposeAsync()
    {
        await _http.DeleteAsync("/proxies/" + _name);
        _http.Dispose();
    }

    private static async Task SendAsync(HttpClient http, HttpMethod method, string path, string? json)
    {
        using var request = new HttpRequestMessage(method, path);
        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var response = await http.SendAsync(request);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException("Toxiproxy " + method + " " + path + " failed: " + (int)response.StatusCode + " " + await response.Content.ReadAsStringAsync());
        }
    }

    /// <summary>WSL forwards a newly opened port to Windows localhost after a short delay.</summary>
    private static async Task WaitForWindowsForwardingAsync(int port)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            using var client = new System.Net.Sockets.TcpClient();
            try
            {
                await client.ConnectAsync("127.0.0.1", port);
                return;
            }
            catch (System.Net.Sockets.SocketException)
            {
                await Task.Delay(100);
            }
        }

        throw new InvalidOperationException("Proxy port " + port + " never became reachable from Windows.");
    }
}
