using System.IO;
using System.Text.Json;

namespace Ishanova.Redis.RedisCache.Tests.Infrastructure;

/// <summary>
/// Finds the test servers (ARCHITECTURE.md §16.0). Endpoints come from environment variables, or from the git-ignored
/// <c>tests/infrastructure/test-endpoints.json</c>. A test whose server is missing is skipped as pending, never passed.
/// </summary>
public static class TestEnvironment
{
    public const string RedisVariable = "ISHANOVA_TEST_REDIS";
    public const string SecondRedisVariable = "ISHANOVA_TEST_REDIS_SECOND";
    public const string ClusterVariable = "ISHANOVA_TEST_REDIS_CLUSTER";
    public const string SentinelVariable = "ISHANOVA_TEST_REDIS_SENTINEL";
    public const string SearchVariable = "ISHANOVA_TEST_REDIS_SEARCH";
    public const string ToxiproxyVariable = "ISHANOVA_TEST_TOXIPROXY";

    /// <summary>
    /// A server whose <c>default</c> user is disabled, given as <c>host:port|adminUser|adminPassword</c>. Only set it
    /// while such a server exists (tests/infrastructure/wsl/auth-required-on.sh); never in the endpoints file.
    /// </summary>
    public const string AuthRequiredVariable = "ISHANOVA_TEST_REDIS_AUTH_REQUIRED";

    private const string EndpointsFileName = "test-endpoints.json";

    private static readonly Lazy<Dictionary<string, string>> s_fileEndpoints = new(LoadEndpointsFile);

    /// <summary>A standalone server; also the upstream of the Toxiproxy proxies.</summary>
    public static string RequireRedis() => Require(RedisVariable, "Redis");

    /// <summary>A second, independent standalone server (dedicated-instance tests).</summary>
    public static string RequireSecondRedis() => Require(SecondRedisVariable, "Redis");

    public static string RequireCluster() => Require(ClusterVariable, "RedisCluster");

    /// <summary>A Sentinel connection string, including <c>serviceName=...</c>.</summary>
    public static string RequireSentinel() => Require(SentinelVariable, "RedisSentinel");

    public static string RequireSearch() => Require(SearchVariable, "RedisSearch");

    /// <summary>The Toxiproxy API base address, for example <c>http://127.0.0.1:8474</c>.</summary>
    public static string RequireToxiproxy() => Require(ToxiproxyVariable, "FaultInjection");

    /// <summary>The endpoint and an admin login of a server that rejects unauthenticated connections.</summary>
    public static (string Endpoint, string AdminUser, string AdminPassword) RequireAuthRequiredRedis()
    {
        var parts = Require(AuthRequiredVariable, "RedisAuthRequired").Split('|');
        Assert.True(parts.Length == 3, AuthRequiredVariable + " must be host:port|adminUser|adminPassword.");
        return (parts[0], parts[1], parts[2]);
    }

    public static string? Find(string variable)
    {
        var value = Environment.GetEnvironmentVariable(variable);
        if (!string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        return s_fileEndpoints.Value.TryGetValue(variable, out var fromFile) && !string.IsNullOrWhiteSpace(fromFile) ? fromFile : null;
    }

    private static string Require(string variable, string category)
    {
        var value = Find(variable);
        Assert.SkipWhen(value is null, "Pending infrastructure: " + category + " (" + variable + ")");
        return value!;
    }

    private static Dictionary<string, string> LoadEndpointsFile()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "tests", "infrastructure", EndpointsFileName);
            if (File.Exists(candidate))
            {
                return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(candidate))
                    ?? new Dictionary<string, string>();
            }

            directory = directory.Parent;
        }

        return new Dictionary<string, string>();
    }
}
