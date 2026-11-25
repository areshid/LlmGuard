using LlmGuard.Budget;
using StackExchange.Redis;

namespace LlmGuard.Redis;

public sealed class RedisBudgetOptions
{
    public string KeyPrefix { get; set; } = "llmguard:budget";
    public int Database { get; set; } = -1;
    public TimeSpan TtlBuffer { get; set; } = TimeSpan.FromMinutes(1);
}

public sealed record RedisBucketCounters(long Tokens, long MicroUsd);

/// <summary>
/// Abstraction over Redis bucket reads and atomic Lua increments, enabling deterministic unit tests
/// alongside real <see cref="IConnectionMultiplexer"/> execution in production.
/// </summary>
public interface IRedisBudgetExecutor
{
    ValueTask<RedisBucketCounters> ReadBucketAsync(string key, CancellationToken cancellationToken = default);

    ValueTask<RedisBucketCounters> IncrementBucketAtomicAsync(
        string key,
        long tokenDelta,
        long microUsdDelta,
        long ttlMilliseconds,
        CancellationToken cancellationToken = default);
}

internal sealed class StackExchangeRedisBudgetExecutor(
    IConnectionMultiplexer multiplexer,
    int database) : IRedisBudgetExecutor
{
    /// <summary>
    /// Atomically increments token and micro-USD integer counters and sets an expiry on first write.
    /// Integer micro-USD (1 USD = 1,000,000 micro-USD) avoids IEEE-754 float drift in billing ledgers.
    /// </summary>
    public const string RecordLuaScript = """
        local tokens = redis.call('HINCRBY', KEYS[1], 'tokens', tonumber(ARGV[1]))
        local microUsd = redis.call('HINCRBY', KEYS[1], 'micro_usd', tonumber(ARGV[2]))
        if redis.call('PTTL', KEYS[1]) < 0 then
            redis.call('PEXPIRE', KEYS[1], tonumber(ARGV[3]))
        end
        return {tokens, microUsd}
        """;

    private IDatabase Db => multiplexer.GetDatabase(database);

    public async ValueTask<RedisBucketCounters> ReadBucketAsync(string key, CancellationToken cancellationToken = default)
    {
        var values = await Db.HashGetAsync(key, ["tokens", "micro_usd"]).ConfigureAwait(false);
        var tokens = values[0].HasValue && long.TryParse(values[0].ToString(), out var t) ? t : 0L;
        var microUsd = values[1].HasValue && long.TryParse(values[1].ToString(), out var m) ? m : 0L;
        return new RedisBucketCounters(tokens, microUsd);
    }

    public async ValueTask<RedisBucketCounters> IncrementBucketAtomicAsync(
        string key,
        long tokenDelta,
        long microUsdDelta,
        long ttlMilliseconds,
        CancellationToken cancellationToken = default)
    {
        var result = (RedisResult[]?)await Db.ScriptEvaluateAsync(
            RecordLuaScript,
            [(RedisKey)key],
            [(RedisValue)tokenDelta, (RedisValue)microUsdDelta, (RedisValue)ttlMilliseconds])
            .ConfigureAwait(false);

        if (result is { Length: >= 2 })
        {
            return new RedisBucketCounters((long)result[0], (long)result[1]);
        }

        return new RedisBucketCounters(tokenDelta, microUsdDelta);
    }
}

/// <summary>
/// Distributed multi-tenant <see cref="ITokenBudgetStore"/> backed by Redis hash buckets
/// and atomic Lua increments using integer micro-dollars ($1 = 1,000,000 micro-USD).
/// </summary>
public sealed class RedisTokenBudgetStore : ITokenBudgetStore
{
    public const decimal MicroUsdPerDollar = 1_000_000m;

    private readonly IRedisBudgetExecutor _executor;
    private readonly RedisBudgetOptions _options;
    private readonly TimeProvider _timeProvider;

    public RedisTokenBudgetStore(
        IConnectionMultiplexer multiplexer,
        RedisBudgetOptions? options = null,
        TimeProvider? timeProvider = null)
        : this(
            new StackExchangeRedisBudgetExecutor(
                multiplexer ?? throw new ArgumentNullException(nameof(multiplexer)),
                (options ?? new RedisBudgetOptions()).Database),
            options,
            timeProvider)
    {
    }

    public RedisTokenBudgetStore(
        IRedisBudgetExecutor executor,
        RedisBudgetOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _options = options ?? new RedisBudgetOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async ValueTask<BudgetDecision> CheckAsync(
        string tenantId,
        BudgetPolicy policy,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var (key, windowStart, windowReset) = ComputeBucket(tenantId, policy.WindowDuration);
        var counters = await _executor.ReadBucketAsync(key, cancellationToken).ConfigureAwait(false);
        var costUsd = FromMicroUsd(counters.MicroUsd);
        var usage = new TenantBudgetUsage(tenantId, counters.Tokens, costUsd, windowStart, windowReset);

        if (policy.MaxTokensPerWindow > 0 && counters.Tokens >= policy.MaxTokensPerWindow)
        {
            return new BudgetDecision(
                false,
                usage,
                $"Tenant '{tenantId}' exceeded distributed token budget ({counters.Tokens}/{policy.MaxTokensPerWindow}). Resets at {windowReset:O}.");
        }

        if (policy.MaxCostUsdPerWindow > 0 && costUsd >= policy.MaxCostUsdPerWindow)
        {
            return new BudgetDecision(
                false,
                usage,
                $"Tenant '{tenantId}' exceeded distributed USD budget (${costUsd:F6}/${policy.MaxCostUsdPerWindow:F4}). Resets at {windowReset:O}.");
        }

        return new BudgetDecision(true, usage);
    }

    public async ValueTask<TenantBudgetUsage> RecordAsync(
        string tenantId,
        long totalTokens,
        decimal costUsd,
        BudgetPolicy policy,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var (key, windowStart, windowReset) = ComputeBucket(tenantId, policy.WindowDuration);

        var tokenDelta = Math.Max(0, totalTokens);
        var microUsdDelta = ToMicroUsd(Math.Max(0m, costUsd));
        var ttlMs = (long)Math.Ceiling((policy.WindowDuration + _options.TtlBuffer).TotalMilliseconds);

        var updated = await _executor
            .IncrementBucketAtomicAsync(key, tokenDelta, microUsdDelta, ttlMs, cancellationToken)
            .ConfigureAwait(false);

        return new TenantBudgetUsage(tenantId, updated.Tokens, FromMicroUsd(updated.MicroUsd), windowStart, windowReset);
    }

    /// <summary>
    /// Synchronous lookup is intentionally unsupported for network-backed Redis stores;
    /// use <see cref="CheckAsync"/> to query live distributed usage without blocking threads.
    /// </summary>
    public TenantBudgetUsage? GetUsage(string tenantId) => null;

    public (string Key, DateTimeOffset WindowStart, DateTimeOffset WindowReset) ComputeBucket(
        string tenantId,
        TimeSpan windowDuration)
    {
        var windowMs = Math.Max(1L, (long)windowDuration.TotalMilliseconds);
        var nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var bucketId = nowMs / windowMs;
        var startMs = bucketId * windowMs;
        var windowStart = DateTimeOffset.FromUnixTimeMilliseconds(startMs);
        var windowReset = windowStart.AddMilliseconds(windowMs);
        var key = $"{_options.KeyPrefix}:{tenantId}:{bucketId}";
        return (key, windowStart, windowReset);
    }

    public static long ToMicroUsd(decimal usd) =>
        (long)decimal.Round(usd * MicroUsdPerDollar, 0, MidpointRounding.AwayFromZero);

    public static decimal FromMicroUsd(long microUsd) => microUsd / MicroUsdPerDollar;
}
