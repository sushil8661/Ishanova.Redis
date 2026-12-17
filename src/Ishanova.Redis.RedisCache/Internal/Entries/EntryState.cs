namespace Ishanova.Redis.RedisCache.Internal.Entries;

/// <summary>
/// The observed state of a versioned key, as the Lua scripts see it: absent, foreign, invalid (written by the library
/// but unreadable) or a version token. Load-then-write passes it back as the expected state (§10.2).
/// </summary>
internal readonly struct EntryState : IEquatable<EntryState>
{
    private const string AbsentText = "absent";
    private const string ForeignText = "foreign";
    private const string InvalidText = "invalid";
    private const string UnconditionalText = "*";

    private readonly string? _text;

    private EntryState(string text)
    {
        _text = text;
    }

    public static EntryState Absent => new(AbsentText);

    /// <summary>A value written by another client; the scripts never replace or remove it (I-17).</summary>
    public static EntryState Foreign => new(ForeignText);

    /// <summary>A value written by the library but unreadable (for example truncated); it can be replaced.</summary>
    public static EntryState Invalid => new(InvalidText);

    /// <summary>Accepted only by <c>semantic_write</c>: write whatever the current state is (semantic <c>SetAsync</c>).</summary>
    public static EntryState Unconditional => new(UnconditionalText);

    public static EntryState FromToken(VersionToken token) => new(token.ToString());

    /// <summary>Parses a state string returned by a script.</summary>
    public static EntryState Parse(string? text) =>
        text is null || text.Length == 0 ? Absent : new EntryState(text);

    /// <summary>The state string as the scripts compare it.</summary>
    public string ScriptArgument => _text ?? AbsentText;

    public bool Equals(EntryState other) => string.Equals(ScriptArgument, other.ScriptArgument, StringComparison.Ordinal);

    public override bool Equals(object? obj) => obj is EntryState other && Equals(other);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(ScriptArgument);

    public override string ToString() => ScriptArgument;

    public static bool operator ==(EntryState left, EntryState right) => left.Equals(right);

    public static bool operator !=(EntryState left, EntryState right) => !left.Equals(right);
}
