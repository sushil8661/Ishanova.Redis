using System.Security.Cryptography;
using Ishanova.Redis.RedisCache.Internal.Compatibility;

namespace Ishanova.Redis.RedisCache.Internal.Entries;

/// <summary>
/// A version token (incarnation, counter) of an entry, semantic document, tag or epoch (ARCHITECTURE.md §7.0).
/// Tokens are compared for equality only, never by order.
/// </summary>
internal readonly struct VersionToken : IEquatable<VersionToken>
{
    /// <summary>Text length of "&lt;16 hex&gt;:&lt;16 hex&gt;".</summary>
    public const int TextLength = 33;

    private const int HexLength = 16;

    private static readonly RandomNumberGenerator s_random = RandomNumberGenerator.Create();

    public VersionToken(ulong incarnation, long counter)
    {
        Incarnation = incarnation;
        Counter = counter;
    }

    public ulong Incarnation { get; }

    public long Counter { get; }

    /// <summary>All-zero token, used for "no tenant epoch" in root entries.</summary>
    public bool IsNone => Incarnation == 0 && Counter == 0;

    /// <summary>
    /// A fresh random incarnation (16 hex characters), passed to every script that may create a versioned key.
    /// Random rather than clock-based, so a recreated key never repeats earlier tokens (§7.0).
    /// </summary>
    public static string NewIncarnation()
    {
        var bytes = new byte[8];
        s_random.GetBytes(bytes);
        return TextEncoding.ToLowerHex(bytes);
    }

    public static bool TryParse(string? text, out VersionToken token)
    {
        token = default;
        if (text is null || text.Length != TextLength || text[HexLength] != ':')
        {
            return false;
        }

        if (!TextEncoding.TryParseHex16(text, 0, out var incarnation) || !TextEncoding.TryParseHex16(text, HexLength + 1, out var counter))
        {
            return false;
        }

        token = new VersionToken(incarnation, (long)counter);
        return true;
    }

    /// <summary>Formats as the Lua scripts do: lowercase "&lt;incarnation&gt;:&lt;counter&gt;".</summary>
    public override string ToString() => TextEncoding.ToHex16(Incarnation) + ":" + TextEncoding.ToHex16((ulong)Counter);

    public bool Equals(VersionToken other) => Incarnation == other.Incarnation && Counter == other.Counter;

    public override bool Equals(object? obj) => obj is VersionToken other && Equals(other);

    public override int GetHashCode() => Incarnation.GetHashCode() ^ Counter.GetHashCode();

    public static bool operator ==(VersionToken left, VersionToken right) => left.Equals(right);

    public static bool operator !=(VersionToken left, VersionToken right) => !left.Equals(right);
}
