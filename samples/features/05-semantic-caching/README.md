# 05 Semantic caching

Answers (for example LLM responses) cached by prompt. The same prompt is an exact hit; a similar prompt (other word
order, a typo) is found by vector similarity, but only when both the configuration and the call allow it (double
opt-in). `SearchAsync` returns zero, one or several matches, each with the original prompt, value, similarity and
group, best first. Searches never cross group, tenant, model or scope boundaries. Also: warm-up (`InitializeAsync`),
a group policy that forbids similarity search, `ExistsAsync`, TTL and group invalidation.

**Requires Redis 8 (or Redis Stack)** for the vector index. The sample uses an offline stand-in embedding generator
(`Shared/DemoEmbeddingGenerator.cs`); an application registers its model's `IEmbeddingGenerator` instead.

## Configuration

```csharp
builder.UseEmbeddingGenerator(generator);                // any Microsoft.Extensions.AI embedding generator
builder.AddCache(options => { /* connection, ApplicationId */ })
       .AddSemanticCache(semantic =>
       {
           semantic.AllowSemanticSearch = true;          // permission 1 of 2 (per call: AllowSemanticMatch)
           semantic.Dimensions = 256;                    // must match the generator
           semantic.MinSimilarity = 0.80;                // default threshold, overridable per call
           semantic.MaxResults = 5;                      // default cap of SearchAsync
           semantic.GroupPolicies["hr"] = new SemanticSearchPolicy { AllowSemanticSearch = false };
       });
```

## Run

```shell
dotnet run --project samples/features/05-semantic-caching -- localhost:6379
```

## Expected output (abridged; similarities depend on the embedding model)

```text
-- Similar prompts: exact-only unless the caller opts in
   [ok]   without AllowSemanticMatch a different prompt is a miss (only the exact key is looked up)
   'Shoes: what is the return policy?' -> Semantic, similarity 0.831
   'What is the retrun policy for shoes?' -> Semantic, similarity 0.876
   'return policy shoes' -> None, no match at or above MinSimilarity 0.80
-- SearchAsync: zero, one or several matches; the caller chooses
   product name       -> Product.Name      similarity 0.832 group product-fields (Semantic)
   product price      -> Product.Price     similarity 0.793 group product-fields (Semantic)
   product brand      -> Product.Brand     similarity 0.769 group product-fields (Semantic)
   product category   -> Product.Category  similarity 0.721 group product-fields (Semantic)
-- Boundaries: group, tenant, model and the group policy
   search in group 'hr': ExactOnlyNotPermitted, 0 matches
All 20 checks passed.
```

Spelling variations, word order and partial phrases match only as far as the embedding model scores them above the
threshold; the library adds no fuzzy matching of its own. The caller decides which matches to use.
