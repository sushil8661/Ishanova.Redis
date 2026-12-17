using System.Reflection;
using Ishanova.Redis.RedisCache.Internal;

namespace Ishanova.Redis.RedisCache.Tests.Integration;

/// <summary>Regression tests for remediation phase 6: P2-15 (bounded group listing). P2-18 is verified by running the Web API sample.</summary>
public sealed class RemediationPhase6Tests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task R601_GroupListing_ReadsCandidatesInBoundedPages_AndStaysCorrect()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), options => options.Reclaim = new ReclaimOptions { Enabled = true, PollInterval = TimeSpan.FromMinutes(10) });
        var expirations = new[] { TimeSpan.FromHours(1), TimeSpan.FromHours(2), TimeSpan.FromHours(4) };
        for (var i = 0; i < 300; i++)
        {
            await test.Cache.SetAsync("m" + i, i, new CacheEntryOptions { Group = "big", Expiration = expirations[i % 3] }, Token);
        }

        // Invalid candidates (removed members) and duplicate hints (a member rewritten into another bucket).
        for (var i = 0; i < 300; i += 10)
        {
            await test.Cache.RemoveAsync("m" + i, Token);
        }

        for (var i = 1; i < 300; i += 10)
        {
            await test.Cache.SetAsync("m" + i, i, new CacheEntryOptions { Group = "big", Expiration = expirations[(i + 1) % 3] }, Token);
        }

        await FeatureTests.WaitUntilAsync(async () => (await test.Cache.GetGroupMembersAsync("big", cancellationToken: Token)).Keys.Count == 270, timeoutMs: 10_000);
        var groups = GroupsOf(test.Cache);

        var before = groups.CandidatesRead;
        var one = await test.Cache.GetGroupMembersAsync("big", 1, Token);
        var readForOne = groups.CandidatesRead - before;

        before = groups.CandidatesRead;
        var all = await test.Cache.GetGroupMembersAsync("big", cancellationToken: Token);
        var readForAll = groups.CandidatesRead - before;

        Assert.Single(one.Keys);
        Assert.False(one.IsComplete);
        Assert.True(readForOne <= 32, "A listing limited to one key read " + readForOne + " candidates.");
        Assert.True(all.IsComplete);
        Assert.Equal(270, all.Keys.Count);
        Assert.Equal(270, all.Keys.Distinct(StringComparer.Ordinal).Count());
        Assert.DoesNotContain("m0", all.Keys);
        Assert.True(readForAll >= 300, "The full listing must examine every hint, duplicates included.");
    }

    private static GroupMembership GroupsOf(IRedisCache cache)
    {
        var context = (CacheContext)cache.GetType().GetField("_context", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(cache)!;
        return context.Groups;
    }
}
