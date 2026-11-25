using System.Collections.Concurrent;
using LlmGuard.Budget;
using LlmGuard.Redis;
using Microsoft.Extensions.Time.Testing;

namespace LlmGuard.Tests;

public sealed class RedisTokenBudgetStoreTests
{
    private sealed class FakeRedisExecutor : IRedisBudgetExecutor
    {
        private readonly ConcurrentDictionary<string, (long Tokens, long MicroUsd, long TtlMs)> _buckets = new();
        public List<(string Key, long Tokens, long MicroUsd, long TtlMs)> RecordedCalls { get; } = [];

        public ValueTask<RedisBucketCounters> ReadBucketAsync(string key, CancellationToken cancellationToken = default)
        {
            if (_buckets.TryGetValue(key, out var v))
            {
                return ValueTask.FromResult(new RedisBucketCounters(v.Tokens, v.MicroUsd));
            }

            return ValueTask.FromResult(new RedisBucketCounters(0, 0));
        }

        public ValueTask<RedisBucketCounters> IncrementBucketAtomicAsync(
            string key,
            long tokenDelta,
            long microUsdDelta,
            long ttlMilliseconds,
            CancellationToken cancellationToken = default)
        {
            lock (RecordedCalls)
            {
                RecordedCalls.Add((key, tokenDelta, microUsdDelta, ttlMilliseconds));
            }

            var updated = _buckets.AddOrUpdate(
                key,
                _ => (tokenDelta, microUsdDelta, ttlMilliseconds),
                (_, prev) => (prev.Tokens + tokenDelta, prev.MicroUsd + microUsdDelta, prev.TtlMs));

            return ValueTask.FromResult(new RedisBucketCounters(updated.Tokens, updated.MicroUsd));
        }
    }

    [Fact]
    public async Task SharedRedisBackend_EnforcesExactMicroUsdBudgetAcrossMultipleNodes()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 25, 15, 0, 0, TimeSpan.Zero));
        var sharedRedis = new FakeRedisExecutor();
        var options = new RedisBudgetOptions { KeyPrefix = "prod:llm", TtlBuffer = TimeSpan.FromSeconds(30) };

        // Simulate two independent app instances sharing the same Redis store.
        var nodeA = new RedisTokenBudgetStore(sharedRedis, options, clock);
        var nodeB = new RedisTokenBudgetStore(sharedRedis, options, clock);
        var policy = new BudgetPolicy(MaxTokensPerWindow: 100_000, MaxCostUsdPerWindow: 0.000500m, WindowDuration: TimeSpan.FromMinutes(10));

        await nodeA.RecordAsync("tenant-fin", 500, 0.000125m, policy);
        var afterB = await nodeB.RecordAsync("tenant-fin", 750, 0.000375m, policy);

        // Integer micro-USD ensures exact decimal equality ($0.000125 + $0.000375 == $0.000500).
        Assert.Equal(1_250, afterB.TokensUsed);
        Assert.Equal(0.000500m, afterB.CostUsd);

        // Node A immediately sees the shared budget cap exceeded.
        var decision = await nodeA.CheckAsync("tenant-fin", policy);
        Assert.False(decision.Allowed);
        Assert.Contains("distributed USD budget", decision.RejectionReason);

        // Verify TTL included window + buffer (10m + 30s = 630,000 ms).
        Assert.All(sharedRedis.RecordedCalls, c => Assert.Equal(630_000L, c.TtlMs));

        // Advancing time into next 10-minute bucket creates a fresh key and allows requests again.
        clock.Advance(TimeSpan.FromMinutes(10));
        var nextDecision = await nodeA.CheckAsync("tenant-fin", policy);
        Assert.True(nextDecision.Allowed);
        Assert.Equal(0, nextDecision.Usage.TokensUsed);
    }

    [Fact]
    public void ComputeBucket_ProducesDeterministicKeyAndAlignedBoundaries()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 25, 15, 7, 30, TimeSpan.Zero));
        var store = new RedisTokenBudgetStore(new FakeRedisExecutor(), new RedisBudgetOptions { KeyPrefix = "lg" }, clock);

        var (key, start, reset) = store.ComputeBucket("acme", TimeSpan.FromMinutes(5));

        Assert.StartsWith("lg:acme:", key);
        Assert.Equal(new DateTimeOffset(2026, 11, 25, 15, 5, 0, TimeSpan.Zero), start);
        Assert.Equal(new DateTimeOffset(2026, 11, 25, 15, 10, 0, TimeSpan.Zero), reset);
    }
}
