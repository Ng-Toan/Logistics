using System.Text.Json;
using System.Text.Json.Nodes;
using Logistics.Application.AiAssistant;

namespace Logistics.UnitTests.TransportRequests;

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
