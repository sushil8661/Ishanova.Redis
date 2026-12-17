using Ishanova.Redis.RedisCache.Internal.Coordination;
using Ishanova.Redis.RedisCache.Internal.Entries;
using Ishanova.Redis.RedisCache.Internal.Scripts;
using StackExchange.Redis;

namespace Ishanova.Redis.RedisCache.Internal.Semantic;

/// <summary>A semantic document as read from Redis, together with the state a later write must expect.</summary>
internal sealed class SemanticDocument
{
    public static readonly SemanticDocument Missing = new(EntryState.Absent, default, null, null);

    public SemanticDocument(EntryState observed, VersionToken version, string? contentKey, byte[]? metadata, string? groupTag = null, string? prompt = null)
    {
        GroupTag = groupTag;
        Prompt = prompt;
        Observed = observed;
        Version = version;
        ContentKey = contentKey;
        Metadata = metadata;
    }

    public EntryState Observed { get; }

    public VersionToken Version { get; }

    public string? ContentKey { get; }

    public byte[]? Metadata { get; }

    /// <summary>The indexed group tag; <see langword="null"/> for documents written before groups were indexed.</summary>
    public string? GroupTag { get; }

    /// <summary>The stored prompt, when the cache does not hash keys.</summary>
    public string? Prompt { get; }

    public bool Exists => ContentKey is not null && Metadata is not null;
}

/// <summary>
/// Commands on semantic documents, tombstones and deduplicated content (§9.12). Documents and their tombstones share a
/// hash slot; content is addressed by hash and immutable, so it is never deleted directly.
/// </summary>
internal sealed class SemanticStore
{
    private const string ContentField = "content";
    private const string MetadataField = "meta";
    private const string VersionField = "ver";
    private const string GroupField = "grp";
    private const string PromptField = "prompt";
    private const string ScopeField = "scope";

    private readonly CacheContext _context;

    public SemanticStore(CacheContext context)
    {
        _context = context;
    }

    /// <summary>Reads the document and its tombstone in one round trip, mirroring <c>read_semantic_state</c> in Lua.</summary>
    public async Task<SemanticDocument> ReadAsync(IDatabaseAsync database, string documentId)
    {
        var documentRead = database.HashGetAllAsync(_context.Keys.SemanticDocumentKey(documentId));
        var tombstoneRead = database.StringGetAsync(_context.Keys.SemanticTombstoneKey(documentId));
        HashEntry[] fields;
        string? tombstone;
        try
        {
            fields = await documentRead.ConfigureAwait(false);
            tombstone = (string?)await tombstoneRead.ConfigureAwait(false);
        }
        catch (RedisServerException exception) when (exception.Message.StartsWith("WRONGTYPE", StringComparison.Ordinal))
        {
            // Another client stored a different data type at the document or tombstone key: foreign, never touched (G-E8).
            _ = tombstoneRead.ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
            return new SemanticDocument(EntryState.Foreign, default, null, null);
        }

        if (tombstone is not null && !VersionToken.TryParse(tombstone, out _))
        {
            return new SemanticDocument(EntryState.Foreign, default, null, null);
        }

        if (fields.Length > 0)
        {
            string? version = null;
            string? contentKey = null;
            byte[]? metadata = null;
            string? groupTag = null;
            string? prompt = null;
            foreach (var field in fields)
            {
                switch ((string?)field.Name)
                {
                    case VersionField:
                        version = field.Value;
                        break;
                    case ContentField:
                        contentKey = field.Value;
                        break;
                    case MetadataField:
                        metadata = field.Value;
                        break;
                    case GroupField:
                        groupTag = field.Value;
                        break;
                    case PromptField:
                        prompt = field.Value;
                        break;
                }
            }

            if (VersionToken.TryParse(version, out var token))
            {
                return new SemanticDocument(EntryState.FromToken(token), token, contentKey, metadata, groupTag, prompt);
            }

            // Mirrors read_semantic_state: a hash with the library's fields but an unreadable version is a corrupted
            // document of ours (replaceable); anything else is foreign data.
            var ours = contentKey is not null && Array.Exists(fields, field => (string?)field.Name == ScopeField);
            return new SemanticDocument(ours ? EntryState.Invalid : EntryState.Foreign, default, null, null);
        }

        if (tombstone is null)
        {
            return SemanticDocument.Missing;
        }

        return VersionToken.TryParse(tombstone, out var tombstoneToken)
            ? new SemanticDocument(EntryState.FromToken(tombstoneToken), default, null, null)
            : new SemanticDocument(EntryState.Foreign, default, null, null);
    }

    public static Task<RedisValue> GetContentAsync(IDatabaseAsync database, string contentKey) => database.StringGetAsync(contentKey);

    /// <summary>Writes content first, then the document (§9.12 write order), so a visible document never lacks content for long.</summary>
    /// <returns>Whether it was written, the new token, and whether the key holds foreign data (never overwritten).</returns>
    public async Task<(bool Written, VersionToken Token, bool Foreign, bool TimedOut)> WriteAsync(
        IDatabaseAsync database,
        string documentId,
        EntryState expected,
        long ttlMs,
        string scopeFingerprint,
        string contentKey,
        byte[] content,
        byte[] metadata,
        byte[]? vector,
        string groupTag,
        string? prompt,
        LoadDeadline deadline)
    {
        if (deadline.Expired)
        {
            return (false, default, false, true);
        }

        // Content outlives the document: it is shared and only ever extended (PEXPIRE GT).
        var contentTtlMs = ttlMs + (long)_context.Options.LeaseSafetyMargin.TotalMilliseconds;
        await LuaScripts.EvaluateAsync(database, LuaScripts.ContentPut, new RedisKey[] { contentKey }, new RedisValue[] { content, contentTtlMs }).ConfigureAwait(false);

        if (deadline.Expired)
        {
            return (false, default, false, true);
        }

        var reply = await LuaScripts.EvaluateAsync(
            database,
            LuaScripts.SemanticWrite,
            new RedisKey[] { _context.Keys.SemanticDocumentKey(documentId), _context.Keys.SemanticTombstoneKey(documentId) },
            new RedisValue[]
            {
                expected.ScriptArgument,
                VersionToken.NewIncarnation(),
                ttlMs,
                scopeFingerprint,
                contentKey,
                metadata,
                vector ?? Array.Empty<byte>(),
                groupTag,
                prompt ?? string.Empty,
                FenceTtlMs(ttlMs),
            }).ConfigureAwait(false);
        var parts = ScriptReplies.Array(reply, 2);
        return (long)parts[0] == 1
            ? (true, ScriptReplies.ParseToken(parts[1]), false, false)
            : (false, default, (string?)parts[1] == EntryState.Foreign.ScriptArgument, false);
    }

    /// <summary>Replaces the document with a tombstone. Returns <see langword="null"/> when the key holds foreign data, which is left untouched.</summary>
    public async Task<VersionToken?> RemoveAsync(IDatabaseAsync database, string documentId)
    {
        var reply = await LuaScripts.EvaluateAsync(
            database,
            LuaScripts.SemanticRemove,
            new RedisKey[] { _context.Keys.SemanticDocumentKey(documentId), _context.Keys.SemanticTombstoneKey(documentId) },
            new RedisValue[] { VersionToken.NewIncarnation(), _context.TombstoneTtlMs }).ConfigureAwait(false);
        var text = (string?)reply;
        return string.IsNullOrEmpty(text) ? null : ScriptReplies.ParseToken(text);
    }

    /// <summary>Replaces the document with a tombstone carrying its own token, if it still holds <paramref name="expected"/>.</summary>
    public Task<RedisResult> DeleteIfVersion(IDatabaseAsync database, string documentKey, VersionToken expected)
    {
        var documentId = DocumentIdOf(documentKey) ?? throw new ArgumentException("Not a semantic document key.", nameof(documentKey));
        return LuaScripts.EvaluateAsync(
            database,
            LuaScripts.SemanticDeleteIfVersion,
            new RedisKey[] { documentKey, _context.Keys.SemanticTombstoneKey(documentId) },
            new RedisValue[] { expected.ToString(), _context.TombstoneTtlMs });
    }

    /// <summary>
    /// Sets a document's TTL if it still holds <paramref name="version"/>. The shared content is extended first, never
    /// shortened (PEXPIRE GT), so the document cannot outlive it.
    /// </summary>
    public async Task<bool> ExpireAsync(IDatabaseAsync database, string documentKey, VersionToken version, string contentKey, long ttlMs)
    {
        var contentTtlMs = ttlMs + (long)_context.Options.LeaseSafetyMargin.TotalMilliseconds;
        await database.ExecuteAsync("PEXPIRE", (RedisKey)contentKey, contentTtlMs, "GT").ConfigureAwait(false);
        var reply = await LuaScripts.EvaluateAsync(
            database,
            LuaScripts.SemanticExpire,
            new RedisKey[] { documentKey, _context.Keys.SemanticTombstoneKey(DocumentIdOf(documentKey)!) },
            new RedisValue[] { version.ToString(), ttlMs, FenceTtlMs(ttlMs) }).ConfigureAwait(false);
        return (long)reply == 1;
    }

    /// <summary>Replays a journaled remove after failover (§12.3.1); throws if it cannot be confirmed.</summary>
    public Task ReplayRemoveAsync(string documentId) =>
        _context.Redis.RunOrThrowAsync("replay-semantic-remove", database => RemoveAsync(database, documentId), CancellationToken.None).AsTask();

    /// <summary>The version fence outlives the document by the consistency window (P1-03).</summary>
    private long FenceTtlMs(long documentTtlMs) => documentTtlMs + _context.TombstoneTtlMs;

    /// <summary>Extracts the document ID from a document key (<c>…{id}</c>).</summary>
    public static string? DocumentIdOf(string documentKey)
    {
        var open = documentKey.LastIndexOf('{');
        return open >= 0 && documentKey[documentKey.Length - 1] == '}'
            ? documentKey.Substring(open + 1, documentKey.Length - open - 2)
            : null;
    }
}
