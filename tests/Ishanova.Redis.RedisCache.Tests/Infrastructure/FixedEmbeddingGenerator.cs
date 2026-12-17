using Microsoft.Extensions.AI;

namespace Ishanova.Redis.RedisCache.Tests.Infrastructure;

/// <summary>
/// A deterministic embedding generator for semantic tests (S-03, X-08, B7). Prompts listed in the constructor get the
/// given vectors; any other prompt gets a vector derived from its hash, so unrelated prompts are far apart. Counts calls
/// and can be switched to fail.
/// </summary>
public sealed class FixedEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    private readonly int _dimensions;
    private readonly Dictionary<string, float[]> _vectors;
    private int _calls;

    public FixedEmbeddingGenerator(int dimensions, Dictionary<string, float[]>? vectors = null)
    {
        _dimensions = dimensions;
        _vectors = vectors ?? new Dictionary<string, float[]>(StringComparer.Ordinal);
    }

    public int Calls => Volatile.Read(ref _calls);

    public bool Fail { get; set; }

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _calls);
        if (Fail)
        {
            throw new InvalidOperationException("Embedding service unavailable (test).");
        }

        var embeddings = new GeneratedEmbeddings<Embedding<float>>();
        foreach (var value in values)
        {
            embeddings.Add(new Embedding<float>(_vectors.TryGetValue(value, out var vector) ? vector : HashVector(value)));
        }

        return Task.FromResult(embeddings);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }

    /// <summary>A unit vector along <paramref name="axis"/>, tilted by <paramref name="tilt"/> toward the next axis.</summary>
    public static float[] Axis(int dimensions, int axis, float tilt = 0)
    {
        var vector = new float[dimensions];
        vector[axis] = 1;
        vector[(axis + 1) % dimensions] = tilt;
        return vector;
    }

    private float[] HashVector(string value)
    {
        var random = new Random(StringComparer.Ordinal.GetHashCode(value));
        var vector = new float[_dimensions];
        for (var i = 0; i < vector.Length; i++)
        {
            vector[i] = (float)(random.NextDouble() - 0.5);
        }

        return vector;
    }
}
