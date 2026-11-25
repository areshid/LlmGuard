using System.Runtime.CompilerServices;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using LlmGuard;
using LlmGuard.Budget;
using LlmGuard.Failover;
using LlmGuard.Validation;
using Microsoft.Extensions.AI;

BenchmarkSwitcher.FromAssembly(typeof(MiddlewareOverheadBenchmarks).Assembly).Run(args);

[MemoryDiagnoser]
public class MiddlewareOverheadBenchmarks
{
    private sealed record Payload(string Status, decimal Amount);

    private readonly IReadOnlyList<ChatMessage> _messages = [new(ChatRole.User, "Return status payload")];
    private readonly ChatOptions _options = new ChatOptions { ModelId = "gpt-4o-mini" }
        .WithTenant("bench-tenant")
        .WithOperation("bench");

    private IChatClient _raw = null!;
    private IChatClient _failoverOnly = null!;
    private IChatClient _budgetedOnly = null!;
    private IChatClient _validatedOnly = null!;
    private IChatClient _fullPipeline = null!;

    [GlobalSetup]
    public void Setup()
    {
        _raw = new ZeroIoChatClient();
        _failoverOnly = new ResilientFailoverChatClient(
            [new NamedChatClient("primary", _raw)],
            new FailoverOptions { PerAttemptTimeout = Timeout.InfiniteTimeSpan });

        _budgetedOnly = _raw
            .AsBuilder()
            .UseTokenBudget(
                new InMemoryTokenBudgetStore(),
                new BudgetOptions { MaxTokensPerWindow = long.MaxValue, MaxCostUsdPerWindow = 1_000_000m })
            .Build();

        var validator = new JsonOutputValidator<Payload>(p => p.Amount > 0 ? [] : ["Amount must be positive"]);
        _validatedOnly = _raw
            .AsBuilder()
            .UseOutputValidation(validator)
            .Build();

        _fullPipeline = LlmGuardBuilderExtensions.BuildGuardedPipeline(
            [new NamedChatClient("primary", _raw)],
            failoverOptions: new FailoverOptions { PerAttemptTimeout = Timeout.InfiniteTimeSpan },
            budgetStore: new InMemoryTokenBudgetStore(),
            budgetOptions: new BudgetOptions { MaxTokensPerWindow = long.MaxValue, MaxCostUsdPerWindow = 1_000_000m },
            validators: [validator]);
    }

    [Benchmark(Baseline = true)]
    public Task<ChatResponse> Raw_IChatClient() => _raw.GetResponseAsync(_messages, _options);

    [Benchmark]
    public Task<ChatResponse> Failover_Only() => _failoverOnly.GetResponseAsync(_messages, _options);

    [Benchmark]
    public Task<ChatResponse> Budgeted_Only() => _budgetedOnly.GetResponseAsync(_messages, _options);

    [Benchmark]
    public Task<ChatResponse> ValidatedJson_Only() => _validatedOnly.GetResponseAsync(_messages, _options);

    [Benchmark]
    public Task<ChatResponse> FullPipeline_AllLayers() => _fullPipeline.GetResponseAsync(_messages, _options);

    private sealed class ZeroIoChatClient : IChatClient
    {
        private static readonly ChatResponse CachedResponse = new(
            new ChatMessage(ChatRole.Assistant, """{"status":"ok","amount":42.50}"""))
        {
            ModelId = "gpt-4o-mini",
            Usage = new UsageDetails { InputTokenCount = 50, OutputTokenCount = 15, TotalTokenCount = 65 }
        };

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(CachedResponse.Messages)
            {
                ModelId = CachedResponse.ModelId,
                Usage = CachedResponse.Usage
            });

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield return new ChatResponseUpdate(ChatRole.Assistant, """{"status":"ok","amount":42.50}""");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
