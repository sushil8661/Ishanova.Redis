using System.Text;
using Ishanova.Redis.RedisCache.Internal.Compatibility;

namespace Ishanova.Redis.RedisCache.Internal.Entries;

/// <summary>
/// Writes the token assigned by <c>entry_write.lua</c> into a local copy of the envelope, so the L1 copy matches what
/// Redis stores. The created-at field stays zero locally; it is only used for sliding touches, which L1 never sends.
/// </summary>
internal static class EnvelopeTokenPatch
{
    public static byte[] WithToken(byte[] envelope, VersionToken token)
    {
        var copy = (byte[])envelope.Clone();
        var incarnation = Encoding.ASCII.GetBytes(TextEncoding.ToHex16(token.Incarnation));
        var counter = Encoding.ASCII.GetBytes(TextEncoding.ToHex16((ulong)token.Counter));
        Buffer.BlockCopy(incarnation, 0, copy, EnvelopeLayout.IncarnationOffset, EnvelopeLayout.HexFieldLength);
        Buffer.BlockCopy(counter, 0, copy, EnvelopeLayout.CounterOffset, EnvelopeLayout.HexFieldLength);
        return copy;
    }
}
