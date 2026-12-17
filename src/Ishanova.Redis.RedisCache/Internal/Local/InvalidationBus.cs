using Ishanova.Redis.RedisCache.Internal.Diagnostics;
using Ishanova.Redis.RedisCache.Internal.Entries;
using Ishanova.Redis.RedisCache.Internal.Tags;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Ishanova.Redis.RedisCache.Internal.Local;

/// <summary>
/// Publishes and consumes invalidation events on the scope's channel (§9.11), keeping L1 and the Bounded-mode tag cache
/// close to Redis. Events are hints: losing one is covered by the time bounds (<c>BoundedStaleness</c>, <c>MaxAge</c>).
/// </summary>
/// <remarks>
/// Messages: <c>k|&lt;entryKey&gt;|&lt;token&gt;</c> (entry changed), <c>t|&lt;versionKey&gt;|&lt;token&gt;</c> (tag invalidated),
/// <c>e|&lt;versionKey&gt;\n…</c> (epoch shards advanced). Events can arrive out of order, so a version event removes the
/// cached token instead of installing the event's token, which could be older.
/// </remarks>
internal sealed class InvalidationBus
{
    private const char Separator = '|';
    private const char EpochKeySeparator = '\n';
    private const string EntryEvent = "k";
    private const string TagEvent = "t";
    private const string EpochEvent = "e";
    private const char TrailerSeparator = '\u001F';

    /// <summary>Trailer kinds: what the sender did, for remote lifecycle events.</summary>
    public const char RemovedKind = 'r';
    public const char WrittenKind = 'w';

    /// <summary>A write that created a value, announced for <c>Events.EnableWriteNotifications</c>.</summary>
    public const char AddedKind = 'a';

    /// <summary>A write that replaced a live value, announced for <c>Events.EnableWriteNotifications</c>.</summary>
    public const char UpdatedKind = 'u';
    public const char HardKind = 'h';
    public const char SoftKind = 's';

    private readonly string _channel;
    private readonly LocalCache? _localCache;
    private readonly TagVersionCache? _tagCache;
    private readonly ILogger _logger;
    private readonly string _cacheName;
    private readonly Action<string, char, string>? _remoteEvent;
    private readonly object _subscriptionGate = new();
    private ChannelMessageQueue? _subscription;
    private bool _closed;

    /// <summary>Identifies this cache instance as the sender, so its own messages are not reported as remote events.</summary>
    private readonly string _origin = Guid.NewGuid().ToString("N");

    public InvalidationBus(string channel, LocalCache? localCache, TagVersionCache? tagCache, ILogger logger, string cacheName, Action<string, char, string>? remoteEvent = null)
    {
        _remoteEvent = remoteEvent;
        _channel = channel;
        _localCache = localCache;
        _tagCache = tagCache;
        _logger = logger;
        _cacheName = cacheName;
    }

    /// <summary>Whether this process keeps local state that events update.</summary>
    public bool HasLocalState => _localCache is not null || _tagCache is not null;

    /// <summary>Whether this process listens on the channel: for local state, or for remote lifecycle events.</summary>
    private bool Listens => HasLocalState || _remoteEvent is not null;

    /// <summary>
    /// Appends the sender trailer (<c>\u001F&lt;origin&gt;\u001F&lt;kind&gt;</c>). Receivers strip it before applying the
    /// message, and report messages from other origins as remote events.
    /// </summary>
    public string WithOrigin(string message, char kind) => message + TrailerSeparator + _origin + TrailerSeparator + kind;

    public static string EntryChanged(string entryKey, VersionToken token) => EntryEvent + Separator + entryKey + Separator + token;

    public static string TagInvalidated(string versionKey, VersionToken token) => TagEvent + Separator + versionKey + Separator + token;

    public static string EpochsAdvanced(IReadOnlyList<string> epochKeys) => EpochEvent + Separator + string.Join(EpochKeySeparator.ToString(), epochKeys);

    public Task PublishAsync(IDatabaseAsync database, string message) =>
        database.PublishAsync(RedisChannel.Literal(_channel), message);

    public async Task SubscribeAsync(IConnectionMultiplexer multiplexer)
    {
        if (!Listens)
        {
            return;
        }

        try
        {
            var queue = await multiplexer.GetSubscriber().SubscribeAsync(RedisChannel.Literal(_channel)).ConfigureAwait(false);
            lock (_subscriptionGate)
            {
                if (!_closed)
                {
                    _subscription = queue;
                    queue.OnMessage(message => Apply((string?)message.Message));
                    return;
                }
            }

            // The cache was disposed while subscribing: the late subscription is ended at once (P2-10).
            queue.Unsubscribe(CommandFlags.FireAndForget);
        }
        catch (Exception exception) when (exception is RedisException or ObjectDisposedException)
        {
            Log.SubscriptionFailed(_logger, _cacheName, exception);
        }
    }

    /// <summary>
    /// Ends this cache's own subscription (never the whole channel: other caches may share the connection and channel),
    /// now or, when it is still being established, as soon as it completes (P2-10).
    /// </summary>
    public void Close()
    {
        ChannelMessageQueue? subscription;
        lock (_subscriptionGate)
        {
            _closed = true;
            subscription = _subscription;
            _subscription = null;
        }

        try
        {
            subscription?.Unsubscribe(CommandFlags.FireAndForget);
        }
        catch (Exception exception) when (exception is RedisException or ObjectDisposedException)
        {
            Log.SubscriptionFailed(_logger, _cacheName, exception);
        }
    }

    /// <summary>Forgets local state after a disconnect, because events may have been missed while disconnected.</summary>
    public void ClearLocalState()
    {
        if (!HasLocalState)
        {
            return;
        }

        _localCache?.Clear();
        _tagCache?.Clear();
        Log.LocalCachesCleared(_logger, _cacheName);
    }

    /// <summary>Applies this process's own invalidation immediately, without waiting for the event round trip.</summary>
    public void ApplyLocally(string message) => Apply(message);

    private void Apply(string? message)
    {
        if (message is null || message.Length < 2 || message[1] != Separator)
        {
            return;
        }

        var trailer = message.IndexOf(TrailerSeparator);
        if (trailer > 0)
        {
            var origin = message.Substring(trailer + 1, Math.Max(0, message.Length - trailer - 3));
            var senderKind = message[message.Length - 1];
            message = message.Substring(0, trailer);
            if (_remoteEvent is not null && !string.Equals(origin, _origin, StringComparison.Ordinal))
            {
                try
                {
                    _remoteEvent(message.Substring(0, 1), senderKind, message.Substring(2));
                }
                catch (Exception exception)
                {
                    // Event raising never throws by design; this protects the subscriber callback regardless.
                    Log.SubscriptionFailed(_logger, _cacheName, exception);
                }
            }
        }

        var kind = message.Substring(0, 1);
        var body = message.Substring(2);
        switch (kind)
        {
            case EntryEvent:
                ApplyEntryEvent(body);
                break;
            case TagEvent:
                RemoveVersion(body.Substring(0, Math.Max(body.LastIndexOf(Separator), 0)));
                break;
            case EpochEvent:
                foreach (var epochKey in body.Split(EpochKeySeparator))
                {
                    RemoveVersion(epochKey);
                }

                break;
        }
    }

    private void ApplyEntryEvent(string body)
    {
        // The token is fixed-length at the end; the entry key itself may contain the separator.
        var separatorIndex = body.LastIndexOf(Separator);
        if (_localCache is null || separatorIndex <= 0)
        {
            return;
        }

        var entryKey = body.Substring(0, separatorIndex);
        if (VersionToken.TryParse(body.Substring(separatorIndex + 1), out var token))
        {
            _localCache.EvictIfDifferent(entryKey, token);
        }
        else
        {
            _localCache.Remove(entryKey);
        }
    }

    private void RemoveVersion(string versionKey)
    {
        if (versionKey.Length > 0)
        {
            _tagCache?.Remove(versionKey);
        }
    }
}
