using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using LlmGuard.Telemetry;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LlmGuard.Failover;

/// <summary>
/// Routes chat requests across an ordered pool of named <see cref="IChatClient"/> providers,
/// applying error-typed circuit-breaker cooldowns and safe pre-first-token streaming failover.
/// </summary>
public sealed class ResilientFailoverChatClient : IChatClient
{
    private sealed record ProviderCircuitState(
        DateTimeOffset CooldownUntil,
        ProviderFailureKind FailureKind,
        string ErrorMessage);

    private readonly IReadOnlyList<NamedChatClient> _providers;
    private readonly FailoverOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ResilientFailoverChatClient> _logger;
    private readonly ConcurrentDictionary<string, ProviderCircuitState> _circuits = new(StringComparer.OrdinalIgnoreCase);

    public ResilientFailoverChatClient(
        IEnumerable<NamedChatClient> providers,
        FailoverOptions? options = null,
        TimeProvider? timeProvider = null,
        ILogger<ResilientFailoverChatClient>? logger = null)
    {
        _providers = providers?.ToList() ?? throw new ArgumentNullException(nameof(providers));
        if (_providers.Count == 0)
        {
            throw new ArgumentException("At least one provider must be configured.", nameof(providers));
        }

        _options = options ?? new FailoverOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<ResilientFailoverChatClient>.Instance;
    }

    public IReadOnlyList<ProviderHealthStatus> GetHealthSnapshot()
    {
        var now = _timeProvider.GetUtcNow();
        return _providers.Select(p =>
        {
            if (_circuits.TryGetValue(p.Name, out var state) && state.CooldownUntil > now)
            {
                return new ProviderHealthStatus(p.Name, false, state.CooldownUntil, state.FailureKind, state.ErrorMessage);
            }

            return new ProviderHealthStatus(p.Name, true, null, null, null);
        }).ToList();
    }

    public void ResetCircuit(string providerName) => _circuits.TryRemove(providerName, out _);

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var messageList = messages as IList<ChatMessage> ?? messages.ToList();
        var candidates = SelectCandidates();
        if (candidates.Count == 0)
        {
            throw new AllProvidersFailedException(
                "All configured LLM providers are currently in cooldown.",
                new Dictionary<string, Exception>());
        }

        var errors = new Dictionary<string, Exception>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < candidates.Count; i++)
        {
            var provider = candidates[i];
            using var attemptCts = CreateAttemptCancellation(cancellationToken);

            try
            {
                var response = await provider.Client
                    .GetResponseAsync(messageList, options, attemptCts.Token)
                    .ConfigureAwait(false);

                _circuits.TryRemove(provider.Name, out _);
                response.AdditionalProperties ??= new AdditionalPropertiesDictionary();
                response.AdditionalProperties[LlmGuardContext.ProviderNameKey] = provider.Name;
                return response;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var kind = ProviderErrorClassifier.Classify(ex, cancellationToken.IsCancellationRequested);
                RecordFailure(provider.Name, kind, ex);
                errors[provider.Name] = ex;

                if (i + 1 < candidates.Count)
                {
                    var next = candidates[i + 1];
                    LlmGuardDiagnostics.RecordFailover(provider.Name, next.Name, kind);
                    _logger.LogWarning(
                        ex,
                        "Provider {FromProvider} failed ({FailureKind}); failing over to {ToProvider}.",
                        provider.Name,
                        kind,
                        next.Name);
                }
            }
        }

        throw new AllProvidersFailedException(
            $"All {candidates.Count} candidate LLM providers failed: {string.Join("; ", errors.Select(kv => $"{kv.Key}: {kv.Value.Message}"))}",
            errors);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var messageList = messages as IList<ChatMessage> ?? messages.ToList();
        var candidates = SelectCandidates();
        if (candidates.Count == 0)
        {
            throw new AllProvidersFailedException(
                "All configured LLM providers are currently in cooldown.",
                new Dictionary<string, Exception>());
        }

        var errors = new Dictionary<string, Exception>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < candidates.Count; i++)
        {
            var provider = candidates[i];
            var yieldedText = false;
            Exception? failure = null;

            using var attemptCts = CreateAttemptCancellation(cancellationToken);
            IAsyncEnumerator<ChatResponseUpdate>? enumerator = null;

            try
            {
                enumerator = provider.Client
                    .GetStreamingResponseAsync(messageList, options, attemptCts.Token)
                    .GetAsyncEnumerator(attemptCts.Token);

                while (true)
                {
                    bool moved;
                    try
                    {
                        moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                        break;
                    }

                    if (!moved)
                    {
                        _circuits.TryRemove(provider.Name, out _);
                        yield break;
                    }

                    var update = enumerator.Current;
                    if (!string.IsNullOrEmpty(update.Text))
                    {
                        yieldedText = true;
                    }

                    yield return update;
                }
            }
            finally
            {
                if (enumerator is not null)
                {
                    await enumerator.DisposeAsync().ConfigureAwait(false);
                }
            }

            if (failure is not null)
            {
                var kind = ProviderErrorClassifier.Classify(failure, cancellationToken.IsCancellationRequested);
                RecordFailure(provider.Name, kind, failure);
                errors[provider.Name] = failure;

                // Never switch providers after partial text has already been delivered to the caller.
                if (yieldedText)
                {
                    throw failure;
                }

                if (i + 1 < candidates.Count)
                {
                    var next = candidates[i + 1];
                    LlmGuardDiagnostics.RecordFailover(provider.Name, next.Name, kind);
                    _logger.LogWarning(
                        failure,
                        "Streaming provider {FromProvider} failed before first token ({FailureKind}); failing over to {ToProvider}.",
                        provider.Name,
                        kind,
                        next.Name);
                }
            }
        }

        throw new AllProvidersFailedException(
            $"All {candidates.Count} streaming LLM providers failed.",
            errors);
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceKey is null && serviceType.IsInstanceOfType(this))
        {
            return this;
        }

        foreach (var provider in _providers)
        {
            var svc = provider.Client.GetService(serviceType, serviceKey);
            if (svc is not null)
            {
                return svc;
            }
        }

        return null;
    }

    public void Dispose()
    {
        foreach (var provider in _providers)
        {
            provider.Client.Dispose();
        }
    }

    private List<NamedChatClient> SelectCandidates()
    {
        var now = _timeProvider.GetUtcNow();
        var healthy = new List<NamedChatClient>(_providers.Count);
        foreach (var provider in _providers)
        {
            if (!_circuits.TryGetValue(provider.Name, out var state) || state.CooldownUntil <= now)
            {
                healthy.Add(provider);
            }
        }

        return healthy;
    }

    private void RecordFailure(string providerName, ProviderFailureKind kind, Exception ex)
    {
        var cooldown = _options.GetCooldown(kind);
        if (cooldown > TimeSpan.Zero)
        {
            var until = _timeProvider.GetUtcNow().Add(cooldown);
            _circuits[providerName] = new ProviderCircuitState(until, kind, ex.Message);
        }
    }

    private CancellationTokenSource CreateAttemptCancellation(CancellationToken callerToken)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        if (_options.PerAttemptTimeout > TimeSpan.Zero && _options.PerAttemptTimeout != Timeout.InfiniteTimeSpan)
        {
            linked.CancelAfter(_options.PerAttemptTimeout);
        }

        return linked;
    }
}
