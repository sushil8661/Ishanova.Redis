using System.IO;
using System.Text;
using Ishanova.Redis.RedisCache.Internal.Compatibility;
using StackExchange.Redis;

namespace Ishanova.Redis.RedisCache.Internal.Scripts;

/// <summary>A Lua script with its final text (prelude included) and the SHA-1 Redis uses to address it.</summary>
internal sealed class LuaScript
{
    public LuaScript(string name, string text)
    {
        Name = name;
        Text = text;
        Sha1 = Hashing.Sha1(Encoding.UTF8.GetBytes(text));
    }

    public string Name { get; }

    public string Text { get; }

    public byte[] Sha1 { get; }
}

/// <summary>
/// The embedded Lua scripts (ARCHITECTURE.md §8). Scripts are invoked by SHA; a NOSCRIPT reply (for example after
/// SCRIPT FLUSH or a failover to a fresh replica) falls back once to EVAL, which also reloads the script.
/// </summary>
internal static class LuaScripts
{
    private const string ResourcePrefix = "Ishanova.Redis.RedisCache.Scripts.";
    private const string PreludeName = "_prelude";
    private const string Shebang = "#!";
    private const string NoScriptErrorPrefix = "NOSCRIPT";

    private static readonly char[] s_lineSeparator = { '\n' };

    private static readonly string s_prelude = ReadResource(PreludeName);

    public static readonly LuaScript EntryRead = Load("entry_read");
    public static readonly LuaScript EntryWrite = Load("entry_write");
    public static readonly LuaScript EntryRemove = Load("entry_remove");
    public static readonly LuaScript EntryDeleteIfVersion = Load("entry_delete_if_version");
    public static readonly LuaScript EntryTouch = Load("entry_touch");
    public static readonly LuaScript EntryExpire = Load("entry_expire");
    public static readonly LuaScript LeaseRelease = Load("lease_release");
    public static readonly LuaScript TagCapture = Load("tag_capture");
    public static readonly LuaScript TagInvalidate = Load("tag_invalidate");
    public static readonly LuaScript GroupCapture = Load("group_capture");
    public static readonly LuaScript ContentPut = Load("content_put");
    public static readonly LuaScript SemanticWrite = Load("semantic_write");
    public static readonly LuaScript SemanticRemove = Load("semantic_remove");
    public static readonly LuaScript SemanticDeleteIfVersion = Load("semantic_delete_if_version");
    public static readonly LuaScript SemanticExpire = Load("semantic_expire");
    public static readonly LuaScript LeaseExtend = Load("lease_extend");
    public static readonly LuaScript LruTouch = Load("lru_touch");
    public static readonly LuaScript LruRemove = Load("lru_remove");

    public static readonly IReadOnlyList<LuaScript> All = new[]
    {
        EntryRead, EntryWrite, EntryRemove, EntryDeleteIfVersion, EntryTouch, EntryExpire, LeaseRelease, TagCapture,
        TagInvalidate, GroupCapture, ContentPut, SemanticWrite, SemanticRemove, SemanticDeleteIfVersion, SemanticExpire, LeaseExtend, LruTouch, LruRemove,
    };

    /// <summary>
    /// Runs a script by SHA. The first command is sent synchronously, before the first await, so several calls
    /// issued back to back are pipelined into one round trip.
    /// </summary>
    public static async Task<RedisResult> EvaluateAsync(IDatabaseAsync database, LuaScript script, RedisKey[] keys, RedisValue[] arguments)
    {
        try
        {
            return await database.ScriptEvaluateAsync(script.Sha1, keys, arguments).ConfigureAwait(false);
        }
        catch (RedisServerException exception) when (exception.Message.StartsWith(NoScriptErrorPrefix, StringComparison.Ordinal))
        {
            return await database.ScriptEvaluateAsync(script.Text, keys, arguments).ConfigureAwait(false);
        }
    }


    /// <summary>The synchronous counterpart of <see cref="EvaluateAsync"/>, for the synchronous API surface.</summary>
    public static RedisResult Evaluate(IDatabase database, LuaScript script, RedisKey[] keys, RedisValue[] arguments)
    {
        try
        {
            return database.ScriptEvaluate(script.Sha1, keys, arguments);
        }
        catch (RedisServerException exception) when (exception.Message.StartsWith(NoScriptErrorPrefix, StringComparison.Ordinal))
        {
            return database.ScriptEvaluate(script.Text, keys, arguments);
        }
    }
    private static LuaScript Load(string name)
    {
        var body = ReadResource(name);
        if (!body.StartsWith(Shebang, StringComparison.Ordinal))
        {
            return new LuaScript(name, s_prelude + "\n" + body);
        }

        // Redis requires the shebang (script flags) on the very first line.
        var lines = body.Split(s_lineSeparator, 2);
        return new LuaScript(name, lines[0] + "\n" + s_prelude + "\n" + lines[1]);
    }

    private static string ReadResource(string name)
    {
        var assembly = typeof(LuaScripts).Assembly;
        using var stream = assembly.GetManifestResourceStream(ResourcePrefix + name + ".lua")
            ?? throw new InvalidOperationException("The embedded Lua script '" + name + "' is missing from the assembly.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().Replace("\r\n", "\n");
    }
}
