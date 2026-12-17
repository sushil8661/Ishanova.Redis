namespace Ishanova.Redis.RedisCache.DependencyInjection;

/// <summary>What was registered for one named cache, beyond its options.</summary>
internal sealed class CacheRegistration
{
    public CacheRegistration(string name)
    {
        Name = name;
    }

    public string Name { get; }

    /// <summary>Creates the serializer; <see langword="null"/> means <see cref="SystemTextJsonCacheSerializer"/>.</summary>
    public Func<IServiceProvider, ICacheSerializer>? SerializerFactory { get; set; }

    public bool SemanticEnabled { get; set; }
}

/// <summary>The named caches registered in one service collection. Registered once as a singleton instance.</summary>
internal sealed class CacheRegistrations
{
    /// <summary>The options name of the default cache.</summary>
    public const string DefaultName = "";

    /// <summary>The alias accepted by <see cref="IRedisCacheProvider"/> for the default cache.</summary>
    public const string DefaultAlias = "default";

    private readonly Dictionary<string, CacheRegistration> _registrations = new(StringComparer.Ordinal);

    public IEnumerable<CacheRegistration> All => _registrations.Values;

    public static string Normalize(string? name) =>
        name is null || name.Length == 0 || string.Equals(name, DefaultAlias, StringComparison.Ordinal) ? DefaultName : name;

    public CacheRegistration GetOrAdd(string name)
    {
        if (!_registrations.TryGetValue(name, out var registration))
        {
            registration = new CacheRegistration(name);
            _registrations[name] = registration;
        }

        return registration;
    }

    public bool TryGet(string name, out CacheRegistration registration)
    {
        var found = _registrations.TryGetValue(name, out var value);
        registration = value!;
        return found;
    }
}
