using System.Net;

namespace LlmGuard.Failover;

public enum ProviderFailureKind
{
    RateLimited,
    ServiceUnavailable,
    Timeout,
    Authentication,
    Unknown
}

public static class ProviderErrorClassifier
{
    public static ProviderFailureKind Classify(Exception exception, bool callerCancelled)
    {
        if (exception is TimeoutException || (exception is OperationCanceledException && !callerCancelled))
        {
            return ProviderFailureKind.Timeout;
        }

        if (exception is HttpRequestException httpEx && httpEx.StatusCode is HttpStatusCode status)
        {
            return status switch
            {
                HttpStatusCode.TooManyRequests => ProviderFailureKind.RateLimited,
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => ProviderFailureKind.Authentication,
                HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => ProviderFailureKind.Timeout,
                >= HttpStatusCode.InternalServerError => ProviderFailureKind.ServiceUnavailable,
                _ => ClassifyByMessage(httpEx.Message)
            };
        }

        return ClassifyByMessage(exception.Message);
    }

    private static ProviderFailureKind ClassifyByMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return ProviderFailureKind.Unknown;
        }

        var lower = message.ToLowerInvariant();
        if (lower.Contains("429") || lower.Contains("rate limit") || lower.Contains("too many requests") || lower.Contains("quota"))
        {
            return ProviderFailureKind.RateLimited;
        }

        if (lower.Contains("401") || lower.Contains("403") || lower.Contains("unauthorized") || lower.Contains("invalid api key") || lower.Contains("authentication"))
        {
            return ProviderFailureKind.Authentication;
        }

        if (lower.Contains("timeout") || lower.Contains("timed out"))
        {
            return ProviderFailureKind.Timeout;
        }

        if (lower.Contains("500") || lower.Contains("502") || lower.Contains("503") || lower.Contains("504") || lower.Contains("overloaded") || lower.Contains("unavailable"))
        {
            return ProviderFailureKind.ServiceUnavailable;
        }

        return ProviderFailureKind.Unknown;
    }
}
