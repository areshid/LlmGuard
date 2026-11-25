using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace LlmGuard.Tests;

internal sealed class FakeChatClient : IChatClient
{
    private readonly Func<IReadOnlyList<ChatMessage>, ChatOptions?, int, CancellationToken, Task<ChatResponse>>? _handler;
    private readonly Func<IReadOnlyList<ChatMessage>, ChatOptions?, int, CancellationToken, IAsyncEnumerable<ChatResponseUpdate>>? _streamHandler;
    private int _callCount;

    public int CallCount => Volatile.Read(ref _callCount);

    public FakeChatClient(Func<IReadOnlyList<ChatMessage>, ChatOptions?, int, CancellationToken, Task<ChatResponse>> handler)
    {
        _handler = handler;
    }

    private FakeChatClient(Func<IReadOnlyList<ChatMessage>, ChatOptions?, int, CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> streamHandler)
    {
        _streamHandler = streamHandler;
    }

    public static FakeChatClient FromStream(Func<IReadOnlyList<ChatMessage>, ChatOptions?, int, CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> streamHandler) =>
        new(streamHandler);

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var n = Interlocked.Increment(ref _callCount);
        var list = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        return _handler is not null
            ? _handler(list, options, n, cancellationToken)
            : Task.FromResult(MakeResponse("ok"));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var n = Interlocked.Increment(ref _callCount);
        var list = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        return _streamHandler is not null
            ? _streamHandler(list, options, n, cancellationToken)
            : DefaultStream(cancellationToken);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }

    public static ChatResponse MakeResponse(
        string text,
        string modelId = "gpt-4o-mini",
        long inputTokens = 100,
        long outputTokens = 50) =>
        new(new ChatMessage(ChatRole.Assistant, text))
        {
            ModelId = modelId,
            Usage = new UsageDetails
            {
                InputTokenCount = inputTokens,
                OutputTokenCount = outputTokens,
                TotalTokenCount = inputTokens + outputTokens
            }
        };

    private static async IAsyncEnumerable<ChatResponseUpdate> DefaultStream(
        [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
    }
}
