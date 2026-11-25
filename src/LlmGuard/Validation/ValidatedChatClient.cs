using LlmGuard.Telemetry;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LlmGuard.Validation;

public sealed class ValidationOptions
{
    public int MaxRepairAttempts { get; set; } = 2;

    public Func<IReadOnlyList<string>, string> RepairPromptFactory { get; set; } = errors =>
        "Your previous response failed automated validation with the following errors:\n" +
        string.Join("\n", errors.Select(e => $"- {e}")) +
        "\nReturn ONLY a corrected response that resolves every error above.";
}

public sealed class OutputValidationException : Exception
{
    public IReadOnlyList<string> ValidationErrors { get; }
    public ChatResponse LastResponse { get; }
    public int Attempts { get; }

    public OutputValidationException(
        string message,
        IReadOnlyList<string> validationErrors,
        ChatResponse lastResponse,
        int attempts)
        : base(message)
    {
        ValidationErrors = validationErrors;
        LastResponse = lastResponse;
        Attempts = attempts;
    }
}

/// <summary>
/// Middleware that enforces automated output validation and executes a bounded self-healing
/// repair loop when model outputs violate schema or business invariants.
/// </summary>
public sealed class ValidatedChatClient : DelegatingChatClient
{
    private readonly IReadOnlyList<IOutputValidator> _validators;
    private readonly ValidationOptions _options;
    private readonly ILogger<ValidatedChatClient> _logger;

    public ValidatedChatClient(
        IChatClient innerClient,
        IEnumerable<IOutputValidator> validators,
        ValidationOptions? options = null,
        ILogger<ValidatedChatClient>? logger = null)
        : base(innerClient)
    {
        _validators = validators?.ToList() ?? throw new ArgumentNullException(nameof(validators));
        _options = options ?? new ValidationOptions();
        _logger = logger ?? NullLogger<ValidatedChatClient>.Instance;
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (_validators.Count == 0)
        {
            return await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        }

        var conversation = messages.ToList();
        var maxAttempts = Math.Max(1, _options.MaxRepairAttempts + 1);
        long totalInputTokens = 0;
        long totalOutputTokens = 0;
        ChatResponse? lastResponse = null;
        List<string> lastErrors = [];

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            lastResponse = await base.GetResponseAsync(conversation, options, cancellationToken).ConfigureAwait(false);
            if (lastResponse.Usage is { } usage)
            {
                totalInputTokens += usage.InputTokenCount ?? 0;
                totalOutputTokens += usage.OutputTokenCount ?? 0;
            }

            lastErrors = [];
            foreach (var validator in _validators)
            {
                var result = await validator.ValidateAsync(lastResponse, cancellationToken).ConfigureAwait(false);
                if (!result.IsValid)
                {
                    lastErrors.AddRange(result.Errors.Select(e => $"[{validator.Name}] {e}"));
                }
            }

            if (lastErrors.Count == 0)
            {
                if (totalInputTokens > 0 || totalOutputTokens > 0)
                {
                    lastResponse.Usage = new UsageDetails
                    {
                        InputTokenCount = totalInputTokens,
                        OutputTokenCount = totalOutputTokens,
                        TotalTokenCount = totalInputTokens + totalOutputTokens
                    };
                }

                lastResponse.AdditionalProperties ??= new AdditionalPropertiesDictionary();
                lastResponse.AdditionalProperties[LlmGuardContext.ValidationAttemptsKey] = attempt;
                return lastResponse;
            }

            if (attempt < maxAttempts)
            {
                LlmGuardDiagnostics.RecordValidationRetry(string.Join(",", _validators.Select(v => v.Name)));
                _logger.LogWarning(
                    "LLM output failed validation on attempt {Attempt}/{MaxAttempts}: {Errors}",
                    attempt,
                    maxAttempts,
                    string.Join(" | ", lastErrors));

                conversation.Add(new ChatMessage(ChatRole.Assistant, lastResponse.Text ?? string.Empty));
                conversation.Add(new ChatMessage(ChatRole.User, _options.RepairPromptFactory(lastErrors)));
            }
        }

        throw new OutputValidationException(
            $"LLM output failed validation after {maxAttempts} attempt(s): {string.Join("; ", lastErrors)}",
            lastErrors,
            lastResponse!,
            maxAttempts);
    }
}
