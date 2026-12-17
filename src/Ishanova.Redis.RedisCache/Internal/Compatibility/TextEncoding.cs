namespace Ishanova.Redis.RedisCache.Internal.Compatibility;

/// <summary>Lowercase hex and base64url encodings, which are not inbox on every target framework.</summary>
internal static class TextEncoding
{
    private const string HexDigits = "0123456789abcdef";
    private const int Hex64Length = 16;

    public static string ToLowerHex(byte[] bytes, int count)
    {
        var characters = new char[count * 2];
        for (var i = 0; i < count; i++)
        {
            characters[i * 2] = HexDigits[bytes[i] >> 4];
            characters[(i * 2) + 1] = HexDigits[bytes[i] & 0xF];
        }

        return new string(characters);
    }

    public static string ToLowerHex(byte[] bytes) => ToLowerHex(bytes, bytes.Length);

    /// <summary>Formats a 64-bit value as exactly 16 lowercase hex characters, the token format used by the Lua scripts.</summary>
    public static string ToHex16(ulong value) => value.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Parses 16 hex characters (one 64-bit value) at <paramref name="start"/> without allocating substrings (span overloads are not on every target).</summary>
    public static bool TryParseHex16(string text, int start, out ulong value)
    {
        value = 0;
        if (start < 0 || text.Length - start < Hex64Length)
        {
            return false;
        }

        for (var i = start; i < start + Hex64Length; i++)
        {
            var digit = HexDigitValue(text[i]);
            if (digit < 0)
            {
                return false;
            }

            value = (value << 4) | (uint)digit;
        }

        return true;
    }

    /// <summary>The value of a hex digit (either case), or -1.</summary>
    public static int HexDigitValue(int character) => character switch
    {
        >= '0' and <= '9' => character - '0',
        >= 'a' and <= 'f' => character - 'a' + 10,
        >= 'A' and <= 'F' => character - 'A' + 10,
        _ => -1,
    };

    /// <summary>Decodes UTF-8 without an intermediate copy where the target framework allows it.</summary>
    public static string GetUtf8String(System.Text.Encoding encoding, ReadOnlySpan<byte> bytes)
    {
#if NET8_0_OR_GREATER
        return encoding.GetString(bytes);
#else
        return encoding.GetString(bytes.ToArray());
#endif
    }

    public static string ToBase64Url(byte[] bytes)
    {
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
