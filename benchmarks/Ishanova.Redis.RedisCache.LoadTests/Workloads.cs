using System.Text.Json;
using StackExchange.Redis;

namespace Ishanova.Redis.RedisCache.LoadTests;

/// <summary>The value every scenario stores: a small object whose serialized size is about <c>PayloadBytes</c>.</summary>
public sealed record Product(int Id, string Name, string Description);

/// <summary>One scenario (B0–B4): how to populate the data set and run one read or one write.</summary>
public interface IWorkload : IAsyncDisposable
{
    Task PopulateAsync(int records, Func<int, Product> productFor);

    Task ReadAsync(int key);

    Task WriteAsync(int key, Product product);
}

/// <summary>B0: direct StackExchange.Redis GET / SET PX with the same JSON serialization, as the baseline.</summary>
public sealed class RawWorkload : IWorkload
{
    private static readonly TimeSpan s_expiration = TimeSpan.FromHours(1);
    private readonly ConnectionMultiplexer _multiplexer;
    private readonly IDatabase _database;

    public RawWorkload(ConnectionMultiplexer multiplexer)
    {
        _multiplexer = multiplexer;
        _database = multiplexer.GetDatabase();
    }

    public async Task PopulateAsync(int records, Func<int, Product> productFor)
    {
        const int Batch = 1000;
        for (var start = 0; start < records; start += Batch)
        {
            var writes = new List<Task>(Batch);
            for (var key = start; key < Math.Min(records, start + Batch); key++)
            {
                writes.Add(_database.StringSetAsync(Key(key), JsonSerializer.SerializeToUtf8Bytes(productFor(key)), s_expiration));
            }

            await Task.WhenAll(writes);
        }
    }

    public async Task ReadAsync(int key)
    {
        var value = await _database.StringGetAsync(Key(key));
        if (value.HasValue)
        {
            JsonSerializer.Deserialize<Product>((byte[])value!);
        }
    }

    public Task WriteAsync(int key, Product product) =>
        _database.StringSetAsync(Key(key), JsonSerializer.SerializeToUtf8Bytes(product), s_expiration);

    public ValueTask DisposeAsync() => _multiplexer.DisposeAsync();

    private static RedisKey Key(int key) => "bench:raw:" + key;
}

/// <summary>
/// A library call that reported a Redis failure in its result (a failed read, or a write that failed or whose outcome is
/// unknown). The library does not throw for these by default, so the workload turns them into failures the harness counts.
/// </summary>
public sealed class ReportedFailureException : Exception
{
    public ReportedFailureException(string message)
        : base(message)
    {
    }
}

/// <summary>B1–B4: the library, configured per scenario.</summary>
public sealed class LibraryWorkload : IWorkload
{
    private const int TagPool = 1000;
    private const int TagsPerEntry = 3;

    private readonly RedisCacheRuntime _runtime;
    private readonly IRedisCache _cache;
    private readonly bool _tagged;
    private readonly bool _getOrCreate;
    private Func<int, Product> _productFor = null!;

    public LibraryWorkload(string connection, string scenario, ConnectionMultiplexer multiplexer)
    {
        _tagged = scenario is "B2" or "B3" or "B4";
        _getOrCreate = scenario == "B1-GetOrCreate";
        _runtime = IshanovaRedisCache.Create(builder => builder.UseLoggerFactory(Logs).AddCache(options =>
        {
            options.ConnectionFactory = _ => multiplexer;
            options.ApplicationId = "bench-" + scenario.Replace("-GetOrCreate", "g", StringComparison.Ordinal);
            options.DefaultEntryOptions = options.DefaultEntryOptions with { Expiration = TimeSpan.FromHours(1) };
            // Write-notification cost runs (docs/BENCHMARKS.md): set ISHANOVA_BENCH_WRITE_NOTIFICATIONS=1 to turn the option on.
            options.Events.EnableWriteNotifications = Environment.GetEnvironmentVariable("ISHANOVA_BENCH_WRITE_NOTIFICATIONS") == "1";
            if (scenario is "B3" or "B4")
            {
                options.TagValidation = TagValidationMode.Bounded;
            }

            if (scenario == "B4")
            {
                options.LocalCache = new LocalCacheOptions { Enabled = true };
            }
        }));
        _cache = _runtime.DefaultCache;
        Connection = connection;
    }

    public string Connection { get; }

    public static CapturingLoggerFactory Logs { get; } = new();

    public async Task PopulateAsync(int records, Func<int, Product> productFor)
    {
        _productFor = productFor;
        const int Batch = 1000;
        for (var start = 0; start < records; start += Batch)
        {
            var writes = new List<Task>(Batch);
            for (var key = start; key < Math.Min(records, start + Batch); key++)
            {
                writes.Add(_cache.SetAsync(Key(key), productFor(key), OptionsFor(key)).AsTask());
            }

            await Task.WhenAll(writes);
        }
    }

    public async Task ReadAsync(int key)
    {
        if (_getOrCreate)
        {
            var loaded = await _cache.GetOrCreateAsync(Key(key), _ => new ValueTask<Product>(_productFor(key)), OptionsFor(key));
            ThrowIfFailed(loaded.Failure);
            if (loaded.WriteResult is { IsSuccess: false } write)
            {
                throw new ReportedFailureException("write " + write.Status + " " + write.FailureReason);
            }

            return;
        }

        var read = await _cache.GetAsync<Product>(Key(key));
        ThrowIfFailed(read.Failure);
    }

    public async Task WriteAsync(int key, Product product)
    {
        var result = await _cache.SetAsync(Key(key), product, OptionsFor(key));
        if (!result.IsSuccess)
        {
            throw new ReportedFailureException("write " + result.Status + " " + result.FailureReason);
        }
    }

    private static void ThrowIfFailed(CacheFailureReason failure)
    {
        if (failure != CacheFailureReason.None)
        {
            throw new ReportedFailureException("read " + failure);
        }
    }

    public ValueTask DisposeAsync() => _runtime.DisposeAsync();

    private static string Key(int key) => "product:" + key;

    private CacheEntryOptions? OptionsFor(int key) => _tagged
        ? new CacheEntryOptions { Tags = Enumerable.Range(0, TagsPerEntry).Select(i => "tag:" + ((key + (i * 337)) % TagPool)).ToArray() }
        : null;
}

/// <summary>Keeps the first warnings the library logs (with their exceptions), to explain reported failures.</summary>
public sealed class CapturingLoggerFactory : Microsoft.Extensions.Logging.ILoggerFactory, Microsoft.Extensions.Logging.ILogger
{
    private const int MaxEntries = 5;
    private readonly List<string> _entries = new();

    public IReadOnlyList<string> Entries
    {
        get
        {
            lock (_entries)
            {
                return _entries.ToArray();
            }
        }
    }

    public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => this;

    public void AddProvider(Microsoft.Extensions.Logging.ILoggerProvider provider)
    {
    }

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => logLevel >= Microsoft.Extensions.Logging.LogLevel.Warning;

    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_entries)
        {
            if (_entries.Count < MaxEntries)
            {
                _entries.Add(logLevel + " " + eventId.Id + ": " + formatter(state, exception) + (exception is null ? string.Empty : " | " + exception.GetType().Name + ": " + exception.Message));
            }
        }
    }

    public void Dispose()
    {
    }
}
