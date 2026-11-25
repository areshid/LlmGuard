using LlmGuard.Budget;
using LlmGuard.Failover;
using LlmGuard.Telemetry;
using LlmGuard.Validation;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace LlmGuard;

/// <summary>
/// Fluent middleware extensions for composing LlmGuard layers onto any <see cref="ChatClientBuilder"/>.
/// </summary>
public static class LlmGuardBuilderExtensions
{
    public static ChatClientBuilder UseLlmGuardTelemetry(
        this ChatClientBuilder builder,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.Use(inner => new TelemetryChatClient(inner, timeProvider));
    }

    public static ChatClientBuilder UseTokenBudget(
        this ChatClientBuilder builder,
        ITokenBudgetStore store,
        BudgetOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.Use(inner => new BudgetedChatClient(inner, store, options));
    }

    public static ChatClientBuilder UseOutputValidation(
        this ChatClientBuilder builder,
        IEnumerable<IOutputValidator> validators,
        ValidationOptions? options = null,
        ILogger<ValidatedChatClient>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.Use(inner => new ValidatedChatClient(inner, validators, options, logger));
    }

    public static ChatClientBuilder UseOutputValidation(
        this ChatClientBuilder builder,
        IOutputValidator validator,
        ValidationOptions? options = null,
        ILogger<ValidatedChatClient>? logger = null) =>
        builder.UseOutputValidation([validator], options, logger);

    /// <summary>
    /// Builds a complete production-hardened <see cref="IChatClient"/> pipeline in the recommended order:
    /// Telemetry -> Multi-Tenant Budget -> Output Validation/Repair -> Multi-Provider Failover.
    /// </summary>
    public static IChatClient BuildGuardedPipeline(
        IEnumerable<NamedChatClient> providers,
        FailoverOptions? failoverOptions = null,
        ITokenBudgetStore? budgetStore = null,
        BudgetOptions? budgetOptions = null,
        IEnumerable<IOutputValidator>? validators = null,
        ValidationOptions? validationOptions = null,
        TimeProvider? timeProvider = null)
    {
        var failover = new ResilientFailoverChatClient(providers, failoverOptions, timeProvider);
        var builder = failover.AsBuilder();

        if (validators is not null)
        {
            var list = validators.ToList();
            if (list.Count > 0)
            {
                builder.UseOutputValidation(list, validationOptions);
            }
        }

        if (budgetStore is not null)
        {
            builder.UseTokenBudget(budgetStore, budgetOptions);
        }

        builder.UseLlmGuardTelemetry(timeProvider);
        return builder.Build();
    }
}
