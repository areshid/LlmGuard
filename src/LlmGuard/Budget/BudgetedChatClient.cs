using LlmGuard.Telemetry;
using Microsoft.Extensions.AI;

namespace LlmGuard.Budget;

public sealed class BudgetOptions
{
    public long MaxTokensPerWindow { get; set; } = 100_000;
    public decimal MaxCostUsdPerWindow { get; set; } = 5.00m;
    public TimeSpan WindowDuration { get; set; } = TimeSpan.FromHours(1);
    public string DefaultTenantId { get; set; } = "default";
    public bool RequireTenantId { get; set; }
    public PricingCatalog Pricing { get; set; } = new();

    public BudgetPolicy ToPolicy() => new(MaxTokensPerWindow, MaxCostUsdPerWindow, WindowDuration);
}

public sealed class BudgetExceededException : Exception
{
    public TenantBudgetUsage Usage { get; }

    public BudgetExceededException(string message, TenantBudgetUsage usage)
        : base(message)
    {
        Usage = usage;
    }
}

/// <summary>
/// Enforces per-tenant token and USD spend ceilings before dispatching calls to upstream LLMs
/// and atomically records actual token consumption upon completion.
/// </summary>
public sealed class BudgetedChatClient : DelegatingChatClient
{
    private readonly ITokenBudgetStore _store;
    private readonly BudgetOptions _options;

    public BudgetedChatClient(
        IChatClient innerClient,
        ITokenBudgetStore store,
        BudgetOptions? options = null)
        : base(innerClient)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _options = options ?? new BudgetOptions();
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var tenantId = ResolveTenantId(options);
        var policy = _options.ToPolicy();

        var decision = await _store.CheckAsync(tenantId, policy, cancellationToken).ConfigureAwait(false);
        if (!decision.Allowed)
        {
            throw new BudgetExceededException(
                decision.RejectionReason ?? $"Tenant '{tenantId}' exceeded LLM budget.",
                decision.Usage);
        }

        var response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);

        var inputTokens = response.Usage?.InputTokenCount ?? EstimateTokens(messages);
        var outputTokens = response.Usage?.OutputTokenCount ?? EstimateTokens(response.Text);
        var totalTokens = response.Usage?.TotalTokenCount ?? (inputTokens + outputTokens);

        var modelId = response.ModelId ?? options?.ModelId;
        var costUsd = _options.Pricing.Resolve(modelId).CalculateCost(inputTokens, outputTokens);

        await _store.RecordAsync(tenantId, totalTokens, costUsd, policy, cancellationToken).ConfigureAwait(false);

        response.AdditionalProperties ??= new AdditionalPropertiesDictionary();
        response.AdditionalProperties[LlmGuardContext.EstimatedCostUsdKey] = costUsd;

        var provider = response.AdditionalProperties.TryGetValue(LlmGuardContext.ProviderNameKey, out var p)
            ? p?.ToString() ?? "unknown"
            : "unknown";
        LlmGuardDiagnostics.RecordUsage(provider, tenantId, inputTokens, outputTokens, costUsd);

        return response;
    }

    private string ResolveTenantId(ChatOptions? options)
    {
        var tenantId = LlmGuardContext.GetTenantId(options);
        if (!string.IsNullOrWhiteSpace(tenantId))
        {
            return tenantId;
        }

        if (_options.RequireTenantId)
        {
            throw new InvalidOperationException(
                $"A tenant ID is required. Call options.WithTenant(\"...\") to set '{LlmGuardContext.TenantIdKey}'.");
        }

        return _options.DefaultTenantId;
    }

    private static long EstimateTokens(IEnumerable<ChatMessage> messages) =>
        messages.Sum(m => EstimateTokens(m.Text));

    private static long EstimateTokens(string? text) =>
        string.IsNullOrEmpty(text) ? 0 : Math.Max(1, text.Length / 4);
}
