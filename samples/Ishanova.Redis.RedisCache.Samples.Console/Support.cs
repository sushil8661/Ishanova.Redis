using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace Ishanova.Redis.RedisCache.Samples.ConsoleApp;

/// <summary>The cached type. Any type your serializer handles works; the default serializer is System.Text.Json.</summary>
public sealed class Customer
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;
}

/// <summary>Stands in for a database: customers 1 and 2 exist, everything else does not.</summary>
public sealed class CustomerRepository
{
    private static readonly Dictionary<int, Customer> s_customers = new()
    {
        [1] = new Customer { Id = 1, Name = "Grace" },
        [2] = new Customer { Id = 2, Name = "Alan" },
    };

    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public Task<Customer?> FindAsync(int id)
    {
        Interlocked.Increment(ref _calls);
        return Task.FromResult(s_customers.TryGetValue(id, out var customer) ? customer : null);
    }

    /// <summary>Returns the customers found, keyed by cache key. Keys left out are cached as "not found".</summary>
    public Task<IReadOnlyDictionary<string, Customer>> FindManyAsync(IReadOnlyList<string> keys)
    {
        Interlocked.Increment(ref _calls);
        var found = new Dictionary<string, Customer>();
        foreach (var key in keys)
        {
            var id = int.Parse(key.Split(':')[1], System.Globalization.CultureInfo.InvariantCulture); // "customer:<id>"
            if (s_customers.TryGetValue(id, out var customer))
            {
                found[key] = customer;
            }
        }

        return Task.FromResult<IReadOnlyDictionary<string, Customer>>(found);
    }
}

/// <summary>
/// A stand-in embedding generator so the sample runs without an AI service. Use a real
/// <c>IEmbeddingGenerator&lt;string, Embedding&lt;float&gt;&gt;</c> (OpenAI, Azure OpenAI, Ollama, ONNX and others) in an application.
/// </summary>
public sealed class DemoEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    public const int Dimensions = 8;

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var embeddings = new GeneratedEmbeddings<Embedding<float>>();
        foreach (var value in values)
        {
            var vector = new float[Dimensions];
            for (var i = 0; i < value.Length; i++)
            {
                vector[value[i] % Dimensions] += 1;
            }

            embeddings.Add(new Embedding<float>(vector));
        }

        return Task.FromResult(embeddings);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }
}

/// <summary>A catalog record for the initial-load example; <see cref="Category"/> becomes the entry's group.</summary>
public sealed class Product
{
    public Product(int id, string category, string name)
    {
        Id = id;
        Category = category;
        Name = name;
    }

    public int Id { get; }

    public string Category { get; }

    public string Name { get; }
}
