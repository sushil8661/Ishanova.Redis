using System.IO;
using System.Text;
using Ishanova.Redis.RedisCache.Internal;
using Ishanova.Redis.RedisCache.Internal.Compatibility;
using Ishanova.Redis.RedisCache.Internal.Keys;
using Ishanova.Redis.RedisCache.Internal.Resilience;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

// StackExchange.Redis 3.x marks the exception constructors used to simulate server replies as obsolete (X-05 builds).
#pragma warning disable CS0618

namespace Ishanova.Redis.RedisCache.Tests.Unit;

/// <summary>Unit tests added by the final campaign: breaker ratio rule, failure classification, events, keys, reload, sources.</summary>
public sealed class CampaignUnitTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // ---- Circuit breaker: intermittent failures (defect: consecutive-only breaker never tripped) ----

    [Fact]
    public void C01_Breaker_IntermittentFailuresAboveTheRatio_OpenTheCircuit()
    {
        var time = new FakeTimeProvider();
        var breaker = new RedisCircuitBreaker(
            new CircuitBreakerOptions { ConsecutiveFailureThreshold = 100, FailureRatioThreshold = 0.5, MinimumThroughput = 20, SamplingDuration = TimeSpan.FromSeconds(30) },
            time,
            NullLogger.Instance,
            "test");
        var transitions = new List<(CircuitState From, CircuitState To, CircuitTripReason Reason)>();
        breaker.StateChanged = (from, to, reason) => transitions.Add((from, to, reason));

        // Alternate success and failure: never two failures in a row, so the consecutive rule can never trip.
        for (var i = 0; i < 40 && breaker.State == CircuitState.Closed; i++)
        {
            if (i % 2 == 0)
            {
                breaker.RecordSuccess();
            }
            else
            {
                breaker.RecordFailure();
            }
        }

        Assert.Equal(CircuitState.Open, breaker.State);
        Assert.Contains(transitions, t => t.To == CircuitState.Open && t.Reason == CircuitTripReason.FailureRatio);
    }

    [Fact]
    public void C02_Breaker_FailuresBelowTheRatio_KeepTheCircuitClosed()
    {
        var breaker = new RedisCircuitBreaker(
            new CircuitBreakerOptions { ConsecutiveFailureThreshold = 100, FailureRatioThreshold = 0.5, MinimumThroughput = 20 },
            new FakeTimeProvider(),
            NullLogger.Instance,
            "test");

        for (var i = 0; i < 200; i++)
        {
            if (i % 4 == 0)
            {
                breaker.RecordFailure();
            }
            else
            {
                breaker.RecordSuccess();
            }
        }

        Assert.Equal(CircuitState.Closed, breaker.State);
    }

    [Fact]
    public void C03_Breaker_FailuresOutsideTheSamplingWindow_AreForgotten()
    {
        var time = new FakeTimeProvider();
        var breaker = new RedisCircuitBreaker(
            new CircuitBreakerOptions { ConsecutiveFailureThreshold = 100, FailureRatioThreshold = 0.5, MinimumThroughput = 20, SamplingDuration = TimeSpan.FromSeconds(10) },
            time,
            NullLogger.Instance,
            "test");

        for (var i = 0; i < 9; i++)
        {
            breaker.RecordFailure();
            breaker.RecordSuccess();
        }

        time.Advance(TimeSpan.FromSeconds(11));
        breaker.RecordFailure();

        Assert.Equal(CircuitState.Closed, breaker.State);
        Assert.Equal((1, 1), breaker.WindowTotals());
    }

    [Fact]
    public void C04_Breaker_AuthenticationFailure_OpensAtOnce_AndRecoversThroughAProbe()
    {
        var time = new FakeTimeProvider();
        var breaker = new RedisCircuitBreaker(new CircuitBreakerOptions { BreakDuration = TimeSpan.FromSeconds(5) }, time, NullLogger.Instance, "test");
        CircuitTripReason? reason = null;
        breaker.StateChanged = (_, to, why) =>
        {
            if (to == CircuitState.Open)
            {
                reason = why;
            }
        };

        breaker.RecordFailure(immediately: true);
        Assert.Equal(CircuitState.Open, breaker.State);
        Assert.Equal(CircuitTripReason.AuthenticationFailed, reason);

        time.Advance(TimeSpan.FromSeconds(6));
        Assert.True(breaker.TryAcquirePermission());
        breaker.RecordSuccess();
        Assert.Equal(CircuitState.Closed, breaker.State);
    }

    [Fact]
    public void C05_Breaker_Reconfigure_AppliesNewThresholds()
    {
        var breaker = new RedisCircuitBreaker(new CircuitBreakerOptions { ConsecutiveFailureThreshold = 10, FailureRatioThreshold = 0 }, new FakeTimeProvider(), NullLogger.Instance, "test");
        breaker.Reconfigure(new CircuitBreakerOptions { ConsecutiveFailureThreshold = 2, FailureRatioThreshold = 0 });

        breaker.RecordFailure();
        breaker.RecordFailure();

        Assert.Equal(CircuitState.Open, breaker.State);
    }

    // ---- Failure classification (authentication, NOPERM) ----

    [Fact]
    public void C06_Classifier_RefusedCredentials_AreAuthenticationFailures()
    {
        var inner = new RedisServerException("WRONGPASS invalid username-password pair or user is disabled.");
        var connection = new RedisConnectionException(ConnectionFailureType.AuthenticationFailure, "Authentication failed", inner);
        var outer = new RedisConnectionException(ConnectionFailureType.UnableToConnect, "message timed out in the backlog", connection);

        var failure = RedisErrorClassifier.Classify(outer);

        Assert.NotNull(failure);
        Assert.Equal(CacheWriteFailureReason.AuthenticationFailed, failure!.Reason);
        Assert.True(failure.OpensCircuitImmediately);
        Assert.False(failure.IsTransient);
        Assert.Equal(CacheFailureReason.AuthenticationFailed, failure.ReadFailure);
    }

    [Theory]
    [InlineData("NOAUTH Authentication required.")]
    [InlineData("Error: NOAUTH Authentication required.")]
    [InlineData("WRONGPASS invalid username-password pair")]
    public void C07_Classifier_AuthReplies_AreAuthenticationFailures(string message)
    {
        var failure = RedisErrorClassifier.Classify(new RedisServerException(message));

        Assert.Equal(CacheWriteFailureReason.AuthenticationFailed, failure!.Reason);
    }

    [Fact]
    public void C08_Classifier_NoPermission_IsPermissionDenied_AndDoesNotCountTowardTheCircuit()
    {
        var failure = RedisErrorClassifier.Classify(new RedisServerException("NOPERM User limited has no permissions to run the 'evalsha' command"));

        Assert.Equal(CacheWriteFailureReason.PermissionDenied, failure!.Reason);
        Assert.False(failure.CountsTowardCircuit);
        Assert.Equal(CacheFailureReason.PermissionDenied, failure.ReadFailure);
    }

    // ---- Events ----

    [Fact]
    public void C09_Events_WithoutSubscribers_AreDisabled()
    {
        var events = NewEvents();

        Assert.False(events.IsEnabled(CacheEventTypes.CacheHit));
        Assert.Equal(CacheEventTypes.None, events.SubscribedTypes);
    }

    [Fact]
    public async Task C10_Events_AreDeliveredOnlyToMatchingSubscriptions_InOrder()
    {
        var events = NewEvents();
        var hits = new List<string>();
        var all = 0;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var hitSubscription = events.Subscribe(CacheEventTypes.CacheHit, e =>
        {
            lock (hits)
            {
                hits.Add(e.Key!);
                if (hits.Count == 50)
                {
                    done.TrySetResult(true);
                }
            }
        });
        using var allSubscription = events.Subscribe(CacheEventTypes.All, (_, _) =>
        {
            Interlocked.Increment(ref all);
            return default;
        });

        for (var i = 0; i < 50; i++)
        {
            events.Raise(new CacheEvent(events, CacheEventTypes.CacheHit, null) { Key = "k" + i });
            events.Raise(new CacheEvent(events, CacheEventTypes.CacheMiss, null) { Key = "m" + i });
        }

        Assert.Same(done.Task, await Task.WhenAny(done.Task, Task.Delay(5_000, Token)));
        await WaitForAsync(() => Volatile.Read(ref all) == 100);

        Assert.Equal(Enumerable.Range(0, 50).Select(i => "k" + i), hits);
        Assert.Equal(CacheEventTypes.All, events.SubscribedTypes);
    }

    [Fact]
    public async Task C11_Events_AThrowingHandler_DoesNotStopDelivery()
    {
        var events = NewEvents();
        var delivered = 0;
        using var subscription = events.Subscribe(CacheEventTypes.Removed, e =>
        {
            Interlocked.Increment(ref delivered);
            throw new InvalidOperationException("handler bug");
        });

        for (var i = 0; i < 10; i++)
        {
            events.Raise(new CacheEvent(events, CacheEventTypes.Removed, null) { Key = "k" });
        }

        await WaitForAsync(() => Volatile.Read(ref delivered) == 10);
    }

    [Fact]
    public async Task C12_Events_ASlowHandler_DropsBeyondTheQueueCapacity_WithoutBlocking()
    {
        var events = NewEvents(capacity: 16);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = events.Subscribe(CacheEventTypes.CacheMiss, async (_, ct) => await release.Task.WaitAsync(ct));

        var started = DateTime.UtcNow;
        for (var i = 0; i < 1_000; i++)
        {
            events.Raise(new CacheEvent(events, CacheEventTypes.CacheMiss, null));
        }

        var elapsed = DateTime.UtcNow - started;
        release.SetResult(true);

        Assert.True(elapsed < TimeSpan.FromSeconds(1), "Raising blocked for " + elapsed);
        Assert.InRange(events.DroppedEventCount, 1_000 - 17, 1_000 - 16);
        await Task.Yield();
    }

    [Fact]
    public async Task C13_Events_DisposedSubscription_ReceivesNothingMore()
    {
        var events = NewEvents();
        var delivered = 0;
        var subscription = events.Subscribe(CacheEventTypes.Added, _ => Interlocked.Increment(ref delivered));
        events.Raise(new CacheEvent(events, CacheEventTypes.Added, null));
        await WaitForAsync(() => Volatile.Read(ref delivered) == 1);

        subscription.Dispose();
        events.Raise(new CacheEvent(events, CacheEventTypes.Added, null));
        await Task.Delay(100, Token);

        Assert.Equal(1, Volatile.Read(ref delivered));
        Assert.False(events.IsEnabled(CacheEventTypes.Added));
    }

    [Fact]
    public async Task C14_Events_RaisedFromInsideAHandler_AreSuppressed()
    {
        var events = NewEvents();
        var delivered = 0;
        using var subscription = events.Subscribe(CacheEventTypes.CacheHit, e =>
        {
            Interlocked.Increment(ref delivered);

            // A handler that triggers the cache again must not start a loop.
            if (events.IsEnabled(CacheEventTypes.CacheHit))
            {
                events.Raise(new CacheEvent(events, CacheEventTypes.CacheHit, null));
            }
        });

        events.Raise(new CacheEvent(events, CacheEventTypes.CacheHit, null));
        await Task.Delay(200, Token);

        Assert.Equal(1, Volatile.Read(ref delivered));
    }

    [Fact]
    public void C15_Events_SubscribeValidatesItsArguments()
    {
        var events = NewEvents();

        Assert.Throws<ArgumentException>(() => events.Subscribe(CacheEventTypes.None, _ => { }));
        Assert.Throws<ArgumentException>(() => events.Subscribe((CacheEventTypes)(1L << 40), _ => { }));
        Assert.Throws<ArgumentNullException>(() => events.Subscribe(CacheEventTypes.All, (Action<CacheEvent>)null!));
    }

    // ---- Keys ----

    [Theory]
    [InlineData(null, "order:1")]
    [InlineData("tenant-a", "order:1")]
    [InlineData("t", "a:b:c")]
    public void C16_ReadableIdentifiers_RoundTripTenantAndKey(string? tenant, string key)
    {
        var id = KeySegmentEncoder.EncodeIdentifier(tenant, key);

        Assert.True(KeySegmentEncoder.TryDecodeReadable(id, out var decodedTenant, out var decodedKey));
        Assert.Equal(tenant ?? string.Empty, decodedTenant);
        Assert.Equal(key, decodedKey);
    }

    [Fact]
    public void C17_HashedIdentifiers_CannotBeDecoded()
    {
        var id = KeySegmentEncoder.EncodeIdentifier("tenant", "key", alwaysHash: true);

        Assert.False(KeySegmentEncoder.TryDecodeReadable(id, out _, out _));
    }

    // ---- Runtime reload ----

    [Fact]
    public void C18_Reload_AppliesRuntimeSettings_AndReportsRestartOnlySettings()
    {
        var live = new RedisCacheOptions();
        var next = new RedisCacheOptions
        {
            ThrowOnReadFailure = true,
            JitterRatio = 0.2,
            KeyPrefix = "other",
            CircuitBreaker = new CircuitBreakerOptions { BreakDuration = TimeSpan.FromSeconds(3) },
            Bulk = new BulkOptions { MaxBatchSize = 50 },
            LocalCache = new LocalCacheOptions { Enabled = true },
        };

        var (applied, ignored) = OptionsReload.Apply(live, next);

        Assert.True(live.ThrowOnReadFailure);
        Assert.Equal(0.2, live.JitterRatio);
        Assert.Equal(TimeSpan.FromSeconds(3), live.CircuitBreaker.BreakDuration);
        Assert.Equal(50, live.Bulk.MaxBatchSize);
        Assert.Equal("isc", live.KeyPrefix);
        Assert.False(live.LocalCache.Enabled);
        Assert.Equal(4, applied.Count);
        Assert.Equal(new[] { "KeyPrefix", "LocalCache.Enabled" }, ignored);
    }

    [Fact]
    public void C19_Reload_WithIdenticalOptions_ChangesNothing()
    {
        var (applied, ignored) = OptionsReload.Apply(new RedisCacheOptions(), new RedisCacheOptions());

        Assert.Empty(applied);
        Assert.Empty(ignored);
    }

    // ---- Concurrency helper ----

    [Fact]
    public async Task C20_ForEachAsync_KeepsOrder_AndBoundsConcurrency()
    {
        var running = 0;
        var peak = 0;
        var items = Enumerable.Range(0, 100).ToList();

        var results = await Concurrency.ForEachAsync(items, 4, async item =>
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref peak, now);
            await Task.Delay(1, Token);
            Interlocked.Decrement(ref running);
            return item * 2;
        });

        Assert.Equal(items.Select(i => i * 2), results);
        Assert.InRange(peak, 1, 4);
    }

    // ---- Initialization sources ----

    [Fact]
    public async Task C21_JsonSource_StreamsArrayElements()
    {
        var json = "[" + string.Join(",", Enumerable.Range(0, 1_000).Select(i => "{\"Id\":" + i + ",\"Name\":\"n" + i + "\"}")) + "]";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var source = CacheInitializationSource.FromJson<Item>(stream, item => "item:" + item.Id);

        var records = await ToListAsync(source);

        Assert.Equal(1_000, records.Count);
        Assert.Equal("item:999", records[^1].Key);
        Assert.Equal("n999", records[^1].Value.Name);
    }

    [Fact]
    public async Task C22_JsonObjectSource_UsesPropertyNamesAsKeys()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("{\"a\":{\"Id\":1,\"Name\":\"x\"},\"b\":{\"Id\":2,\"Name\":\"y\"}}"));

        var records = await ToListAsync(CacheInitializationSource.FromJsonObject<Item>(stream));

        Assert.Equal(new[] { "a", "b" }, records.Select(r => r.Key).OrderBy(k => k));
    }

    [Fact]
    public async Task C23_PagedSource_StopsAtTheFirstEmptyPage()
    {
        var calls = 0;
        var source = CacheInitializationSource.FromPages<int>(
            (page, _) =>
            {
                calls++;
                IReadOnlyCollection<int> items = page < 3 ? Enumerable.Range(page * 10, 10).ToArray() : Array.Empty<int>();
                return new ValueTask<IReadOnlyCollection<int>>(items);
            },
            i => "n:" + i);

        var records = await ToListAsync(source);

        Assert.Equal(30, records.Count);
        Assert.Equal(4, calls);
    }

    [Fact]
    public async Task C24_JsonFileSource_IsOpenedWhenTheLoadStarts()
    {
        var path = Path.Combine(Path.GetTempPath(), "isc-init-" + Guid.NewGuid().ToString("N") + ".json");
        var source = CacheInitializationSource.FromJsonFile<Item>(path, item => "item:" + item.Id);
        File.WriteAllText(path, "[{\"Id\":7,\"Name\":\"seven\"}]");
        try
        {
            var records = await ToListAsync(source);

            Assert.Single(records);
            Assert.Equal("item:7", records[0].Key);
        }
        finally
        {
            File.Delete(path);
        }
    }

    public sealed record Item(int Id, string Name);

    private static RedisCacheEvents NewEvents(int capacity = 1024) =>
        new("test", "isc", capacity, NullLogger.Instance, TimeProvider.System);

    private static async Task<List<CacheInitializationRecord<T>>> ToListAsync<T>(CacheInitializationSource<T> source)
    {
        var records = new List<CacheInitializationRecord<T>>();
        await foreach (var record in source.ReadAsync(Token))
        {
            records.Add(record);
        }

        return records;
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition not met within 5 s.");
            await Task.Delay(10, Token);
        }
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }
}
