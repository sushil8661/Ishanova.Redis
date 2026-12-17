using System.Text;

namespace Ishanova.Redis.RedisCache.Internal.Semantic;

/// <summary>
/// Normalizes prompts before hashing (§9.12 step 2): Unicode NFC and outer whitespace only. Internal whitespace and case
/// are kept, because either can change the meaning of a prompt.
/// </summary>
internal static class PromptNormalizer
{
    public static string Normalize(string prompt) => prompt.Normalize(NormalizationForm.FormC).Trim();
}
