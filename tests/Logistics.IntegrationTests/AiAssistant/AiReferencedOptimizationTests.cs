using Logistics.Application.Geospatial;
using Logistics.Contracts.AiAssistant;
using Logistics.Infrastructure.Trips;
using Microsoft.Extensions.Options;
using System.Text.Json.Nodes;
using Logistics.Contracts.TransportRequests;
using Logistics.Infrastructure.AiAssistant;
using Logistics.Application.Common.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed partial class AiPlanningGroupTests
{
    [Log36PostgreSqlFact]
    public async Task ReferencedOptimizeMustCompareSelectedRouteInsteadOfCloningIt()
    {
        var start = DateTimeOffset.Parse("2030-01-07T08:00:00+07:00");
        await using var db = fixture.Db(); var provider = new PlanningProvider();
        var planner = new TripPlanningService(db, provider, new FixedClock(start.AddDays(-1)), Options.Create(TestDepot()));
        var routes = new RouteSuggestionService(provider, provider, new FixtureArea(), new(), new(), new CompanyDepotSource(TestDepot()));
        var payload = ThreeStops(1, start);
        var original = await planner.PreviewAiProposalAsync(payload, AiPostgreSqlFixture.Locations(), "reference-regression", 1,
            new(), [], new FixtureArea(), routes, default);
        var matrices = provider.Matrices;
        var optimized = await planner.PreviewAiProposalAsync(payload, AiPostgreSqlFixture.Locations(), "reference-regression", 1,
            new(SuggestOrder: true, ScenarioId: original.Id), [], new FixtureArea(), routes, default, original);
        Assert.True(provider.Matrices > matrices, "Optimize must actually call the shared route comparison for a reference.");
        Assert.NotNull(optimized.Assessment!.Route); Assert.True(optimized.Assessment.Route.Improved);
        Assert.Equal(new long[] { 1, 2, 3 }, optimized.Assessment.Route.OriginalOrder);
        Assert.Equal(new long[] { 1, 3, 2 }, optimized.Plan.Stops.Select(s => s.StopId));
        Assert.Equal(start, optimized.Plan.StartAt); Assert.True(optimized.Plan.CompletionAt < original.Plan.CompletionAt);
        Assert.Equal(1800, optimized.Plan.BufferSeconds);
    }

    [Log36PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReferencedAnalysisChainsKeepSelectedTimesRouteSourceAndStableCargoLinks(bool savedRequest)
    {
        var start = DateTimeOffset.Parse("2030-01-07T08:00:00+07:00");
        await using var db = fixture.Db(); var provider = new PlanningProvider(); using var model = new GeminiReviewProbe();
        var driverCode = await AddDriverAsync();
        var services = fixture.Services(db, model, new AiPostgreSqlFixture.Actor(fixture.AdminId), provider,
            testClock: new FixedClock(start.AddDays(-1)), matrix: provider, area: new FixtureArea(), depot: TestDepot());
        var service = services.Assistant;
        var raw = JsonNode.Parse(AiJson.Write(ThreeStops(await fixture.CustomerAsync(), start)))!;
        for (var i = 0; i < 3; i++) raw["stops"]![i]!["contactName"] = "Contact " + i;
        var payload = AiJson.Read<CreateTransportRequestDraftRequest>(raw.ToJsonString());
        var beforePayload = AiJson.Write(payload);
        var c = await service.StartAsync(new(), default);
        long? requestId = null;
        if (savedRequest)
        {
            var created = await services.Writer.CreateDraftAsync(payload, default); requestId = created.Request.Id;
            c = await service.StartAsync(new(created.Request.Id, created.Request.RowVersion), default);
        }
        else c = await service.EditAsync(c.Id, new(0, payload), default);

        async Task Analyze(string action, Guid? id = null, bool drivers = false)
        {
            var first = model.LogicalCalls + 1;
            var args = new JsonObject { ["action"] = action, ["source"] = savedRequest ? "Request" : "Proposal" };
            if (id.HasValue) args["scenarioId"] = id.Value;
            if (drivers) args["checkDrivers"] = true;
            model.Script = (round, _, _) => GeminiReviewProbe.Reply(round == first ? GeminiReviewProbe.Function("analyze_transport", args) :
                GeminiReviewProbe.Say(action == "Optimize" ? "Đã tối ưu theo kết quả so sánh backend; chưa phân công." : "Kết quả theo phương án đã chọn, chưa phân công."));
            c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, action switch
            { "Optimize" when drivers => "Tối ưu tuyến và kiểm tra tài xế", "Optimize" => "Tối ưu tuyến", "Drivers" => "Kiểm tra tài xế", "Review" => "Xem lại phương án", _ => "Tính tuyến" }), default);
            Assert.Null(c.Turns[^1].ErrorCode); Assert.Equal("Completed", c.Turns[^1].Status);
        }
        AiTimePlan Last() => c.Cards!.Last(k => k.Kind == "TransportPlan").Data.Plan!;
        await Analyze("Calculate"); var original = Last();
        var baseOrder = original.Plan.Stops.Select(s => s.StopId).ToArray();
        var optimizedOrder = new[] { baseOrder[0], baseOrder[2], baseOrder[1] };
        await AskPreview(new() { ["scenarioId"] = original.Id, ["startAt"] = start.AddHours(1), ["desiredDeliveryAt"] = start.AddHours(4) });
        var trial = Last(); var matrices = provider.Matrices;
        await Analyze("Optimize", trial.Id, drivers: true); var optimized = Last();
        Assert.True(provider.Matrices > matrices); Assert.Equal("Completed", optimized.Assessment!.OptimizationOutcome);
        Assert.Equal(baseOrder, optimized.Assessment.Route!.OriginalOrder);
        Assert.Equal(optimizedOrder, optimized.Plan.Stops.Select(s => s.StopId));
        Assert.Equal(trial.Id, optimized.Assessment.ComparedScenarioId); Assert.Equal(trial.Plan.StartAt, optimized.Baseline.StartAt);
        Assert.Equal(start.AddHours(1), optimized.Plan.StartAt); Assert.Equal(start.AddHours(4), optimized.Plan.DesiredDeliveryAt);
        Assert.Equal(start.AddHours(2), optimized.OriginalDesiredDeliveryAt); Assert.Equal(start, optimized.OriginalStartAt);
        Assert.Equal(original.SourceFingerprint, optimized.SourceFingerprint); Assert.Equal(original.SourceVersion, optimized.SourceVersion);
        Assert.Equal(savedRequest ? "Request" : "Proposal", optimized.SourceType);
        Assert.Equal("OriginAndServiceStops", optimized.Plan.Origin!.OptimizationScope);
        Assert.Equal(optimized.Assessment.Route.ProposedMeters, optimized.Plan.Legs.Sum(l => l.DistanceMeters) + optimized.Plan.Origin.Leg!.DistanceMeters);
        Assert.Equal(optimized.Assessment.Route.ProposedSeconds, optimized.Plan.TravelSeconds + optimized.Plan.Origin.Leg.DurationSeconds);
        Assert.Equal("Eligible", Assert.Single(optimized.Assessment.Drivers, d => d.Code == driverCode).Outcome);
        Assert.All(optimized.Assessment.Drivers, d => Assert.Null(d.CandidatePlan));
        Assert.Contains("Đã tối ưu", c.Turns[^1].Answer);

        var routes = provider.Routes; matrices = provider.Matrices;
        await Analyze("Drivers", optimized.Id); var evaluated = Last();
        Assert.Equal(AiJson.Write(optimized.Plan), AiJson.Write(evaluated.Plan)); Assert.Equal(matrices, provider.Matrices);
        Assert.Equal("Eligible", Assert.Single(evaluated.Assessment!.Drivers, d => d.Code == driverCode).Outcome);
        var afterDriversRoutes = provider.Routes;
        await AskPreview(new() { ["scenarioId"] = optimized.Id, ["startAt"] = start.AddHours(2) });
        var later = Last(); Assert.Equal(optimizedOrder, later.Plan.Stops.Select(s => s.StopId));
        Assert.Equal(optimized.Plan.Legs, later.Plan.Legs); Assert.Equal(start.AddHours(2), later.Plan.StartAt);
        Assert.Equal(afterDriversRoutes, provider.Routes); Assert.Equal(matrices, provider.Matrices);
        Assert.Equal(later.Plan.CompletionAt!.Value.AddMinutes(30), later.Plan.OccupiedUntil);
        var cards = c.Cards!.Count; routes = provider.Routes;
        await Analyze("Review", later.Id);
        Assert.Equal(cards, c.Cards!.Count); Assert.Equal(routes, provider.Routes); Assert.Equal(matrices, provider.Matrices);
        Assert.Equal(later.Id, c.Turns[^1].PlanAction!.ScenarioId); Assert.Equal(0, Assert.Single(c.Turns[^1].Details!.Tools!).RoutingCalls);
        await Analyze("Optimize", optimized.Id); var comparedAgain = Last();
        Assert.Equal(optimizedOrder, comparedAgain.Assessment!.Route!.OriginalOrder);
        Assert.Equal(optimizedOrder, comparedAgain.Assessment.Route.ProposedOrder);
        Assert.False(comparedAgain.Assessment.Route.Improved); Assert.Equal("Completed", comparedAgain.Assessment.OptimizationOutcome);
        Assert.Equal(optimized.Plan.StartAt, comparedAgain.Baseline.StartAt); Assert.Equal(optimized.Plan.StartAt, comparedAgain.Plan.StartAt);
        Assert.Equal(matrices + 1, provider.Matrices);
        if (!savedRequest)
        {
            Assert.Equal(beforePayload, AiJson.Write(c.Proposal!.Payload)); Assert.Null(c.Proposal.RequestId);
            var planCard = c.Cards!.Single(k => k.Data.Plan?.Id == optimized.Id);
            c = await service.ActOnCardAsync(c.Id, planCard.Id, new(Guid.NewGuid(), "ApplyPlanOrder"), default);
            Assert.Equal(payload.Stops.Select(s => s.ClientKey).Order(), c.Proposal!.Payload.Stops.Select(s => s.ClientKey).Order());
            foreach (var point in payload.Stops)
            {
                var after = c.Proposal.Payload.Stops.Single(s => s.ClientKey == point.ClientKey);
                Assert.Equal(point.ContactName, after.ContactName); Assert.Equal(point.LocationConfirmationToken, after.LocationConfirmationToken);
            }
            Assert.Equal(AiJson.Write(payload.CargoLots), AiJson.Write(c.Proposal.Payload.CargoLots));
        }
        else
        {
            var stops = await db.RequestStops.AsNoTracking().Where(s => s.RequestId == requestId).OrderBy(s => s.SequenceNumber).ToArrayAsync();
            Assert.Equal(payload.Stops.Select(s => s.Address), stops.Select(s => s.Address));
        }
        Assert.Equal(savedRequest ? 1 : 0, await db.TransportRequests.CountAsync(r => r.CustomerId == payload.CustomerId));
        Assert.False(await db.Trips.AnyAsync(t => t.RequestId == requestId));

        async Task AskPreview(JsonObject args)
        {
            c = await AskAsync(service, model, c, "Thử giờ, giữ tuyến đã chọn.", args);
            Assert.Null(c.Turns[^1].ErrorCode);
        }
    }

    [Log36PostgreSqlFact]
    public async Task NoBetterRouteIsKeptOnlyAfterARealComparison()
    {
        var start = DateTimeOffset.Parse("2030-01-07T08:00:00+07:00");
        await using var db = fixture.Db(); var p = new PlanningProvider { NoImprovement = true };
        var planner = new TripPlanningService(db, p, new FixedClock(start.AddDays(-1)), Options.Create(TestDepot()));
        var routes = new RouteSuggestionService(p, p, new FixtureArea(), new(), new(), new CompanyDepotSource(TestDepot()));
        var payload = ThreeStops(1, start);
        var original = await planner.PreviewAiProposalAsync(payload, AiPostgreSqlFixture.Locations(), "no-better", 1, new(), [], new FixtureArea(), routes, default);
        var optimized = await planner.PreviewAiProposalAsync(payload, AiPostgreSqlFixture.Locations(), "no-better", 1,
            new(SuggestOrder: true, ScenarioId: original.Id), [], new FixtureArea(), routes, default, original);
        Assert.Equal(1, p.Matrices); Assert.False(optimized.Assessment!.Route!.Improved);
        Assert.Equal("Completed", optimized.Assessment.OptimizationOutcome);
        Assert.Equal(optimized.Assessment.Route.OriginalOrder, optimized.Assessment.Route.ProposedOrder);
        Assert.Equal(0, optimized.Assessment.Route.DurationDeltaSeconds); Assert.Equal(original.Plan.CompletionAt, optimized.Plan.CompletionAt);
        Assert.Contains("Giữ thứ tự", optimized.Assessment.RouteNote);
    }

    [Log36PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OptimizationProviderFailureRetainsReferenceWithoutClaimingSuccess(bool malformedLegs)
    {
        var start = DateTimeOffset.Parse("2030-01-07T08:00:00+07:00");
        await using var db = fixture.Db(); var p = new PlanningProvider();
        var planner = new TripPlanningService(db, p, new FixedClock(start.AddDays(-1)), Options.Create(TestDepot()));
        var routes = new RouteSuggestionService(p, p, new FixtureArea(), new(), new(), new CompanyDepotSource(TestDepot()));
        var payload = ThreeStops(1, start);
        var original = await planner.PreviewAiProposalAsync(payload, AiPostgreSqlFixture.Locations(), "provider-failure", 1, new(), [], new FixtureArea(), routes, default);
        var snapshot = AiJson.Write(original); p.MatrixTimeout = !malformedLegs; p.BadRoute = malformedLegs;
        var result = await planner.PreviewAiProposalAsync(payload, AiPostgreSqlFixture.Locations(), "provider-failure", 1,
            new(SuggestOrder: true, CheckDrivers: true, ScenarioId: original.Id), [], new FixtureArea(), routes, default, original);
        Assert.Equal("Incomplete", result.Assessment!.OptimizationOutcome); Assert.Null(result.Assessment.Route);
        Assert.Equal("InsufficientData", result.Assessment.DriverOutcome); Assert.Empty(result.Assessment.Drivers);
        Assert.Equal(original.Plan.Legs, result.Plan.Legs); Assert.Equal(snapshot, AiJson.Write(original));
        Assert.Contains(result.Plan.Issues, i => i.Code == "OptimizationIncomplete");
        Assert.DoesNotContain("Giữ thứ tự", result.Assessment.RouteNote);
    }

    [Log36PostgreSqlTheory]
    [InlineData("version")]
    [InlineData("fingerprint")]
    [InlineData("source")]
    [InlineData("policy")]
    [InlineData("depot")]
    public async Task InvalidReferenceIsRejectedBeforeOptimization(string changed)
    {
        var start = DateTimeOffset.Parse("2030-01-07T08:00:00+07:00");
        await using var db = fixture.Db(); var p = new PlanningProvider();
        var planner = new TripPlanningService(db, p, new FixedClock(start.AddDays(-1)), Options.Create(TestDepot()));
        var routes = new RouteSuggestionService(p, p, new FixtureArea(), new(), new(), new CompanyDepotSource(TestDepot()));
        var payload = ThreeStops(1, start);
        var original = await planner.PreviewAiProposalAsync(payload, AiPostgreSqlFixture.Locations(), "invalid-reference", 1, new(), [], new FixtureArea(), routes, default);
        var invalid = changed switch { "version" => original with { SourceVersion = 99 }, "fingerprint" => original with { SourceFingerprint = "other" },
            "source" => original with { SourceType = "Request" }, "policy" => original with { CapacityPolicyVersion = 1 }, _ => original };
        if (changed == "depot") planner = new(db, p, new FixedClock(start.AddDays(-1)), Options.Create(new Logistics.Application.Trips.CompanyHandoverOptions
            { Latitude = 10.71m, Longitude = 106.70m, VerificationSource = "changed fixture" }));
        var calls = p.Routes;
        await Assert.ThrowsAsync<ConflictException>(() => planner.PreviewAiProposalAsync(payload, AiPostgreSqlFixture.Locations(), "invalid-reference", 1,
            new(SuggestOrder: true, ScenarioId: invalid.Id), [], new FixtureArea(), routes, default, invalid));
        Assert.Equal(calls, p.Routes); Assert.Equal(0, p.Matrices);
    }

    [Log36PostgreSqlTheory]
    [InlineData("chat")]
    [InlineData("stale")]
    [InlineData("source")]
    public async Task OptimizeToolDoesNotReplaceAnInvalidExplicitReference(string change)
    {
        var start = DateTimeOffset.Parse("2030-01-07T08:00:00+07:00");
        await using var db = fixture.Db(); var provider = new PlanningProvider(); using var model = new GeminiReviewProbe();
        var services = fixture.Services(db, model, new AiPostgreSqlFixture.Actor(fixture.AdminId), provider,
            testClock: new FixedClock(start.AddDays(-1)), matrix: provider, area: new FixtureArea(), depot: TestDepot());
        var service = services.Assistant; var payload = ThreeStops(await fixture.CustomerAsync(), start);
        var c = await service.StartAsync(new(), default); c = await service.EditAsync(c.Id, new(0, payload), default);
        c = await AskAsync(service, model, c, "Tính phương án.", new());
        var reference = c.Cards!.Last(k => k.Kind == "TransportPlan").Data.Plan!;
        var args = new JsonObject { ["action"] = "Optimize", ["source"] = "Proposal", ["scenarioId"] = reference.Id };
        if (change == "chat") { c = await service.StartAsync(new(), default); c = await service.EditAsync(c.Id, new(0, payload), default); }
        if (change == "stale")
        {
            var changed = JsonNode.Parse(AiJson.Write(payload))!; changed["cargoLots"]![0]!["weightKg"] = 301;
            c = await service.EditAsync(c.Id, new(c.Proposal!.Version, AiJson.Read<CreateTransportRequestDraftRequest>(changed.ToJsonString())), default);
        }
        if (change == "source")
        {
            var request = await services.Writer.CreateDraftAsync(payload, default);
            args["source"] = "Request"; args["requestCode"] = request.Request.RequestCode;
        }
        var before = AiJson.Write(c.Proposal); var count = c.Cards!.Count; var routes = provider.Routes; var matrices = provider.Matrices;
        var first = model.LogicalCalls + 1;
        model.Script = (round, _, _) => GeminiReviewProbe.Reply(round == first ? GeminiReviewProbe.Function("analyze_transport", args) :
            GeminiReviewProbe.Say("Phương án tham chiếu không còn phù hợp; bạn chọn lại nguồn cần phân tích nhé."));
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Tối ưu phương án đã chỉ định", default), default);
        Assert.Equal("ScenarioReferenceUnavailable", LastToolResponse(model)["error"]!.GetValue<string>());
        Assert.Equal(routes, provider.Routes); Assert.Equal(matrices, provider.Matrices); Assert.Equal(count, c.Cards!.Count);
        Assert.Equal(before, AiJson.Write(c.Proposal)); Assert.DoesNotContain("Đã tối ưu", c.Turns[^1].Answer);
    }

    [Log36PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedOptimizationClaimIsRepairedFromBackendEvidenceWithoutRunningItTwice(bool malformedLegs)
    {
        var start = DateTimeOffset.Parse("2030-01-07T08:00:00+07:00");
        await using var db = fixture.Db(); var provider = new PlanningProvider(); using var model = new GeminiReviewProbe();
        var service = fixture.Service(db, model, routes: provider, matrix: provider, area: new FixtureArea(), depot: TestDepot(),
            testClock: new FixedClock(start.AddDays(-1)));
        var c = await service.StartAsync(new(), default);
        c = await service.EditAsync(c.Id, new(0, ThreeStops(await fixture.CustomerAsync(), start)), default);
        c = await AskAsync(service, model, c, "Tính phương án.", new());
        var reference = c.Cards!.Last(k => k.Kind == "TransportPlan").Data.Plan!; var before = AiJson.Write(c.Proposal!.Payload);
        provider.MatrixTimeout = !malformedLegs; provider.BadRoute = malformedLegs;
        var first = model.LogicalCalls + 1;
        model.Script = (round, _, _) => GeminiReviewProbe.Reply(round == first ? GeminiReviewProbe.Function("analyze_transport", new()
            { ["action"] = "Optimize", ["source"] = "Proposal", ["scenarioId"] = reference.Id }) :
            GeminiReviewProbe.Say(round == first + 1 ? "Đã tối ưu phương án thành công." : "Chưa hoàn tất tối ưu do lỗi provider. Tuyến trước vẫn được giữ để tham khảo."));
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Tối ưu tuyến này"), default);
        Assert.Contains("Chưa hoàn tất tối ưu", c.Turns[^1].Answer); Assert.DoesNotContain("Đã tối ưu", c.Turns[^1].Answer);
        Assert.Equal(3, c.Turns[^1].Details!.ModelCalls); Assert.Equal(1, c.Turns[^1].Details!.ToolCalls); Assert.True(c.Turns[^1].Details!.AnalysisRecoveryUsed);
        var result = c.Cards!.Last(k => k.Kind == "TransportPlan").Data.Plan!;
        Assert.Equal("Incomplete", result.Assessment!.OptimizationOutcome); Assert.Equal(reference.Plan.Legs, result.Plan.Legs);
        Assert.Equal(before, AiJson.Write(c.Proposal!.Payload)); Assert.Null(c.Proposal.RequestId);
    }

    [Log36PostgreSqlFact]
    public async Task IncompleteReferenceCannotSilentlyFallBackToOriginalTimeOrOrder()
    {
        var start = DateTimeOffset.Parse("2030-01-07T08:00:00+07:00");
        await using var db = fixture.Db(); var p = new PlanningProvider();
        var planner = new TripPlanningService(db, p, new FixedClock(start.AddDays(-1)), Options.Create(TestDepot()));
        var routes = new RouteSuggestionService(p, p, new FixtureArea(), new(), new(), new CompanyDepotSource(TestDepot()));
        var payload = ThreeStops(1, start);
        var original = await planner.PreviewAiProposalAsync(payload, AiPostgreSqlFixture.Locations(), "incomplete-reference", 1, new(), [], new FixtureArea(), routes, default);
        var reference = original with { Overrides = new(StartAt: start.AddHours(1)), Plan = original.Plan with
            { Outcome = "InsufficientData", StartAt = null, Stops = [], Legs = [], CompletionAt = null, OccupiedUntil = null } };
        var calls = p.Routes;
        var result = await planner.PreviewAiProposalAsync(payload, AiPostgreSqlFixture.Locations(), "incomplete-reference", 1,
            new(SuggestOrder: true, ScenarioId: reference.Id), [], new FixtureArea(), routes, default, reference);
        Assert.Equal("Incomplete", result.Assessment!.OptimizationOutcome); Assert.Null(result.Assessment.Route);
        Assert.Null(result.Plan.StartAt); Assert.Equal(reference.Overrides.StartAt, result.Overrides.StartAt);
        Assert.Equal(calls, p.Routes); Assert.Equal(0, p.Matrices);
    }
}
