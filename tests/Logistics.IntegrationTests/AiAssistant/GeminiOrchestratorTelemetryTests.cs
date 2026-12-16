using System.Net;
using System.Text.Json.Nodes;
using Logistics.Application.AiAssistant;
using Logistics.Infrastructure.AiAssistant;
using Logistics.Infrastructure.AiAssistant.Mcp;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed class GeminiOrchestratorTelemetryTests
{
    [Theory]
    [InlineData("Xin chào")]
    [InlineData("Soạn yêu cầu vận chuyển mới")]
    public async Task DirectReplyHasOneLogicalCallAndOneHttpAttempt(string text)
    {
        using var probe = new GeminiReviewProbe { Script = (_, _, _) => GeminiReviewProbe.Reply(GeminiReviewProbe.Say("Bạn bổ sung thông tin còn thiếu nhé.")) };
        var stop = await RunAsync(probe, text);
        Assert.Equal("Completed", stop); Assert.Single(probe.Calls); Assert.Single(probe.Attempts); Assert.Empty(probe.Tools);
    }

    [Theory]
    [InlineData(503, false, 0, "Completed", 3)]
    [InlineData(503, true, 0, "ProviderUnavailable", 2)]
    [InlineData(429, false, 1, "Completed", 3)]
    [InlineData(429, true, 11, "ProviderRateLimited", 1)]
    [InlineData(500, true, 0, "ProviderUnavailable", 1)]
    [InlineData(502, false, 0, "Completed", 3)]
    [InlineData(503, true, 11, "ProviderUnavailable", 1)]
    [InlineData(429, true, 0, "ProviderRateLimited", 2)]
    public async Task RetryCountsActualAttemptsSeparately(int status, bool continuous, int wait, string expected, int attempts)
    {
        using var probe = new GeminiReviewProbe { Script = (logical, attempt, _) =>
            attempt == 1 || continuous ? GeminiReviewProbe.Status(status, wait) : GeminiReviewProbe.Reply(logical == 1
                ? GeminiReviewProbe.Function("search_customers", new() { ["query"] = "fixture" }) : GeminiReviewProbe.Say("Bạn chọn khách trên thẻ.")) };
        var stop = await RunAsync(probe, "Soạn yêu cầu vận chuyển mới");
        Assert.Equal(expected, stop); Assert.Equal(attempts, probe.Attempts.Count);
        Assert.Equal(expected == "Completed" ? 2 : 1, probe.LogicalCalls);
        Assert.Equal(probe.LogicalCalls, probe.Records.Count(i => i.Kind == "Model"));
        Assert.Equal(attempts, probe.Records.Count(i => i.Kind == "HttpStart"));
        Assert.Equal(attempts, probe.Records.Count(i => i.Kind == "Http"));
        Assert.All(probe.Records.Where(i => i.Kind == "Http"), i => Assert.NotNull(i.CallId));
    }

    [Fact]
    public async Task NetworkExceptionIsNotRetriedByAdapter()
    {
        using var probe = new GeminiReviewProbe { Script = (_, _, _) => throw new HttpRequestException("Synthetic transport failure") };
        Assert.Equal("Network", await RunAsync(probe, "Xin chào"));
        Assert.Single(probe.Attempts); Assert.Single(probe.Records, i => i.Kind == "Http" && i.Code == "Network");
    }

    [Theory]
    [InlineData(1, "NoProgress", 2, 1)]
    [InlineData(3, "NoProgress", 1, 1)]
    public async Task RepeatedSameToolStopsBeforeHandlerRunsAgain(int copies, string expected, int models, int tools)
    {
        using var probe = new GeminiReviewProbe { Script = (_, _, _) => GeminiReviewProbe.Reply(
            GeminiReviewProbe.Function("get_request_context", new(), copies)) };
        var stop = await RunAsync(probe, "Đọc thông tin", "NoRequestContext");
        Assert.Equal(expected, stop); Assert.Equal(models, probe.LogicalCalls); Assert.Equal(tools, probe.Tools.Count);
        Assert.Single(probe.Tools.Select(t => t.ArgumentsHash).Distinct());
    }

    [Theory]
    [InlineData("CustomerSelectionRequired")]
    [InlineData("LocationConfirmationRequired")]
    public async Task ToolWaitSuspendsOrchestratorWithoutAnotherGeneration(string toolError)
    {
        using var probe = new GeminiReviewProbe { Script = (_, _, _) => GeminiReviewProbe.Reply(GeminiReviewProbe.Function("get_request_context", new())) };
        var stop = await RunAsync(probe, "Chờ Admin", toolError);
        Assert.Equal(toolError == "CustomerSelectionRequired" ? "AwaitingCustomer" : "AwaitingLocation", stop); Assert.Single(probe.Tools);
        Assert.Single(probe.Calls);
    }

    [Theory]
    [InlineData(60001, 0, "ContextLimit", 0, 0)]
    [InlineData(0, 23000, "ContextLimit", 3, 3)]
    [InlineData(0, 25000, "ToolOutputLimit", 1, 1)]
    public async Task ContextAndToolOutputCapsHaveDifferentEffects(int input, int output, string expected, int models, int tools)
    {
        using var probe = new GeminiReviewProbe { Script = (_, _, _) => GeminiReviewProbe.Reply(GeminiReviewProbe.Function("get_request_context", new())) };
        var stop = await RunAsync(probe, new string('x', input), outputChars: output);
        Assert.Equal(expected, stop); Assert.Equal(models, probe.LogicalCalls); Assert.Equal(tools, probe.Tools.Count);
        if (output > 24000) Assert.Contains(probe.Records, i => i.Kind == "Tool" && i.Code == "ToolOutputLimit");
    }

    [Fact]
    public async Task ProviderByteCapAndMaxTokensAreNotModelCallOrQuotaLimits()
    {
        using (var probe = new GeminiReviewProbe { Script = (_, _, _) => new(HttpStatusCode.OK) { Content = new StringContent(new string('x', 256001)) } })
        {
            var stop = await RunAsync(probe, "Xin chào"); Assert.Equal("ProviderOutputLimit", stop);
            Assert.Single(probe.Attempts); Assert.Single(probe.Records, i => i.Kind == "Http" && i.Code == "ProviderOutputLimit");
        }
        using (var probe = new GeminiReviewProbe { Script = (_, _, _) => new(HttpStatusCode.OK)
            { Content = new StringContent("{\"candidates\":[{\"finishReason\":\"MAX_TOKENS\"}]}") } })
        {
            var stop = await RunAsync(probe, "Xin chào"); Assert.Equal("IncompleteModelOutput", stop);
            Assert.Single(probe.Attempts);
        }
    }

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

    [Fact]
    public async Task MissingUsageIsNullInBothAttemptAndLogicalRecord()
    {
        using var probe = new GeminiReviewProbe { Script = (_, _, _) => new(HttpStatusCode.OK) { Content = new StringContent(
            """{"candidates":[{"content":{"role":"model","parts":[{"text":"Fixture"}]}}]}""") } };
        await using var session = await Session();
        await new AiChatOrchestrator(probe).RunAsync("fixture", [], session, new(), CancellationToken.None, probe.Records.Add);
        Assert.All(probe.Records.Where(i => i.Kind is "Http" or "Model"), i => { Assert.Null(i.InputTokens); Assert.Null(i.OutputTokens); });
    }

    private static Task<IAiToolSession> Session() => new LogisticsMcpSessionFactory().OpenAsync(_ => Task.CompletedTask,
        (_, _, _) => Task.FromResult(AiJson.Element(new { value = "fixture" })), CancellationToken.None);

    private static async Task<string> RunAsync(GeminiReviewProbe probe, string text, string? toolError = null, int outputChars = 0)
    {
        await using var session = await new LogisticsMcpSessionFactory().OpenAsync(_ => Task.CompletedTask, (name, args, _) =>
        {
            var result = toolError is "CustomerSelectionRequired" or "LocationConfirmationRequired"
                ? AiJson.Element(new { error = toolError, interaction = new { state = toolError == "CustomerSelectionRequired" ? "AwaitingCustomer" : "AwaitingLocation" } })
                : toolError is not null ? AiJson.Element(new { error = toolError, guidance = "Chờ Admin; dữ liệu giả lập." })
                : AiJson.Element(new { data = new string('x', outputChars) });
            probe.TraceTool(name, args, result); return Task.FromResult(result);
        }, CancellationToken.None);
        try
        {
            var result = await new AiChatOrchestrator(probe).RunAsync("Review-only synthetic instruction", new JsonArray(new JsonObject
                { ["role"] = "user", ["parts"] = new JsonArray(new JsonObject { ["text"] = text }) }), session,
                new AiAssistantOptions(), CancellationToken.None, probe.Records.Add,
                sourceBasis: outputChars == 23000 ? (_, _, _) => Task.FromResult("synthetic-changing-source-" + probe.Tools.Count) : null);
            return result.StopReason;
        }
        catch (AiAssistantException error) { return error.Code; }
    }
}
