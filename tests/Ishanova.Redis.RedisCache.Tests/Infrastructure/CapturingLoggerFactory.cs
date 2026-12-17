using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Ishanova.Redis.RedisCache.Tests.Infrastructure;

/// <summary>Keeps every log record a cache writes: the formatted message, every structured value and the exception chain.</summary>
public sealed class CapturingLoggerFactory : ILoggerFactory
{
    public ConcurrentQueue<CapturedLog> Records { get; } = new();

    /// <summary>Everything a log consumer could see, as one text per record.</summary>
    public IEnumerable<string> AllText() => Records.Select(record => record.FullText);

    public ILogger CreateLogger(string categoryName) => new Logger(this);

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public void Dispose()
    {
    }

    private sealed class Logger : ILogger
    {
        private readonly CapturingLoggerFactory _owner;

        public Logger(CapturingLoggerFactory owner) => _owner = owner;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var values = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? string.Join(" ", pairs.Select(pair => pair.Key + "=" + pair.Value))
                : string.Empty;
            var exceptions = new List<string>();
            for (var current = exception; current is not null; current = current.InnerException)
            {
                exceptions.Add(current.GetType().Name + ": " + current.Message);
            }

            _owner.Records.Enqueue(new CapturedLog(logLevel, eventId.Id, formatter(state, exception), values, string.Join(" | ", exceptions)));
        }
    }
}

public sealed record CapturedLog(LogLevel Level, int EventId, string Message, string Values, string Exceptions)
{
    public string FullText => Message + " " + Values + " " + Exceptions;
}
