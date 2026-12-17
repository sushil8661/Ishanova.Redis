using System.Globalization;
using System.Text;
using Ishanova.Redis.RedisCache.Internal.Compatibility;

namespace Ishanova.Redis.RedisCache.Internal.Keys;

/// <summary>
/// Encodes scope segments and identifiers (ARCHITECTURE.md §6.1). The encodings are length-prefixed so that
/// different inputs can never produce the same key, and they are identical on every target framework.
/// </summary>
internal static class KeySegmentEncoder
{
    /// <summary>Longest readable identifier, in UTF-8 bytes; longer ones are hashed to bound key size.</summary>
    private const int MaxReadableIdentifierBytes = 256;

    /// <summary>Base64url characters of SHA-256(tenant) kept in hashed identifiers so a tenant's hashed keys can be selected by SCAN MATCH.</summary>
    private const int TenantTagLength = 12;

    /// <summary>Tenant tag of root (non-tenant) identifiers.</summary>
    private const string RootTenantTag = "-";

    private const int MaxNameLength = 64;

    /// <summary>
    /// Encodes (tenant, value) as <c>r:&lt;tenantLength&gt;:&lt;tenant&gt;:&lt;value&gt;</c> when short and printable,
    /// otherwise as <c>h:&lt;tenantTag&gt;:&lt;base64url(SHA-256(tenant ‖ 0x00 ‖ value))&gt;</c>.
    /// </summary>
    /// <param name="tenant">The tenant, or <see langword="null"/> for root identifiers.</param>
    /// <param name="value">The key or tag as passed by the application.</param>
    /// <param name="alwaysHash">When <see langword="true"/> (the <c>HashKeys</c> option), readable identifiers are never used, so keys and tenant IDs never appear in Redis key names.</param>
    public static string EncodeIdentifier(string? tenant, string value, bool alwaysHash = false)
    {
        var tenantText = tenant ?? string.Empty;
        if (!alwaysHash && IsReadable(tenantText, value))
        {
            return "r:" + tenantText.Length.ToString(CultureInfo.InvariantCulture) + ":" + tenantText + ":" + value;
        }

        var tenantBytes = Encoding.UTF8.GetBytes(tenantText);
        var valueBytes = Encoding.UTF8.GetBytes(value);
        var input = new byte[tenantBytes.Length + 1 + valueBytes.Length];
        Buffer.BlockCopy(tenantBytes, 0, input, 0, tenantBytes.Length);
        Buffer.BlockCopy(valueBytes, 0, input, tenantBytes.Length + 1, valueBytes.Length);
        return "h:" + TenantTag(tenant) + ":" + TextEncoding.ToBase64Url(Hashing.Sha256(input));
    }

    /// <summary>
    /// Recovers the application's key from a readable identifier (<c>r:&lt;tenantLength&gt;:&lt;tenant&gt;:&lt;value&gt;</c>).
    /// Hashed identifiers cannot be reversed and return <see langword="false"/>.
    /// </summary>
    public static bool TryDecodeReadable(string id, out string value) => TryDecodeReadable(id, out _, out value);

    /// <summary>Recovers the tenant (empty for root) and the application's key from a readable identifier.</summary>
    public static bool TryDecodeReadable(string id, out string tenant, out string value)
    {
        tenant = string.Empty;
        value = string.Empty;
        if (!id.StartsWith("r:", StringComparison.Ordinal))
        {
            return false;
        }

        var lengthEnd = id.IndexOf(':', 2);
        if (lengthEnd < 3 || lengthEnd > 8)
        {
            return false;
        }

        var tenantLength = 0;
        for (var i = 2; i < lengthEnd; i++)
        {
            if (id[i] is < '0' or > '9')
            {
                return false;
            }

            tenantLength = (tenantLength * 10) + (id[i] - '0');
        }

        var valueStart = lengthEnd + 1 + tenantLength + 1;
        if (valueStart > id.Length || id[valueStart - 1] != ':')
        {
            return false;
        }

        tenant = id.Substring(lengthEnd + 1, tenantLength);
        value = id.Substring(valueStart);
        return true;
    }

    /// <summary>Hashed form with a precomputed digest (semantic document and content IDs).</summary>
    public static string EncodeHashedIdentifier(string? tenant, byte[] digest) =>
        "h:" + TenantTag(tenant) + ":" + TextEncoding.ToBase64Url(digest);

    /// <summary>Selects a tenant's hashed keys in SCAN MATCH; isolation itself comes from the full hash.</summary>
    public static string TenantTag(string? tenant)
    {
        if (string.IsNullOrEmpty(tenant))
        {
            return RootTenantTag;
        }

        return TextEncoding.ToBase64Url(Hashing.Sha256(Encoding.UTF8.GetBytes(tenant))).Substring(0, TenantTagLength);
    }

    /// <summary>
    /// Builds the scope segment: <c>a&lt;len&gt;-&lt;ApplicationId&gt;-&lt;Namespace&gt;</c> (isolated) or
    /// <c>s&lt;len&gt;-&lt;SharedScopeName&gt;-&lt;Namespace&gt;</c> (shared). The mode letter keeps the two key spaces disjoint, the
    /// length prefix makes the name and namespace unambiguous, and the namespace separates caches in both modes.
    /// </summary>
    public static string BuildScopeSegment(CacheSharing sharing, string? applicationId, string @namespace, string? sharedScopeName)
    {
        if (sharing == CacheSharing.Shared)
        {
            var scope = sharedScopeName ?? string.Empty;
            return "s" + scope.Length.ToString(CultureInfo.InvariantCulture) + "-" + scope + "-" + @namespace;
        }

        var application = applicationId ?? string.Empty;
        return "a" + application.Length.ToString(CultureInfo.InvariantCulture) + "-" + application + "-" + @namespace;
    }

    /// <summary>Validates names used in scope segments: <c>[A-Za-z0-9_-]{1,64}</c>.</summary>
    public static bool IsValidName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name!.Length > MaxNameLength)
        {
            return false;
        }

        foreach (var character in name)
        {
            if (!IsNameCharacter(character))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Turns a host application name (which may contain '.', spaces, …) into a valid ApplicationId.</summary>
    public static string? SanitizeApplicationName(string? applicationName)
    {
        if (string.IsNullOrWhiteSpace(applicationName))
        {
            return null;
        }

        var builder = new StringBuilder(Math.Min(applicationName!.Length, MaxNameLength));
        foreach (var character in applicationName)
        {
            if (builder.Length == MaxNameLength)
            {
                break;
            }

            builder.Append(IsNameCharacter(character) ? character : '-');
        }

        return builder.ToString();
    }

    /// <summary>Escapes Redis glob special characters so user text matches literally in SCAN MATCH.</summary>
    public static string EscapeGlob(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            if (character is '*' or '?' or '[' or ']' or '\\')
            {
                builder.Append('\\');
            }

            builder.Append(character);
        }

        return builder.ToString();
    }

    private static bool IsReadable(string tenant, string value)
    {
        if (Encoding.UTF8.GetByteCount(tenant) + Encoding.UTF8.GetByteCount(value) > MaxReadableIdentifierBytes)
        {
            return false;
        }

        return IsPrintableWithoutBraces(tenant) && IsPrintableWithoutBraces(value);
    }

    private static bool IsPrintableWithoutBraces(string text)
    {
        foreach (var character in text)
        {
            if (character is '{' or '}' || char.IsControl(character))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsNameCharacter(char character) =>
        character is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '-';
}
