using Microsoft.Extensions.AI;

namespace Ishanova.Redis.RedisCache.Samples;

/// <summary>
/// An offline stand-in for an embedding model, so the semantic samples run without an AI service. It hashes words and
/// character trigrams into a vector: word order does not matter, a small typo changes the vector a little, and texts
/// without shared words are far apart. A real application registers its model's generator instead (OpenAI, Azure
/// OpenAI, Ollama, ONNX and others, through Microsoft.Extensions.AI).
/// </summary>
public sealed class DemoEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    public const int Dimensions = 256;

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var embeddings = new GeneratedEmbeddings<Embedding<float>>();
        foreach (var value in values)
        {
            embeddings.Add(new Embedding<float>(Embed(value)));
        }

        return Task.FromResult(embeddings);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }

    private static float[] Embed(string text)
    {
        var vector = new float[Dimensions];
        var words = text.ToUpperInvariant().Split(new[] { ' ', ',', '.', '?', '!', '-' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var word in words)
        {
            vector[Hash(word) % Dimensions] += 2f;
            var padded = "#" + word + "#";
            for (var i = 0; i + 3 <= padded.Length; i++)
            {
                vector[Hash(padded.Substring(i, 3)) % Dimensions] += 1f;
            }
        }

        var length = (float)Math.Sqrt(vector.Sum(v => v * v));
        if (length > 0)
        {
            for (var i = 0; i < vector.Length; i++)
            {
                vector[i] /= length;
            }
        }

        return vector;
    }

    // FNV-1a: stable across processes (string.GetHashCode is randomized per process).
    private static int Hash(string value)
    {
        unchecked
        {
            var hash = 2166136261u;
            foreach (var character in value)
            {
                hash = (hash ^ character) * 16777619u;
            }

            return (int)(hash & 0x7FFFFFFF);
        }
    }
}
