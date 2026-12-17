using System.Collections.Concurrent;
using Ishanova.Redis.RedisCache.DependencyInjection;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Ishanova.Redis.RedisCache.Internal;

/// <summary>
/// Creates and owns the <see cref="CacheContext"/> of every registered cache, once per process. Rejects two caches that
/// would share a key space by accident (§5.3): same scope segment on the same connection, unless both are explicitly
/// shared under the same name.
/// </summary>
internal sealed class CacheRegistry : IDisposable, IAsyncDisposable
{
    private readonly CacheRegistrations _registrations;
    private readonly IServiceProvider _services;
    private readonly ConcurrentDictionary<string, Lazy<CacheContext>> _contexts = new(StringComparer.Ordinal);
    private readonly object _aliasGate = new();
    private readonly List<CacheContext> _created = new();

    public CacheRegistry(CacheRegistrations registrations, IServiceProvider services)
    {
        _registrations = registrations;
        _services = services;
    }

    public IEnumerable<string> Names
    {
        get
        {
            foreach (var registration in _registrations.All)
            {
                yield return registration.Name;
            }
        }
    }

    /// <summary>The contexts created so far.</summary>
    public IReadOnlyList<CacheContext> Created
    {
        get
        {
            lock (_aliasGate)
            {
                return _created.ToArray();
            }
        }
    }

    public CacheContext Get(string name)
    {
        var cacheName = CacheRegistrations.Normalize(name);
        if (!_registrations.TryGet(cacheName, out var registration))
        {
            throw new InvalidOperationException("No Ishanova Redis cache named '" + name + "' is registered.");
        }

        return _contexts.GetOrAdd(cacheName, _ => new Lazy<CacheContext>(() => Create(registration))).Value;
    }

    public void Dispose()
    {
        foreach (var context in Created)
        {
            context.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var context in Created)
        {
            await context.DisposeAsync().ConfigureAwait(false);
        }
    }

    private CacheContext Create(CacheRegistration registration)
    {
        var name = registration.Name;
        var options = _services.GetRequiredService<IOptionsMonitor<RedisCacheOptions>>().Get(name);
        var serializer = registration.SerializerFactory?.Invoke(_services) ?? new SystemTextJsonCacheSerializer();
        SemanticCacheOptions? semanticOptions = null;
        IEmbeddingGenerator<string, Embedding<float>>? embeddings = null;
        if (registration.SemanticEnabled)
        {
            semanticOptions = _services.GetRequiredService<IOptionsMonitor<SemanticCacheOptions>>().Get(name);

            // Exact-only semantic caching never embeds, so it needs no generator.
            embeddings = semanticOptions.AllowSemanticSearch ? ResolveEmbeddingGenerator(name) : null;
        }

        var context = new CacheContext(
            name.Length == 0 ? CacheRegistrations.DefaultAlias : name,
            options,
            serializer,
            semanticOptions,
            embeddings,
            _services,
            _services.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance,
            _services.GetService<TimeProvider>() ?? TimeProvider.System);

        lock (_aliasGate)
        {
            foreach (var existing in _created)
            {
                if (IsAccidentalAlias(existing, context))
                {
                    context.Dispose();
                    throw new CacheConfigurationException(
                        "Caches '" + existing.Name + "' and '" + context.Name + "' resolve to the same scope '" + context.Keys.ScopeSegment
                        + "' on the same Redis connection. Give them different namespaces, or share them explicitly with Sharing = Shared.");
                }
            }

            _created.Add(context);
        }

        WatchForReload(name, context);

        return context;
    }

    /// <summary>
    /// Re-creates the options when their configuration changes and hands them to the context, which applies the settings
    /// that can change at runtime. The options factory (not IOptionsMonitor) is used so that invalid reloaded
    /// configuration is caught and logged instead of throwing on the configuration reload thread.
    /// </summary>
    private void WatchForReload(string name, CacheContext context)
    {
        var factory = _services.GetService<IOptionsFactory<RedisCacheOptions>>();
        if (factory is null)
        {
            return;
        }

        foreach (var source in _services.GetServices<IOptionsChangeTokenSource<RedisCacheOptions>>())
        {
            if (string.Equals(source.Name ?? string.Empty, name, StringComparison.Ordinal))
            {
                context.TrackReloadSubscription(ChangeToken.OnChange(source.GetChangeToken, () => context.Reload(() => factory.Create(name))));
            }
        }
    }

    private static bool IsAccidentalAlias(CacheContext existing, CacheContext created) =>
        string.Equals(existing.Connection.Identity, created.Connection.Identity, StringComparison.Ordinal)
        && string.Equals(existing.Keys.ScopeSegment, created.Keys.ScopeSegment, StringComparison.Ordinal)
        && !(existing.Options.Sharing == CacheSharing.Shared && created.Options.Sharing == CacheSharing.Shared);

    private IEmbeddingGenerator<string, Embedding<float>> ResolveEmbeddingGenerator(string name)
    {
        var generator = name.Length == 0 ? null : _services.GetKeyedService<IEmbeddingGenerator<string, Embedding<float>>>(name);
        return generator
            ?? _services.GetService<IEmbeddingGenerator<string, Embedding<float>>>()
            ?? throw new CacheConfigurationException(
                "Semantic caching for cache '" + (name.Length == 0 ? CacheRegistrations.DefaultAlias : name)
                + "' requires an IEmbeddingGenerator<string, Embedding<float>> registered in the service provider.");
    }
}
