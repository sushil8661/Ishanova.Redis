namespace Ishanova.Redis.RedisCache.Semantic;

/// <summary>A prompt and everything that can change its response.</summary>
/// <param name="Prompt">The prompt text. Normalized with Unicode NFC and trimmed; case and inner whitespace are preserved.</param>
/// <param name="ModelId">The model that produces the response. Matches never cross models.</param>
public sealed record SemanticCacheRequest(string Prompt, string ModelId)
{
    /// <summary>
    /// Every parameter that can change the response (temperature, system prompt hash, tools, …).
    /// Matches require identical parameters; order does not matter.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Parameters { get; init; }
}
