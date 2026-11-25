using Microsoft.Extensions.AI;

namespace LlmGuard;

/// <summary>
/// Standardized metadata keys carried through <see cref="ChatOptions.AdditionalProperties"/>
/// and <see cref="ChatResponse.AdditionalProperties"/> across the LlmGuard middleware pipeline.
/// </summary>
public static class LlmGuardContext
{
    public const string TenantIdKey = "llmguard.tenant_id";
    public const string OperationNameKey = "llmguard.operation";
    public const string ProviderNameKey = "llmguard.provider";
    public const string ValidationAttemptsKey = "llmguard.validation_attempts";
    public const string EstimatedCostUsdKey = "llmguard.cost_usd";

    public static ChatOptions WithTenant(this ChatOptions options, string tenantId)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        options.AdditionalProperties ??= new AdditionalPropertiesDictionary();
        options.AdditionalProperties[TenantIdKey] = tenantId;
        return options;
    }

    public static ChatOptions WithOperation(this ChatOptions options, string operationName)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationName);
        options.AdditionalProperties ??= new AdditionalPropertiesDictionary();
        options.AdditionalProperties[OperationNameKey] = operationName;
        return options;
    }

    public static string? GetTenantId(ChatOptions? options) =>
        options?.AdditionalProperties?.TryGetValue(TenantIdKey, out var value) == true
            ? value?.ToString()
            : null;

    public static string? GetOperationName(ChatOptions? options) =>
        options?.AdditionalProperties?.TryGetValue(OperationNameKey, out var value) == true
            ? value?.ToString()
            : null;
}
