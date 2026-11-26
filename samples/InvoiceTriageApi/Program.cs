using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using LlmGuard;
using LlmGuard.Budget;
using LlmGuard.Evals;
using LlmGuard.Failover;
using LlmGuard.Validation;
using Microsoft.Extensions.AI;

var builder = WebApplication.CreateBuilder(args);

var budgetStore = new InMemoryTokenBudgetStore();
var budgetOptions = new BudgetOptions
{
    MaxTokensPerWindow = 20_000,
    MaxCostUsdPerWindow = 0.50m,
    WindowDuration = TimeSpan.FromHours(1),
    RequireTenantId = true
};

var invoiceValidator = new JsonOutputValidator<InvoiceExtraction>(
    InvoiceJsonContext.Default.InvoiceExtraction,
    domainRules: invoice =>
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(invoice.Vendor))
        {
            errors.Add("Vendor must be non-empty.");
        }

        if (invoice.Currency is not ("USD" or "CAD" or "EUR"))
        {
            errors.Add($"Currency '{invoice.Currency}' is unsupported; expected USD, CAD, or EUR.");
        }

        if (Math.Abs((invoice.Subtotal + invoice.Tax) - invoice.Total) > 0.01m)
        {
            errors.Add($"Arithmetic mismatch: Subtotal ({invoice.Subtotal}) + Tax ({invoice.Tax}) != Total ({invoice.Total}).");
        }

        return errors;
    });

var failoverClient = new ResilientFailoverChatClient(
    [
        new NamedChatClient("primary-openai", new SimulatedChaosChatClient("gpt-4o-mini", failRateLimitEveryN: 3)),
        new NamedChatClient("fallback-claude", new SimulatedChaosChatClient("claude-haiku", emitBadMathOnce: true))
    ],
    new FailoverOptions
    {
        RateLimitCooldown = TimeSpan.FromSeconds(10),
        PerAttemptTimeout = TimeSpan.FromSeconds(10)
    });

var guardedClient = failoverClient
    .AsBuilder()
    .UseOutputValidation(invoiceValidator, new ValidationOptions { MaxRepairAttempts = 2 })
    .UseTokenBudget(budgetStore, budgetOptions)
    .UseLlmGuardTelemetry()
    .Build();

builder.Services.AddSingleton(failoverClient);
builder.Services.AddSingleton<ITokenBudgetStore>(budgetStore);
builder.Services.AddSingleton<IChatClient>(guardedClient);

var app = builder.Build();

app.MapGet("/api/guard/health", (ResilientFailoverChatClient fc) => Results.Ok(fc.GetHealthSnapshot()));

app.MapGet("/api/guard/budgets/{tenantId}", (string tenantId, ITokenBudgetStore store) =>
{
    var usage = store.GetUsage(tenantId);
    return usage is null ? Results.NotFound(new { tenantId, message = "No recorded usage yet." }) : Results.Ok(usage);
});

app.MapPost("/api/invoices/triage", async (InvoiceTriageRequest req, IChatClient client, CancellationToken ct) =>
{
    var options = new ChatOptions { ModelId = "gpt-4o-mini" }
        .WithTenant(req.TenantId)
        .WithOperation("invoice-triage");

    var messages = new List<ChatMessage>
    {
        new(ChatRole.System, "Extract invoice fields as JSON: { vendor, currency, subtotal, tax, total }."),
        new(ChatRole.User, req.RawInvoiceText)
    };

    try
    {
        var response = await client.GetResponseAsync(messages, options, ct);
        var parsed = JsonSerializer.Deserialize(
            JsonOutputValidator<InvoiceExtraction>.ExtractJson(response.Text),
            InvoiceJsonContext.Default.InvoiceExtraction);

        return Results.Ok(new
        {
            tenantId = req.TenantId,
            provider = response.AdditionalProperties?[LlmGuardContext.ProviderNameKey],
            validationAttempts = response.AdditionalProperties?[LlmGuardContext.ValidationAttemptsKey],
            costUsd = response.AdditionalProperties?[LlmGuardContext.EstimatedCostUsdKey],
            tokens = response.Usage?.TotalTokenCount,
            invoice = parsed
        });
    }
    catch (BudgetExceededException ex)
    {
        return Results.Problem(title: "Tenant budget exceeded", detail: ex.Message, statusCode: 429);
    }
    catch (OutputValidationException ex)
    {
        return Results.Problem(title: "LLM output validation failed", detail: ex.Message, statusCode: 422);
    }
});

app.MapGet("/api/evals/run", async (IChatClient client, CancellationToken ct) =>
{
    var runner = new EvalRunner();
    var cases = new[]
    {
        new EvalCase(
            "inv-001",
            "Standard CAD vendor invoice",
            [new ChatMessage(ChatRole.User, "Vendor: Acme Cloud, CAD, subtotal 100.00, tax 13.00, total 113.00")],
            r => EvalAssertionResult.Pass("Validated schema & arithmetic"),
            new ChatOptions { ModelId = "gpt-4o-mini" }.WithTenant("eval-suite")),
        new EvalCase(
            "inv-002",
            "Triggers simulated failover & repair loop",
            [new ChatMessage(ChatRole.User, "Vendor: Northwind Logistics, USD, subtotal 250.00, tax 20.00, total 270.00")],
            r => EvalAssertionResult.Pass("Recovered cleanly"),
            new ChatOptions { ModelId = "gpt-4o-mini" }.WithTenant("eval-suite"))
    };

    var report = await runner.RunAsync("InvoiceTriage-Offline", client, cases, maxConcurrency: 1, cancellationToken: ct);
    return Results.Text(MarkdownEvalReporter.Format(report), "text/markdown");
});

app.Run();

public sealed record InvoiceTriageRequest(string TenantId, string RawInvoiceText);

public sealed record InvoiceExtraction(
    string Vendor,
    string Currency,
    decimal Subtotal,
    decimal Tax,
    decimal Total);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(InvoiceExtraction))]
internal sealed partial class InvoiceJsonContext : JsonSerializerContext;

/// <summary>
/// Zero-key deterministic provider that simulates rate limits and recoverable JSON errors
/// so the sample API can be exercised locally out of the box.
/// </summary>
internal sealed class SimulatedChaosChatClient(
    string modelId,
    int failRateLimitEveryN = 0,
    bool emitBadMathOnce = false) : IChatClient
{
    private int _calls;

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var n = Interlocked.Increment(ref _calls);
        var list = messages.ToList();
        var isRepairTurn = list.Any(m => m.Text.Contains("failed automated validation", StringComparison.OrdinalIgnoreCase));

        if (failRateLimitEveryN > 0 && n % failRateLimitEveryN == 0)
        {
            throw new HttpRequestException("429 Too Many Requests: simulated rate limit", null, HttpStatusCode.TooManyRequests);
        }

        string json = emitBadMathOnce && !isRepairTurn && n == 1
            ? """{"vendor":"Acme Cloud","currency":"CAD","subtotal":100.00,"tax":13.00,"total":999.00}"""
            : """{"vendor":"Acme Cloud","currency":"CAD","subtotal":100.00,"tax":13.00,"total":113.00}""";

        var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, json))
        {
            ModelId = modelId,
            Usage = new UsageDetails { InputTokenCount = 120, OutputTokenCount = 45, TotalTokenCount = 165 }
        };
        return Task.FromResult(response);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var resp = await GetResponseAsync(messages, options, cancellationToken);
        yield return new ChatResponseUpdate(ChatRole.Assistant, resp.Text);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
