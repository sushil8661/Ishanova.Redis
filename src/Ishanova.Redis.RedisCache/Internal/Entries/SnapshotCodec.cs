using System.Text;

namespace Ishanova.Redis.RedisCache.Internal.Entries;

/// <summary>Encodes the version snapshot shared by entry envelopes and semantic document metadata.</summary>
/// <remarks>
/// Layout: scope-epoch token, tenant-epoch token, tag count, tags (UTF-8 identifier with a uint16 length, token), then a
/// group flag byte (0 none, 1 present) followed by the group's identifier and token.
/// </remarks>
internal static class SnapshotCodec
{
    /// <summary>Fixed bytes: two epoch tokens, the tag count and the group flag.</summary>
    private const int FixedLength = (2 * EnvelopeLayout.BinaryTokenLength) + 2;

    private const int MaxTags = byte.MaxValue;
    private const byte NoGroup = 0;
    private const byte HasGroup = 1;

    /// <summary>Encodes tag and group identifiers once, so the size can be computed before writing.</summary>
    public static EncodedSnapshotIds EncodeIds(VersionSnapshot snapshot)
    {
        var tags = snapshot.Tags;
        if (tags.Count > MaxTags)
        {
            throw new ArgumentException("An entry cannot carry more than " + MaxTags + " tags.", nameof(snapshot));
        }

        var encodedTags = new byte[tags.Count][];
        for (var i = 0; i < tags.Count; i++)
        {
            encodedTags[i] = EncodeId(tags[i].TagId);
        }

        var encodedGroup = snapshot.Group is { } group ? EncodeId(group.TagId) : null;
        return new EncodedSnapshotIds(encodedTags, encodedGroup);
    }

    public static int GetLength(EncodedSnapshotIds ids)
    {
        var length = FixedLength;
        foreach (var tagId in ids.Tags)
        {
            length += sizeof(ushort) + tagId.Length + EnvelopeLayout.BinaryTokenLength;
        }

        if (ids.Group is not null)
        {
            length += sizeof(ushort) + ids.Group.Length + EnvelopeLayout.BinaryTokenLength;
        }

        return length;
    }

    public static void Write(ref BinaryWriterCursor writer, VersionSnapshot snapshot, EncodedSnapshotIds ids)
    {
        writer.WriteToken(snapshot.ScopeEpoch);
        writer.WriteToken(snapshot.TenantEpoch);
        writer.WriteByte((byte)ids.Tags.Length);
        for (var i = 0; i < ids.Tags.Length; i++)
        {
            writer.WriteLengthPrefixedUtf8(ids.Tags[i]);
            writer.WriteToken(snapshot.Tags[i].Token);
        }

        if (ids.Group is null || snapshot.Group is not { } group)
        {
            writer.WriteByte(NoGroup);
            return;
        }

        writer.WriteByte(HasGroup);
        writer.WriteLengthPrefixedUtf8(ids.Group);
        writer.WriteToken(group.Token);
    }

    public static bool TryRead(ref BinaryReaderCursor reader, out VersionSnapshot snapshot)
    {
        snapshot = null!;
        if (!reader.TryReadToken(out var scopeEpoch)
            || !reader.TryReadToken(out var tenantEpoch)
            || !reader.TryReadByte(out var tagCount))
        {
            return false;
        }

        var tags = tagCount == 0 ? VersionSnapshot.NoTags : new TagVersion[tagCount];
        for (var i = 0; i < tagCount; i++)
        {
            if (!reader.TryReadLengthPrefixedUtf8(out var tagId) || !reader.TryReadToken(out var token))
            {
                return false;
            }

            ((TagVersion[])tags)[i] = new TagVersion(tagId, token);
        }

        if (!reader.TryReadByte(out var groupFlag))
        {
            return false;
        }

        TagVersion? group = null;
        if (groupFlag == HasGroup)
        {
            if (!reader.TryReadLengthPrefixedUtf8(out var groupId) || !reader.TryReadToken(out var groupToken))
            {
                return false;
            }

            group = new TagVersion(groupId, groupToken);
        }
        else if (groupFlag != NoGroup)
        {
            return false;
        }

        snapshot = new VersionSnapshot(scopeEpoch, tenantEpoch, tags, group);
        return true;
    }

    private static byte[] EncodeId(string id)
    {
        var encoded = Encoding.UTF8.GetBytes(id);
        return encoded.Length <= EnvelopeLayout.MaxTagIdBytes
            ? encoded
            : throw new ArgumentException("A tag or group identifier is too long.", nameof(id));
    }
}

/// <summary>The UTF-8 tag and group identifiers of a snapshot, encoded once per write.</summary>
internal readonly struct EncodedSnapshotIds
{
    public EncodedSnapshotIds(byte[][] tags, byte[]? group)
    {
        Tags = tags;
        Group = group;
    }

    public byte[][] Tags { get; }

    public byte[]? Group { get; }
}
