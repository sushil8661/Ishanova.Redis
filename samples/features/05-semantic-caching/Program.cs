// 05 Semantic caching: answers cached by prompt, found again by the same prompt (exact) or a similar one (semantic).
// Needs Redis 8 (or Redis Stack) for the vector index. Usage: dotnet run -- [redis-connection]
using Ishanova.Redis.RedisCache.Samples;
using Ishanova.Redis.RedisCache.Semantic;

Demo.Title("05 Semantic caching");
const string Model = "support-model-v1";
var modelCalls = 0;

// Semantic caching is configured per cache: an embedding generator for the runtime, AddSemanticCache for the cache.
// AllowSemanticSearch is permission 1 of 2; a lookup must also ask for similarity matching (AllowSemanticMatch).
await using var runtime = IshanovaRedisCache.Create(builder =>
{
    builder.UseEmbeddingGenerator(new DemoEmbeddingGenerator()); // a real model's generator in an application
    builder.AddCache(options =>
    {
        options.ConnectionString = Demo.Connection(args);
        options.ApplicationId = "sample-semantic-" + Demo.RunId;
    })
    .AddSemanticCache(semantic =>
    {
        semantic.AllowSemanticSearch = true;
        semantic.Dimensions = DemoEmbeddingGenerator.Dimensions;
        semantic.MinSimilarity = 0.80;   // default threshold; a call can raise or lower it
        semantic.MaxResults = 5;         // default cap of SearchAsync
        // Answers of the "hr" group are personal: exact prompts only, never embedded or indexed.
        semantic.GroupPolicies["hr"] = new SemanticSearchPolicy { AllowSemanticSearch = false };
    });
});
var semanticCache = runtime.GetSemanticCache("default");
var support = new SemanticCacheEntryOptions { Group = "support", Expiration = TimeSpan.FromHours(1) };
var withSimilarity = support with { AllowSemanticMatch = true };

Demo.Step("Exact prompt: the model runs once");
var question = new SemanticCacheRequest("What is the return policy for shoes?", Model);
var first = await semanticCache.GetOrCreateAsync(question, AskModelAsync, support);
var repeat = await semanticCache.GetOrCreateAsync(question, AskModelAsync, support);
Demo.Info($"first: {first.Source}; repeat: {repeat.Source} ({repeat.MatchKind}) -> {repeat.Value}");
Demo.Check(modelCalls == 1 && repeat.MatchKind == SemanticMatchKind.Exact, "the same prompt is answered from the cache");

Demo.Step("Similar prompts: exact-only unless the caller opts in");
var reordered = new SemanticCacheRequest("Shoes: what is the return policy?", Model);
var exactOnly = await semanticCache.GetAsync<string>(reordered, support);
Demo.Check(!exactOnly.HasValue, "without AllowSemanticMatch a different prompt is a miss (only the exact key is looked up)");
foreach (var prompt in new[] { "Shoes: what is the return policy?", "What is the retrun policy for shoes?", "return policy shoes" })
{
    var similar = await semanticCache.GetAsync<string>(new SemanticCacheRequest(prompt, Model), withSimilarity);
    Demo.Info($"'{prompt}' -> {similar.MatchKind}, {(similar.HasValue ? $"similarity {similar.Similarity:F3}" : "no match at or above MinSimilarity 0.80")}");
}

var typo = await semanticCache.GetOrCreateAsync(new SemanticCacheRequest("What is the retrun policy for shoes?", Model), AskModelAsync, withSimilarity);
Demo.Check(typo.MatchKind == SemanticMatchKind.Semantic && modelCalls == 1, "with AllowSemanticMatch a misspelt question reuses the cached answer");
var unrelated = await semanticCache.GetOrCreateAsync(new SemanticCacheRequest("How long does laptop delivery take?", Model), AskModelAsync, withSimilarity);
Demo.Check(unrelated.Source == CacheValueSource.Factory && modelCalls == 2, "an unrelated question is below the threshold and asks the model");
var strict = await semanticCache.GetAsync<string>(reordered, withSimilarity with { MinSimilarity = 0.999 });
Demo.Check(!strict.HasValue, "a per-call MinSimilarity of 0.999 accepts only near-identical prompts");

Demo.Step("SearchAsync: zero, one or several matches; the caller chooses");
var fields = new SemanticCacheEntryOptions { Group = "product-fields" };
var load = await semanticCache.InitializeAsync(new[]
{
    new SemanticInitializationRecord<string>(new SemanticCacheRequest("product name", Model), "Product.Name", fields),
    new SemanticInitializationRecord<string>(new SemanticCacheRequest("product price", Model), "Product.Price", fields),
    new SemanticInitializationRecord<string>(new SemanticCacheRequest("product brand", Model), "Product.Brand", fields),
    new SemanticInitializationRecord<string>(new SemanticCacheRequest("product category", Model), "Product.Category", fields),
    new SemanticInitializationRecord<string>(new SemanticCacheRequest("customer email", Model), "Customer.Email", fields),
}, new SemanticInitializationOptions { Name = "product-fields" });
Demo.Info($"warm-up: {load.Status}, {load.Progress.RecordsWritten} prompts embedded in one batch");
var search = await semanticCache.SearchAsync<string>(new SemanticCacheRequest("product", Model),
    new SemanticSearchOptions { AllowSemanticMatch = true, Group = "product-fields", MinSimilarity = 0.5, MaxResults = 10 });
foreach (var match in search.Matches)
{
    Demo.Info($"{match.Prompt,-18} -> {match.Value,-17} similarity {match.Similarity:F3} group {match.Group} ({match.MatchKind})");
}

Demo.Check(search.Mode == SemanticSearchMode.Similarity && search.Matches.Count >= 4 && search.Matches.All(m => m.Value.StartsWith("Product.", StringComparison.Ordinal)), "'product' finds the four product fields with their prompt, value, similarity and group");
Demo.Check(search.Matches.Zip(search.Matches.Skip(1), (x, y) => x.Similarity >= y.Similarity).All(ordered => ordered), "matches are ordered best first");
var capped = await semanticCache.SearchAsync<string>(new SemanticCacheRequest("product", Model), new SemanticSearchOptions { AllowSemanticMatch = true, Group = "product-fields", MinSimilarity = 0.5, MaxResults = 2 });
Demo.Check(capped.Matches.Count == 2, "MaxResults caps the number of matches");
var none = await semanticCache.SearchAsync<string>(new SemanticCacheRequest("weather tomorrow", Model), new SemanticSearchOptions { AllowSemanticMatch = true, Group = "product-fields" });
Demo.Check(none.Matches.Count == 0, "an unrelated search returns zero matches");

Demo.Step("Boundaries: group, tenant, model and the group policy");
var otherGroup = await semanticCache.SearchAsync<string>(new SemanticCacheRequest("product price", Model), new SemanticSearchOptions { AllowSemanticMatch = true, Group = "support" });
Demo.Check(otherGroup.Matches.Count == 0, "a search in group 'support' never returns answers of group 'product-fields'");
await semanticCache.ForTenant("contoso").SetAsync(new SemanticCacheRequest("discount code", Model), "CONTOSO-10", support);
var otherTenant = await semanticCache.ForTenant("fabrikam").GetAsync<string>(new SemanticCacheRequest("discount code", Model), withSimilarity);
Demo.Check(!otherTenant.HasValue, "another tenant cannot find contoso's answer, even by similarity");
var otherModel = await semanticCache.GetAsync<string>(question with { ModelId = "support-model-v2" }, withSimilarity);
Demo.Check(!otherModel.HasValue, "answers of another model (or other Parameters) are never reused");
var hr = new SemanticCacheEntryOptions { Group = "hr" };
await semanticCache.SetAsync(new SemanticCacheRequest("salary of employee 17", Model), "confidential", hr);
var hrSearch = await semanticCache.SearchAsync<string>(new SemanticCacheRequest("salary employee 17", Model), new SemanticSearchOptions { AllowSemanticMatch = true, Group = "hr" });
Demo.Info($"search in group 'hr': {hrSearch.Mode}, {hrSearch.Matches.Count} matches");
Demo.Check(hrSearch.Mode == SemanticSearchMode.ExactOnlyNotPermitted && hrSearch.Matches.Count == 0, "the 'hr' policy forbids similarity search: exact prompts only");

Demo.Step("Managing cached answers");
var faq = new SemanticCacheEntryOptions { Group = "faq", Tags = new[] { "shipping" } };
var questions = new[] { new SemanticCacheRequest("shipping cost to Canada", Model), new SemanticCacheRequest("shipping time to Canada", Model) };
await semanticCache.SetManyAsync(new[] { new KeyValuePair<SemanticCacheRequest, string>(questions[0], "12 EUR"), new KeyValuePair<SemanticCacheRequest, string>(questions[1], "5 days") }, faq);
var many = await semanticCache.GetManyAsync<string>(questions, faq);
Demo.Check(many.Count == 2 && many.All(r => r.HasValue), "SetManyAsync and GetManyAsync store and read several answers in one round trip");
await semanticCache.SetTimeToLiveAsync(questions[0], TimeSpan.FromMinutes(5));
Demo.Check(await semanticCache.GetTimeToLiveAsync(questions[0]) <= TimeSpan.FromMinutes(5), "SetTimeToLiveAsync shortens one answer's lifetime");
await semanticCache.InvalidateTagAsync("shipping");
Demo.Check((await semanticCache.GetManyAsync<string>(questions, faq)).All(r => !r.HasValue), "InvalidateTagAsync drops every answer with the tag (e.g. new shipping rates)");
await semanticCache.RemoveAsync(new SemanticCacheRequest("product brand", Model));
Demo.Check(!await semanticCache.ExistsAsync(new SemanticCacheRequest("product brand", Model)), "RemoveAsync deletes one answer (RemoveManyAsync several)");
Demo.Check(await semanticCache.ExistsAsync(question), "ExistsAsync checks an exact prompt");
Demo.Info($"TTL of the first answer: {await semanticCache.GetTimeToLiveAsync(question):hh\\:mm\\:ss}");
await semanticCache.InvalidateGroupAsync("support");
Demo.Check(!(await semanticCache.GetAsync<string>(question, support)).HasValue, "InvalidateGroupAsync drops every answer of the group (e.g. after a policy change)");
Demo.Check((await semanticCache.GetAsync<string>(new SemanticCacheRequest("product name", Model), fields)).HasValue, "other groups are unaffected");

return Demo.Finish();

ValueTask<string> AskModelAsync(CancellationToken token)
{
    Interlocked.Increment(ref modelCalls); // a real application calls its LLM here
    return new ValueTask<string>($"Answer #{modelCalls} from {Model}");
}
