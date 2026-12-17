namespace Ishanova.Redis.RedisCache.Internal.Entries;

/// <summary>How an entry's snapshot compares with the current tag and epoch versions (§9.6).</summary>
internal enum SnapshotValidity
{
    /// <summary>Every captured token is current.</summary>
    Current,

    /// <summary>
    /// At least one captured token was replaced by a soft invalidation and none by a hard one: the entry may be served as
    /// stale while it is refreshed.
    /// </summary>
    SoftStale,

    /// <summary>A captured token was replaced by a hard invalidation, or a version key was lost.</summary>
    Invalid,
}

/// <summary>
/// The value of a tag or epoch version key: <c>&lt;token&gt;</c>, or <c>&lt;token&gt;~&lt;softPreviousToken&gt;</c> after a
/// soft invalidation. Entries captured with the soft-previous token are stale but still servable; any later
/// invalidation (hard or soft) drops it, so softness never extends past the next invalidation.
/// </summary>
internal readonly struct VersionKeyValue
{
    /// <summary>Separates the current token from the soft-previous token; matches <c>tag_invalidate.lua</c>.</summary>
    public const char SoftSeparator = '~';

    private VersionKeyValue(VersionToken current, VersionToken softPrevious)
    {
        Current = current;
        SoftPrevious = softPrevious;
    }

    public VersionToken Current { get; }

    /// <summary>The token replaced by the latest soft invalidation, or none.</summary>
    public VersionToken SoftPrevious { get; }

    public static bool TryParse(string? text, out VersionKeyValue value)
    {
        value = default;
        if (text is null)
        {
            return false;
        }

        if (text.Length == VersionToken.TextLength)
        {
            if (!VersionToken.TryParse(text, out var current))
            {
                return false;
            }

            value = new VersionKeyValue(current, default);
            return true;
        }

        if (text.Length != (2 * VersionToken.TextLength) + 1 || text[VersionToken.TextLength] != SoftSeparator)
        {
            return false;
        }

        if (!VersionToken.TryParse(text.Substring(0, VersionToken.TextLength), out var head)
            || !VersionToken.TryParse(text.Substring(VersionToken.TextLength + 1), out var previous))
        {
            return false;
        }

        value = new VersionKeyValue(head, previous);
        return true;
    }

    public SnapshotValidity Check(VersionToken captured)
    {
        if (captured == Current)
        {
            return SnapshotValidity.Current;
        }

        return !SoftPrevious.IsNone && captured == SoftPrevious ? SnapshotValidity.SoftStale : SnapshotValidity.Invalid;
    }
}
