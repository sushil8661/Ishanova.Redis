using System.Net.Sockets;
using Ishanova.Redis.RedisCache.Internal.Scripts;
using StackExchange.Redis;

namespace Ishanova.Redis.RedisCache.Internal.Resilience;

/// <summary>
/// Maps exceptions raised while running a Redis command to a <see cref="RedisFailure"/> (ARCHITECTURE.md §12.1).
/// Exceptions that are not Redis-related (defects in library code) return <see langword="null"/> and propagate.
/// </summary>
internal static class RedisErrorClassifier
{
    /// <summary>Errors that occur while a cluster or replica set changes topology; the command may have been applied.</summary>
    private static readonly string[] s_transitionalErrorPrefixes = { "READONLY", "LOADING", "MOVED", "ASK", "CLUSTERDOWN", "TRYAGAIN", "MASTERDOWN" };

    /// <summary>Server replies that mean the connection's credentials were refused.</summary>
    private static readonly string[] s_authenticationErrorPrefixes = { "NOAUTH", "WRONGPASS" };

    private const string OutOfMemoryPrefix = "OOM";

    /// <summary>Another client stored a value of a different Redis type at a library key.</summary>
    private const string WrongTypePrefix = "WRONGTYPE";

    /// <summary>The ACL user may not run the command or access the key.</summary>
    private const string NoPermissionPrefix = "NOPERM";

    /// <summary>How deep the inner-exception chain is searched for the root cause of a connection failure.</summary>
    private const int MaxInnerExceptionDepth = 4;

    public static RedisFailure? Classify(Exception exception)
    {
        switch (exception)
        {
            case RedisTimeoutException timeout:
                return new RedisFailure(CacheWriteFailureReason.Timeout, WasSent(timeout.Commandstatus), countsTowardCircuit: true, timeout);
            case RedisConnectionException connection:
                return IsAuthenticationFailure(connection)
                    ? AuthenticationFailure(connection)
                    : new RedisFailure(CacheWriteFailureReason.RedisUnavailable, WasSent(connection.CommandStatus), countsTowardCircuit: true, connection);
            case RedisServerException server:
                return ClassifyServerError(server);
            case SocketException or ObjectDisposedException:
                return new RedisFailure(CacheWriteFailureReason.RedisUnavailable, outcomeUnknown: false, countsTowardCircuit: true, exception);
            case RedisCommandException:
                return new RedisFailure(CacheWriteFailureReason.RedisUnavailable, outcomeUnknown: false, countsTowardCircuit: false, exception) { IsServerDefect = true };
            case RedisReplyException or InvalidCastException:
                // An unexpected reply: a foreign or corrupted value, or a defect. The command itself ran.
                return new RedisFailure(CacheWriteFailureReason.RedisUnavailable, outcomeUnknown: true, countsTowardCircuit: false, exception) { IsServerDefect = true };
            default:
                return null;
        }
    }

    /// <summary>
    /// A refused credential makes every later command fail the same way, each after the full connect or backlog
    /// timeout. The circuit therefore opens at once, so callers get fast misses until the break duration has passed.
    /// </summary>
    private static RedisFailure AuthenticationFailure(Exception exception) =>
        new(CacheWriteFailureReason.AuthenticationFailed, outcomeUnknown: false, countsTowardCircuit: true, exception) { OpensCircuitImmediately = true };

    /// <summary>
    /// StackExchange.Redis reports a refused credential as a connection failure whose type (or the type of an inner
    /// connection failure) is <see cref="ConnectionFailureType.AuthenticationFailure"/>, with the server's NOAUTH or
    /// WRONGPASS reply further down the chain.
    /// </summary>
    private static bool IsAuthenticationFailure(Exception exception)
    {
        var current = exception;
        for (var depth = 0; current is not null && depth <= MaxInnerExceptionDepth; depth++)
        {
            if (current is RedisConnectionException { FailureType: ConnectionFailureType.AuthenticationFailure }
                || StartsWithAny(StripErrorPrefix(current.Message), s_authenticationErrorPrefixes))
            {
                return true;
            }

            current = current.InnerException;
        }

        return false;
    }

    private static RedisFailure ClassifyServerError(RedisServerException exception)
    {
        var message = StripErrorPrefix(exception.Message);
        if (message.StartsWith(OutOfMemoryPrefix, StringComparison.Ordinal))
        {
            // The server is healthy, just full: not a reason to open the circuit.
            return new RedisFailure(CacheWriteFailureReason.RedisUnavailable, outcomeUnknown: false, countsTowardCircuit: false, exception) { IsOutOfMemory = true };
        }

        if (message.StartsWith(WrongTypePrefix, StringComparison.Ordinal))
        {
            return new RedisFailure(CacheWriteFailureReason.ForeignValue, outcomeUnknown: false, countsTowardCircuit: false, exception);
        }

        if (message.StartsWith(NoPermissionPrefix, StringComparison.Ordinal))
        {
            // The server answered at once, so the circuit would not save any waiting; the command was not run.
            return new RedisFailure(CacheWriteFailureReason.PermissionDenied, outcomeUnknown: false, countsTowardCircuit: false, exception);
        }

        if (StartsWithAny(message, s_authenticationErrorPrefixes))
        {
            return AuthenticationFailure(exception);
        }

        foreach (var prefix in s_transitionalErrorPrefixes)
        {
            if (message.StartsWith(prefix, StringComparison.Ordinal))
            {
                return new RedisFailure(CacheWriteFailureReason.RedisUnavailable, outcomeUnknown: true, countsTowardCircuit: true, exception);
            }
        }

        return new RedisFailure(CacheWriteFailureReason.RedisUnavailable, outcomeUnknown: false, countsTowardCircuit: false, exception) { IsServerDefect = true };
    }

    /// <summary>StackExchange.Redis prefixes some relayed server replies with "Error: ".</summary>
    private static string StripErrorPrefix(string message) =>
        message.StartsWith("Error: ", StringComparison.Ordinal) ? message.Substring("Error: ".Length) : message;

    private static bool StartsWithAny(string message, string[] prefixes)
    {
        foreach (var prefix in prefixes)
        {
            if (message.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool WasSent(CommandStatus status) =>
        status is not (CommandStatus.WaitingToBeSent or CommandStatus.WaitingInBacklog);
}
