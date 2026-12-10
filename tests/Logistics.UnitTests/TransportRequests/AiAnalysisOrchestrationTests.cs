using System.Text.Json;
using System.Text.Json.Nodes;
using Logistics.Application.AiAssistant;

namespace Logistics.UnitTests.TransportRequests;

public sealed class AiAnalysisOrchestrationTests
{
    private static JsonObject Call(string name) => new() { ["functionCall"] = new JsonObject { ["name"] = name, ["args"] = new JsonObject() } };
    private sealed class Model(Func<int, JsonObject> reply) : IAiModel
    {
        public int Calls;
        public Task<AiModelReply> GenerateAsync(string system, JsonArray contents, IReadOnlyList<AiToolDefinition> tools, CancellationToken ct) =>
            Task.FromResult(new AiModelReply(reply(++Calls), null, null));
    }
    private sealed class Session(string state) : IAiToolSession
    {
        public readonly List<string> Called = [];
        public Task<IReadOnlyList<AiToolDefinition>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AiToolDefinition>>(
            [new("present_request_result", "fixture", JsonSerializer.SerializeToElement(new { })), new("preview_transport_plan", "fixture", JsonSerializer.SerializeToElement(new { })),
                new("analyze_transport", "fixture", JsonSerializer.SerializeToElement(new { }))]);
        public Task<JsonElement> CallAsync(string name, JsonElement arguments, CancellationToken ct)
        {
            Called.Add(name);
            if (name == "analyze_transport") return Task.FromResult(JsonSerializer.SerializeToElement(new { error = "InvalidArguments" }));
            return Task.FromResult(name == "preview_transport_plan" ? JsonSerializer.SerializeToElement(new { plan = new { outcome = "Calculated" } }) :
                JsonSerializer.SerializeToElement(new { interaction = new { state } }));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    [Fact]
    public async Task ModelSelectedAnalysisInSameBatchIsNotSkippedBecauseDraftConfirmationIsPending()
    {
        var model = new Model(n => n == 1 ? new() { ["role"] = "model", ["parts"] = new JsonArray(Call("present_request_result"), Call("preview_transport_plan")) } :
            new() { ["role"] = "model", ["parts"] = new JsonArray(new JsonObject { ["text"] = "Kết quả chỉ để xem xét." }) });
        await using var session = new Session("AwaitingConfirmation");
        var result = await new AiChatOrchestrator(model).RunAsync("fixture", [], session, new(), default,
            analysis: new AiAnalysisTurn("rà giúp mình nhé", true));
        Assert.Equal("Completed", result.State); Assert.Equal(2, model.Calls);
        Assert.Equal(new[] { "present_request_result", "preview_transport_plan" }, session.Called);
        Assert.DoesNotContain(result.Invocations, i => i.Kind == "ToolSkipped");
    }
    [Theory]
    [InlineData("AwaitingCustomer")]
    [InlineData("AwaitingLocation")]
    public async Task GenuineHumanSelectionStillStopsBeforeDownstreamAnalysis(string state)
    {
        var model = new Model(_ => new() { ["role"] = "model", ["parts"] = new JsonArray(Call("present_request_result"), Call("preview_transport_plan")) });
        await using var session = new Session(state);
        var result = await new AiChatOrchestrator(model).RunAsync("fixture", [], session, new(), default);
        Assert.Equal(state, result.State); Assert.Equal(1, model.Calls); Assert.Single(session.Called);
        Assert.Contains(result.Invocations, i => i.Kind == "ToolSkipped" && i.Name == "preview_transport_plan" && i.Code == state);
    }
    [Fact]
    public async Task RepeatedWrongToolStopsAfterOneCorrectionWithoutCallingDraftHandler()
    {
        var model = new Model(_ => new() { ["role"] = "model", ["parts"] = new JsonArray(Call("present_request_result")) });
        await using var session = new Session("AwaitingConfirmation");
        var result = await new AiChatOrchestrator(model).RunAsync("fixture", [], session, new(), default,
            analysis: new AiAnalysisTurn("Tính tuyến tối ưu", true));
        Assert.Equal(2, model.Calls); Assert.Empty(session.Called); Assert.Equal("AnalysisTaskMismatch", result.StopReason);
        Assert.Single(result.Invocations, i => i.Kind == "Recovery");
    }
    [Fact]
    public async Task OneCorrectionMayAskAConcreteQuestionInsteadOfInventingASourceOrResult()
    {
        var model = new Model(n => new() { ["role"] = "model", ["parts"] = new JsonArray(new JsonObject
            { ["text"] = n == 1 ? "Cần mã yêu cầu trước khi phân tích." : "Bạn muốn kiểm phương án lấy lúc 8 giờ hay lúc 9 giờ?" }) });
        await using var session = new Session("AwaitingConfirmation");
        var result = await new AiChatOrchestrator(model).RunAsync("fixture", [], session, new(), default,
            analysis: new AiAnalysisTurn("Kiểm tra tài xế cho phương án này", true));
        Assert.Equal(2, model.Calls); Assert.Empty(session.Called);
        Assert.Contains("8 giờ hay lúc 9 giờ", result.Answer); Assert.Equal("Completed", result.State);
    }
    [Theory]
    [InlineData("[]")]
    [InlineData("{\"action\":12,\"source\":false}")]
    [InlineData("{\"action\":\"untrusted metadata\",\"source\":\"untrusted metadata\"}")]
    public async Task InvalidAnalysisArgumentsDoNotBreakOrPolluteTaskTelemetry(string json)
    {
        var model = new Model(n => n == 1 ? new()
        {
            ["role"] = "model", ["parts"] = new JsonArray(new JsonObject
                { ["functionCall"] = new JsonObject { ["name"] = "analyze_transport", ["args"] = JsonNode.Parse(json) } })
        } : new() { ["role"] = "model", ["parts"] = new JsonArray(new JsonObject { ["text"] = "Bạn muốn xem nguồn nào?" }) });
        await using var session = new Session("AwaitingConfirmation");
        var result = await new AiChatOrchestrator(model).RunAsync("fixture", [], session, new(), default,
            analysis: new AiAnalysisTurn("Tính tuyến", true));
        Assert.Equal(2, model.Calls); Assert.Equal("Completed", result.State);
        Assert.Contains(result.Invocations, i => i.Kind == "Tool" && i.Code == "InvalidArguments");
        Assert.Contains(result.Invocations, i => i.Kind == "Analysis" && i.Name == "Calculate" && i.Source == "Context");
    }
}
