using Microsoft.Extensions.AI;

namespace LlmGuard.Failover;

public sealed record NamedChatClient(string Name, IChatClient Client);

public sealed record ProviderHealthStatus(
    string Name,
    bool IsHealthy,
    DateTimeOffset? CooldownUntil,
    ProviderFailureKind? LastFailureKind,
    string? LastError);

public sealed class FailoverOptions
{
    public TimeSpan PerAttemptTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan RateLimitCooldown { get; set; } = TimeSpan.FromMinutes(15);
    public TimeSpan UnavailableCooldown { get; set; } = TimeSpan.FromMinutes(2);
    public TimeSpan AuthFailureCooldown { get; set; } = TimeSpan.FromMinutes(30);
    public TimeSpan TimeoutCooldown { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan UnknownFailureCooldown { get; set; } = TimeSpan.Zero;

    public TimeSpan GetCooldown(ProviderFailureKind kind) => kind switch
    {
        ProviderFailureKind.RateLimited => RateLimitCooldown,
        ProviderFailureKind.ServiceUnavailable => UnavailableCooldown,
        ProviderFailureKind.Authentication => AuthFailureCooldown,
        ProviderFailureKind.Timeout => TimeoutCooldown,
        _ => UnknownFailureCooldown
    };
}

public sealed class AllProvidersFailedException : Exception
{
    public IReadOnlyDictionary<string, Exception> ProviderErrors { get; }

    public AllProvidersFailedException(
        string message,
        IReadOnlyDictionary<string, Exception> providerErrors)
        : base(message, providerErrors.Values.LastOrDefault())
    {
        ProviderErrors = providerErrors;
    }
}
