using Logistics.Application.AiAssistant;
using Logistics.Infrastructure.AiAssistant;
using System.Text.Json.Nodes;
using System.Text.Json;

namespace Logistics.UnitTests.AiAssistant;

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

public sealed class AiAnalysisIntentTests
{
    [Theory]
    [InlineData("Tôi muốn kiểm tra tài xế cho yêu cầu khác", "Bạn cho mã yêu cầu khác cần kiểm tra nhé.")]
    [InlineData("Tra cứu một yêu cầu khác", "Cần mã yêu cầu để xác định hồ sơ bạn muốn xem.")]
    [InlineData("Xem lại phương án", "Bạn muốn xem phương án lúc 8 giờ hay 9 giờ?")]
    [InlineData("Tính tuyến cho hồ sơ của khách B", "Bạn cho biết mã yêu cầu cần phân tích nhé.")]
    [InlineData("Kiểm tra tài xế", "Bạn cần cho biết mã yêu cầu của hồ sơ muốn kiểm tra.")]
    public void LegitimateSourceAndScenarioQuestionsAreAllowed(string question, string answer) =>
        Assert.False(new AiAnalysisTurn(question, true).RejectText(answer));

    [Theory]
    [InlineData("Kiểm tra tài xế cho phương án này", "Calculate", false, true)]
    [InlineData("Xem lại tuyến vừa tính", "Calculate", false, true)]
    [InlineData("Tối ưu tuyến và kiểm tra tài xế", "Optimize", false, true)]
    [InlineData("Tối ưu tuyến và kiểm tra tài xế", "Optimize", true, false)]
    [InlineData("Kiểm tra tài xế", "Calculate", true, false)]
    [InlineData("Xem lại tuyến vừa tính", "Review", false, false)]
    public void ActualActionCannotRewriteExpectedTask(string question, string action, bool checkDrivers, bool wrong)
    {
        var guard = new AiAnalysisTurn(question, true); var expected = guard.Task;
        var args = JsonSerializer.SerializeToElement(new { action, checkDrivers });
        Assert.Equal(wrong, guard.WrongAnalysisTool("analyze_transport", args));
        guard.Observe("analyze_transport", args, JsonSerializer.SerializeToElement(new { plan = new { outcome = "Calculated" } }));
        Assert.Equal(expected, guard.Task); Assert.Equal(action, guard.ActualAction);
    }

    private sealed class Model(string first, string second) : IAiModel
    {
        public int Calls;
        public Task<AiModelReply> GenerateAsync(string system, JsonArray contents, IReadOnlyList<AiToolDefinition> tools, CancellationToken ct) =>
            Task.FromResult(new AiModelReply(new JsonObject { ["role"] = "model", ["parts"] = new JsonArray(new JsonObject
            { ["functionCall"] = new JsonObject { ["name"] = "analyze_transport", ["args"] = new JsonObject { ["action"] = ++Calls == 1 ? first : second, ["source"] = "Proposal" } } }) }, null, null));
    }
    private sealed class Session : IAiToolSession
    {
        public List<string> Actions = [];
        public Task<IReadOnlyList<AiToolDefinition>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AiToolDefinition>>([new("analyze_transport", "fixture", JsonSerializer.SerializeToElement(new { }))]);
        public Task<JsonElement> CallAsync(string name, JsonElement args, CancellationToken ct)
        { Actions.Add(args.GetProperty("action").GetString()!); return Task.FromResult(JsonSerializer.SerializeToElement(new { interaction = new { state = "AwaitingLocation" } })); }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    [Theory]
    [InlineData("Xem lại tuyến vừa tính", "Review")]
    [InlineData("Kiểm tra tài xế cho phương án này", "Drivers")]
    public async Task MismatchedCalculationIsStoppedBeforeCallingTheBackend(string question, string expected)
    {
        var model = new Model("Calculate", expected); await using var session = new Session();
        var result = await new AiChatOrchestrator(model).RunAsync("fixture", [], session, new(), default, analysis: new AiAnalysisTurn(question, true));
        Assert.Equal([expected], session.Actions); Assert.Equal(2, model.Calls);
        Assert.Single(result.Invocations, i => i.Kind == "Recovery");
    }
}

public sealed class AiWorkflowIntentTests
{
    [Theory]
    [InlineData("{}")]
    [InlineData("""{"goal":"Lookup","intent":"Observe","changeCustomer":false}""")]
    [InlineData("""{"goal":"Clarify","pendingIntent":"NewDraft","changeCustomer":true,"viewedCustomerId":null}""")]
    public void OldWorkflowWithoutViewedCustomerRestoresNoSelection(string json) =>
        Assert.Null(AiWorkflow.Read(json).ViewedCustomerId);

    [Fact]
    public void OldWorkflowRetainsOnlyViewedCustomer()
    {
        var restored = AiWorkflow.Read("""{"goal":"Clarify","changeCustomer":true,"pendingIntent":"ContinueDraft","viewedCustomerId":42}""");
        Assert.Equal(42, restored.ViewedCustomerId);
        Assert.Equal("""{"viewedCustomerId":42}""", AiJson.Write(restored));
    }
}
