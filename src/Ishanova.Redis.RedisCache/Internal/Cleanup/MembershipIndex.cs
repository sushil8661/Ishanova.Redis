using Ishanova.Redis.RedisCache.Internal.Compatibility;
using Ishanova.Redis.RedisCache.Internal.Entries;
using Ishanova.Redis.RedisCache.Internal.Keys;
using StackExchange.Redis;

namespace Ishanova.Redis.RedisCache.Internal.Cleanup;

/// <summary>A decoded membership member: which entry or document, at which version, under which tag incarnation.</summary>
internal readonly struct MembershipMember
{
    public MembershipMember(char kind, string key, VersionToken token, ulong tagIncarnation)
    {
        Kind = kind;
        Key = key;
        Token = token;
        TagIncarnation = tagIncarnation;
    }

    /// <summary><see cref="MembershipIndex.EntryKind"/> or <see cref="MembershipIndex.SemanticKind"/>.</summary>
    public char Kind { get; }

    public string Key { get; }

    public VersionToken Token { get; }

    public ulong TagIncarnation { get; }
}

/// <summary>
/// Membership hints for active cleanup (§9.7): per tag, sorted sets bucketed by expected expiry time ("timing-wheel pages").
/// Membership is never the source of truth for invalidation; tag versions are. Buckets expire on their own, so
/// pruning needs no worker.
/// </summary>
internal sealed class MembershipIndex
{
    public const char EntryKind = 'e';
    public const char SemanticKind = 's';

    /// <summary>Absorbs client clock skew, because bucket numbers come from the client clock.</summary>
    private static readonly TimeSpan s_skewAllowance = TimeSpan.FromMinutes(5);

    private const char Separator = '|';

    private readonly CacheKeyBuilder _keys;
    private readonly long _bucketWidthMs;
    private readonly int _bucketCount;
    private readonly long _maxEntryLifetimeMs;
    private readonly TimeProvider _timeProvider;

    public MembershipIndex(CacheKeyBuilder keys, TimeSpan maxEntryLifetime, int bucketCount, TimeProvider timeProvider)
    {
        _keys = keys;
        _bucketCount = bucketCount;
        _maxEntryLifetimeMs = (long)maxEntryLifetime.TotalMilliseconds;
        _bucketWidthMs = Math.Max(1, _maxEntryLifetimeMs / bucketCount);
        _timeProvider = timeProvider;
    }

    /// <summary>Adds a hint per tag. Sent without awaiting individually, so all commands share one round trip.</summary>
    public Task RecordAsync(IDatabaseAsync database, char kind, string key, VersionToken token, IReadOnlyList<TagVersion> tags, long ttlMs)
    {
        var expiresAt = NowMs() + ttlMs;
        var bucket = expiresAt / _bucketWidthMs;
        var bucketExpiry = DateTimeOffset.FromUnixTimeMilliseconds(((bucket + 1) * _bucketWidthMs) + (long)s_skewAllowance.TotalMilliseconds).UtcDateTime;
        var commands = new List<Task>(tags.Count * 3);
        foreach (var tag in tags)
        {
            var bucketKey = _keys.MembershipKey(tag.TagId, bucket);
            var member = kind + Separator.ToString() + key + Separator + token + Separator + TextEncoding.ToHex16(tag.Token.Incarnation);
            commands.Add(database.SortedSetAddAsync(bucketKey, member, tag.Token.Counter));

            // NX gives a new bucket its TTL (GT never applies to a key without one); GT then only ever extends it.
            commands.Add(database.KeyExpireAsync(bucketKey, bucketExpiry, ExpireWhen.HasNoExpiry));
            commands.Add(database.KeyExpireAsync(bucketKey, bucketExpiry, ExpireWhen.GreaterThanCurrentExpiry));
        }

        return Task.WhenAll(commands);
    }

    /// <summary>Whether an expiry moved from <paramref name="previousTtlMs"/> to <paramref name="newTtlMs"/> from now lands in a later bucket.</summary>
    public bool MovesToLaterBucket(long previousTtlMs, long newTtlMs)
    {
        if (previousTtlMs <= 0)
        {
            return true;
        }

        var now = NowMs();
        return (now + newTtlMs) / _bucketWidthMs > (now + previousTtlMs) / _bucketWidthMs;
    }

    /// <summary>The bucket keys that may hold members of a tag: from one bucket ago to the longest possible expiry.</summary>
    public IReadOnlyList<string> BucketKeysFor(string tagId)
    {
        var first = (NowMs() / _bucketWidthMs) - 1;
        var last = (NowMs() + _maxEntryLifetimeMs) / _bucketWidthMs + 1;
        var keys = new List<string>((int)Math.Min(last - first + 1, _bucketCount + 3));
        for (var bucket = first; bucket <= last; bucket++)
        {
            keys.Add(_keys.MembershipKey(tagId, bucket));
        }

        return keys;
    }

    /// <summary>Parses a member from the right, because the entry key itself may contain the separator.</summary>
    public static bool TryParse(string member, out MembershipMember parsed)
    {
        parsed = default;
        var incarnationStart = member.LastIndexOf(Separator);
        var tokenStart = incarnationStart > 0 ? member.LastIndexOf(Separator, incarnationStart - 1) : -1;
        if (member.Length < 3 || member[1] != Separator || tokenStart <= 2)
        {
            return false;
        }

        if (!VersionToken.TryParse(member.Substring(tokenStart + 1, incarnationStart - tokenStart - 1), out var token)
            || !TextEncoding.TryParseHex16(member, incarnationStart + 1, out var incarnation))
        {
            return false;
        }

        parsed = new MembershipMember(member[0], member.Substring(2, tokenStart - 2), token, incarnation);
        return true;
    }

    private long NowMs() => _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
}
