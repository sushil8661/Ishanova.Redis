namespace Ishanova.Redis.RedisCache;

/// <summary>
/// The current members of a group context, returned by <see cref="IRedisCache.GetGroupMembersAsync"/>: the keys of the
/// values that are currently servable under the group (written under its current version, not removed, expired or
/// invalidated by a tag or scope invalidation).
/// </summary>
/// <remarks>
/// Membership is recorded when an entry is written with a <c>Group</c>, and each candidate is verified with a normal
/// validated read, so the list never contains entries a read would not return. It is a point-in-time answer: entries
/// written or removed while it runs may or may not be included. Keys whose identifiers are stored only as hashes
/// (<c>HashKeys = true</c>, or keys longer than 256 UTF-8 bytes together with the tenant ID) cannot be turned back
/// into application keys; they are counted in <see cref="HashedKeyCount"/>.
/// </remarks>
public sealed class CacheGroupMembers
{
    /// <summary>Creates a result. Intended for test doubles of <see cref="IRedisCache"/>.</summary>
    /// <param name="keys">The application keys of the members.</param>
    /// <param name="hashedKeyCount">Members whose keys are stored only as hashes.</param>
    /// <param name="isComplete">Whether every member was examined (<see langword="false"/> when the limit was reached).</param>
    public CacheGroupMembers(IReadOnlyList<string> keys, int hashedKeyCount, bool isComplete)
    {
        Keys = keys ?? throw new ArgumentNullException(nameof(keys));
        HashedKeyCount = hashedKeyCount;
        IsComplete = isComplete;
    }

    /// <summary>The application keys of the group's current members, in no particular order.</summary>
    public IReadOnlyList<string> Keys { get; }

    /// <summary>Current members whose application keys cannot be recovered, because they are stored only as hashes.</summary>
    public int HashedKeyCount { get; }

    /// <summary>
    /// <see langword="false"/> when the <c>maxKeys</c> limit was reached before every candidate was examined; call again
    /// with a higher limit for the full list.
    /// </summary>
    public bool IsComplete { get; }

    /// <summary>The number of current members: <see cref="Keys"/> plus <see cref="HashedKeyCount"/>.</summary>
    public int Count => Keys.Count + HashedKeyCount;
}
