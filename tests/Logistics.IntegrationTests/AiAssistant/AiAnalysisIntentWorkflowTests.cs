using Logistics.Contracts.AiAssistant;
using Microsoft.EntityFrameworkCore;
using System.Text.Json.Nodes;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed partial class AiAnalysisWorkflowTests
{
    [Log36PostgreSqlTheory]
    [InlineData("Review", "Xem lại tuyến vừa tính")]
    [InlineData("Drivers", "Kiểm tra tài xế cho phương án này")]
    public async Task WrongCalculateDoesNotSupplantRequestedReviewOrDrivers(string action, string question)
    {
        await using var db = fixture.Db(); var c = await Prepared(db); var routes = new Routes();
        c = await Ask(fixture.Service(db, Good("Calculate"), routes: routes), c, "Tính tuyến");
        var existing = Assert.Single(c.Cards!, k => k.Kind == "TransportPlan"); var before = routes.Calls;
        var model = new McpProtocolTests.ScriptModel((round, _) => round == 1 ? Call("Calculate") : round == 2 ?
            Call(action, existing.Data.Plan!.Id) : Say());
        c = await Ask(fixture.Service(db, model, routes: routes), c, question);
        Assert.True(c.Turns[^1].Details!.AnalysisRecoveryUsed); Assert.Equal("Completed", c.Turns[^1].Status);
        Assert.Contains(c.Turns[^1].Details!.Tools!, t => t.Code == "AnalysisTaskMismatch");
        Assert.Equal(action == "Review" ? 1 : 2, c.Cards!.Count(k => k.Kind == "TransportPlan"));
        if (action == "Review") { Assert.Equal(before, routes.Calls); Assert.Equal(existing.Id, c.Turns[^1].PlanAction!.CardId); }
        Assert.Null(c.Proposal!.RequestId);
    }

    [Log36PostgreSqlFact]
    public async Task AnotherUnidentifiedRequestCanBeClarifiedWithoutAnalyzingCurrentProposal()
    {
        await using var db = fixture.Db(); var c = await Prepared(db); var routes = new Routes();
        var model = new McpProtocolTests.ScriptModel((_, _) => Say("Bạn cho mã yêu cầu khác cần kiểm tra nhé."));
        c = await Ask(fixture.Service(db, model, routes: routes), c, "Kiểm tra tài xế cho một yêu cầu khác giúp tôi");
        Assert.Equal(1, model.Calls); Assert.Equal(0, routes.Calls); Assert.DoesNotContain(c.Cards!, k => k.Kind == "TransportPlan");
        Assert.False(c.Turns[^1].Details!.AnalysisRecoveryUsed); Assert.Equal("Completed", c.Turns[^1].Status);
    }
}
