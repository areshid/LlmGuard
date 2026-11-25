using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using LlmGuard.Budget;
using LlmGuard.Evals;
using LlmGuard.Failover;
using LlmGuard.Telemetry;
using LlmGuard.Validation;
using Microsoft.Extensions.AI;

namespace LlmGuard.Tests;

public sealed class TelemetryAndPipelineTests
{
    private sealed record TriageOutput(string Category, int Priority);

    [Fact]
    public async Task FullGuardedPipeline_EmitsActivitySpansMetricsAndRunsEvalReport()
    {
        var recordedActivities = new List<Activity>();
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == LlmGuardDiagnostics.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => recordedActivities.Add(activity)
        };
        ActivitySource.AddActivityListener(activityListener);

        long failoverEvents = 0;
        long retryEvents = 0;
        long requestEvents = 0;
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == LlmGuardDiagnostics.MeterName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, measurement, _, _) =>
        {
            switch (instrument.Name)
            {
                case "llmguard.failovers": Interlocked.Add(ref failoverEvents, measurement); break;
                case "llmguard.validation.retries": Interlocked.Add(ref retryEvents, measurement); break;
                case "llmguard.requests": Interlocked.Add(ref requestEvents, measurement); break;
            }
        });
        meterListener.Start();

        var primary = new FakeChatClient((_, _, _, _) =>
            throw new HttpRequestException("429", null, HttpStatusCode.TooManyRequests));
        var fallback = new FakeChatClient((_, _, call, _) => call == 1
            ? Task.FromResult(FakeChatClient.MakeResponse("bad json", modelId: "claude-haiku"))
            : Task.FromResult(FakeChatClient.MakeResponse("""{"category":"billing","priority":1}""", modelId: "claude-haiku")));

        var store = new InMemoryTokenBudgetStore();
        var validator = new JsonOutputValidator<TriageOutput>(t =>
            t.Priority is >= 1 and <= 5 ? [] : ["Priority must be between 1 and 5."]);

        var pipeline = LlmGuardBuilderExtensions.BuildGuardedPipeline(
            [new NamedChatClient("openai", primary), new NamedChatClient("claude", fallback)],
            budgetStore: store,
            budgetOptions: new BudgetOptions { MaxTokensPerWindow = 10_000 },
            validators: [validator]);

        var runner = new EvalRunner();
        var cases = new[]
        {
            new EvalCase(
                "triage-001",
                "Failover + self-healing repair",
                [new ChatMessage(ChatRole.User, "Double charge on invoice #44")],
                resp => resp.Text.Contains("billing")
                    ? EvalAssertionResult.Pass("Matched billing category")
                    : EvalAssertionResult.Fail("Wrong category"),
                new ChatOptions { ModelId = "claude-haiku" }.WithTenant("acme").WithOperation("triage"))
        };

        var report = await runner.RunAsync("PipelineSmoke", pipeline, cases, maxConcurrency: 1);
        var markdown = MarkdownEvalReporter.Format(report);

        Assert.Equal(1, report.Passed);
        Assert.Equal(1.0, report.PassRate);
        Assert.Equal("claude", report.Results[0].Provider);
        Assert.Equal(2, report.Results[0].ValidationAttempts);
        Assert.Contains("## Eval Report: PipelineSmoke", markdown);
        Assert.Contains("`triage-001`", markdown);

        Assert.Contains(recordedActivities, a => a.OperationName == "llmguard.triage" && a.Status == ActivityStatusCode.Ok);
        Assert.True(Volatile.Read(ref failoverEvents) >= 1);
        Assert.True(Volatile.Read(ref retryEvents) >= 1);
        Assert.True(Volatile.Read(ref requestEvents) >= 1);
    }
}
