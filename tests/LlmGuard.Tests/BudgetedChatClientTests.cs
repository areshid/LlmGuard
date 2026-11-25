using LlmGuard.Budget;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;

namespace LlmGuard.Tests;

public sealed class BudgetedChatClientTests
{
    [Fact]
    public async Task EnforcesTenantIsolation_AndResetsAfterWindowRolls()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.Zero));
        var store = new InMemoryTokenBudgetStore(clock);
        var inner = new FakeChatClient((_, _, _, _) =>
            Task.FromResult(FakeChatClient.MakeResponse("ok", modelId: "gpt-4o-mini", inputTokens: 600, outputTokens: 400)));

        var client = new BudgetedChatClient(
            inner,
            store,
            new BudgetOptions
            {
                MaxTokensPerWindow = 1_000,
                MaxCostUsdPerWindow = 10m,
                WindowDuration = TimeSpan.FromMinutes(30),
                RequireTenantId = true
            });

        // Tenant A consumes its full 1,000-token window on call 1.
        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { ModelId = "gpt-4o-mini" }.WithTenant("tenant-a"));

        // Tenant A is rejected pre-flight (inner client must NOT be called).
        await Assert.ThrowsAsync<BudgetExceededException>(() =>
            client.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "blocked")],
                new ChatOptions { ModelId = "gpt-4o-mini" }.WithTenant("tenant-a")));
        Assert.Equal(1, inner.CallCount);

        // Tenant B is completely isolated and succeeds.
        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "isolated")],
            new ChatOptions { ModelId = "gpt-4o-mini" }.WithTenant("tenant-b"));
        Assert.Equal(2, inner.CallCount);

        // Rolling the window restores Tenant A.
        clock.Advance(TimeSpan.FromMinutes(31));
        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "window rolled")],
            new ChatOptions { ModelId = "gpt-4o-mini" }.WithTenant("tenant-a"));
        Assert.Equal(3, inner.CallCount);
    }

    [Fact]
    public async Task ConcurrentRequests_AccountTokensAtomically()
    {
        var store = new InMemoryTokenBudgetStore();
        var inner = new FakeChatClient((_, _, _, _) =>
            Task.FromResult(FakeChatClient.MakeResponse("ok", inputTokens: 100, outputTokens: 50)));

        var client = new BudgetedChatClient(
            inner,
            store,
            new BudgetOptions { MaxTokensPerWindow = 100_000, MaxCostUsdPerWindow = 50m });

        var tasks = Enumerable.Range(0, 32).Select(_ =>
            client.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "concurrent")],
                new ChatOptions { ModelId = "gpt-4o-mini" }.WithTenant("tenant-stress")));

        await Task.WhenAll(tasks);

        var usage = store.GetUsage("tenant-stress");
        Assert.NotNull(usage);
        Assert.Equal(32 * 150, usage!.TokensUsed);
    }
}
