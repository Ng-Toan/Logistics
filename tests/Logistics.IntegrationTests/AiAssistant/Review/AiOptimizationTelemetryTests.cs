using System.Net;
using System.Text.Json.Nodes;
using Logistics.Application.AiAssistant;
using Logistics.Infrastructure.AiAssistant;
using Logistics.Infrastructure.AiAssistant.Mcp;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed class AiOptimizationTelemetryTests
{
    [Fact]
    public async Task CancellationBeforeSendRecordsLogicalCompletionAndNoHttpAttempt()
    {
        using var cancelled = new CancellationTokenSource(); using var probe = new GeminiReviewProbe();
        await using var session = await Session();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new AiChatOrchestrator(probe).RunAsync("fixture", [], session,
            new(), cancelled.Token, probe.Records.Add, checkpoint: entry =>
            { if (entry.Kind == "ModelStart") cancelled.Cancel(); return Task.CompletedTask; }));
        Assert.Equal(1, probe.LogicalCalls); Assert.Empty(probe.Attempts);
        Assert.DoesNotContain(probe.Records, i => i.Kind.StartsWith("Http"));
        Assert.Single(probe.Records, i => i.Kind == "Model" && i.Code == "Cancelled");
        probe.Write("telemetry-cancel-before-send", 1, 1, "Cancelled");
    }
    [Theory]
    [InlineData(false, "Timeout")]
    [InlineData(true, "Cancelled")]
    public async Task CancellationOrTimeoutAfterSendKeepsAttemptAndFailure(bool cancelCaller, string expected)
    {
        using var cancelled = new CancellationTokenSource(); using var probe = new GeminiReviewProbe();
        probe.BeforeAttempt = (_, _, _) =>
        { if (cancelCaller) cancelled.Cancel(); throw new OperationCanceledException(new CancellationToken(true)); };
        await using var session = await Session();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new AiChatOrchestrator(probe).RunAsync("fixture", [], session,
            new(), cancelled.Token, probe.Records.Add));
        Assert.Single(probe.Attempts);
        var failed = Assert.Single(probe.Records, i => i.Kind == "Http" && i.Code == expected);
        Assert.Equal("NoResponseBody", failed.ProviderResponse?.Category);
        Assert.Equal(4096, failed.ProviderResponse?.MaxOutputTokens);
        Assert.NotNull(failed.AttemptId);
        Assert.Single(probe.Records, i => i.Kind == "Model" && i.Code == expected);
        probe.Write("telemetry-after-send-" + expected, 1, 1, expected);
    }
    [Fact]
    public async Task UsageMissingStaysNullAndTruncatedResponseKeepsProvidedUsage()
    {
        using var probe = new GeminiReviewProbe { Script = (_, _, _) => new(HttpStatusCode.OK) { Content = new StringContent(
            """{"candidates":[{"finishReason":"MAX_TOKENS"}],"usageMetadata":{"promptTokenCount":233,"candidatesTokenCount":44,"totalTokenCount":311,"thoughtsTokenCount":34}}""") } };
        await using var session = await Session();
        var error = await Assert.ThrowsAsync<AiAssistantException>(() => new AiChatOrchestrator(probe).RunAsync("fixture", [], session, new(), CancellationToken.None, probe.Records.Add));
        Assert.Equal("IncompleteModelOutput", error.Code); var failed = Assert.Single(probe.Records, i => i.Kind == "Http");
        Assert.Equal(233, failed.InputTokens); Assert.Equal(44, failed.OutputTokens); Assert.Equal(311, failed.TotalTokens); Assert.Equal(34, failed.ThoughtTokens);
        Assert.Null(failed.CachedTokens); Assert.Null(probe.Records.Single(i => i.Kind == "Model").InputTokens);
        probe.Write("telemetry-incomplete-usage", 1, 1, error.Code);
    }
    [Fact]
    public async Task MetadataHasNoPromptsAnswersKeysReceiptsArgumentsOrUnknownModelToolNames()
    {
        using var probe = new GeminiReviewProbe { Script = (round, _, _) => GeminiReviewProbe.Reply(round == 1
            ? GeminiReviewProbe.Function("search_customers", new() { ["query"] = "CANARY_RAW_ARGUMENTS" }) : GeminiReviewProbe.Say("CANARY_ANSWER")) };
        await using var session = await new LogisticsMcpSessionFactory().OpenAsync(_ => Task.CompletedTask,
            (_, _, _) => Task.FromResult(AiJson.Element(new { data = "CANARY_PAYLOAD", receipt = "CANARY_RECEIPT" })), CancellationToken.None);
        var result = await new AiChatOrchestrator(probe).RunAsync("CANARY_SYSTEM", [new JsonObject { ["role"] = "user",
            ["parts"] = new JsonArray(new JsonObject { ["text"] = "CANARY_PROMPT" }) }], session, new(), CancellationToken.None, probe.Records.Add,
            checkpoint: _ => throw new InvalidOperationException("Synthetic diagnostic sink failure"));
        Assert.Equal("CANARY_ANSWER", result.Answer);
        var serialized = AiJson.Write(probe.Records); Assert.DoesNotContain("CANARY", serialized); Assert.DoesNotContain("review-synthetic", serialized);
        Assert.All(probe.Records.Where(i => i.Kind == "Tool"), i => Assert.Equal(64, i.Fingerprint!.Length));
        var trace = probe.Records.Where(i => i.Kind == "Http").ToArray(); Assert.Equal(2, trace.Length);
        Assert.All(trace, i => Assert.NotNull(i.CallId)); Assert.Equal(2, trace.Select(i => i.CallId).Distinct().Count());
    }
    [Fact]
    public async Task CanonicalArgumentOrderAndNumberFormatDoNotDefeatRepeatGuardButPageChangeDoes()
    {
        using var probe = new GeminiReviewProbe { Script = (round, _, _) => GeminiReviewProbe.Reply(round switch
        {
            1 => GeminiReviewProbe.Function("search_customers", new() { ["query"] = "fixture", ["page"] = 1 }),
            2 => GeminiReviewProbe.Function("search_customers", new() { ["page"] = 2, ["query"] = "fixture" }),
            _ => GeminiReviewProbe.Function("search_customers", new() { ["page"] = 1.0m, ["query"] = "fixture" })
        }) };
        await using var session = await Session();
        var result = await new AiChatOrchestrator(probe).RunAsync("fixture", [], session, new(), CancellationToken.None, probe.Records.Add);
        Assert.Equal("NoProgress", result.StopReason); Assert.Equal(3, probe.LogicalCalls); Assert.Equal(2, result.Invocations.Count(i => i.Kind == "Tool"));
        var identity = new AiCallIdentity(); var args = AiJson.Element(new { query = "fixture" });
        Assert.NotEqual(identity.Arguments(args), new AiCallIdentity().Arguments(args));
    }
    [Theory]
    [InlineData(true, "ModelCallLimit", 2, 2)]
    [InlineData(false, "ToolLimit", 1, 2)]
    public async Task RealBudgetsStillApplyToDistinctCallsWithoutBeingIncreased(bool modelLimit, string expected, int models, int tools)
    {
        using var probe = new GeminiReviewProbe { Script = (round, _, _) => GeminiReviewProbe.Reply(modelLimit
            ? GeminiReviewProbe.Function("search_customers", new() { ["query"] = "fixture-" + round })
            : new JsonObject { ["role"] = "model", ["parts"] = new JsonArray(Enumerable.Range(1, 3).Select(i => (JsonNode)new JsonObject
                { ["functionCall"] = new JsonObject { ["name"] = "search_customers", ["args"] = new JsonObject { ["query"] = "fixture-" + i } } }).ToArray()) }) };
        await using var session = await Session();
        var error = await Assert.ThrowsAsync<AiAssistantException>(() => new AiChatOrchestrator(probe).RunAsync("fixture", [], session,
            new() { MaxModelCalls = modelLimit ? 2 : 6, MaxToolCalls = modelLimit ? 12 : 2 }, CancellationToken.None, probe.Records.Add));
        Assert.Equal(expected, error.Code); Assert.Equal(models, probe.LogicalCalls); Assert.Equal(tools, probe.Records.Count(i => i.Kind == "Tool"));
    }
    private static Task<IAiToolSession> Session() => new LogisticsMcpSessionFactory().OpenAsync(_ => Task.CompletedTask,
        (_, _, _) => Task.FromResult(AiJson.Element(new { value = "fixture" })), CancellationToken.None);
    [Fact]
    public async Task MissingUsageIsNullInBothAttemptAndLogicalRecord()
    {
        using var probe = new GeminiReviewProbe { Script = (_, _, _) => new(HttpStatusCode.OK) { Content = new StringContent(
            """{"candidates":[{"content":{"role":"model","parts":[{"text":"Fixture"}]}}]}""") } };
        await using var session = await Session();
        await new AiChatOrchestrator(probe).RunAsync("fixture", [], session, new(), CancellationToken.None, probe.Records.Add);
        Assert.All(probe.Records.Where(i => i.Kind is "Http" or "Model"), i => { Assert.Null(i.InputTokens); Assert.Null(i.OutputTokens); });
    }
}
