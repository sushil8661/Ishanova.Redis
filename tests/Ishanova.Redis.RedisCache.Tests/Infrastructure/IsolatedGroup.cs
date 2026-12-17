namespace Ishanova.Redis.RedisCache.Tests.Infrastructure;

/// <summary>
/// Tests that run alone, after the parallel ones: the multi-process tests (their worker processes load the CPU) and
/// the timeout-bound test (it measures the library's timeout mechanism, which a starved thread pool delays; see
/// docs/KNOWN-LIMITATIONS.md).
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class IsolatedGroup
{
    public const string Name = "Isolated";
}
