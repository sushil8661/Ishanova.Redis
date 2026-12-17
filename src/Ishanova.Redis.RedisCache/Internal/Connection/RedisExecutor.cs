using Ishanova.Redis.RedisCache.Internal.Compatibility;
using Ishanova.Redis.RedisCache.Internal.Diagnostics;
using Ishanova.Redis.RedisCache.Internal.Resilience;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Ishanova.Redis.RedisCache.Internal.Connection;

/// <summary>The outcome of a Redis call made through <see cref="RedisExecutor"/>.</summary>
internal readonly struct RedisCall<T>
{
    private RedisCall(T value, RedisFailure? failure)
    {
        Value = value;
        Failure = failure;
    }

    public T Value { get; }

    public RedisFailure? Failure { get; }

    public bool Succeeded => Failure is null;

    public static RedisCall<T> Success(T value) => new(value, null);

    public static RedisCall<T> Failed(RedisFailure failure) => new(default!, failure);
}

/// <summary>
/// The single path through which every Redis command runs: checks the circuit breaker and capability state,
/// classifies failures (§12.1), feeds the breaker, and logs. Callers decide whether a failure is reported
/// (reads, writes) or thrown (removes, invalidations).
/// </summary>
/// <remarks>
/// Asynchronous and synchronous commands share every policy. The synchronous path never waits for the connection to be
/// established: until it exists, synchronous calls fail fast as <see cref="CacheFailureReason.RedisUnavailable"/> while
/// the connection is created in the background, so no thread blocks on asynchronous work.
/// </remarks>
internal sealed class RedisExecutor
{
    /// <summary>Server defects and wrong-type keys repeat on every access; one log line per interval is enough.</summary>
    private static readonly TimeSpan s_defectLogInterval = TimeSpan.FromSeconds(1);

    private readonly string _cacheName;
    private readonly RedisConnectionProvider _connection;
    private readonly RedisCircuitBreaker _breaker;
    private readonly ServerCapabilityCheck _capabilities;
    private readonly RetryOptions _retry;
    private readonly CacheMetrics _metrics;
    private readonly ILogger _logger;
    private readonly LogThrottle _defectLogThrottle;
    private readonly LogThrottle _authenticationLogThrottle;

    public RedisExecutor(
        string cacheName,
        RedisConnectionProvider connection,
        RedisCircuitBreaker breaker,
        ServerCapabilityCheck capabilities,
        RetryOptions retry,
        CacheMetrics metrics,
        TimeProvider timeProvider,
        ILogger logger)
    {
        _cacheName = cacheName;
        _connection = connection;
        _breaker = breaker;
        _capabilities = capabilities;
        _retry = retry;
        _metrics = metrics;
        _logger = logger;
        _defectLogThrottle = new LogThrottle(timeProvider, s_defectLogInterval);
        _authenticationLogThrottle = new LogThrottle(timeProvider, s_defectLogInterval);
    }

    /// <summary><see langword="true"/> while Redis calls are being skipped or the server is unsupported (degraded mode).</summary>
    public bool IsDegraded => _breaker.IsOpen || _capabilities.State == CapabilityState.Unsupported;

    public async ValueTask<RedisCall<T>> TryAsync<T>(string operation, Func<IDatabase, Task<T>> command)
    {
        var refused = CheckPermission(out var permit);
        if (refused is not null)
        {
            return RedisCall<T>.Failed(refused);
        }

        try
        {
            var multiplexer = await _connection.GetAsync().ConfigureAwait(false);
            var result = await command(multiplexer.GetDatabase()).ConfigureAwait(false);
            _breaker.RecordSuccess(permit);
            return RedisCall<T>.Success(result);
        }
        catch (Exception exception)
        {
            return RedisCall<T>.Failed(HandleException(operation, exception, permit));
        }
    }

    /// <summary>
    /// Runs a command that needs the multiplexer itself rather than a database (for example <c>SCAN</c> on each primary),
    /// with the same breaker, classification and logging as every other command. Failures throw
    /// <see cref="CacheUnavailableException"/>, or <see cref="CacheConfigurationException"/> for an unsupported server.
    /// </summary>
    public async ValueTask<T> RunOnConnectionOrThrowAsync<T>(string operation, Func<IConnectionMultiplexer, Task<T>> command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfUnsupported();
        var refused = CheckPermission(out var permit);
        if (refused is not null)
        {
            ThrowIfUnsupported();
            throw ToUnavailableException(operation, refused);
        }

        try
        {
            var multiplexer = await _connection.GetAsync().ConfigureAwait(false);
            var result = await command(multiplexer).ConfigureAwait(false);
            _breaker.RecordSuccess(permit);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _breaker.RecordNeutral(permit);
            throw;
        }
        catch (Exception exception)
        {
            throw ToUnavailableException(operation, HandleException(operation, exception, permit));
        }
    }

    /// <summary>The synchronous counterpart of <see cref="TryAsync{T}"/>, for the synchronous API surface.</summary>
    public RedisCall<T> Try<T>(string operation, Func<IDatabase, T> command)
    {
        var refused = CheckPermission(out var permit);
        if (refused is not null)
        {
            return RedisCall<T>.Failed(refused);
        }

        if (!_connection.TryGetConnected(out var multiplexer))
        {
            // Never block a synchronous caller on connection establishment; it continues in the background.
            _breaker.RecordNeutral(permit);
            return RedisCall<T>.Failed(RedisFailure.NotConnected);
        }

        try
        {
            var result = command(multiplexer.GetDatabase());
            _breaker.RecordSuccess(permit);
            return RedisCall<T>.Success(result);
        }
        catch (Exception exception)
        {
            return RedisCall<T>.Failed(HandleException(operation, exception, permit));
        }
    }

    /// <summary>
    /// Runs a command whose failure must never be swallowed (removes, invalidations, TTL changes): failures throw
    /// <see cref="CacheUnavailableException"/>, or <see cref="CacheConfigurationException"/> for an unsupported server.
    /// Transient failures are retried when <c>InvalidationRetry</c> allows it and <paramref name="isRetrySafe"/> is set.
    /// </summary>
    public async ValueTask<T> RunOrThrowAsync<T>(string operation, Func<IDatabase, Task<T>> command, CancellationToken cancellationToken, bool isRetrySafe = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfUnsupported();
        var call = isRetrySafe
            ? await TryWithRetryAsync(operation, command, cancellationToken).ConfigureAwait(false)
            : await TryAsync(operation, command).ConfigureAwait(false);
        if (call.Succeeded)
        {
            return call.Value;
        }

        ThrowIfUnsupported();
        throw ToUnavailableException(operation, call.Failure!);
    }

    /// <summary>The synchronous counterpart of <see cref="RunOrThrowAsync{T}"/>, without retries (a synchronous retry would block the caller's thread).</summary>
    public T RunOrThrow<T>(string operation, Func<IDatabase, T> command)
    {
        ThrowIfUnsupported();
        var call = Try(operation, command);
        if (call.Succeeded)
        {
            return call.Value;
        }

        ThrowIfUnsupported();
        throw ToUnavailableException(operation, call.Failure!);
    }

    /// <summary>
    /// <see cref="TryAsync{T}"/> with bounded, jittered exponential retries of transient failures. Only for commands that
    /// are safe to repeat: removes and invalidations, whose repetition produces a newer version and never restores data.
    /// </summary>
    public async ValueTask<RedisCall<T>> TryWithRetryAsync<T>(string operation, Func<IDatabase, Task<T>> command, CancellationToken cancellationToken)
    {
        var call = await TryAsync(operation, command).ConfigureAwait(false);
        var delay = _retry.BaseDelay;
        for (var attempt = 1; attempt <= _retry.MaxRetries && !call.Succeeded && call.Failure!.IsTransient; attempt++)
        {
            _metrics.Retry(operation);
            await Task.Delay(Jitter(delay), cancellationToken).ConfigureAwait(false);
            delay = TimeSpan.FromTicks(delay.Ticks * 2);
            call = await TryAsync(operation, command).ConfigureAwait(false);
        }

        return call;
    }

    public static CacheUnavailableException ToUnavailableException(string operation, RedisFailure failure) =>
        new(operation + " could not be confirmed: " + failure.Describe() + ".", failure.OutcomeUnknown, failure.ReadFailure, failure.Exception);

    /// <summary>Throws <see cref="CacheUnavailableException"/> for a failed read when <c>ThrowOnReadFailure</c> is enabled.</summary>
    public static CacheUnavailableException ToReadException(string operation, CacheFailureReason reason) =>
        new(operation + " could not read from Redis: " + reason + ".", isOutcomeUnknown: false, reason);

    public void ThrowIfUnsupported()
    {
        if (_capabilities.State == CapabilityState.Unsupported)
        {
            throw new CacheConfigurationException("The Redis server does not support this cache: " + _capabilities.UnsupportedReason);
        }
    }

    /// <summary>Returns the failure to report without contacting Redis, or <see langword="null"/> when the call may proceed.</summary>
    private RedisFailure? CheckPermission(out CircuitPermit permit)
    {
        permit = default;
        _capabilities.EnsureChecked();
        if (_capabilities.State == CapabilityState.Unsupported)
        {
            return RedisFailure.Unsupported;
        }

        return _breaker.TryAcquirePermission(out permit) ? null : RedisFailure.CircuitOpen;
    }

    private RedisFailure HandleException(string operation, Exception exception, CircuitPermit permit)
    {
        var failure = RedisErrorClassifier.Classify(exception);
        if (failure is null)
        {
            // Not a Redis failure: a defect in library code. It propagates with its original stack trace.
            _breaker.RecordNeutral(permit);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception).Throw();
        }

        RecordFailure(operation, failure!, permit);
        return failure!;
    }

    private void RecordFailure(string operation, RedisFailure failure, CircuitPermit permit)
    {
        if (failure.CountsTowardCircuit)
        {
            _breaker.RecordFailure(permit, failure.OpensCircuitImmediately);
        }
        else
        {
            _breaker.RecordNeutral(permit);
        }

        _metrics.RedisFailure(operation, failure.ReadFailure);
        if (failure.Reason == CacheWriteFailureReason.AuthenticationFailed)
        {
            if (_authenticationLogThrottle.TryEnter())
            {
                Log.RedisAuthenticationFailed(_logger, _cacheName, operation, failure.Exception!);
            }
        }
        else if (failure.Reason == CacheWriteFailureReason.PermissionDenied)
        {
            if (_defectLogThrottle.TryEnter())
            {
                Log.RedisPermissionDenied(_logger, _cacheName, operation, failure.Exception!);
            }
        }
        else if (failure.Reason == CacheWriteFailureReason.ForeignValue)
        {
            if (_defectLogThrottle.TryEnter())
            {
                Log.ForeignValue(_logger, _cacheName, operation, failure.Exception!);
            }
        }
        else if (failure.IsOutOfMemory)
        {
            Log.RedisOutOfMemory(_logger, _cacheName, operation, failure.Exception!);
        }
        else if (failure.IsServerDefect)
        {
            if (_defectLogThrottle.TryEnter())
            {
                Log.RedisServerError(_logger, _cacheName, operation, failure.Exception!);
            }
        }
        else
        {
            Log.RedisCommandFailed(_logger, _cacheName, operation, failure.Describe(), failure.Exception!);
        }
    }

    /// <summary>±20 % jitter, so clients retrying after the same outage do not retry in lockstep.</summary>
    private static TimeSpan Jitter(TimeSpan delay) => TimeSpan.FromTicks((long)(delay.Ticks * (0.8 + (ThreadSafeRandom.NextDouble() * 0.4))));
}
