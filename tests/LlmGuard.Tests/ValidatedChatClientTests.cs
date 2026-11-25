using LlmGuard.Validation;
using Microsoft.Extensions.AI;

namespace LlmGuard.Tests;

public sealed class ValidatedChatClientTests
{
    private sealed record PaymentSummary(string Currency, decimal Subtotal, decimal Tax, decimal Total);

    [Fact]
    public async Task InvalidJsonAndDomainError_RepairsAutomaticallyAndAggregatesUsage()
    {
        var inner = new FakeChatClient((messages, _, call, _) =>
        {
            return call switch
            {
                1 => Task.FromResult(FakeChatClient.MakeResponse("not valid json at all", inputTokens: 100, outputTokens: 20)),
                2 => Task.FromResult(FakeChatClient.MakeResponse(
                    """{"currency":"CAD","subtotal":100,"tax":13,"total":999}""",
                    inputTokens: 150,
                    outputTokens: 30)),
                _ => Task.FromResult(FakeChatClient.MakeResponse(
                    """
                    ```json
                    {"currency":"CAD","subtotal":100,"tax":13,"total":113}
                    ```
                    """,
                    inputTokens: 180,
                    outputTokens: 35))
            };
        });

        var validator = new JsonOutputValidator<PaymentSummary>(p =>
            p.Subtotal + p.Tax == p.Total ? [] : ["Subtotal + Tax must equal Total."]);

        var client = new ValidatedChatClient(inner, [validator], new ValidationOptions { MaxRepairAttempts = 2 });

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "parse invoice")]);

        Assert.Equal(3, inner.CallCount);
        Assert.Equal(3, response.AdditionalProperties?[LlmGuardContext.ValidationAttemptsKey]);
        Assert.Equal(430, response.Usage?.InputTokenCount);
        Assert.Equal(85, response.Usage?.OutputTokenCount);
        Assert.Equal(515, response.Usage?.TotalTokenCount);
    }

    [Fact]
    public async Task ExhaustedRetries_ThrowsOutputValidationException()
    {
        var inner = new FakeChatClient((_, _, _, _) =>
            Task.FromResult(FakeChatClient.MakeResponse("""{"currency":"XXX","subtotal":10,"tax":1,"total":11}""")));

        var validator = new JsonOutputValidator<PaymentSummary>(p =>
            p.Currency == "USD" ? [] : [$"Unsupported currency '{p.Currency}'"]);

        var client = new ValidatedChatClient(inner, [validator], new ValidationOptions { MaxRepairAttempts = 1 });

        var ex = await Assert.ThrowsAsync<OutputValidationException>(() =>
            client.GetResponseAsync([new ChatMessage(ChatRole.User, "parse")]));

        Assert.Equal(2, ex.Attempts);
        Assert.Contains(ex.ValidationErrors, e => e.Contains("Unsupported currency"));
    }
}
