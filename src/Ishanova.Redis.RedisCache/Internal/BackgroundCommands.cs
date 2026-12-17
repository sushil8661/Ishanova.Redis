using Ishanova.Redis.RedisCache.Internal.Connection;
using Ishanova.Redis.RedisCache.Internal.Diagnostics;
using StackExchange.Redis;

namespace Ishanova.Redis.RedisCache.Internal;

/// <summary>
/// Runs best-effort Redis work without blocking the caller: lazy deletes, sliding touches, membership hints, LRU
/// touches, lease releases and events (§12.2: skipped while Redis fails, logged and counted). Redis failures are
/// classified and logged by <see cref="RedisExecutor"/>; anything else is a defect, reported by <see cref="BackgroundWork"/>.
/// Nothing here is required for correctness.
/// </summary>
internal sealed class BackgroundCommands
{
    private readonly RedisExecutor _redis;
    private readonly BackgroundWork _work;

    public BackgroundCommands(RedisExecutor redis, BackgroundWork work)
    {
        _redis = redis;
        _work = work;
    }

    public void Run(string operation, Func<IDatabase, Task> command) => _work.Observe(RunAsync(operation, command), operation);

    private async Task RunAsync(string operation, Func<IDatabase, Task> command) =>
        await _redis.TryAsync(operation, async database =>
        {
            await command(database).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
}
