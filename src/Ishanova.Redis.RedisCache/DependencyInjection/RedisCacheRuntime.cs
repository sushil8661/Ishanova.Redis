using Ishanova.Redis.RedisCache.DependencyInjection;
using Ishanova.Redis.RedisCache.Internal;
using Ishanova.Redis.RedisCache.Internal.Diagnostics;
using Ishanova.Redis.RedisCache.Semantic;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ishanova.Redis.RedisCache;

/// <summary>
/// Owns the caches, connections and background services of an application without the .NET Generic Host. Thread-safe.
/// Create it with <see cref="IshanovaRedisCache.Create(Action{RedisCacheRuntimeBuilder})"/>.
/// </summary>
public sealed class RedisCacheRuntime : IRedisCacheProvider, IDisposable, IAsyncDisposable
{
    /// <summary>How long disposal waits for background services to stop.</summary>
    private static readonly TimeSpan s_stopTimeout = TimeSpan.FromSeconds(5);

    private readonly ServiceProvider _services;
    private readonly IRedisCacheProvider _provider;
    private readonly IHostedService[] _hostedServices;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _started;
    private readonly ILogger _logger;
    private int _disposed;

    internal RedisCacheRuntime(IServiceCollection services)
    {
        _services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
        try
        {
            // Creating every cache now validates the options and fails fast, as ValidateOnStart does under a host.
            var registry = _services.GetRequiredService<CacheRegistry>();
            foreach (var name in registry.Names)
            {
                registry.Get(name);
            }

            _provider = _services.GetRequiredService<IRedisCacheProvider>();
            _logger = (_services.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance).CreateLogger("Ishanova.Redis.RedisCache");
            _hostedServices = new List<IHostedService>(_services.GetServices<IHostedService>()).ToArray();
        }
        catch
        {
            _services.Dispose();
            throw;
        }

        // Started on the thread pool, so a caller with a synchronization context (ASP.NET, WinForms) never blocks on it.
        _started = Task.Run(StartBackgroundServicesAsync);
    }

    /// <summary>The default cache.</summary>
    /// <exception cref="InvalidOperationException">No default cache was added.</exception>
    public IRedisCache DefaultCache => GetCache(string.Empty);

    /// <inheritdoc />
    public IRedisCache GetCache(string name) => _provider.GetCache(name);

    /// <inheritdoc />
    public ISemanticCache GetSemanticCache(string name) => _provider.GetSemanticCache(name);

    /// <inheritdoc />
    public IRedisCacheMaintenance GetMaintenance(string name) => _provider.GetMaintenance(name);

    /// <summary>
    /// Returns a named cache as <c>IDistributedCache</c>, for components written against that abstraction. Values are
    /// stored as raw bytes in the cache's scope; see <see cref="IRedisCacheBuilder.AddDistributedCache"/> for the mapping.
    /// </summary>
    /// <param name="name">The cache name; <c>""</c> or <c>"default"</c> for the default cache.</param>
    /// <returns>An <c>IDistributedCache</c> over the cache's root view.</returns>
    /// <exception cref="InvalidOperationException">No cache with that name was added.</exception>
    public IDistributedCache GetDistributedCache(string name)
    {
        var context = _services.GetRequiredService<CacheRegistry>().Get(CacheRegistrations.Normalize(name));
        return new RedisDistributedCache(new RedisCacheView(context, tenant: null), context.TimeProvider, context.Options.MaxEntryLifetime);
    }

    /// <summary>Stops background services without waiting for them and releases connections owned by the caches.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _lifetime.Cancel();
        _services.Dispose();
        _lifetime.Dispose();
    }

    /// <summary>Stops background services gracefully (bounded wait), then releases connections owned by the caches.</summary>
    /// <returns>A task that completes when the runtime is disposed.</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _lifetime.Cancel();
        using (var stopTimeout = new CancellationTokenSource(s_stopTimeout))
        {
            await StopBackgroundServicesAsync(stopTimeout.Token).ConfigureAwait(false);
        }

        await _services.DisposeAsync().ConfigureAwait(false);
        _lifetime.Dispose();
    }

    private async Task StartBackgroundServicesAsync()
    {
        foreach (var service in _hostedServices)
        {
            try
            {
                await service.StartAsync(_lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // Background services never take the application down; caches keep working without them.
                Log.BackgroundServiceStartFailed(_logger, nameof(RedisCacheRuntime), exception);
            }
        }
    }

    private async Task StopBackgroundServicesAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _started.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Startup did not finish in time; stop whatever did start.
        }

        foreach (var service in _hostedServices)
        {
            try
            {
                await service.StopAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
