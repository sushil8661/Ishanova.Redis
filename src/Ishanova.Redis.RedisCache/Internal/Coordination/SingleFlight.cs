using System.Collections.Concurrent;

namespace Ishanova.Redis.RedisCache.Internal.Coordination;

/// <summary>
/// Runs at most one load per key at a time in this process; concurrent callers share its result (§10.1).
/// A flight is removed as soon as it completes, so memory does not grow with key cardinality.
/// </summary>
internal sealed class SingleFlight
{
    private readonly ConcurrentDictionary<string, Lazy<Task<object>>> _flights = new(StringComparer.Ordinal);

    /// <summary>
    /// Joins the flight for <paramref name="key"/>, starting it with <paramref name="load"/> if none is running.
    /// <paramref name="callerToken"/> only stops this caller's wait; the shared load keeps running for the others.
    /// An exception from the load reaches every caller of that flight; the next call starts a new flight.
    /// </summary>
    /// <param name="key">The load key (the entry key, scoped).</param>
    /// <param name="load">Starts the load; called at most once per flight.</param>
    /// <param name="joined">Called when this caller joined a flight started by another caller.</param>
    /// <param name="callerToken">Stops only this caller's wait.</param>
    public async Task<TResult> RunAsync<TResult>(string key, Func<Task<TResult>> load, Action joined, CancellationToken callerToken)
        where TResult : class
    {
        var candidate = new Lazy<Task<object>>(() => StartAsync(load), LazyThreadSafetyMode.ExecutionAndPublication);
        var flight = _flights.GetOrAdd(key, candidate);
        while (!ReferenceEquals(flight, candidate) && flight.IsValueCreated && flight.Value.IsCompleted)
        {
            // A finished flight not yet removed is never joined: its result predates this call.
            flight = _flights.TryUpdate(key, candidate, flight) ? candidate : _flights.GetOrAdd(key, candidate);
        }

        if (ReferenceEquals(flight, candidate))
        {
            _ = RemoveWhenCompletedAsync(key, flight);
        }
        else
        {
            joined();
        }

        var result = await flight.Value.WaitAsync(callerToken).ConfigureAwait(false);
        return result as TResult
            ?? throw new InvalidOperationException("Concurrent loads of the same cache key requested different value types.");
    }

    private static async Task<object> StartAsync<TResult>(Func<Task<TResult>> load)
        where TResult : class
    {
        return await load().ConfigureAwait(false);
    }

    private async Task RemoveWhenCompletedAsync(string key, Lazy<Task<object>> flight)
    {
        try
        {
            await flight.Value.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Observed by the callers of the flight; only its removal matters here.
        }
        finally
        {
            // Removes this flight only; a newer flight for the same key is left alone.
            ((ICollection<KeyValuePair<string, Lazy<Task<object>>>>)_flights).Remove(new KeyValuePair<string, Lazy<Task<object>>>(key, flight));
        }
    }
}
