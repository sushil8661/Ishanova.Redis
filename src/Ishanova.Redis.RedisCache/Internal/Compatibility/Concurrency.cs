namespace Ishanova.Redis.RedisCache.Internal.Compatibility;

/// <summary>Bounded-concurrency helpers for bulk work, available on every target framework.</summary>
internal static class Concurrency
{
    /// <summary>
    /// Runs <paramref name="operation"/> for every item with at most <paramref name="maxConcurrency"/> in flight and
    /// returns the results in input order. The first exception is rethrown after every started operation has finished,
    /// so no work is left running unobserved.
    /// </summary>
    public static async Task<TResult[]> ForEachAsync<TItem, TResult>(IReadOnlyList<TItem> items, int maxConcurrency, Func<TItem, Task<TResult>> operation)
    {
        var results = new TResult[items.Count];
        if (items.Count == 0)
        {
            return results;
        }

        var next = -1;
        var workers = new Task[Math.Min(Math.Max(1, maxConcurrency), items.Count)];
        for (var w = 0; w < workers.Length; w++)
        {
            workers[w] = RunWorkerAsync();
        }

        await Task.WhenAll(workers).ConfigureAwait(false);
        return results;

        async Task RunWorkerAsync()
        {
            int index;
            while ((index = Interlocked.Increment(ref next)) < items.Count)
            {
                results[index] = await operation(items[index]).ConfigureAwait(false);
            }
        }
    }
}
