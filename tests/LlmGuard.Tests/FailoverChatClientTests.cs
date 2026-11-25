using System.Net;
using System.Runtime.CompilerServices;
using LlmGuard.Failover;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;

namespace LlmGuard.Tests;

public sealed class ResilientFailoverChatClientTests
{
    [Fact]
    public async Task RateLimitedPrimary_FailsOverAndCoolsDownUntilTimeAdvances()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.Zero));
        var primary = new FakeChatClient((_, _, call, _) =>
        {
            if (call == 1)
            {
                throw new HttpRequestException("Rate limit exceeded", null, HttpStatusCode.TooManyRequests);
            }

            return Task.FromResult(FakeChatClient.MakeResponse("from-primary"));
        });
        var backup = new FakeChatClient((_, _, _, _) => Task.FromResult(FakeChatClient.MakeResponse("from-backup")));

        var client = new ResilientFailoverChatClient(
            [new NamedChatClient("primary", primary), new NamedChatClient("backup", backup)],
            new FailoverOptions { RateLimitCooldown = TimeSpan.FromMinutes(15) },
            clock);

        var first = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")]);
        Assert.Equal("from-backup", first.Text);
        Assert.Equal("backup", first.AdditionalProperties?[LlmGuardContext.ProviderNameKey]);
        Assert.Equal(1, primary.CallCount);

        // Primary is in cooldown: second call must bypass primary completely.
        var second = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hello again")]);
        Assert.Equal("from-backup", second.Text);
        Assert.Equal(1, primary.CallCount);
        Assert.Equal(2, backup.CallCount);

        var health = client.GetHealthSnapshot();
        Assert.False(health.Single(h => h.Name == "primary").IsHealthy);
        Assert.Equal(ProviderFailureKind.RateLimited, health.Single(h => h.Name == "primary").LastFailureKind);

        // Advance past cooldown -> primary recovers.
        clock.Advance(TimeSpan.FromMinutes(16));
        var third = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "back online")]);
        Assert.Equal("from-primary", third.Text);
        Assert.Equal("primary", third.AdditionalProperties?[LlmGuardContext.ProviderNameKey]);
        Assert.Equal(2, primary.CallCount);
    }

    [Fact]
    public async Task Streaming_FailsOverBeforeFirstToken_ButNeverAfterPartialOutput()
    {
        var failingBeforeToken = FakeChatClient.FromStream(StreamFailBeforeToken);
        var healthyBackup = FakeChatClient.FromStream(StreamSuccess);

        var client = new ResilientFailoverChatClient(
            [new NamedChatClient("p1", failingBeforeToken), new NamedChatClient("p2", healthyBackup)]);

        var chunks = new List<string>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            if (!string.IsNullOrEmpty(update.Text))
            {
                chunks.Add(update.Text);
            }
        }

        Assert.Equal(["hello ", "world"], chunks);

        // Now test failure AFTER text has already streamed: must throw instead of splicing backup output.
        var failingMidStream = FakeChatClient.FromStream(StreamFailMidStream);
        var backupNeverCalled = FakeChatClient.FromStream(StreamSuccess);
        var midClient = new ResilientFailoverChatClient(
            [new NamedChatClient("p1", failingMidStream), new NamedChatClient("p2", backupNeverCalled)]);

        var received = new List<string>();
        await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await foreach (var update in midClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
            {
                if (!string.IsNullOrEmpty(update.Text))
                {
                    received.Add(update.Text);
                }
            }
        });

        Assert.Equal(["partial-"], received);
        Assert.Equal(0, backupNeverCalled.CallCount);
    }

    [Fact]
    public async Task AllProvidersFail_ThrowsAggregatedException()
    {
        var p1 = new FakeChatClient((_, _, _, _) => throw new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable));
        var p2 = new FakeChatClient((_, _, _, _) => throw new TimeoutException("timed out"));

        var client = new ResilientFailoverChatClient([new NamedChatClient("p1", p1), new NamedChatClient("p2", p2)]);

        var ex = await Assert.ThrowsAsync<AllProvidersFailedException>(() =>
            client.GetResponseAsync([new ChatMessage(ChatRole.User, "test")]));

        Assert.Equal(2, ex.ProviderErrors.Count);
        Assert.Contains("p1", ex.ProviderErrors.Keys);
        Assert.Contains("p2", ex.ProviderErrors.Keys);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamFailBeforeToken(
        IReadOnlyList<ChatMessage> _, ChatOptions? __, int ___, [EnumeratorCancellation] CancellationToken ____)
    {
        await Task.Yield();
        throw new HttpRequestException("503 overloaded", null, HttpStatusCode.ServiceUnavailable);
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamFailMidStream(
        IReadOnlyList<ChatMessage> _, ChatOptions? __, int ___, [EnumeratorCancellation] CancellationToken ____)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, "partial-");
        throw new HttpRequestException("502 mid-stream reset", null, HttpStatusCode.BadGateway);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamSuccess(
        IReadOnlyList<ChatMessage> _, ChatOptions? __, int ___, [EnumeratorCancellation] CancellationToken ____)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, "hello ");
        yield return new ChatResponseUpdate(ChatRole.Assistant, "world");
    }
}
