using Ishanova.Redis.RedisCache.Internal.Cleanup;
using Ishanova.Redis.RedisCache.Internal.Entries;
using Ishanova.Redis.RedisCache.Internal.Keys;
using StackExchange.Redis;

namespace Ishanova.Redis.RedisCache.Internal;

/// <summary>
/// Group management queries (§9.5a): the current members of a group context and its remaining lifetime.
/// </summary>
/// <remarks>
/// Every grouped write records a membership hint in the group's expiry-bucketed sorted sets, scored by the group
/// version it was written under. Listing reads only the hints of the current version, in bounded pages
/// (ZRANGEBYSCORE ... LIMIT) bucket by bucket, and verifies each distinct candidate with the regular validated read, so
/// removed, expired, replaced or otherwise invalidated entries are never reported. It stops once the limit is reached, so
/// the cost follows the limit rather than the group's size: O(B + M) commands for B buckets and M candidates examined.
/// A management operation, not a request-path one.
/// </remarks>
internal sealed class GroupMembership
{
    /// <summary>Candidates verified per pipelined round trip.</summary>
    private const int VerificationBatchSize = 256;

    /// <summary>The smallest candidate page, so a limit of one still tolerates a few invalid or duplicate hints per round trip.</summary>
    private const int MinCandidatePageSize = 16;

    private static readonly IReadOnlyList<string> s_noTags = Array.Empty<string>();

    private readonly CacheContext _context;
    private long _candidatesRead;

    public GroupMembership(CacheContext context)
    {
        _context = context;
    }

    public async ValueTask<CacheGroupMembers> ListAsync(string? tenant, string group, int maxKeys, CancellationToken cancellationToken)
    {
        var groupId = _context.Keys.GroupId(tenant, group);
        var groupKey = _context.Keys.GroupKey(groupId);
        var value = await _context.Redis
            .RunOrThrowAsync("group-members", database => database.StringGetAsync(groupKey), cancellationToken)
            .ConfigureAwait(false);
        if (!VersionKeyValue.TryParse((string?)value, out var version))
        {
            // No group context: nothing can be a member.
            return new CacheGroupMembers(Array.Empty<string>(), 0, isComplete: true);
        }

        // Candidates are read in bounded pages and verified page by page, so a small limit reads few candidates instead
        // of every hint of the group (P2-15). Duplicates across buckets are skipped.
        var buckets = _context.Membership.BucketKeysFor(groupId);
        var pageSize = Math.Min(Math.Max(maxKeys, MinCandidatePageSize), VerificationBatchSize);
        var found = new MemberCollector(maxKeys);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var batch = new List<EntryKeys>(pageSize);
        var complete = true;
        foreach (var bucket in buckets)
        {
            for (long offset = 0; complete; )
            {
                var start = offset;
                var page = await _context.Redis
                    .RunOrThrowAsync("group-members", database => database.SortedSetRangeByScoreAsync(bucket, version.Current.Counter, version.Current.Counter, Exclude.None, Order.Ascending, start, pageSize), cancellationToken)
                    .ConfigureAwait(false);
                offset += page.Length;
                Interlocked.Add(ref _candidatesRead, page.Length);
                foreach (var member in page)
                {
                    if (found.IsFull)
                    {
                        // The limit is reached with a candidate left unexamined.
                        complete = false;
                        break;
                    }

                    if (MembershipIndex.TryParse((string?)member ?? string.Empty, out var parsed)
                        && parsed.Kind == MembershipIndex.EntryKind
                        && parsed.TagIncarnation == version.Current.Incarnation
                        && seen.Add(parsed.Key)
                        && _context.Keys.TryParseEntryKey(tenant, parsed.Key, out var entryKeys))
                    {
                        batch.Add(entryKeys);
                    }
                }

                await VerifyAsync(batch, groupId, found, cancellationToken).ConfigureAwait(false);
                batch.Clear();
                if (page.Length < pageSize)
                {
                    break;
                }
            }

            if (!complete)
            {
                break;
            }
        }

        return new CacheGroupMembers(found.Keys, found.Hashed, isComplete: complete && !found.Truncated);
    }

    /// <summary>Membership hints read so far by listings (diagnostics; the regression test of bounded paging reads it).</summary>
    internal long CandidatesRead => Interlocked.Read(ref _candidatesRead);

    /// <summary>
    /// The remaining lifetime of a group context: for a context with a fixed <c>GroupExpiration</c>, the time until it
    /// (and with it every member) expires; for a renewing context, the time until it would expire if no entry captured
    /// it again. <see langword="null"/> when the context does not exist.
    /// </summary>
    public async ValueTask<TimeSpan?> GetTimeToLiveAsync(string? tenant, string group, CancellationToken cancellationToken)
    {
        var groupKey = _context.Keys.GroupKey(_context.Keys.GroupId(tenant, group));
        var pttl = await _context.Redis
            .RunOrThrowAsync("group-ttl", async database => (long)await database.ExecuteAsync("PTTL", (RedisKey)groupKey).ConfigureAwait(false), cancellationToken)
            .ConfigureAwait(false);
        return pttl > 0 ? TimeSpan.FromMilliseconds(pttl) : null;
    }

    /// <summary>Reads each candidate with full validation (one pipelined round trip) and collects the live values of this group.</summary>
    private async Task VerifyAsync(List<EntryKeys> batch, string groupId, MemberCollector found, CancellationToken cancellationToken)
    {
        if (batch.Count == 0 || found.IsFull)
        {
            return;
        }

        var reads = await _context.Redis.RunOrThrowAsync("group-members", async database =>
        {
            var pending = new Task<RawEntryRead>[batch.Count];
            for (var i = 0; i < pending.Length; i++)
            {
                pending[i] = _context.Reader.ReadRawAsync(database, batch[i], s_noTags);
            }

            return await Task.WhenAll(pending).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

        var i = 0;
        for (; i < reads.Length && !found.IsFull; i++)
        {
            if (reads[i].LiveEnvelope is { Kind: EntryKind.Value } envelope
                && reads[i].Validity == SnapshotValidity.Current
                && envelope.Snapshot.Group is { } group
                && string.Equals(group.TagId, groupId, StringComparison.Ordinal))
            {
                found.Add(batch[i].UserKey);
            }
        }

        if (i < reads.Length)
        {
            found.Truncated = true;
        }
    }

    /// <summary>Collects member keys up to the caller's limit; an empty user key means the identifier is hashed.</summary>
    private sealed class MemberCollector
    {
        private readonly int _limit;

        public MemberCollector(int limit)
        {
            _limit = limit;
        }

        public List<string> Keys { get; } = new();

        public int Hashed { get; private set; }

        /// <summary>Set when the limit stopped verification with candidates left over.</summary>
        public bool Truncated { get; set; }

        public bool IsFull => Keys.Count + Hashed >= _limit;

        public void Add(string userKey)
        {
            if (userKey.Length == 0)
            {
                Hashed++;
            }
            else
            {
                Keys.Add(userKey);
            }
        }
    }
}
