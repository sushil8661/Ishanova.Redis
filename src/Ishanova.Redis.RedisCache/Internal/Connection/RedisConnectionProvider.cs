using Ishanova.Redis.RedisCache.Configuration;
using StackExchange.Redis;

namespace Ishanova.Redis.RedisCache.Internal.Connection;

/// <summary>
/// Provides the multiplexer of one named cache. A connection created from a connection string or configuration is
/// owned and disposed here; a connection supplied by <c>ConnectionFactory</c> is never disposed by the library (§4.6).
/// </summary>
internal sealed class RedisConnectionProvider : IDisposable
{
    /// <summary>The StackExchange.Redis default, read once so a later library default change is respected.</summary>
    private static readonly TimeSpan s_defaultHeartbeatInterval = new ConfigurationOptions().HeartbeatInterval;

    private readonly Lazy<Task<IConnectionMultiplexer>> _connection;
    private readonly bool _ownsConnection;
    private int _disposed;
    private int _closed;

    public RedisConnectionProvider(RedisCacheOptions options, IServiceProvider services)
    {
        if (options.ConnectionFactory is not null)
        {
            var supplied = options.ConnectionFactory(services)
                ?? throw new InvalidOperationException("RedisCacheOptions.ConnectionFactory returned null.");
            _connection = new Lazy<Task<IConnectionMultiplexer>>(() => Task.FromResult(supplied));
            Identity = supplied.Configuration;
            return;
        }

        var configuration = BuildConfiguration(options);
        _ownsConnection = true;
        Identity = configuration.ToString(includePassword: false);
        _connection = new Lazy<Task<IConnectionMultiplexer>>(() => ConnectOwnedAsync(() => ConnectAsync(configuration)));
    }

    /// <summary>For tests: an owned connection created by <paramref name="connect"/>.</summary>
    internal RedisConnectionProvider(Func<Task<IConnectionMultiplexer>> connect, string identity)
    {
        _ownsConnection = true;
        Identity = identity;
        _connection = new Lazy<Task<IConnectionMultiplexer>>(() => ConnectOwnedAsync(connect));
    }

    /// <summary>Identifies the server endpoint set, to detect two caches aliasing the same scope on the same server.</summary>
    public string Identity { get; }

    public bool IsConnectionCreated => _connection.IsValueCreated && _connection.Value.Status == TaskStatus.RanToCompletion;

    public Task<IConnectionMultiplexer> GetAsync() => _connection.Value;

    /// <summary>
    /// Returns the multiplexer when it already exists; otherwise starts connecting in the background and returns
    /// <see langword="false"/>. Used by synchronous operations, which must never wait for asynchronous work.
    /// </summary>
    public bool TryGetConnected(out IConnectionMultiplexer multiplexer)
    {
        var connecting = _connection.Value;
        if (connecting.Status == TaskStatus.RanToCompletion)
        {
            multiplexer = connecting.Result;
            return true;
        }

        multiplexer = null!;
        return false;
    }

    /// <summary>
    /// Closes an owned connection exactly once: now if it is connected, or as soon as a connection still being established
    /// completes (P2-11). A supplied connection is never closed.
    /// </summary>
    public void Dispose()
    {
        if (!_ownsConnection || Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_connection.IsValueCreated)
        {
            _ = _connection.Value.ContinueWith(
                static (connecting, state) =>
                {
                    if (connecting.Status == TaskStatus.RanToCompletion)
                    {
                        ((RedisConnectionProvider)state!).CloseOnce(connecting.Result);
                    }
                },
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    /// <summary>A connection that completes after disposal (Dispose saw no connection yet) is closed here.</summary>
    private async Task<IConnectionMultiplexer> ConnectOwnedAsync(Func<Task<IConnectionMultiplexer>> connect)
    {
        var multiplexer = await connect().ConfigureAwait(false);
        if (Volatile.Read(ref _disposed) != 0)
        {
            CloseOnce(multiplexer);
        }

        return multiplexer;
    }

    private void CloseOnce(IConnectionMultiplexer multiplexer)
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            multiplexer.Dispose();
        }
    }

    private static ConfigurationOptions BuildConfiguration(RedisCacheOptions options)
    {
        var configuration = options.ConfigurationOptions?.Clone()
            ?? ConfigurationOptions.Parse(options.ConnectionString ?? throw new InvalidOperationException("No Redis connection is configured."));

        // The application must start even when Redis is down; operations fail open until it connects (§12.4).
        configuration.AbortOnConnectFail = false;

        // StackExchange.Redis puts command arguments (key names, which can contain user data) into exception messages
        // by default. Library-owned connections opt out unless the application explicitly wants the detail.
        configuration.IncludeDetailInExceptions = options.IncludeCommandDetailsInExceptions;

        // StackExchange.Redis detects timeouts on its heartbeat; at the default of one second a call could overrun its
        // timeout by up to a second (known limitation 5). A configured non-default interval is kept.
        if (configuration.HeartbeatInterval == s_defaultHeartbeatInterval)
        {
            configuration.HeartbeatInterval = RedisCacheDefaults.ConnectionHeartbeatInterval;
        }

        return configuration;
    }

    private static async Task<IConnectionMultiplexer> ConnectAsync(ConfigurationOptions configuration) =>
        await ConnectionMultiplexer.ConnectAsync(configuration).ConfigureAwait(false);
}
