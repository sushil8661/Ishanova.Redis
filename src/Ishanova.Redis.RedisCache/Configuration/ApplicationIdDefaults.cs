using Ishanova.Redis.RedisCache.Internal.Keys;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Ishanova.Redis.RedisCache.Configuration;

/// <summary>
/// Defaults <c>ApplicationId</c> to the host's application name (OD-9), sanitized to the allowed characters. Without a
/// host the value must be set explicitly; validation reports it.
/// </summary>
internal sealed class ApplicationIdDefaults : IPostConfigureOptions<RedisCacheOptions>
{
    private readonly IServiceProvider _services;

    public ApplicationIdDefaults(IServiceProvider services)
    {
        _services = services;
    }

    public void PostConfigure(string? name, RedisCacheOptions options)
    {
        if (options.ApplicationId is null && options.Sharing == CacheSharing.Isolated
            && _services.GetService(typeof(IHostEnvironment)) is IHostEnvironment environment)
        {
            options.ApplicationId = KeySegmentEncoder.SanitizeApplicationName(environment.ApplicationName);
        }
    }
}
