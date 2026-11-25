using System.Collections.Concurrent;

namespace LlmGuard.Budget;

public sealed record ModelPricing(decimal InputPerMillionUsd, decimal OutputPerMillionUsd)
{
    public decimal CalculateCost(long inputTokens, long outputTokens) =>
        (inputTokens * InputPerMillionUsd + outputTokens * OutputPerMillionUsd) / 1_000_000m;
}

public sealed class PricingCatalog
{
    private readonly Dictionary<string, ModelPricing> _prices = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gpt-4o-mini"] = new(0.15m, 0.60m),
        ["gpt-4o"] = new(2.50m, 10.00m),
        ["claude-sonnet"] = new(3.00m, 15.00m),
        ["claude-haiku"] = new(0.80m, 4.00m),
        ["gemini-flash"] = new(0.10m, 0.40m),
        ["gemini-pro"] = new(1.25m, 5.00m)
    };

    public ModelPricing DefaultPricing { get; set; } = new(1.00m, 3.00m);

    public PricingCatalog WithModel(string modelId, decimal inputPerMillionUsd, decimal outputPerMillionUsd)
    {
        _prices[modelId] = new ModelPricing(inputPerMillionUsd, outputPerMillionUsd);
        return this;
    }

    public ModelPricing Resolve(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return DefaultPricing;
        }

        if (_prices.TryGetValue(modelId, out var exact))
        {
            return exact;
        }

        foreach (var kv in _prices)
        {
            if (modelId.Contains(kv.Key, StringComparison.OrdinalIgnoreCase))
            {
                return kv.Value;
            }
        }

        return DefaultPricing;
    }
}

public sealed record TenantBudgetUsage(
    string TenantId,
    long TokensUsed,
    decimal CostUsd,
    DateTimeOffset WindowStart,
    DateTimeOffset WindowResetAt);

public sealed record BudgetDecision(
    bool Allowed,
    TenantBudgetUsage Usage,
    string? RejectionReason = null);

public interface ITokenBudgetStore
{
    ValueTask<BudgetDecision> CheckAsync(
        string tenantId,
        BudgetPolicy policy,
        CancellationToken cancellationToken = default);

    ValueTask<TenantBudgetUsage> RecordAsync(
        string tenantId,
        long totalTokens,
        decimal costUsd,
        BudgetPolicy policy,
        CancellationToken cancellationToken = default);

    TenantBudgetUsage? GetUsage(string tenantId);
}

public sealed record BudgetPolicy(
    long MaxTokensPerWindow,
    decimal MaxCostUsdPerWindow,
    TimeSpan WindowDuration);

/// <summary>
/// Thread-safe, per-tenant fixed-window budget store with atomic usage accounting.
/// </summary>
public sealed class InMemoryTokenBudgetStore : ITokenBudgetStore
{
    private sealed class TenantWindowState
    {
        public readonly object SyncRoot = new();
        public DateTimeOffset WindowStart;
        public long TokensUsed;
        public decimal CostUsd;
    }

    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, TenantWindowState> _states = new(StringComparer.OrdinalIgnoreCase);

    public InMemoryTokenBudgetStore(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public ValueTask<BudgetDecision> CheckAsync(
        string tenantId,
        BudgetPolicy policy,
        CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        var state = _states.GetOrAdd(tenantId, _ => new TenantWindowState { WindowStart = now });

        lock (state.SyncRoot)
        {
            RollWindowIfExpired(state, now, policy.WindowDuration);
            var usage = Snapshot(tenantId, state, policy.WindowDuration);

            if (policy.MaxTokensPerWindow > 0 && state.TokensUsed >= policy.MaxTokensPerWindow)
            {
                return ValueTask.FromResult(new BudgetDecision(
                    false,
                    usage,
                    $"Tenant '{tenantId}' exceeded token budget ({state.TokensUsed}/{policy.MaxTokensPerWindow}). Resets at {usage.WindowResetAt:O}."));
            }

            if (policy.MaxCostUsdPerWindow > 0 && state.CostUsd >= policy.MaxCostUsdPerWindow)
            {
                return ValueTask.FromResult(new BudgetDecision(
                    false,
                    usage,
                    $"Tenant '{tenantId}' exceeded USD cost budget (${state.CostUsd:F4}/${policy.MaxCostUsdPerWindow:F4}). Resets at {usage.WindowResetAt:O}."));
            }

            return ValueTask.FromResult(new BudgetDecision(true, usage));
        }
    }

    public ValueTask<TenantBudgetUsage> RecordAsync(
        string tenantId,
        long totalTokens,
        decimal costUsd,
        BudgetPolicy policy,
        CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        var state = _states.GetOrAdd(tenantId, _ => new TenantWindowState { WindowStart = now });

        lock (state.SyncRoot)
        {
            RollWindowIfExpired(state, now, policy.WindowDuration);
            state.TokensUsed += Math.Max(0, totalTokens);
            state.CostUsd += Math.Max(0m, costUsd);
            return ValueTask.FromResult(Snapshot(tenantId, state, policy.WindowDuration));
        }
    }

    public TenantBudgetUsage? GetUsage(string tenantId)
    {
        if (!_states.TryGetValue(tenantId, out var state))
        {
            return null;
        }

        lock (state.SyncRoot)
        {
            return new TenantBudgetUsage(tenantId, state.TokensUsed, state.CostUsd, state.WindowStart, state.WindowStart);
        }
    }

    private static void RollWindowIfExpired(TenantWindowState state, DateTimeOffset now, TimeSpan duration)
    {
        if (now - state.WindowStart >= duration)
        {
            state.WindowStart = now;
            state.TokensUsed = 0;
            state.CostUsd = 0m;
        }
    }

    private static TenantBudgetUsage Snapshot(string tenantId, TenantWindowState state, TimeSpan duration) =>
        new(tenantId, state.TokensUsed, state.CostUsd, state.WindowStart, state.WindowStart.Add(duration));
}
