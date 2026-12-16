using Logistics.Application.AiAssistant;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Infrastructure.AiAssistant;
using Microsoft.EntityFrameworkCore;
using System.Text.Json.Nodes;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed partial class AiAnalysisWorkflowTests(AiPostgreSqlFixture fixture, Xunit.Abstractions.ITestOutputHelper output) : IClassFixture<AiPostgreSqlFixture>
{
    private static readonly CancellationToken None = default;
    private static JsonObject Call(string action, Guid? scenario = null, string source = "Proposal", string? request = null)
    {
        var args = new JsonObject { ["action"] = action, ["source"] = source };
        if (scenario.HasValue) args["scenarioId"] = scenario.Value;
        if (request is not null) args["requestCode"] = request;
        return Function("analyze_transport", args);
    }
    private static JsonObject Function(string name, JsonObject args) => new() { ["role"] = "model", ["parts"] = new JsonArray(
        new JsonObject { ["functionCall"] = new JsonObject { ["name"] = name, ["args"] = args } }) };
    private static JsonObject Say(string text = "Kết quả phân tích chỉ phục vụ kiểm tra, chưa giữ chỗ hay phân công.") =>
        new() { ["role"] = "model", ["parts"] = new JsonArray(new JsonObject { ["text"] = text }) };
    private static McpProtocolTests.ScriptModel Good(string action, Guid? scenario = null, string source = "Proposal", string? request = null) =>
        new((round, _) => round == 1 ? Call(action, scenario, source, request) : Say());
    private async Task<AiConversationResponse> Prepared(Logistics.Infrastructure.Persistence.LogisticsDbContext db, bool confirmed = true, bool time = true)
    {
        var service = fixture.Service(db, Good("Calculate"));
        var c = await service.StartAsync(new(), None);
        var payload = JsonNode.Parse(AiJson.Write(AiPostgreSqlFixture.Payload(await fixture.CustomerAsync(), confirmed: confirmed)))!;
        if (time) payload["requestedPickupAt"] = DateTimeOffset.UtcNow.AddDays(20);
        return await service.EditAsync(c.Id, new(0, AiJson.Read<CreateTransportRequestDraftRequest>(payload.ToJsonString())), None);
    }
    private static Task<AiConversationResponse> Ask(IAiAssistantService service, AiConversationResponse c, string text) =>
        service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, text), None);
    private void Report(AiConversationResponse c, int providerCalls)
    {
        var details = c.Turns[^1].Details!;
        output.WriteLine($"task={details.AnalysisTask}; source={details.AnalysisSource}; model={details.ModelCalls}; tools={details.ToolCalls}; provider={providerCalls}; recovery={details.AnalysisRecoveryUsed}; end={details.StopReason}");
    }
    private sealed class Routes : IRoutingService
    {
        public int Calls;
        public Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<Logistics.Domain.ValueObjects.GeoCoordinate> points, CancellationToken ct)
        {
            Calls++;
            var legs = points.Skip(1).Select(_ => new RouteLegResult(1000, 60)).ToArray();
            return Task.FromResult(new RouteCalculationResult(legs.Sum(l => l.DistanceMeters), legs.Sum(l => l.DurationSeconds), points) { Legs = legs });
        }
    }

    [Log36PostgreSqlTheory]
    [InlineData("bạn tính tuyến tối ưu để tôi kiểm tra thử", "Optimize")]
    [InlineData("tính phương án tuyến tối ưu để tôi kiểm tra", "Optimize")]
    [InlineData("có tài xế nào phù hợp không", "Drivers")]
    [InlineData("có tài xế nào phù hợp với yêu cầu này không", "Drivers")]
    [InlineData("tinh tuyen toi uu giup toi nha", "Optimize")]
    [InlineData("ktra tx cho pa này đc kh", "Drivers")]
    public async Task FalseRequestCodeRefusalGetsOneCorrectionAndAnalyzesUnsavedProposal(string question, string action)
    {
        await using var db = fixture.Db(); var c = await Prepared(db); var original = c.Proposal!; var routes = new Routes();
        var model = new McpProtocolTests.ScriptModel((round, contents) =>
        {
            Assert.Contains("requiresSavedRequest", contents[0]!.ToJsonString());
            Assert.Contains("analyze_transport", contents[0]!.ToJsonString());
            if (round == 1) return Say("Bạn cần tạo nháp trước để có mã yêu cầu, tôi chưa thể phân tích.");
            if (round == 2) { Assert.Contains("AnalysisTaskMismatch", contents[^1]!.ToJsonString()); return Call(action); }
            return Say();
        });
        c = await Ask(fixture.Service(db, model, routes: routes), c, question);
        Assert.Equal(3, model.Calls); Assert.Equal("Completed", c.Turns[^1].Status);
        var plan = Assert.Single(c.Cards!, k => k.Kind == "TransportPlan").Data.Plan!;
        Assert.Equal("Proposal", plan.SourceType); Assert.Equal(original.Version, plan.SourceVersion);
        Assert.Equal(original.Fingerprint, plan.SourceFingerprint); Assert.Equal(AiJson.Write(original.Payload), AiJson.Write(c.Proposal!.Payload));
        Assert.Null(c.Proposal.RequestId); Assert.DoesNotContain("mã yêu cầu", c.Turns[^1].Answer);
        Assert.Equal(1, c.Turns[^1].Details!.ToolCalls); Assert.Equal(1, routes.Calls);
        Assert.Equal(routes.Calls, Assert.Single(c.Turns[^1].Details!.Tools!, t => t.Name == "analyze_transport").RoutingCalls);
        if (action == "Drivers") Assert.NotEqual("NotChecked", plan.Assessment!.DriverOutcome);
        var turnId = c.Turns[^1].Id;
        var trace = AiJson.Read<List<AiInvocation>>((await db.Set<AiTurn>().AsNoTracking().SingleAsync(t => t.Id == turnId)).Invocations);
        Assert.Single(trace, i => i.Kind == "Recovery");
        Assert.Contains(trace, i => i.Kind == "Analysis" && i.Source == "Proposal");
        Report(c, routes.Calls);
    }

    [Log36PostgreSqlFact]
    public async Task WrongDraftToolAndMixedBatchCannotSwallowPendingAnalysisOrWriteProposal()
    {
        await using var db = fixture.Db(); var c = await Prepared(db); var p = c.Proposal!;
        var card = c.Cards!.Single(k => k.Kind == "DraftConfirmation");
        var model = new McpProtocolTests.ScriptModel((round, _) => round == 1
            ? Function("present_request_result", new() { ["proposalId"] = p.Id, ["version"] = p.Version, ["fingerprint"] = p.Fingerprint, ["cardId"] = card.Id, ["kind"] = "Preview" })
            : round == 2 ? Call("Optimize") : Say());
        c = await Ask(fixture.Service(db, model), c, "tính phương án tuyến tối ưu để tôi kiểm tra");
        Assert.Single(c.Cards!, k => k.Kind == "TransportPlan"); Assert.Equal(p.Version, c.Proposal!.Version);
        Assert.Equal(3, model.Calls); Assert.Contains(c.Turns[^1].Details!.Tools!, t => t.Name == "present_request_result" && t.Code == "AnalysisTaskMismatch");
        var before = c.Cards!.Count;
        var mixed = new McpProtocolTests.ScriptModel((round, _) =>
        {
            if (round != 1) return Say();
            var batch = Function("present_request_result", new() { ["proposalId"] = p.Id, ["version"] = p.Version, ["fingerprint"] = p.Fingerprint, ["cardId"] = card.Id, ["kind"] = "Preview" });
            batch["parts"]!.AsArray().Add(Call("Drivers")["parts"]![0]!.DeepClone()); return batch;
        });
        c = await Ask(fixture.Service(db, mixed), c, "kiểm tra tài xế cho phương án này");
        Assert.Equal(before + 1, c.Cards!.Count); Assert.Equal(2, mixed.Calls); Assert.Null(c.Proposal!.RequestId);
        Assert.DoesNotContain(c.Turns[^1].Details!.Tools!, t => t.Name == "analyze_transport" && t.Outcome == "Skipped");
    }

    [Log36PostgreSqlTheory]
    [InlineData("cho tôi xem lại phương án tuyến đi")]
    [InlineData("xem lại tuyến vừa tính")]
    [InlineData("xem lai tuyen vua tinh nha")]
    public async Task ReviewReadsExistingCardWithoutProviderCallsOrDuplicatingIt(string question)
    {
        await using var db = fixture.Db(); var routes = new Routes(); var c = await Prepared(db);
        c = await Ask(fixture.Service(db, Good("Optimize"), routes: routes), c, "Tính tuyến tối ưu");
        var cards = c.Cards!.Count; var calls = routes.Calls; var scenario = c.Cards.Single(k => k.Kind == "TransportPlan").Data.Plan!;
        var model = Good("Review");
        c = await Ask(fixture.Service(db, model, routes: routes), c, question);
        Assert.Equal(cards, c.Cards!.Count); Assert.Equal(calls, routes.Calls); Assert.Equal(2, model.Calls);
        Assert.Equal(scenario.Id, c.Turns[^1].PlanAction!.ScenarioId);
        Assert.Equal(0, Assert.Single(c.Turns[^1].Details!.Tools!, t => t.Name == "analyze_transport").RoutingCalls);
        Assert.Equal(scenario.Id, (await fixture.Service(db, Good("Review")).GetAsync(c.Id, None)).Turns[^1].PlanAction!.ScenarioId);
        Assert.Null(c.Proposal!.RequestId);
        Report(c, routes.Calls - calls);
    }

    [Log36PostgreSqlFact]
    public async Task MultipleScenariosNeedClarificationAndStaleOrForeignScenariosCannotBeReused()
    {
        await using var db = fixture.Db(); var routes = new Routes(); var c = await Prepared(db);
        c = await Ask(fixture.Service(db, Good("Calculate"), routes: routes), c, "Tính tuyến");
        var first = c.Cards!.Single(k => k.Kind == "TransportPlan").Data.Plan!.Id;
        c = await Ask(fixture.Service(db, Good("Calculate"), routes: routes), c, "Tính thêm phương án"); var count = routes.Calls;
        var ambiguous = new McpProtocolTests.ScriptModel((round, contents) =>
        {
            if (round == 1) return Call("Review");
            Assert.Contains("AnalysisScenarioAmbiguous", contents[^1]!.ToJsonString()); return Say("Bạn muốn xem phương án nào trong hai phương án đã tính?");
        });
        c = await Ask(fixture.Service(db, ambiguous, routes: routes), c, "Xem lại tuyến vừa tính"); Assert.Equal(count, routes.Calls);
        var other = await Prepared(db);
        var foreign = new McpProtocolTests.ScriptModel((round, contents) =>
        {
            if (round == 1) return Call("Review", first);
            Assert.Contains("ScenarioReferenceUnavailable", contents[^1]!.ToJsonString()); return Say("Phương án không thuộc nguồn hiện hành.");
        });
        other = await Ask(fixture.Service(db, foreign, routes: routes), other, "Xem lại phương án"); Assert.Null(other.Turns[^1].PlanAction);
        var edit = JsonNode.Parse(AiJson.Write(c.Proposal!.Payload))!; edit["cargoLots"]![0]!["weightKg"] = 600;
        c = await fixture.Service(db, Good("Review")).EditAsync(c.Id, new(c.Proposal.Version, AiJson.Read<CreateTransportRequestDraftRequest>(edit.ToJsonString())), None);
        var stale = new McpProtocolTests.ScriptModel((round, contents) => round == 1 ? Call("Review", first) : Say("Phương án đã thay đổi; cần tính lại."));
        c = await Ask(fixture.Service(db, stale, routes: routes), c, "Xem lại tuyến vừa tính"); Assert.Null(c.Turns[^1].PlanAction); Assert.Equal(count, routes.Calls);
        await Assert.ThrowsAsync<ForbiddenException>(() => fixture.Service(db, Good("Review"), new(fixture.AdminId + 1000)).GetAsync(c.Id, None));
    }

    [Log36PostgreSqlFact]
    public async Task MissingConfirmedCoordinatesTimeOrWeightRemainBackendFindingsNotARequestCodeRequirement()
    {
        foreach (var missing in new[] { "location", "time", "weight" })
        {
            await using var db = fixture.Db(); var c = await Prepared(db, confirmed: missing != "location", time: missing != "time");
            if (missing == "weight")
            {
                var node = JsonNode.Parse(AiJson.Write(c.Proposal!.Payload))!; node["cargoLots"]![0]!["weightKg"] = null;
                c = await fixture.Service(db, Good("Drivers")).EditAsync(c.Id, new(c.Proposal.Version, AiJson.Read<CreateTransportRequestDraftRequest>(node.ToJsonString())), None);
            }
            c = await Ask(fixture.Service(db, Good("Drivers")), c, "có tài xế nào phù hợp không");
            var plan = c.Cards!.Last(k => k.Kind == "TransportPlan").Data.Plan!;
            Assert.Contains(plan.Plan.Issues, i => missing == "time" ? i.Code == "NoAnchor" : missing == "location" ? i.Code is "Coordinates" or "LocationConfirmation" : i.Code.Contains("Weight") || i.Code.Contains("weight"));
            Assert.Null(c.Proposal!.RequestId); Assert.DoesNotContain("mã yêu cầu", c.Turns[^1].Answer);
        }
    }

    [Log36PostgreSqlFact]
    public async Task UnsupportedSuccessAndNoProgressStopWithinExistingBudgetWithoutWritingBusinessRows()
    {
        await using var db = fixture.Db(); var c = await Prepared(db); var p = c.Proposal!;
        var model = new McpProtocolTests.ScriptModel((_, _) => Say("Đã tính tuyến tối ưu và đã kiểm tra tài xế cho bạn."));
        c = await Ask(fixture.Service(db, model), c, "Tính tuyến tối ưu");
        Assert.Equal(2, model.Calls); Assert.DoesNotContain(c.Cards!, k => k.Kind == "TransportPlan");
        Assert.DoesNotContain("Đã tính", c.Turns[^1].Answer); Assert.Equal("AnalysisTaskMismatch", c.Turns[^1].Details!.StopReason);
        Assert.Equal(p.Version, c.Proposal!.Version); Assert.Null(c.Proposal.RequestId);
        var greeting = new McpProtocolTests.ScriptModel((_, _) => Say("Chào bạn, mình có thể giúp gì?"));
        c = await Ask(fixture.Service(db, greeting), c, "Xin chào"); Assert.Equal(1, greeting.Calls); Assert.Equal(0, c.Turns[^1].Details!.ToolCalls);
    }

    [Log36PostgreSqlFact]
    public async Task ExplicitRequestThenReturningToProposalAndInterruptedTurnKeepTheirSourcesSeparate()
    {
        await using var db = fixture.Db(); var routes = new Routes(); var c = await Prepared(db); var p = c.Proposal!;
        var setup = fixture.Services(db, Good("Calculate"), new AiPostgreSqlFixture.Actor(fixture.AdminId), routes);
        var otherPayload = JsonNode.Parse(AiJson.Write(AiPostgreSqlFixture.Payload(await fixture.CustomerAsync())))!;
        otherPayload["requestedPickupAt"] = DateTimeOffset.UtcNow.AddDays(21);
        var request = await setup.Writer.CreateDraftAsync(AiJson.Read<CreateTransportRequestDraftRequest>(otherPayload.ToJsonString()), None);
        c = await Ask(fixture.Service(db, Good("Calculate", source: "Request", request: request.Request.RequestCode), routes: routes),
            c, "Tính tuyến cho hồ sơ " + request.Request.RequestCode);
        var stored = c.Cards!.Last(k => k.Kind == "TransportPlan").Data.Plan!;
        Assert.Equal("Request", stored.SourceType); Assert.Equal(request.Request.Id, stored.SourceRequestId);
        db.Add(new AiTurn { Id = Guid.NewGuid(), ConversationId = c.Id, ClientMessageId = Guid.NewGuid(), Sequence = c.Turns.Count + 1,
            UserText = "Lượt chuyển chat", Status = "Interrupted", ErrorCode = "Interrupted", Invocations = "[]", CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        c = await fixture.Service(db, Good("Calculate")).GetAsync(c.Id, None);
        c = await Ask(fixture.Service(db, Good("Optimize"), routes: routes), c, "Quay lại đề xuất đang soạn, tính tuyến tối ưu giúp tôi");
        var proposal = c.Cards!.Last(k => k.Kind == "TransportPlan").Data.Plan!;
        Assert.Equal("Proposal", proposal.SourceType); Assert.Equal(p.Fingerprint, proposal.SourceFingerprint);
        Assert.Equal(AiJson.Write(p.Payload), AiJson.Write(c.Proposal!.Payload)); Assert.Null(c.Proposal.RequestId);
        var linked = await fixture.Service(db, Good("Drivers", source: "Request"), routes: routes).StartAsync(new(request.Request.Id, request.Request.RowVersion), None);
        linked = await Ask(fixture.Service(db, Good("Drivers", source: "Request"), routes: routes), linked, "có tài xế nào phù hợp với yêu cầu này không");
        Assert.Equal(request.Request.Id, linked.Cards!.Last(k => k.Kind == "TransportPlan").Data.Plan!.SourceRequestId);
        Assert.NotEqual("NotChecked", linked.Cards!.Last(k => k.Kind == "TransportPlan").Data.Plan!.Assessment!.DriverOutcome);
    }

    [Log36PostgreSqlFact]
    public async Task NoEligibleDriversIsARealAssessmentBeforeDraftCreationAndDoesNotRequireContractOrDeposit()
    {
        await using var db = fixture.Db(); var c = await Prepared(db); var routes = new Routes();
        var code = "TASK-D-" + Guid.NewGuid().ToString("N")[..10];
        var phone = "09" + Random.Shared.Next(0, 100000000).ToString("D8");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH a AS (
              INSERT INTO accounts(username,password_hash,role,status,must_change_password)
              VALUES({code},repeat('x',60),'DRIVER','ACTIVE',false) RETURNING account_id
            ), v AS (
              INSERT INTO vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3,is_active)
              VALUES({code},{"Synthetic analysis fixture " + code},2500,10,true) RETURNING vehicle_type_id
            ) INSERT INTO drivers(account_id,vehicle_type_id,driver_code,full_name,phone,license_number,license_expires_at)
              SELECT account_id,vehicle_type_id,{code},'Synthetic analysis driver',{phone},{code},'2031-01-01' FROM a,v
            """);
        var node = JsonNode.Parse(AiJson.Write(c.Proposal!.Payload))!;
        node["requestedPickupAt"] = DateTimeOffset.Parse("2038-01-07T08:00:00+07:00");
        c = await fixture.Service(db, Good("Drivers")).EditAsync(c.Id, new(c.Proposal.Version,
            AiJson.Read<CreateTransportRequestDraftRequest>(node.ToJsonString())), None);
        var p = c.Proposal!;
        c = await Ask(fixture.Service(db, Good("Drivers"), routes: routes, depot: new()
            { Latitude = 10.9m, Longitude = 106.7m, VerificationSource = "synthetic analysis fixture only" }), c, "có tài xế nào phù hợp không");
        var assessment = Assert.Single(c.Cards!, card => card.Kind == "TransportPlan").Data.Plan!.Assessment!;
        Assert.Equal("NoEligibleDrivers", assessment.DriverOutcome);
        Assert.DoesNotContain(assessment.Drivers, d => d.Code == code);
        Assert.True(assessment.OutsideShiftCount > 0);
        Assert.Empty(assessment.Drivers);
        Assert.Null(c.Proposal!.RequestId); Assert.Equal(p.Version, c.Proposal.Version);
        Assert.False(await db.TransportRequests.AnyAsync(r => r.CustomerId == p.Payload.CustomerId));
        Report(c, routes.Calls);
    }

    [Log36PostgreSqlFact]
    public async Task CombinedOptimizeAndDriversUsesOneSharedAnalysisWithoutMutatingProposal()
    {
        await using var db = fixture.Db(); var c = await Prepared(db); var p = c.Proposal!;
        var model = new McpProtocolTests.ScriptModel((round, _) =>
        {
            if (round != 1) return Say();
            var call = Call("Optimize"); call["parts"]![0]!["functionCall"]!["args"]!["checkDrivers"] = true; return call;
        });
        c = await Ask(fixture.Service(db, model), c, "tối ưu tuyến rồi kiểm tra tài xế giúp tôi");
        var plan = Assert.Single(c.Cards!, card => card.Kind == "TransportPlan").Data.Plan!;
        Assert.NotEqual("NotChecked", plan.Assessment!.DriverOutcome); Assert.True(plan.Overrides.CheckDrivers); Assert.True(plan.Overrides.SuggestOrder);
        Assert.Equal(2, model.Calls); Assert.Equal(1, c.Turns[^1].Details!.ToolCalls);
        Assert.Equal(p.Version, c.Proposal!.Version); Assert.Null(c.Proposal.RequestId);
    }
    [Log36PostgreSqlTheory]
    [InlineData("[]")]
    [InlineData("{\"action\":12,\"source\":false}")]
    public async Task MalformedAnalysisArgumentsRemainRecoverableThroughTheRealSourceBasisAndMcp(string invalid)
    {
        await using var db = fixture.Db(); var c = await Prepared(db); var p = c.Proposal!;
        var model = new McpProtocolTests.ScriptModel((round, contents) =>
        {
            if (round == 1)
            {
                var call = Call("Calculate"); call["parts"]![0]!["functionCall"]!["args"] = JsonNode.Parse(invalid); return call;
            }
            if (round == 2) { Assert.Contains("InvalidArguments", contents[^1]!.ToJsonString()); return Call("Calculate"); }
            return Say();
        });
        c = await Ask(fixture.Service(db, model), c, "Tính tuyến cho đề xuất");
        Assert.Equal("Completed", c.Turns[^1].Status); Assert.Equal(3, model.Calls);
        Assert.Single(c.Cards!, card => card.Kind == "TransportPlan"); Assert.Equal(p.Version, c.Proposal!.Version); Assert.Null(c.Proposal.RequestId);
    }
}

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

public sealed partial class AiAnalysisWorkflowTests
{
    [Log36PostgreSqlFact]
    public async Task DriverSetRequiresWholeExecutionShiftAndStillRejectsOverweightAndExpiredLicense()
    {
        await using var db = fixture.Db(); var c = await Prepared(db); var routes = new Routes();
        var prefix = "SH-" + Guid.NewGuid().ToString("N")[..9];
        // 1: shift only contains start; 2: in shift but too light; 3: eligible;
        // 4: in shift but expired license. All identities/data belong to this disposable fixture.
        for (var i = 1; i <= 4; i++)
        {
            var code = prefix + i; var phone = "09" + Random.Shared.Next(0, 100000000).ToString("D8");
            var kg = i == 2 ? 100 : 2500;
            var begin = DateTimeOffset.Parse(i == 1 ? "2030-01-07T06:00:00+07:00" : "2030-01-07T14:00:00+07:00").ToUniversalTime();
            var end = DateTimeOffset.Parse(i == 1 ? "2030-01-07T14:00:00+07:00" : "2030-01-07T22:00:00+07:00").ToUniversalTime();
            var shift = i == 1 ? "MORNING" : "AFTERNOON";
            var license = new DateOnly(i == 4 ? 2029 : 2031, 1, 1);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH a AS (
                  INSERT INTO accounts(username,password_hash,role,status,must_change_password)
                  VALUES({code},repeat('x',60),'DRIVER','ACTIVE',false) RETURNING account_id
                ), v AS (
                  INSERT INTO vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3,is_active)
                  VALUES({code},{"Xe " + code},{kg},1,true) RETURNING vehicle_type_id
                ), d AS (
                  INSERT INTO drivers(account_id,vehicle_type_id,driver_code,full_name,phone,license_number,license_expires_at)
                  SELECT account_id,vehicle_type_id,{code},{code},{phone},{code},{license} FROM a,v RETURNING driver_id
                ), inserted AS (
                  INSERT INTO work_schedules(schedule_code,period_start,period_end,status,published_at)
                  VALUES({code},'2030-01-07','2030-01-13','PUBLISHED',CURRENT_TIMESTAMP)
                  ON CONFLICT DO NOTHING RETURNING work_schedule_id
                ), s AS (
                  SELECT work_schedule_id FROM inserted UNION ALL
                  SELECT work_schedule_id FROM work_schedules WHERE period_start='2030-01-07' AND period_end='2030-01-13'
                    AND NOT EXISTS(SELECT 1 FROM inserted)
                ) INSERT INTO work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at)
                  SELECT work_schedule_id,driver_id,'SHIFT',{shift},{begin},{end} FROM d,s
                """);
        }
        var node = JsonNode.Parse(AiJson.Write(c.Proposal!.Payload))!;
        node["requestedPickupAt"] = DateTimeOffset.Parse("2030-01-07T14:00:00+07:00");
        node["cargoLots"]![0]!["volumeM3"] = 99999;
        c = await fixture.Service(db, Good("Drivers")).EditAsync(c.Id, new(c.Proposal.Version,
            AiJson.Read<CreateTransportRequestDraftRequest>(node.ToJsonString())), None);
        c = await Ask(fixture.Service(db, Good("Drivers"), routes: routes, depot: new()
            { Latitude = 10.77m, Longitude = 106.69m, VerificationSource = "synthetic only" }), c, "Kiểm tra tài xế");
        var result = Assert.Single(c.Cards!, k => k.Kind == "TransportPlan").Data.Plan!;
        var a = result.Assessment!;
        Assert.DoesNotContain(a.Drivers, d => d.Code == prefix + "1"); Assert.True(a.OutsideShiftCount >= 1);
        Assert.Equal("Ineligible", Assert.Single(a.Drivers, d => d.Code == prefix + "2").Outcome);
        Assert.Contains(Assert.Single(a.Drivers, d => d.Code == prefix + "2").Reasons, r => r.Contains("kg"));
        Assert.Equal("Eligible", Assert.Single(a.Drivers, d => d.Code == prefix + "3").Outcome);
        Assert.Equal("Ineligible", Assert.Single(a.Drivers, d => d.Code == prefix + "4").Outcome);
        Assert.Contains(Assert.Single(a.Drivers, d => d.Code == prefix + "4").Reasons, r => r.Contains("Giấy phép"));
        Assert.Equal(1800, result.Plan.BufferSeconds); Assert.Equal(result.Plan.CompletionAt!.Value.AddMinutes(30), result.Plan.OccupiedUntil);
        Assert.All(a.Drivers, d => Assert.DoesNotContain(d.Reasons, r => r.Contains("thể tích") || r.Contains("m³")));
    }
}
