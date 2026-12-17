using System.Net;
using System.Net.Sockets;

namespace Ishanova.Redis.RedisCache.Samples.Resilience;

/// <summary>
/// A tiny TCP forwarder between the sample and Redis, standing in for a network cable the sample can unplug:
/// <see cref="Disconnect"/> drops every connection and refuses new ones, <see cref="Reconnect"/> forwards again.
/// Only for the demo; it is not part of the library.
/// </summary>
internal sealed class NetworkSwitch : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly string _redisHost;
    private readonly int _redisPort;
    private readonly List<TcpClient> _open = new();
    private readonly CancellationTokenSource _stop = new();
    private volatile bool _connected = true;

    public NetworkSwitch(string redisHost, int redisPort)
    {
        _redisHost = redisHost;
        _redisPort = redisPort;
        _listener.Start();
        _ = AcceptAsync();
    }

    /// <summary>The local port the cache connects to instead of Redis.</summary>
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public void Disconnect()
    {
        _connected = false;
        lock (_open)
        {
            foreach (var client in _open)
            {
                client.Dispose();
            }

            _open.Clear();
        }
    }

    public void Reconnect() => _connected = true;

    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        Disconnect();
        _stop.Dispose();
        return default;
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            if (!_connected)
            {
                client.Dispose();
                continue;
            }

            _ = ForwardAsync(client);
        }
    }

    private async Task ForwardAsync(TcpClient client)
    {
        var server = new TcpClient();
        lock (_open)
        {
            _open.Add(client);
            _open.Add(server);
        }

        try
        {
            await server.ConnectAsync(_redisHost, _redisPort, _stop.Token);
            await Task.WhenAny(
                client.GetStream().CopyToAsync(server.GetStream(), _stop.Token),
                server.GetStream().CopyToAsync(client.GetStream(), _stop.Token));
        }
        catch (Exception exception) when (exception is System.IO.IOException or SocketException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
            // The connection was cut (Disconnect) or closed by either side.
        }
        finally
        {
            client.Dispose();
            server.Dispose();
        }
    }
}
