using System.Diagnostics;
using Ishanova.Redis.RedisCache.Internal.Diagnostics;
using Ishanova.Redis.RedisCache.Internal.Resilience;
using Ishanova.Redis.RedisCache.Internal.Scripts;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Ishanova.Redis.RedisCache.Internal.Connection;

/// <summary>Result of the capability check.</summary>
internal enum CapabilityState
{
    /// <summary>Not checked yet, or Redis was unreachable. Operations proceed and fail open as usual.</summary>
    Unknown,

    Supported,

    /// <summary>The server lacks a required capability. Operations behave as if Redis were failing (§12.4).</summary>
    Unsupported,
}

/// <summary>
/// Verifies the server version (≥ 7.2), Lua scripting and, for semantic caching, the search module (§12.4).
/// Runs at startup, again after every reconnect, and lazily on first use in hosts without background services.
/// Loading every script here also warms the server script cache for EVALSHA.
/// </summary>
internal sealed class ServerCapabilityCheck
{
    private static readonly Version s_minimumVersion = new(7, 2);
    private const string VersionField = "redis_version";
    private const string HelloVersionField = "version";
    private static readonly char[] s_lineSeparators = { '\r', '\n' };

    private readonly string _cacheName;
    private readonly RedisConnectionProvider _connection;
    private readonly BackgroundWork _work;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private Task? _running;
    private volatile int _state;

    /// <summary>
    /// <see cref="Stopwatch"/> timestamp before which <see cref="EnsureChecked"/> does not start another check, after an ACL
    /// user was refused the check's commands. Without it every operation would rerun the check.
    /// </summary>
    private long _retryAfter;

    /// <summary>How long a permission-denied check waits before it runs again.</summary>
    private static readonly TimeSpan s_permissionRetryDelay = TimeSpan.FromSeconds(30);

    public ServerCapabilityCheck(string cacheName, RedisConnectionProvider connection, BackgroundWork work, ILogger logger)
    {
        _cacheName = cacheName;
        _connection = connection;
        _work = work;
        _logger = logger;
    }

    /// <summary>Set when semantic caching with similarity search is added to the cache, which requires the search module; exact-only semantic caching does not.</summary>
    public bool RequiresSearch { get; set; }

    public CapabilityState State => (CapabilityState)_state;

    public string? UnsupportedReason { get; private set; }

    /// <summary>Starts a check in the background unless one ran successfully or is running.</summary>
    public void EnsureChecked()
    {
        if (State == CapabilityState.Unknown && Stopwatch.GetTimestamp() >= Volatile.Read(ref _retryAfter))
        {
            _work.Observe(RunAsync(), "capability-check");
        }
    }

    /// <summary>Runs the check again, for example after a reconnect (the server may have changed).</summary>
    public Task RecheckAsync()
    {
        lock (_gate)
        {
            if (_running is { IsCompleted: false })
            {
                return _running;
            }

            _running = CheckAsync();
            return _running;
        }
    }

    public Task RunAsync()
    {
        lock (_gate)
        {
            if (_running is not null && (!_running.IsCompleted || State != CapabilityState.Unknown))
            {
                return _running;
            }

            _running = CheckAsync();
            return _running;
        }
    }

    private async Task CheckAsync()
    {
        try
        {
            var multiplexer = await _connection.GetAsync().ConfigureAwait(false);
            var primaries = GetConnectedPrimaries(multiplexer);
            if (primaries.Count == 0)
            {
                return;
            }

            var problem = await FindProblemAsync(multiplexer, primaries).ConfigureAwait(false);
            if (problem is null)
            {
                UnsupportedReason = null;
                _state = (int)CapabilityState.Supported;
                var version = await ReadVersionAsync(primaries[0]).ConfigureAwait(false);
                Log.CapabilityCheckPassed(_logger, _cacheName, version ?? "unknown");
                return;
            }

            UnsupportedReason = problem;
            _state = (int)CapabilityState.Unsupported;
            Log.CapabilityCheckFailed(_logger, _cacheName, problem);
        }
        catch (RedisServerException exception) when (IsPermissionDenied(exception))
        {
            // An ACL that refuses the check's commands is a permission problem, not an unsupported server: the state stays
            // unknown, so operations run and report PermissionDenied themselves.
            Volatile.Write(ref _retryAfter, Stopwatch.GetTimestamp() + (long)(s_permissionRetryDelay.TotalSeconds * Stopwatch.Frequency));
            Log.RedisPermissionDenied(_logger, _cacheName, "the server capability check", exception);
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException or ObjectDisposedException)
        {
            // Unreachable is not unsupported: the check runs again on the next connection.
            Log.CapabilityCheckDeferred(_logger, _cacheName, exception);
        }
    }

    private async Task<string?> FindProblemAsync(IConnectionMultiplexer multiplexer, List<IServer> primaries)
    {
        foreach (var server in primaries)
        {
            var versionText = await ReadVersionAsync(server).ConfigureAwait(false);
            if (versionText is null || !Version.TryParse(versionText, out var version) || version < s_minimumVersion)
            {
                return "Redis or Valkey " + s_minimumVersion + " or later is required; " + server.EndPoint + " reports '" + (versionText ?? "no version") + "'.";
            }

            try
            {
                foreach (var script in LuaScripts.All)
                {
                    await server.ScriptLoadAsync(script.Text).ConfigureAwait(false);
                }
            }
            catch (RedisServerException exception) when (!IsPermissionDenied(exception))
            {
                return "Lua scripting is not available on " + server.EndPoint + ": " + exception.Message;
            }
        }

        if (!RequiresSearch)
        {
            return null;
        }

        try
        {
            await multiplexer.GetDatabase().ExecuteAsync("FT._LIST").ConfigureAwait(false);
            return null;
        }
        catch (RedisServerException exception) when (!IsPermissionDenied(exception))
        {
            return "Semantic caching requires the Redis search module (Redis Stack or Redis 8): " + exception.Message;
        }
    }

    private static bool IsPermissionDenied(RedisServerException exception) =>
        RedisErrorClassifier.Classify(exception)?.Reason == CacheWriteFailureReason.PermissionDenied;

    /// <summary>
    /// Reads the server version without admin rights. <c>HELLO</c> (Redis and Valkey 6+, ACL category
    /// <c>@connection</c>) works on every StackExchange.Redis version and protocol; StackExchange.Redis 3.x refuses
    /// <c>INFO</c>, even through <c>ExecuteAsync</c>, unless <c>allowAdmin=true</c>. <c>INFO server</c> remains the
    /// fallback for a server or ACL that refuses <c>HELLO</c>.
    /// </summary>
    private static async Task<string?> ReadVersionAsync(IServer server)
    {
        try
        {
            return await ReadVersionFromHelloAsync(server).ConfigureAwait(false);
        }
        catch (RedisServerException)
        {
            return await ReadVersionFromInfoAsync(server).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reads <c>version</c> from <c>HELLO</c>, which without arguments reports the connection's state and changes
    /// nothing. Its reply is a flat array under RESP2 and a map under RESP3; both read as alternating names and values.
    /// </summary>
    private static async Task<string?> ReadVersionFromHelloAsync(IServer server)
    {
        var reply = await server.ExecuteAsync("HELLO").ConfigureAwait(false);
        var fields = (RedisResult[]?)reply;
        if (fields is null)
        {
            return null;
        }

        for (var i = 0; i + 1 < fields.Length; i += 2)
        {
            if (string.Equals((string?)fields[i], HelloVersionField, StringComparison.Ordinal))
            {
                return (string?)fields[i + 1];
            }
        }

        return null;
    }

    /// <summary>Reads <c>redis_version</c> from <c>INFO server</c>. Valkey reports the compatible Redis version there.</summary>
    private static async Task<string?> ReadVersionFromInfoAsync(IServer server)
    {
        var reply = await server.ExecuteAsync("INFO", "server").ConfigureAwait(false);
        var text = (string?)reply;
        if (text is null)
        {
            return null;
        }

        foreach (var line in text.Split(s_lineSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith(VersionField + ":", StringComparison.Ordinal))
            {
                return line.Substring(VersionField.Length + 1).Trim();
            }
        }

        return null;
    }

    private static List<IServer> GetConnectedPrimaries(IConnectionMultiplexer multiplexer)
    {
        var primaries = new List<IServer>();
        foreach (var server in multiplexer.GetServers())
        {
            if (server.IsConnected && !server.IsReplica)
            {
                primaries.Add(server);
            }
        }

        return primaries;
    }
}
