using System.Globalization;
using System.Runtime.InteropServices;
using Ishanova.Redis.RedisCache.Internal.Diagnostics;
using StackExchange.Redis;

namespace Ishanova.Redis.RedisCache.Internal.Semantic;

/// <summary>A KNN candidate returned by the search module.</summary>
internal sealed class SemanticCandidate
{
    public SemanticCandidate(string documentKey, string? contentKey, string? version, byte[]? metadata, double similarity, string? prompt = null)
    {
        Prompt = prompt;
        DocumentKey = documentKey;
        ContentKey = contentKey;
        Version = version;
        Metadata = metadata;
        Similarity = similarity;
    }

    public string DocumentKey { get; }

    public string? ContentKey { get; }

    public string? Version { get; }

    public byte[]? Metadata { get; }

    /// <summary>1 − cosine distance.</summary>
    public double Similarity { get; }

    /// <summary>The stored prompt, when the cache does not hash keys.</summary>
    public string? Prompt { get; }
}

/// <summary>
/// The scope's vector index (§9.12): one index per scope (application or shared name, and namespace), so a search can
/// only return the caller's scope; the tenant, model and parameters are filtered by the exact scope-hash tag, and the
/// logical group by the group tag. Only documents with a vector are indexed (FILTER), so exact-only responses cost the
/// index nothing. Commands go through <c>ExecuteAsync</c>, so the search
/// client library is not a dependency.
/// </summary>
internal sealed class SemanticIndex
{
    private const string IndexExistsError = "Index already exists";
    private const string DimensionAttribute = "dim";

    private readonly CacheContext _context;
    private readonly SemanticCacheOptions _options;
    private volatile string? _configurationError;
    private Task? _ready;

    public SemanticIndex(CacheContext context, SemanticCacheOptions options)
    {
        _context = context;
        _options = options;
    }

    /// <summary>
    /// Ensures the index exists, once per process. A failed attempt (for example while Redis is down) is retried by the next
    /// caller, so an index that could not be created at startup is created on first use.
    /// </summary>
    public Task EnsureReadyAsync()
    {
        var ready = Volatile.Read(ref _ready);
        if (ready is null || ready.IsFaulted || ready.IsCanceled)
        {
            ready = EnsureCreatedAsync();
            Volatile.Write(ref _ready, ready);
        }

        return ready;
    }

    /// <summary>Creates the index if missing (idempotent) and verifies the dimension of an existing one.</summary>
    private async Task EnsureCreatedAsync()
    {
        var keys = _context.Keys;
        var multiplexer = await _context.Connection.GetAsync().ConfigureAwait(false);
        var database = multiplexer.GetDatabase();
        try
        {
            await database.ExecuteAsync(
                "FT.CREATE",
                keys.SemanticIndexName, "ON", "HASH", "PREFIX", 1, keys.SemanticDocumentPrefix,
                "FILTER", "exists(@vec)",
                "SCHEMA",
                "scope", "TAG",
                "grp", "TAG",
                "vec", "VECTOR", "HNSW", 10,
                "TYPE", "FLOAT32",
                "DIM", _options.Dimensions,
                "DISTANCE_METRIC", "COSINE",
                "M", _options.HnswM,
                "EF_CONSTRUCTION", _options.HnswEfConstruction).ConfigureAwait(false);
        }
        catch (RedisServerException exception) when (exception.Message.Contains(IndexExistsError))
        {
            var info = await database.ExecuteAsync("FT.INFO", keys.SemanticIndexName).ConfigureAwait(false);
            var dimension = FindAttributeValue(info, DimensionAttribute);
            if (dimension is not null && dimension != _options.Dimensions.ToString(CultureInfo.InvariantCulture))
            {
                _configurationError = "The semantic index " + keys.SemanticIndexName + " has dimension " + dimension
                    + " but SemanticCacheOptions.Dimensions is " + _options.Dimensions + ".";
                Log.CapabilityCheckFailed(_context.Logger, _context.Name, _configurationError);
                return;
            }
        }

        Log.SemanticIndexReady(_context.Logger, _context.Name, keys.SemanticIndexName);
    }

    /// <summary>Throws when the existing index is incompatible with the configuration.</summary>
    public void ThrowIfMisconfigured()
    {
        if (_configurationError is { } error)
        {
            throw new CacheConfigurationException(error);
        }
    }

    /// <summary>The <paramref name="count"/> nearest documents of one scope fingerprint and one group, nearest first.</summary>
    public async Task<IReadOnlyList<SemanticCandidate>> SearchAsync(IDatabaseAsync database, string scopeFingerprint, string groupTag, byte[] vector, int count)
    {
        var query = "(@scope:{" + scopeFingerprint + "} @grp:{" + groupTag + "})=>[KNN " + count.ToString(CultureInfo.InvariantCulture) + " @vec $v AS dist]";
        var reply = await database.ExecuteAsync(
            "FT.SEARCH",
            _context.Keys.SemanticIndexName, query,
            "PARAMS", 2, "v", vector,
            "SORTBY", "dist",
            "LIMIT", 0, count,
            "RETURN", 5, "content", "ver", "meta", "dist", "prompt",
            "DIALECT", 2).ConfigureAwait(false);
        return ParseCandidates(reply);
    }

    /// <summary>Converts an embedding to the FLOAT32 little-endian blob the index expects.</summary>
    public static byte[] ToBlob(ReadOnlySpan<float> vector)
    {
        var bytes = MemoryMarshal.AsBytes(vector).ToArray();
        if (!BitConverter.IsLittleEndian)
        {
            for (var i = 0; i < bytes.Length; i += sizeof(float))
            {
                Array.Reverse(bytes, i, sizeof(float));
            }
        }

        return bytes;
    }

    /// <summary>
    /// Parses an <c>FT.SEARCH</c> reply. Its layout depends on the protocol the application's connection uses
    /// (<c>protocol=resp3</c>, the default from StackExchange.Redis 3.x), not on this library.
    /// </summary>
    internal static List<SemanticCandidate> ParseCandidates(RedisResult reply)
    {
        var candidates = new List<SemanticCandidate>();
        if (reply.Resp3Type == ResultType.Map)
        {
            AddResp3Candidates(reply, candidates);
        }
        else
        {
            AddResp2Candidates(reply, candidates);
        }

        return candidates;
    }

    /// <summary>RESP2: <c>[total, key1, [field, value, …], key2, […], …]</c>.</summary>
    private static void AddResp2Candidates(RedisResult reply, List<SemanticCandidate> candidates)
    {
        var items = (RedisResult[]?)reply;
        if (items is null)
        {
            return;
        }

        for (var i = 1; i + 1 < items.Length; i += 2)
        {
            AddCandidate((string?)items[i], (RedisResult[]?)items[i + 1], candidates);
        }
    }

    /// <summary>RESP3: <c>{ results: [ { id: key1, extra_attributes: { field: value, … }, … }, … ], total_results: n, … }</c>.</summary>
    private static void AddResp3Candidates(RedisResult reply, List<SemanticCandidate> candidates)
    {
        var results = FindMapValue(reply, "results");
        if (results is null || results.Resp2Type != ResultType.Array)
        {
            return;
        }

        foreach (var result in (RedisResult[])results!)
        {
            var documentKey = (string?)FindMapValue(result, "id");
            var fields = FindMapValue(result, "extra_attributes");
            AddCandidate(documentKey, fields is null ? null : (RedisResult[]?)fields, candidates);
        }
    }

    /// <summary>Adds a candidate from its returned fields; one without a distance is not a KNN match and is skipped.</summary>
    private static void AddCandidate(string? documentKey, RedisResult[]? fields, List<SemanticCandidate> candidates)
    {
        if (documentKey is null || fields is null)
        {
            return;
        }

        string? content = null;
        string? version = null;
        byte[]? metadata = null;
        double? distance = null;
        string? prompt = null;
        for (var f = 0; f + 1 < fields.Length; f += 2)
        {
            switch ((string?)fields[f])
            {
                case "content":
                    content = (string?)fields[f + 1];
                    break;
                case "ver":
                    version = (string?)fields[f + 1];
                    break;
                case "meta":
                    metadata = (byte[]?)fields[f + 1];
                    break;
                case "prompt":
                    prompt = (string?)fields[f + 1];
                    break;
                case "dist":
                    distance = double.TryParse((string?)fields[f + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
                    break;
            }
        }

        if (distance is double value)
        {
            candidates.Add(new SemanticCandidate(documentKey, content, version, metadata, 1.0 - value, prompt));
        }
    }

    /// <summary>Returns the value for <paramref name="name"/> in a RESP3 map (read as alternating names and values).</summary>
    private static RedisResult? FindMapValue(RedisResult map, string name)
    {
        if (map.Resp3Type != ResultType.Map)
        {
            return null;
        }

        var items = (RedisResult[])map!;
        for (var i = 0; i + 1 < items.Length; i += 2)
        {
            if (string.Equals((string?)items[i], name, StringComparison.Ordinal))
            {
                return items[i + 1];
            }
        }

        return null;
    }

    /// <summary>Finds the value following an attribute name anywhere in a nested reply (FT.INFO's layout varies by module version).</summary>
    private static string? FindAttributeValue(RedisResult result, string name)
    {
        if (result.Resp2Type != ResultType.Array)
        {
            return null;
        }

        var items = (RedisResult[])result!;
        for (var i = 0; i < items.Length; i++)
        {
            if (items[i].Resp2Type == ResultType.Array)
            {
                var nested = FindAttributeValue(items[i], name);
                if (nested is not null)
                {
                    return nested;
                }
            }
            else if (i + 1 < items.Length && string.Equals((string?)items[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return (string?)items[i + 1];
            }
        }

        return null;
    }
}
