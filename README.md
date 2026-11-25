# LlmGuard

[![CI](https://github.com/areshid/LlmGuard/actions/workflows/ci.yml/badge.svg)](https://github.com/areshid/LlmGuard/actions/workflows/ci.yml)

Production reliability middleware for **`Microsoft.Extensions.AI`** (`IChatClient`) targeting **`.NET 8`** and **`.NET 10`**.

`LlmGuard` wraps any `IChatClient` (OpenAI, Azure OpenAI, Anthropic, Gemini, Ollama, or custom clients) with composable production safeguards: **error-typed multi-provider failover**, **structured output validation with bounded repair retries**, **multi-tenant token & USD cost budgets**, **OpenTelemetry tracing/metrics**, and an **offline regression eval harness**.

---

## Architecture

Every layer implements `IChatClient` / `DelegatingChatClient`, so it drops cleanly into standard `ChatClientBuilder` pipelines and ASP.NET Core dependency injection:

```text
Caller / ASP.NET Core Endpoint
  │
  ▼
TelemetryChatClient        OpenTelemetry Activity spans + Meter counters & latency histograms
  │
  ▼
BudgetedChatClient         Pre-flight per-tenant token & USD cap enforcement + atomic ledger
  │
  ▼
ValidatedChatClient        Typed JSON & domain-invariant checks + bounded self-healing repair loop
  │
  ▼
ResilientFailoverChatClient         Ordered provider pool, error-typed cooldowns, pre-first-token stream safety
  │
  ├──► Primary Provider    (e.g., OpenAI / Azure OpenAI)
  └──► Fallback Provider   (e.g., Claude / Gemini)
```

---

## Why This Exists

Shipping LLM features inside enterprise `.NET` backends fails in predictable ways that prompt engineering alone does not solve:

1. **Upstream 429s & outages** — handled by `ResilientFailoverChatClient` with distinct cooldown windows per failure class (`RateLimited`, `ServiceUnavailable`, `Timeout`, `Authentication`), injected `TimeProvider` for deterministic testing, and strict pre-first-token failover during streaming so callers never receive spliced partial output.
2. **Silent schema & math hallucinations** — handled by `ValidatedChatClient` + `JsonOutputValidator<T>`, which validates JSON deserialization and custom business invariants (e.g., `Subtotal + Tax == Total`), feeds exact failure reasons back to the model for bounded repair retries, and aggregates token usage across attempts.
3. **Runaway multi-tenant spend** — handled by `BudgetedChatClient` + `ITokenBudgetStore`, enforcing isolated per-tenant token and USD spend limits *before* calling upstream providers.
4. **Blind production behavior** — handled by `TelemetryChatClient` + `LlmGuardDiagnostics` using native .NET `ActivitySource` and `Meter` (`llmguard.requests`, `llmguard.failovers`, `llmguard.validation.retries`, `llmguard.tokens.total`, `llmguard.cost.usd`, `llmguard.request.duration.ms`).
5. **Untested prompt/model regressions** — handled by `LlmGuard.Evals`, running concurrent golden suites and emitting Markdown tables suitable for CI job summaries.

---

## Quick Start

### Compose a Guarded Pipeline

```csharp
using LlmGuard;
using LlmGuard.Budget;
using LlmGuard.Failover;
using LlmGuard.Validation;
using Microsoft.Extensions.AI;

var budgetStore = new InMemoryTokenBudgetStore();

var invoiceValidator = new JsonOutputValidator<InvoiceExtraction>(invoice =>
    Math.Abs((invoice.Subtotal + invoice.Tax) - invoice.Total) <= 0.01m
        ? []
        : [$"Arithmetic mismatch: {invoice.Subtotal} + {invoice.Tax} != {invoice.Total}."]);

IChatClient guardedClient = LlmGuardBuilderExtensions.BuildGuardedPipeline(
    providers:
    [
        new NamedChatClient("openai", openAiChatClient),
        new NamedChatClient("claude", claudeChatClient)
    ],
    failoverOptions: new FailoverOptions
    {
        PerAttemptTimeout = TimeSpan.FromSeconds(20),
        RateLimitCooldown = TimeSpan.FromMinutes(15)
    },
    budgetStore: budgetStore,
    budgetOptions: new BudgetOptions
    {
        MaxTokensPerWindow = 50_000,
        MaxCostUsdPerWindow = 2.00m,
        WindowDuration = TimeSpan.FromHours(1),
        RequireTenantId = true
    },
    validators: [invoiceValidator],
    validationOptions: new ValidationOptions { MaxRepairAttempts = 2 });

var options = new ChatOptions { ModelId = "gpt-4o-mini" }
    .WithTenant("acme-corp")
    .WithOperation("invoice-triage");

var response = await guardedClient.GetResponseAsync(
    [new ChatMessage(ChatRole.User, rawInvoiceText)],
    options);
```

### Build, Test, and Run the Zero-Key Sample API

No external API keys are required — both the test suite and `samples/InvoiceTriageApi` include deterministic chaos providers that simulate `429` rate limits, malformed JSON, and arithmetic violations.

```bash
# Restore, build (net8.0 + net10.0, warnings as errors), and run xUnit suite
dotnet build --configuration Release
dotnet test --configuration Release --no-build --verbosity normal

# Run the sample Minimal API locally
dotnet run --project samples/InvoiceTriageApi
```

Sample endpoints:
- `POST /api/invoices/triage` — guarded structured invoice extraction with per-tenant budget & repair loop
- `GET /api/guard/health` — live provider circuit-breaker snapshot
- `GET /api/guard/budgets/{tenantId}` — real-time tenant token & USD usage
- `GET /api/evals/run` — runs the offline eval suite and returns a Markdown report

---

## Project Layout

```text
├── Directory.Build.props                # Strict nullable, TreatWarningsAsErrors, deterministic builds
├── .github/workflows/ci.yml             # GitHub Actions CI (.NET 8 + .NET 10 Release build & test)
├── src/
│   ├── LlmGuard/                        # Core library (net8.0;net10.0) on Microsoft.Extensions.AI
│   │   ├── Failover/                    # ResilientFailoverChatClient, ProviderErrorClassifier, FailoverOptions
│   │   ├── Validation/                  # ValidatedChatClient, IOutputValidator, JsonOutputValidator<T>
│   │   ├── Budget/                      # BudgetedChatClient, ITokenBudgetStore, InMemoryTokenBudgetStore, PricingCatalog
│   │   ├── Telemetry/                   # TelemetryChatClient, LlmGuardDiagnostics (ActivitySource + Meter)
│   │   └── Extensions/                  # ChatClientBuilder middleware extensions
│   └── LlmGuard.Evals/                  # EvalRunner + MarkdownEvalReporter
├── samples/
│   └── InvoiceTriageApi/                # ASP.NET Core Minimal API with simulated chaos providers
└── tests/
    └── LlmGuard.Tests/                  # Deterministic xUnit tests using FakeTimeProvider & OTel listeners
```

## License

MIT — see [LICENSE](LICENSE).
