using System.Text;
using Microsoft.Extensions.AI;

namespace LlmGuard.Evals;

public sealed record EvalAssertionResult(bool Passed, string? Reason = null)
{
    public static EvalAssertionResult Pass(string? reason = null) => new(true, reason);
    public static EvalAssertionResult Fail(string reason) => new(false, reason);
}

public sealed record EvalCase(
    string Id,
    string Description,
    IReadOnlyList<ChatMessage> Messages,
    Func<ChatResponse, EvalAssertionResult> Assert,
    ChatOptions? Options = null);

public sealed record EvalCaseResult(
    string Id,
    string Description,
    bool Passed,
    string? Reason,
    double LatencyMs,
    long TotalTokens,
    decimal CostUsd,
    string Provider,
    int ValidationAttempts);

public sealed record EvalSuiteReport(
    string SuiteName,
    DateTimeOffset ExecutedAtUtc,
    IReadOnlyList<EvalCaseResult> Results)
{
    public int Total => Results.Count;
    public int Passed => Results.Count(r => r.Passed);
    public int Failed => Total - Passed;
    public double PassRate => Total == 0 ? 1.0 : (double)Passed / Total;
    public long TotalTokens => Results.Sum(r => r.TotalTokens);
    public decimal TotalCostUsd => Results.Sum(r => r.CostUsd);
    public double P50LatencyMs => Percentile(Results.Select(r => r.LatencyMs), 0.50);
    public double P95LatencyMs => Percentile(Results.Select(r => r.LatencyMs), 0.95);

    private static double Percentile(IEnumerable<double> values, double p)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        if (sorted.Length == 0)
        {
            return 0;
        }

        var index = (int)Math.Ceiling(p * sorted.Length) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
    }
}

/// <summary>
/// Executes golden regression evaluation suites against any guarded or raw <see cref="IChatClient"/>
/// with bounded concurrency, capturing pass rate, latency percentiles, tokens, and cost.
/// </summary>
public sealed class EvalRunner
{
    private readonly TimeProvider _timeProvider;

    public EvalRunner(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<EvalSuiteReport> RunAsync(
        string suiteName,
        IChatClient client,
        IEnumerable<EvalCase> cases,
        int maxConcurrency = 4,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        var caseList = cases.ToList();
        var results = new EvalCaseResult[caseList.Count];
        using var gate = new SemaphoreSlim(Math.Max(1, maxConcurrency));

        var tasks = caseList.Select(async (evalCase, index) =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                results[index] = await ExecuteCaseAsync(client, evalCase, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return new EvalSuiteReport(suiteName, _timeProvider.GetUtcNow(), results);
    }

    private async Task<EvalCaseResult> ExecuteCaseAsync(
        IChatClient client,
        EvalCase evalCase,
        CancellationToken cancellationToken)
    {
        var start = _timeProvider.GetTimestamp();
        try
        {
            var response = await client
                .GetResponseAsync(evalCase.Messages, evalCase.Options, cancellationToken)
                .ConfigureAwait(false);

            var elapsedMs = _timeProvider.GetElapsedTime(start).TotalMilliseconds;
            var assertion = evalCase.Assert(response);

            var provider = response.AdditionalProperties?.TryGetValue(LlmGuardContext.ProviderNameKey, out var p) == true
                ? p?.ToString() ?? "unknown"
                : "unknown";
            var attempts = response.AdditionalProperties?.TryGetValue(LlmGuardContext.ValidationAttemptsKey, out var a) == true && a is int count
                ? count
                : 1;
            var cost = response.AdditionalProperties?.TryGetValue(LlmGuardContext.EstimatedCostUsdKey, out var c) == true && c is decimal usd
                ? usd
                : 0m;
            var tokens = response.Usage?.TotalTokenCount
                ?? ((response.Usage?.InputTokenCount ?? 0) + (response.Usage?.OutputTokenCount ?? 0));

            return new EvalCaseResult(
                evalCase.Id,
                evalCase.Description,
                assertion.Passed,
                assertion.Reason,
                elapsedMs,
                tokens,
                cost,
                provider,
                attempts);
        }
        catch (Exception ex)
        {
            var elapsedMs = _timeProvider.GetElapsedTime(start).TotalMilliseconds;
            return new EvalCaseResult(
                evalCase.Id,
                evalCase.Description,
                false,
                $"{ex.GetType().Name}: {ex.Message}",
                elapsedMs,
                0,
                0m,
                "none",
                0);
        }
    }
}

public static class MarkdownEvalReporter
{
    public static string Format(EvalSuiteReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"## Eval Report: {report.SuiteName}");
        sb.AppendLine();
        sb.AppendLine(
            $"**Pass Rate:** {report.Passed}/{report.Total} ({report.PassRate:P1}) | " +
            $"**P50:** {report.P50LatencyMs:F1}ms | **P95:** {report.P95LatencyMs:F1}ms | " +
            $"**Tokens:** {report.TotalTokens:N0} | **Est. Cost:** ${report.TotalCostUsd:F5}");
        sb.AppendLine();
        sb.AppendLine("| Case | Status | Provider | Attempts | Tokens | Cost (USD) | Latency | Notes |");
        sb.AppendLine("| :--- | :---: | :--- | :---: | ---: | ---: | ---: | :--- |");

        foreach (var r in report.Results)
        {
            var status = r.Passed ? "PASS" : "FAIL";
            var notes = string.IsNullOrWhiteSpace(r.Reason) ? "-" : r.Reason.Replace("|", "\\|");
            sb.AppendLine(
                $"| `{r.Id}` | {status} | {r.Provider} | {r.ValidationAttempts} | {r.TotalTokens} | ${r.CostUsd:F5} | {r.LatencyMs:F1}ms | {notes} |");
        }

        return sb.ToString();
    }
}
