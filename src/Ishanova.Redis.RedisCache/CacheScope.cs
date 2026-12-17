namespace Ishanova.Redis.RedisCache;

/// <summary>Whether a named cache's key space is private to the application or shared by explicit opt-in.</summary>
public enum CacheSharing
{
    /// <summary>Default. The key space is private to one application (ApplicationId) and namespace.</summary>
    Isolated,

    /// <summary>
    /// The key space is shared by every application configured with the same <c>SharedScopeName</c>.
    /// Invalidating it affects every participant by design.
    /// </summary>
    Shared,
}

/// <summary>The resolved scope of a cache or cache view, for diagnostics and logging.</summary>
/// <param name="CacheName">The registration name of the cache.</param>
/// <param name="Sharing">Whether the scope is isolated or shared.</param>
/// <param name="ScopeSegment">The key-space segment every key of this cache starts with (after the key prefix).</param>
/// <param name="TenantId">The tenant of a tenant view, or <see langword="null"/> for the root view.</param>
public sealed record CacheScopeInfo(string CacheName, CacheSharing Sharing, string ScopeSegment, string? TenantId);

/// <summary>The outcome of <see cref="IRedisCacheMaintenance.PurgeScopeAsync"/>.</summary>
/// <param name="KeysScanned">Keys returned by SCAN that matched the scope pattern.</param>
/// <param name="KeysDeleted">Keys deleted with UNLINK.</param>
/// <param name="Duration">Elapsed time.</param>
/// <param name="Completed"><see langword="true"/> when every primary was scanned to the end.</param>
public sealed record CachePurgeResult(long KeysScanned, long KeysDeleted, TimeSpan Duration, bool Completed);
