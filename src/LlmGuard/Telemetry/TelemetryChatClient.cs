using System.Diagnostics;
using System.Diagnostics.Metrics;
using LlmGuard.Failover;
using Microsoft.Extensions.AI;

namespace LlmGuard.Telemetry;

/// <summary>
/// Central OpenTelemetry-compatible <see cref="ActivitySource"/> and <see cref="Meter"/>
/// definitions for LlmGuard pipelines.
/// </summary>
public static class LlmGuardDiagnostics
{
    public const string SourceName = "LlmGuard";
    public const string MeterName = "LlmGuard";

    public static readonly ActivitySource ActivitySource = new(SourceName, "1.0.0");
    public static readonly Meter Meter = new(MeterName, "1.0.0");

    private static readonly Counter<long> RequestsCounter =
        Meter.CreateCounter<long>("llmguard.requests", unit: "{request}", description: "Total LLM requests processed.");

    private static readonly Counter<long> FailoversCounter =
        Meter.CreateCounter<long>("llmguard.failovers", unit: "{failover}", description: "Provider failover transitions.");

    private static readonly Counter<long> ValidationRetriesCounter =
        Meter.CreateCounter<long>("llmguard.validation.retries", unit: "{retry}", description: "Output validation repair retries.");

    private static readonly Counter<long> TokensCounter =
        Meter.CreateCounter<long>("llmguard.tokens.total", unit: "{token}", description: "Tokens consumed by LLM calls.");

    private static readonly Counter<double> CostCounter =
        Meter.CreateCounter<double>("llmguard.cost.usd", unit: "USD", description: "Estimated LLM spend in USD.");

    private static readonly Histogram<double> DurationHistogram =
        Meter.CreateHistogram<double>("llmguard.request.duration.ms", unit: "ms", description: "End-to-end guarded LLM request duration.");

    public static void RecordRequest(string provider, string tenantId, string outcome, double durationMs)
    {
        var tags = new TagList
        {
            { "provider", provider },
            { "tenant_id", tenantId },
            { "outcome", outcome }
        };
        RequestsCounter.Add(1, tags);
        DurationHistogram.Record(durationMs, tags);
    }

    public static void RecordFailover(string fromProvider, string toProvider, ProviderFailureKind failureKind)
    {
        FailoversCounter.Add(1, new TagList
        {
            { "from_provider", fromProvider },
            { "to_provider", toProvider },
            { "failure_kind", failureKind.ToString() }
        });
    }

    public static void RecordValidationRetry(string validatorName)
    {
        ValidationRetriesCounter.Add(1, new TagList
        {
            { "validator", validatorName }
        });
    }

    public static void RecordUsage(string provider, string tenantId, long inputTokens, long outputTokens, decimal costUsd)
    {
        if (inputTokens > 0)
        {
            TokensCounter.Add(inputTokens, new TagList
            {
                { "provider", provider },
                { "tenant_id", tenantId },
                { "direction", "input" }
            });
        }

        if (outputTokens > 0)
        {
            TokensCounter.Add(outputTokens, new TagList
            {
                { "provider", provider },
                { "tenant_id", tenantId },
                { "direction", "output" }
            });
        }

        if (costUsd > 0)
        {
            CostCounter.Add((double)costUsd, new TagList
            {
                { "provider", provider },
                { "tenant_id", tenantId }
            });
        }
    }
}

/// <summary>
/// Wraps guarded LLM calls in OpenTelemetry traces (<see cref="Activity"/>) and records latency/outcome metrics.
/// </summary>
public sealed class TelemetryChatClient : DelegatingChatClient
{
    private readonly TimeProvider _timeProvider;

    public TelemetryChatClient(IChatClient innerClient, TimeProvider? timeProvider = null)
        : base(innerClient)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var tenantId = LlmGuardContext.GetTenantId(options) ?? "default";
        var operation = LlmGuardContext.GetOperationName(options) ?? "chat";
        var startTimestamp = _timeProvider.GetTimestamp();

        using var activity = LlmGuardDiagnostics.ActivitySource.StartActivity($"llmguard.{operation}", ActivityKind.Client);
        activity?.SetTag("llmguard.tenant_id", tenantId);
        activity?.SetTag("llmguard.operation", operation);
        if (!string.IsNullOrWhiteSpace(options?.ModelId))
        {
            activity?.SetTag("gen_ai.request.model", options.ModelId);
        }

        try
        {
            var response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            var elapsedMs = _timeProvider.GetElapsedTime(startTimestamp).TotalMilliseconds;

            var provider = response.AdditionalProperties?.TryGetValue(LlmGuardContext.ProviderNameKey, out var p) == true
                ? p?.ToString() ?? "unknown"
                : "unknown";

            activity?.SetTag("llmguard.provider", provider);
            if (response.Usage is { } usage)
            {
                activity?.SetTag("gen_ai.usage.input_tokens", usage.InputTokenCount);
                activity?.SetTag("gen_ai.usage.output_tokens", usage.OutputTokenCount);
            }

            if (response.AdditionalProperties?.TryGetValue(LlmGuardContext.ValidationAttemptsKey, out var attempts) == true)
            {
                activity?.SetTag("llmguard.validation_attempts", attempts);
            }

            activity?.SetStatus(ActivityStatusCode.Ok);
            LlmGuardDiagnostics.RecordRequest(provider, tenantId, "success", elapsedMs);
            return response;
        }
        catch (Exception ex)
        {
            var elapsedMs = _timeProvider.GetElapsedTime(startTimestamp).TotalMilliseconds;
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.SetTag("error.type", ex.GetType().Name);
            LlmGuardDiagnostics.RecordRequest("none", tenantId, ex.GetType().Name, elapsedMs);
            throw;
        }
    }
}
