using System.Net;
using System.Text.Json.Nodes;
using Logistics.Application.AiAssistant;
using Logistics.Infrastructure.AiAssistant;
using Logistics.Infrastructure.AiAssistant.Mcp;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed class GeminiMechanismReviewTests
{
    [Theory]
    [InlineData("01-greeting", "Xin chào")]
    [InlineData("02-empty-request", "Soạn yêu cầu vận chuyển mới")]
    public async Task DirectReplyHasOneLogicalCallAndOneHttpAttempt(string scenario, string text)
    {
        using var probe = new GeminiReviewProbe { Script = (_, _, _) => GeminiReviewProbe.Reply(GeminiReviewProbe.Say("Bạn bổ sung thông tin còn thiếu nhé.")) };
        var stop = await RunAsync(probe, text);
        Assert.Equal("Completed", stop); Assert.Single(probe.Calls); Assert.Single(probe.Attempts); Assert.Empty(probe.Tools);
        probe.Write(scenario, 1, 1, stop);
    }
    [Theory]
    [InlineData("09a-503-then-tool-success", 503, false, 0, "Completed", 3)]
    [InlineData("09b-continuous-503", 503, true, 0, "ProviderUnavailable", 2)]
    [InlineData("09c-429-retry", 429, false, 1, "Completed", 3)]
    [InlineData("09d-429-long-wait", 429, true, 11, "ProviderRateLimited", 1)]
    [InlineData("09e-500-no-retry", 500, true, 0, "ProviderUnavailable", 1)]
    [InlineData("09f-502-retry", 502, false, 0, "Completed", 3)]
    [InlineData("09i-503-long-wait", 503, true, 11, "ProviderUnavailable", 1)]
    [InlineData("09j-continuous-429", 429, true, 0, "ProviderRateLimited", 2)]
    public async Task RetryCountsActualAttemptsSeparately(string scenario, int status, bool continuous, int wait, string expected, int attempts)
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
        probe.Write(scenario, 1, 1, stop, new { failedAttemptsRecorded = true });
    }
    [Fact]
    public async Task NetworkExceptionIsNotRetriedByAdapter()
    {
        using var probe = new GeminiReviewProbe { Script = (_, _, _) => throw new HttpRequestException("Synthetic transport failure") };
        Assert.Equal("Network", await RunAsync(probe, "Xin chào"));
        Assert.Single(probe.Attempts); Assert.Single(probe.Records, i => i.Kind == "Http" && i.Code == "Network");
        probe.Write("09g-network-no-retry", 1, 1, "Network");
    }
    [Theory]
    [InlineData("08a-repeat-one-tool", 1, "NoProgress", 2, 1)]
    [InlineData("08b-repeat-three-tools", 3, "NoProgress", 1, 1)]
    public async Task RepeatedSameToolStopsBeforeHandlerRunsAgain(string scenario, int copies, string expected, int models, int tools)
    {
        using var probe = new GeminiReviewProbe { Script = (_, _, _) => GeminiReviewProbe.Reply(
            GeminiReviewProbe.Function("get_request_context", new(), copies)) };
        var stop = await RunAsync(probe, "Đọc thông tin", "NoRequestContext");
        Assert.Equal(expected, stop); Assert.Equal(models, probe.LogicalCalls); Assert.Equal(tools, probe.Tools.Count);
        Assert.Single(probe.Tools.Select(t => t.ArgumentsHash).Distinct());
        probe.Write(scenario, 1, 1, stop);
    }
    [Theory]
    [InlineData("07a-wait-for-admin", "CustomerSelectionRequired")]
    [InlineData("07b-missing-coordinates", "LocationConfirmationRequired")]
    public async Task ToolWaitSuspendsOrchestratorWithoutAnotherGeneration(string scenario, string toolError)
    {
        using var probe = new GeminiReviewProbe { Script = (_, _, _) => GeminiReviewProbe.Reply(GeminiReviewProbe.Function("get_request_context", new())) };
        var stop = await RunAsync(probe, "Chờ Admin", toolError);
        Assert.Equal(toolError == "CustomerSelectionRequired" ? "AwaitingCustomer" : "AwaitingLocation", stop); Assert.Single(probe.Tools);
        Assert.Single(probe.Calls);
        probe.Write(scenario, 1, 1, stop, new { handler = "Synthetic semantic tool result through real MCP" });
    }
    [Theory]
    [InlineData("11a-initial-context", 60001, 0, "ContextLimit", 0, 0)]
    [InlineData("11b-output-expands-context", 0, 23000, "ContextLimit", 3, 3)]
    [InlineData("11c-oversize-tool-output", 0, 25000, "ToolOutputLimit", 1, 1)]
    public async Task ContextAndToolOutputCapsHaveDifferentEffects(string scenario, int input, int output, string expected, int models, int tools)
    {
        using var probe = new GeminiReviewProbe { Script = (_, _, _) => GeminiReviewProbe.Reply(GeminiReviewProbe.Function("get_request_context", new())) };
        var stop = await RunAsync(probe, new string('x', input), outputChars: output);
        Assert.Equal(expected, stop); Assert.Equal(models, probe.LogicalCalls); Assert.Equal(tools, probe.Tools.Count);
        if (output > 24000) Assert.Contains(probe.Records, i => i.Kind == "Tool" && i.Code == "ToolOutputLimit");
        probe.Write(scenario, 1, 1, stop, new { initialTextChars = input, syntheticToolOutputChars = output });
    }
    [Fact]
    public async Task ProviderByteCapAndMaxTokensAreNotModelCallOrQuotaLimits()
    {
        using (var probe = new GeminiReviewProbe { Script = (_, _, _) => new(HttpStatusCode.OK) { Content = new StringContent(new string('x', 256001)) } })
        {
            var stop = await RunAsync(probe, "Xin chào"); Assert.Equal("ProviderOutputLimit", stop);
            Assert.Single(probe.Attempts); Assert.Single(probe.Records, i => i.Kind == "Http" && i.Code == "ProviderOutputLimit"); probe.Write("11d-provider-byte-cap", 1, 1, stop);
        }
        using (var probe = new GeminiReviewProbe { Script = (_, _, _) => new(HttpStatusCode.OK)
            { Content = new StringContent("{\"candidates\":[{\"finishReason\":\"MAX_TOKENS\"}]}") } })
        {
            var stop = await RunAsync(probe, "Xin chào"); Assert.Equal("IncompleteModelOutput", stop);
            Assert.Single(probe.Attempts); probe.Write("11e-provider-max-tokens", 1, 1, stop);
        }
    }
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
