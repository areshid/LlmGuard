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

## NativeAOT & Trimming Compatibility

All library packages (`LlmGuard`, `LlmGuard.Evals`, `LlmGuard.Redis`) are built with `<IsAotCompatible>true</IsAotCompatible>` and `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>` across `net8.0` and `net10.0`.

For reflection-free NativeAOT deployments, pass a source-generated `JsonTypeInfo<T>` to `JsonOutputValidator<T>`:

```csharp
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(InvoiceExtraction))]
internal sealed partial class InvoiceJsonContext : JsonSerializerContext;

var validator = new JsonOutputValidator<InvoiceExtraction>(
    InvoiceJsonContext.Default.InvoiceExtraction,
    invoice => Math.Abs((invoice.Subtotal + invoice.Tax) - invoice.Total) <= 0.01m
        ? []
        : [$"Arithmetic mismatch: {invoice.Subtotal} + {invoice.Tax} != {invoice.Total}."]);
```

The reflection-based `JsonSerializerOptions` constructor remains available for JIT apps and is explicitly annotated with `[RequiresUnreferencedCode]` and `[RequiresDynamicCode]`, so AOT builds emit clear compile-time diagnostics (`IL2026` / `IL3050`) if it is used inadvertently.

---

## Distributed Multi-Tenant Budgets (`LlmGuard.Redis`)

For horizontally scaled ASP.NET Core deployments, swap `InMemoryTokenBudgetStore` for `RedisTokenBudgetStore`:

```csharp
using LlmGuard.Redis;
using StackExchange.Redis;

var redis = await ConnectionMultiplexer.ConnectAsync("localhost:6379");
var budgetStore = new RedisTokenBudgetStore(redis, new RedisBudgetOptions
{
    KeyPrefix = "prod:llmguard:budget",
    TtlBuffer = TimeSpan.FromMinutes(1)
});
```

Key design details:
- **Zero float drift**: Cost is stored as integer **micro-USD** (`$1.00 = 1,000,000 micro-USD`) using `HINCRBY` instead of `HINCRBYFLOAT`.
- **Atomic Lua accounting**: Token increment, cost increment, and first-write `PEXPIRE` execute in a single atomic Redis Lua script so keys never leak TTL across nodes.
- **Deterministic window buckets**: All instances compute identical `{prefix}:{tenantId}:{bucketId}` keys from `TimeProvider` window boundaries.

---

## Middleware Overhead Benchmarks

Measured with `BenchmarkDotNet v0.15.8` on **Apple M2, .NET 10.0.11 (Arm64 RyuJIT)** using an in-process zero-I/O `IChatClient` (`--job short`):

| Pipeline Configuration | Mean | StdDev | Gen0 | Allocated |
| :--- | ---: | ---: | ---: | ---: |
| `Raw_IChatClient` (baseline) | 33.69 ns | 4.86 ns | 0.0229 | 192 B |
| `Failover_Only` | 260.05 ns | 18.87 ns | 0.0877 | 736 B |
| `Budgeted_Only` | 598.01 ns | 17.15 ns | 0.1011 | 848 B |
| `ValidatedJson_Only` | 680.63 ns | 28.00 ns | 0.1316 | 1,104 B |
| `FullPipeline_AllLayers` (all 4 layers) | **1,685.95 ns (~1.69 µs)** | 85.08 ns | 0.2327 | **1,952 B** |

> End-to-end overhead across Telemetry + Multi-Tenant Budget + JSON/Domain Validation + Failover is **~1.69 microseconds** and **< 2 KB allocated per call** — negligible relative to typical 500–2,000 ms upstream LLM network calls.

Reproduce locally:

```bash
dotnet run -c Release --project benchmarks/LlmGuard.Benchmarks -- --filter '*MiddlewareOverheadBenchmarks*' --job short
```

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
│   ├── LlmGuard.Redis/                  # Distributed RedisTokenBudgetStore (atomic Lua + integer micro-USD)
│   └── LlmGuard.Evals/                  # EvalRunner + MarkdownEvalReporter
├── samples/
│   └── InvoiceTriageApi/                # ASP.NET Core Minimal API with simulated chaos providers
├── benchmarks/
│   └── LlmGuard.Benchmarks/             # BenchmarkDotNet latency & allocation overhead suite
└── tests/
    └── LlmGuard.Tests/                  # Deterministic xUnit tests using FakeTimeProvider & OTel listeners
```

## License

MIT — see [LICENSE](LICENSE).
