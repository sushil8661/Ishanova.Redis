# Semantic caching

Semantic caching stores LLM responses (or any value) by prompt. A lookup returns the response stored for the identical
prompt and, if both the configuration and the call allow it, responses stored for similar prompts. A wrong match
returns a wrong answer, so similarity matching is opt-in twice and every match reports its similarity.

## Enabling it

```csharp
services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(myGenerator); // any Microsoft.Extensions.AI provider

services.AddIshanovaRedisCache(options => { options.ConnectionString = "localhost:6379"; options.ApplicationId = "support-bot"; })
        .AddSemanticCache(options =>
        {
            options.AllowSemanticSearch = true; // the default; false = exact prompts only
            options.Dimensions = 1536;          // must match the generator
            options.MinSimilarity = 0.92;
            options.MaxResults = 5;
        });
```

Without a host: `IshanovaRedisCache.Create(b => { b.UseEmbeddingGenerator(myGenerator); b.AddCache(...).AddSemanticCache(...); })`.

Similarity search needs the Redis search module (Redis 8, or Redis Stack). The package depends only on the
`Microsoft.Extensions.AI.Abstractions` interface. Your application supplies the provider; on .NET Framework you can
implement `IEmbeddingGenerator` yourself if your provider has no .NET Framework build.

**Exact-only semantic caching.** With `AllowSemanticSearch = false` the cache matches identical prompts only. It then
needs no embedding generator and no search module, never calls an embedding service, stores no vectors and creates no
index. It still offers groups, tags, negative caching, soft invalidation, TTL management, batches and warm-up.

## Permission: double opt-in

Similarity search runs only when **both** are true:

| Condition | Where | Default |
|---|---|---|
| The configuration permits it for the cache, the tenant and the group | `AllowSemanticSearch`, `TenantPolicies[tenant]`, `GroupPolicies[group]` | permitted |
| The caller requests it | `AllowSemanticMatch = true` on the call | not requested |

If either is false, only the exact prompt is looked up. Policies can only restrict: a tenant or group policy cannot
enable similarity search where the cache forbids it.

```csharp
.AddSemanticCache(options =>
{
    options.Dimensions = 1536;
    options.TenantPolicies["regulated-tenant"] = new SemanticSearchPolicy { AllowSemanticSearch = false };
    options.GroupPolicies["legal"] = new SemanticSearchPolicy { AllowSemanticSearch = false };
    options.GroupPolicies["faq"] = new SemanticSearchPolicy { MinSimilarity = 0.85, MaxResults = 10 };
});
```

Where similarity search is not permitted, nothing is embedded: `SetAsync`, `SetManyAsync`, `GetOrCreateAsync` and
`InitializeAsync` store the response without a vector, and the search index (which only indexes documents with a
vector) never contains it. Policies can be bound from configuration; see [CONFIGURATION.md](CONFIGURATION.md).

## Single answer: `GetOrCreateAsync` and `GetAsync`

```csharp
var request = new SemanticCacheRequest(prompt, "gpt-x")
{
    Parameters = new Dictionary<string, string> { ["temperature"] = "0", ["system"] = systemPromptHash },
};

var result = await semanticCache.GetOrCreateAsync(
    request,
    ct => CallModelAsync(prompt, ct),
    new SemanticCacheEntryOptions { AllowSemanticMatch = true, Group = "faq" });
// result.MatchKind: Exact, Semantic (with result.Similarity) or None (the factory ran)
```

1. **Exact match first.** The prompt is normalized (Unicode NFC and outer whitespace only; case and inner whitespace
   are kept), hashed with the scope, and looked up directly. No embedding call is made. Like a key lookup in the
   regular cache, the exact match does not depend on the group.
2. **Similarity match, only when permitted and requested.** The prompt is embedded, and the nearest neighbours with
   the same tenant, model, parameters and group are checked in order. The first current one at or above the threshold
   is returned, with `MatchKind = Semantic` and its `Similarity`.

## Several answers: `SearchAsync`

`SearchAsync` returns zero, one or several current responses, so the application decides which ones to use. It never
calls a factory.

```csharp
var found = await semanticCache.SearchAsync<string>(
    new SemanticCacheRequest("customer", "gpt-x"),
    new SemanticSearchOptions { AllowSemanticMatch = true, MinSimilarity = 0.8, MaxResults = 10, Group = "crm" });

Console.WriteLine(found.Mode); // Similarity, or why it was exact-only
foreach (var match in found.Matches)  // the exact prompt first, then by descending similarity
{
    Console.WriteLine($"{match.Prompt} -> {match.Value} ({match.Similarity:F3}, group {match.Group}, {match.MatchKind})");
}
```

Each `SemanticSearchMatch<T>` carries:

| Property | Meaning |
|---|---|
| `Prompt` | The normalized prompt the response was stored for: its key. `null` when the cache uses `HashKeys`, because prompts are then never stored in plain text. |
| `Value` | The response. |
| `Similarity` | Cosine similarity to the searched prompt (1 − cosine distance); 1 for the exact match. |
| `MatchKind` | `Exact` for the searched prompt itself, `Semantic` for the others. |
| `Group` | The group the response belongs to (always the searched group). |

`SemanticSearchResult<T>.Mode` reports `Similarity`, `ExactOnlyNotRequested`, `ExactOnlyNotPermitted` or
`ExactOnlyEmbeddingFailed`. `Failure` is set when Redis could not be read (no matches then means "unknown", not "none").
Only current responses are returned: never soft-invalidated, expired or not-found answers.

**Threshold and limit.** The call's `MinSimilarity` and `MaxResults` win; otherwise the group policy, then the tenant
policy, then the cache setting. At most `MaxResults` matches are returned, the exact one included.

**What similarity does and does not handle.** Spelling variations, changed word order and partial phrases match only
as far as the embedding model scores them above the threshold; the library adds no fuzzy or keyword matching. The
exact lookup is case-sensitive.

## Boundaries

A similarity match never crosses:

| Boundary | How it is enforced |
|---|---|
| Application or shared name, and namespace | One search index per scope segment (`ApplicationId` or `SharedScopeName`, plus `Namespace`). |
| Tenant, model, parameters | An exact fingerprint (SHA-256 of tenant, model ID and sorted parameters) filters every search. |
| Logical group | An indexed group tag filters every search: a lookup with a group searches only that group; a lookup without one searches only ungrouped responses. `SearchAsync` also returns the exact match only if it belongs to the searched group. |
| Invalidation | Every candidate is validated against its tag, group, scope and tenant versions before it is returned. |

Pass every parameter that can change the response (temperature, system prompt or its hash, tool definitions, …).
Response content is deduplicated by hash within a tenant, never across tenants.

## Warm-up: `InitializeAsync`

```csharp
var records = answers.Select(a => new SemanticInitializationRecord<string>(
    new SemanticCacheRequest(a.Question, "gpt-x"), a.Answer, new SemanticCacheEntryOptions { Group = "faq" }));

var load = await semanticCache.InitializeAsync(records, new SemanticInitializationOptions { Name = "faq" });
```

One instance loads per name and tenant; others wait and return `Skipped`, as for the regular cache's initial load.
Records are written in batches of `Bulk.MaxBatchSize`, and each batch embeds its permitted prompts in **one** generator
call. Prompts whose tenant or group does not permit similarity search are stored without an embedding call. The
duplicate policy, progress, cancellation and failure reporting are those of the regular `InitializeAsync`. Semantic
and regular initializations are tracked separately, even under the same `Name`. Cancellation is checked before every
record, also for a plain `IEnumerable`.

## Choosing the threshold

`MinSimilarity` defaults to 0.95 (cosine). Similarity scores are not comparable across embedding models, so **tune
the threshold for your model** on a labelled set of prompt pairs: pairs that should match and pairs that must not.
Prefer a threshold with no false matches on that set, and re-check it whenever you change the model. The library
cannot judge whether a cached response fits a new prompt (G-S1).

## Invalidation and lifetime

- `RemoveAsync(request)` removes the exact document. A version fence protects the removal while Redis retains it.
- The fence normally lasts for the document lifetime plus the consistency window. If Redis evicts the fence and
  the document is absent, a load that originally saw a miss can store stale data. See [G-F2](CONSISTENCY.md#failover-eviction-and-persistence).
  A caller that joins an existing load re-reads to check for invalidation.
- `InvalidateTagAsync`, `InvalidateGroupAsync` and `InvalidateAllAsync` behave as for regular entries, hard or soft.
  Tags and groups are shared with the regular cache of the same name and tenant.
- Soft invalidation keeps the answer as a stale fallback: `GetAsync` returns a `StaleHit`, `GetOrCreateAsync` calls
  the factory and serves the stale answer only if the factory fails, and similarity matching ignores it.
- `GetTimeToLiveAsync` / `SetTimeToLiveAsync` read and change an answer's lifetime, capped by a fixed group lifetime.
  An answer that was hard-invalidated, or whose content is gone, has no lifetime (`null`) and is never extended (`false`).
- A factory may return `CacheFactoryResult<T>.NotFound()`: the "no answer" is cached for `NotFoundExpiration` and
  matched exactly only.
- A factory's own expiration (`WithOptions`) must be at least 1 ms and at most `MaxEntryLifetime`; otherwise the call
  throws `ArgumentException` and nothing is stored.
- Data written by another Redis client at an answer's keys is never overwritten or removed: writes report
  `ForeignValue`, lookups miss.
- Content is never deleted directly; it expires when no document extends its TTL.

## Failure behaviour

- A lookup that cannot reach Redis returns a miss with `Failure` set (or throws `CacheUnavailableException` with
  `ThrowOnReadFailure`). `GetOrCreateAsync` then calls your factory.
- The same holds when the exact lookup succeeds but the similarity search fails: the result carries `Failure`; it is
  never reported as an ordinary miss. Cancelling the token stops the caller's wait at once.
- If embedding fails, lookups fall back to exact matching (`SearchAsync` reports `ExactOnlyEmbeddingFailed`), and
  writes store the response for exact matching, without a vector. The failure is logged and counted
  (`cache.semantic.embedding.failures`).
- If the generator returns a vector whose length differs from `Dimensions`, a `CacheConfigurationException` is
  thrown (a semantic warm-up stops). If an existing index has a different dimension, similarity searches throw
  `CacheConfigurationException`.
- If the server has no search module and similarity search is permitted, the health check reports `Unhealthy` with
  `ServerUnsupported`. Use `AllowSemanticSearch = false` for exact-only semantic caching on such a server.

## Cost

| Operation | Cost |
|---|---|
| Exact lookup | A few sequential round trips (document, version validation, content); no embedding call. |
| Similarity lookup (`GetAsync`) | One embedding call, one vector search, then a validation and content read per candidate until one is current. |
| `SearchAsync` with similarity | One embedding call, one vector search, and the validation and content reads of every candidate, run concurrently. |
| Write where similarity is permitted | One embedding call (one per batch for `SetManyAsync` and `InitializeAsync`), a content write and a document write. |
| Write where it is not permitted | A content write and a document write; no embedding call. |
