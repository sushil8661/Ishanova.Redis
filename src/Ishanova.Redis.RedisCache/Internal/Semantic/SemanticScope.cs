using System.Text;
using Ishanova.Redis.RedisCache.Internal.Compatibility;
using Ishanova.Redis.RedisCache.Internal.Keys;
using Ishanova.Redis.RedisCache.Semantic;

namespace Ishanova.Redis.RedisCache.Internal.Semantic;

/// <summary>
/// Identities of semantic documents and content (§9.12). The scope fingerprint makes tenant, model and every response-
/// affecting parameter an exact-match requirement; only the prompt is ever compared by similarity (D8).
/// </summary>
internal static class SemanticScope
{
    /// <summary>SHA-256 (hex) over the length-prefixed tenant, model ID and parameters sorted by ordinal key.</summary>
    public static string Fingerprint(string? tenant, SemanticCacheRequest request)
    {
        var builder = new StringBuilder();
        AppendField(builder, tenant ?? string.Empty);
        AppendField(builder, request.ModelId);
        if (request.Parameters is not null)
        {
            var names = new List<string>(request.Parameters.Keys);
            names.Sort(StringComparer.Ordinal);
            foreach (var name in names)
            {
                AppendField(builder, name);
                AppendField(builder, request.Parameters[name] ?? string.Empty);
            }
        }

        return TextEncoding.ToLowerHex(Hashing.Sha256(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    /// <summary>The document ID: the scope fingerprint and the normalized prompt, hashed under the tenant's tag so a tenant purge finds it.</summary>
    public static string DocumentId(string? tenant, string scopeFingerprint, string normalizedPrompt)
    {
        var builder = new StringBuilder();
        AppendField(builder, scopeFingerprint);
        AppendField(builder, normalizedPrompt);
        return KeySegmentEncoder.EncodeHashedIdentifier(tenant, Hashing.Sha256(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    /// <summary>
    /// The indexed group tag: a hash of the group name (so any name is a valid tag value), or <c>none</c> for responses
    /// without a group. Hex digits never spell <c>none</c>, so the two cannot collide.
    /// </summary>
    public static string GroupTag(string? group) =>
        group is null ? NoGroupTag : TextEncoding.ToLowerHex(Hashing.Sha256(Encoding.UTF8.GetBytes(group))).Substring(0, 32);

    public const string NoGroupTag = "none";

    /// <summary>The content ID: a hash of the stored bytes, per tenant, so identical responses are stored once per tenant.</summary>
    public static string ContentId(string? tenant, byte[] content) =>
        KeySegmentEncoder.EncodeHashedIdentifier(tenant, Hashing.Sha256(content));

    /// <summary>Length prefixes make the encoding unambiguous: no two field lists produce the same text.</summary>
    private static void AppendField(StringBuilder builder, string value) =>
        builder.Append(value.Length).Append(':').Append(value).Append(';');
}
