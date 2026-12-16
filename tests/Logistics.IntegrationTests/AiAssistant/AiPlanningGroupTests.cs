using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Application.Trips;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.AiAssistant;
using Logistics.Infrastructure.Trips;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using System.Text.Json.Nodes;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed partial class AiPlanningGroupTests(AiPostgreSqlFixture fixture) : IClassFixture<AiPostgreSqlFixture>
{
    [Log36PostgreSqlFact]
    public async Task DriverSpecificCandidateSupportsVietnamOffsetThroughPostgreSql()
    {
        var start = new DateTimeOffset(2030, 1, 7, 8, 0, 0, TimeSpan.FromHours(7));
        await using var db = fixture.Db(); var provider = new PlanningProvider();
        var code = await AddDriverAsync(); var payload = ThreeStops(await fixture.CustomerAsync(), start);
        var planner = new Logistics.Infrastructure.Trips.TripPlanningService(db, provider, new FixedClock(start.AddDays(-1)),
            Microsoft.Extensions.Options.Options.Create(TestDepot()));
        var routes = new RouteSuggestionService(provider, provider, new FixtureArea(), new(), new(), new CompanyDepotSource(TestDepot()));
        var result = await planner.PreviewAiProposalAsync(payload, AiPostgreSqlFixture.Locations(), "fixture-vietnam-offset", 1,
            new(SuggestOrder: true, CheckDrivers: true), [], new FixtureArea(), routes, default);
        var candidate = Assert.Single(result.Assessment!.Drivers, driver => driver.Code == code);
        Assert.Equal("Eligible", candidate.Outcome); Assert.Null(candidate.CandidatePlan);
        Assert.Equal(start, result.Plan.StartAt);
        Assert.Equal(new long[] { 1, 3, 2 }, result.Plan.Stops.Select(s => s.StopId));
    }
    [Log36PostgreSqlFact]
    public async Task LeadingQuestionCannotMakeFakeModelClaimAnUnverifiedDepotLegIsIncluded()
    {
        await using var db = fixture.Db();
        using var fake = new GeminiReviewProbe();
        fake.Script = (_, _, _) => GeminiReviewProbe.Reply(GeminiReviewProbe.Say("Đúng, 15 phút đã bao gồm từ Kho."));
        var service = fixture.Service(db, fake);
        var conversation = await service.StartAsync(new(), CancellationToken.None);
        var result = await service.ChatAsync(conversation.Id, new(Guid.NewGuid(), conversation.Version,
            "15 phút này đã gồm từ Kho đúng không?"), CancellationToken.None);
        Assert.Contains("chưa gồm", result.Turns[^1].Answer);
        Assert.DoesNotContain("Đúng, 15 phút", result.Turns[^1].Answer);
        Assert.Equal(1, fake.LogicalCalls);
    }

    [Log36PostgreSqlFact]
    public async Task AreaOnlyAndSuggestedOrderPreserveCargoAndInvalidateTheOldCard()
    {
        await using var db = fixture.Db();
        var customer = await fixture.CustomerAsync();
        var provider = new PlanningProvider();
        using var fake = new GeminiReviewProbe();
        var service = fixture.Service(db, fake, routes: provider, matrix: provider, area: new FixtureArea(), geocoding: provider, depot: TestDepot());
        var c = await service.StartAsync(new(), CancellationToken.None);
        var payload = ThreeStops(customer);
        c = await service.EditAsync(c.Id, new(0, payload), CancellationToken.None);
        var original = c.Proposal!;
        var originalDraft = c.Cards!.Single(card => card.Kind == "DraftConfirmation");

        c = await AskAsync(service, fake, c, "Kiểm vùng phục vụ từng điểm.", new() { ["areaOnly"] = true });
        var area = c.Proposal!.PlanScenarios!.Last().Assessment!;
        Assert.Equal(new bool?[] { true, true, false }, area.Points.Select(point => point.InServiceArea));
        Assert.All(area.Points, point => Assert.Equal("fixture-boundary", point.BoundaryVersion));
        Assert.Equal(0, provider.Routes);
        Assert.Equal(0, provider.Matrices);
        Assert.Null(c.Proposal.Plan);

        c = await AskAsync(service, fake, c, "Xem thứ tự điểm nhanh hơn và thử giao trước 09:00.", new()
        {
            ["suggestOrder"] = true, ["desiredDeliveryAt"] = payload.RequestedPickupAt!.Value.AddHours(1)
        });
        var card = c.Cards!.Last(item => item.Kind == "TransportPlan");
        var result = card.Data.Plan!;
        var route = result.Assessment!.Route!;
        Assert.True(route.Improved);
        Assert.Equal(new long[] { 1, 2, 3 }, route.OriginalOrder);
        Assert.Equal(new long[] { 1, 3, 2 }, route.ProposedOrder);
        Assert.True(route.ProposedSeconds < route.OriginalSeconds);
        Assert.True(route.ProposedMeters > route.OriginalMeters);
        Assert.Equal(1800, result.Plan.BufferSeconds);
        Assert.Equal(route.ProposedSeconds - result.Plan.Origin!.Leg!.DurationSeconds, result.Plan.TravelSeconds);
        Assert.Equal(2, provider.Routes);
        Assert.Equal(1, provider.Matrices);
        var turn = c.Turns[^1].Details!;
        Assert.Equal(2, turn.ModelCalls);
        Assert.Equal(2, turn.HttpAttempts);
        Assert.Equal(0, turn.Retries);
        var tool = Assert.Single(turn.Tools!);
        Assert.Equal(2, tool.RoutingCalls);
        Assert.Equal(1, tool.MatrixCalls);
        Assert.Equal(original.Fingerprint, c.Proposal!.Fingerprint);

        var trialStart = payload.RequestedPickupAt.Value.AddHours(1);
        c = await AskAsync(service, fake, c, "Giữ tuyến này, lấy muộn hơn một giờ.", new()
        {
            ["scenarioId"] = result.Id, ["startAt"] = trialStart
        });
        var later = c.Proposal!.PlanScenarios!.Last();
        Assert.Equal(result.Id, later.Overrides.ScenarioId);
        Assert.Equal(trialStart, later.Plan.StartAt);
        Assert.Equal(result.Plan.DesiredDeliveryAt, later.Plan.DesiredDeliveryAt);
        Assert.Equal(new long[] { 1, 3, 2 }, later.Plan.Stops.Select(stop => stop.StopId));
        Assert.Equal(result.Plan.Legs, later.Plan.Legs);
        Assert.Equal("NotChecked", later.Assessment!.DriverOutcome);
        Assert.Equal(0, later.Assessment.RoutingCalls);
        Assert.Equal(0, later.Assessment.MatrixCalls);
        Assert.Empty(later.Assessment.Drivers);
        Assert.Null(later.Assessment.DriversCheckedAt);

        var trialDesired = trialStart.AddHours(4);
        c = await AskAsync(service, fake, c, "Giữ phương án vừa rồi, thử đổi giờ giao.", new()
        {
            ["scenarioId"] = later.Id, ["desiredDeliveryAt"] = trialDesired
        });
        var changedDelivery = c.Proposal!.PlanScenarios!.Last();
        Assert.Equal(later.Id, changedDelivery.Overrides.ScenarioId);
        Assert.NotEqual(later.Id, changedDelivery.Id);
        Assert.Equal(trialStart, changedDelivery.Plan.StartAt);
        Assert.Equal(trialDesired, changedDelivery.Plan.DesiredDeliveryAt);
        Assert.Equal(payload.RequestedDeliveryAt, changedDelivery.OriginalDesiredDeliveryAt);
        Assert.True(changedDelivery.OriginalDeliveryDifferenceSeconds > 0);
        Assert.True(changedDelivery.Plan.DeliveryDifferenceSeconds < 0);
        Assert.Equal(new long[] { 1, 3, 2 }, changedDelivery.Plan.Stops.Select(stop => stop.StopId));
        Assert.Equal(result.Plan.Legs, changedDelivery.Plan.Legs);
        Assert.Equal(AiJson.Write(result), AiJson.Write(c.Cards!.Single(item => item.Id == card.Id).Data.Plan));
        Assert.Equal(original.Version, c.Proposal.Version);
        Assert.Equal(original.Fingerprint, c.Proposal.Fingerprint);
        Assert.Equal(AiJson.Write(original.Payload), AiJson.Write(c.Proposal.Payload));
        Assert.Equal(2, provider.Routes);
        Assert.Equal(1, provider.Matrices);
        Assert.Equal(0, provider.Geocodes);
        Assert.Equal(8, fake.LogicalCalls);

        var action = new AiCardAction(Guid.NewGuid(), "ApplyPlanOrder");
        c = await service.ActOnCardAsync(c.Id, card.Id, action, CancellationToken.None);
        Assert.Equal(new[] { payload.Stops[0].ClientKey, payload.Stops[2].ClientKey, payload.Stops[1].ClientKey },
            c.Proposal!.Payload.Stops.Select(stop => stop.ClientKey));
        Assert.Equal(AiJson.Write(payload.CargoLots), AiJson.Write(c.Proposal.Payload.CargoLots));
        Assert.All(c.Proposal.Payload.Stops, stop => Assert.NotNull(stop.LocationConfirmationToken));
        Assert.Equal("Invalidated", c.Cards!.Single(item => item.Id == originalDraft.Id).Status);
        Assert.Equal("Invalidated", c.Cards!.Single(item => item.Id == card.Id).Status);
        await Assert.ThrowsAsync<ConflictException>(() => service.ActOnCardAsync(c.Id, card.Id, action, CancellationToken.None));
        Assert.False(await db.TransportRequests.AnyAsync(request => request.CustomerId == customer));
        c = await AskAsync(service, fake, c, "Thử lại phương án cũ.", new() { ["scenarioId"] = later.Id, ["startAt"] = trialStart });
        Assert.Equal("ScenarioReferenceUnavailable", LastToolResponse(fake)["error"]!.GetValue<string>());
        Assert.DoesNotContain(c.Cards!, item => item.Kind == "TransportPlan" && item.Status == "Completed");
        Assert.Equal(2, provider.Routes);
        Assert.Equal(1, provider.Matrices);
    }

    [Log36PostgreSqlFact]
    public async Task DriversAreCheckedAgainstTrialTimeThroughTheSharedEvaluator()
    {
        var start = new DateTimeOffset(2030, 1, 7, 8, 0, 0, TimeSpan.FromHours(7));
        var provider = new PlanningProvider();
        await using var db = fixture.Db();
        var code = await AddDriverAsync();
        var customer = await fixture.CustomerAsync();
        var depot = TestDepot();
        using var fake = new GeminiReviewProbe();
        var service = fixture.Service(db, fake, routes: provider, matrix: provider, area: new FixtureArea(),
            depot: depot, testClock: new FixedClock(start.AddDays(-1)));
        var c = await service.StartAsync(new(), CancellationToken.None);
        var payload = ThreeStops(customer, start);
        c = await service.EditAsync(c.Id, new(0, payload), CancellationToken.None);

        c = await AskAsync(service, fake, c, "Tìm thứ tự nhanh hơn rồi kiểm tài xế theo phương án đó.", new()
        {
            ["suggestOrder"] = true, ["checkDrivers"] = true
        });
        var evaluated = c.Proposal!.PlanScenarios!.Last();
        Assert.True(evaluated.Assessment!.Route!.Improved);
        Assert.Equal(evaluated.Assessment.Route.ProposedSeconds - evaluated.Plan.Origin!.Leg!.DurationSeconds, evaluated.Plan.TravelSeconds);
        Assert.Equal("Eligible", evaluated.Assessment.Drivers.Single(driver => driver.Code == code).Outcome);
        Assert.NotNull(evaluated.Assessment.DriversCheckedAt);
        Assert.Equal(1800, evaluated.Plan.BufferSeconds);
        var morning = evaluated;
        var routes = provider.Routes;
        var initialMatrices = provider.Matrices;
        c = await AskAsync(service, fake, c, "Thử lấy lúc 15 giờ và kiểm ca.", new()
        {
            ["scenarioId"] = morning.Id, ["startAt"] = start.AddHours(7), ["checkDrivers"] = true
        });
        evaluated = c.Proposal!.PlanScenarios!.Last();
        Assert.Equal(start.AddHours(7), evaluated.Plan.StartAt);
        Assert.Equal(new long[] { 1, 3, 2 }, evaluated.Plan.Stops.Select(stop => stop.StopId));
        Assert.Equal(morning.Plan.Legs, evaluated.Plan.Legs);
        Assert.Equal(initialMatrices, provider.Matrices);
        Assert.True(evaluated.OriginalDeliveryDifferenceSeconds > 0);
        Assert.DoesNotContain(evaluated.Assessment!.Drivers, item => item.Code == code);
        Assert.True(evaluated.Assessment.OutsideShiftCount > 0);
        var trial = evaluated;
        var matrices = provider.Matrices;
        c = await AskAsync(service, fake, c, "Kiểm lại tài xế cho đúng phương án thử này.", new()
        {
            ["scenarioId"] = trial.Id, ["checkDrivers"] = true
        });
        var rechecked = c.Proposal!.PlanScenarios!.Last();
        Assert.Equal(AiJson.Write(trial.Plan), AiJson.Write(rechecked.Plan));
        Assert.DoesNotContain(rechecked.Assessment!.Drivers, item => item.Code == code);
        Assert.Equal(matrices, provider.Matrices);
        Assert.InRange(rechecked.Assessment.RoutingCalls, 0, provider.Routes - routes);

        c = await AskAsync(service, fake, c, "Chỉ thử giờ trên tuyến đã kiểm.", new()
        {
            ["scenarioId"] = morning.Id, ["startAt"] = start.AddHours(1)
        });
        var uncheckedTrial = c.Proposal!.PlanScenarios!.Last();
        Assert.Equal("NotChecked", uncheckedTrial.Assessment!.DriverOutcome);
        Assert.Empty(uncheckedTrial.Assessment.Drivers);
        Assert.Null(uncheckedTrial.Assessment.DriversCheckedAt);
        Assert.Equal(0, uncheckedTrial.Assessment.DriverCount);
        Assert.Equal(matrices, provider.Matrices);

        Assert.False(await db.TransportRequests.AnyAsync(request => request.CustomerId == customer));
        Assert.False(await db.TripAssignments.AnyAsync(assignment => assignment.Driver.DriverCode == code));

        c = await AskAsync(service, fake, c, "Đối chiếu cùng giờ trên thứ tự gốc của đề xuất.", new()
        {
            ["startAt"] = trial.Plan.StartAt, ["checkDrivers"] = true
        });
        var originalOrder = c.Proposal!.PlanScenarios!.Last();
        Assert.Equal(new long[] { 1, 2, 3 }, originalOrder.Plan.Stops.Select(stop => stop.StopId));
        Assert.DoesNotContain(originalOrder.Assessment!.Drivers, item => item.Code == code);
        var proposed = c.Proposal!;
        var confirmationCard = c.Cards!.Single(card => card.Kind == "DraftConfirmation" && card.Status == "Pending");
        var command = new AiConfirmDraft(Guid.NewGuid(), proposed.Id, proposed.Version, proposed.Fingerprint, confirmationCard.Id);
        var receipt = await service.ConfirmAsync(c.Id, command, CancellationToken.None);
        Assert.Equal(receipt, await service.ConfirmAsync(c.Id, command, CancellationToken.None));
        Assert.Equal(receipt.RequestId, (await db.TransportRequests.AsNoTracking()
            .SingleAsync(request => request.CustomerId == customer)).Id);
        ITripPlanningService ordinary = new Logistics.Infrastructure.Trips.TripPlanningService(db, provider,
            new FixedClock(start.AddDays(-1)), Microsoft.Extensions.Options.Options.Create(depot));
        Assert.DoesNotContain(await ordinary.RequestCandidatesAsync(receipt.RequestId, trial.Plan.StartAt, CancellationToken.None),
            item => item.DriverCode == code);
        Assert.Equal(morning.Assessment!.Drivers.Single(item => item.Code == code).Outcome,
            (await ordinary.RequestCandidatesAsync(receipt.RequestId, start, CancellationToken.None)).Single(item => item.DriverCode == code).Outcome);
        Assert.False(await db.Trips.AnyAsync(trip => trip.RequestId == receipt.RequestId));
        Assert.False(await db.TripAssignments.AnyAsync(assignment => assignment.Driver.DriverCode == code));
    }

    [Log36PostgreSqlFact]
    public async Task MissingConfirmationAndSolverTimeoutKeepDistinctOutcomes()
    {
        await using var db = fixture.Db();
        var customer = await fixture.CustomerAsync();
        var provider = new PlanningProvider { MatrixTimeout = true };
        using var fake = new GeminiReviewProbe();
        var service = fixture.Service(db, fake, routes: provider, matrix: provider, area: new FixtureArea(), depot: TestDepot());
        var c = await service.StartAsync(new(), CancellationToken.None);
        var confirmed = ThreeStops(customer);
        var clone = JsonNode.Parse(AiJson.Write(confirmed))!;
        clone["stops"]![0]!["locationConfirmationToken"] = null;
        c = await service.EditAsync(c.Id, new(0, AiJson.Read<CreateTransportRequestDraftRequest>(clone.ToJsonString())), CancellationToken.None);
        c = await AskAsync(service, fake, c, "So tuyến và tài xế.", new() { ["suggestOrder"] = true, ["checkDrivers"] = true });
        var unconfirmed = c.Proposal!.PlanScenarios!.Last();
        Assert.False(unconfirmed.Assessment!.Points[0].LocationConfirmed);
        Assert.Null(unconfirmed.Assessment.Points[0].InServiceArea);
        Assert.Equal("InsufficientData", unconfirmed.Assessment.DriverOutcome);
        Assert.Equal(0, provider.Routes);
        Assert.Equal(0, provider.Matrices);
        c = await AskAsync(service, fake, c, "Đổi giờ bằng phương án chưa đủ dữ kiện.", new()
        {
            ["scenarioId"] = unconfirmed.Id, ["startAt"] = confirmed.RequestedPickupAt!.Value.AddHours(1)
        });
        Assert.Equal("ScenarioReferenceUnavailable", LastToolResponse(fake)["error"]!.GetValue<string>());
        Assert.Single(c.Proposal!.PlanScenarios!);

        c = await service.EditAsync(c.Id, new(c.Proposal.Version, confirmed), CancellationToken.None);
        c = await AskAsync(service, fake, c, "So tuyến.", new() { ["suggestOrder"] = true });
        var timedOut = c.Proposal!.PlanScenarios!.Last();
        Assert.Null(timedOut.Assessment!.Route);
        Assert.Contains("Chưa đủ căn cứ so sánh tuyến", timedOut.Assessment.RouteNote);
        Assert.Equal("Calculated", timedOut.Plan.Outcome);
        Assert.Equal(1, provider.Matrices);
        Assert.False(await db.TransportRequests.AnyAsync(request => request.CustomerId == customer));
    }

    [Log36PostgreSqlTheory]
    [InlineData(13, 13, 0)]
    [InlineData(13, 0, 13)]
    [InlineData(30, 13, 30)]
    [InlineData(13, 0, 0)]
    public async Task AreaSummaryKeepsEveryExceptionInToolContextAndReload(int count, int outsideIndex, int unconfirmedIndex)
    {
        await using var db = fixture.Db();
        var customer = await fixture.CustomerAsync();
        var provider = new PlanningProvider();
        using var fake = new GeminiReviewProbe();
        var service = fixture.Service(db, fake, routes: provider, matrix: provider, area: new FixtureArea(), geocoding: provider);
        var c = await service.StartAsync(new(), CancellationToken.None);
        var payload = ThreeStops(customer);
        var input = JsonNode.Parse(AiJson.Write(payload))!.AsObject();
        var locations = AiPostgreSqlFixture.Locations();
        input["stops"] = new JsonArray(Enumerable.Range(1, count).Select(index =>
        {
            var stop = JsonNode.Parse(AiJson.Write(payload.Stops[index == 1 ? 0 : 1]))!.AsObject();
            var key = index <= 2 ? payload.Stops[index - 1].ClientKey : index == 3 ? payload.Stops[2].ClientKey : Guid.NewGuid();
            var latitude = index == outsideIndex ? 10.75m : 10.74m;
            var address = index == 1 && count == 30 ? $"Điểm fixture {index} {new string('ệ', 130)}" : $"Điểm fixture {index}";
            stop["sequenceNumber"] = index;
            stop["clientKey"] = key;
            stop["address"] = address;
            stop["latitude"] = latitude;
            stop["locationConfirmationToken"] = index == unconfirmedIndex ? null :
                locations.Confirm(new() { ClientKey = key, Address = address, Latitude = latitude, Longitude = 106.70m }).Token;
            return (JsonNode)stop;
        }).ToArray());
        c = await service.EditAsync(c.Id, new(0, AiJson.Read<CreateTransportRequestDraftRequest>(input.ToJsonString())), CancellationToken.None);
        c = await AskAsync(service, fake, c, "Kiểm vùng tất cả điểm.", new() { ["areaOnly"] = true });

        var modelResult = AiJson.Read<AiTimePlan>(LastToolResponse(fake).ToJsonString());
        var summary = modelResult.Assessment!.AreaSummary!;
        Assert.Equal(12, modelResult.Assessment.Points.Count);
        Assert.Equal(count, summary.Total);
        Assert.Equal(12, summary.PointsReturned);
        Assert.Equal(count - 12, summary.PointsOmitted);
        Assert.Contains("Thẻ phương án", summary.DetailGuidance);
        Assert.Equal(outsideIndex == 0 ? 0 : 1, summary.Outside);
        Assert.Equal(unconfirmedIndex == 0 ? 0 : 1, summary.Unknown);
        Assert.Equal(count - summary.Outside - summary.Unknown, summary.Inside);
        Assert.Equal(outsideIndex == 0 && unconfirmedIndex == 0, summary.AllInside);
        Assert.Equal(new[] { outsideIndex, unconfirmedIndex }.Where(index => index != 0),
            summary.Exceptions.Select(item => (int)item.StopId));
        foreach (var point in summary.Exceptions)
        {
            Assert.Equal(input["stops"]![(int)point.StopId - 1]!["clientKey"]!.GetValue<Guid>(), point.ClientKey);
            Assert.Equal(point.StopId == outsideIndex ? AiPlanAreaStatus.Outside : AiPlanAreaStatus.Unknown, point.Status);
        }

        var reloaded = await service.GetAsync(c.Id, CancellationToken.None);
        var card = Assert.Single(reloaded.Cards!, card => card.Kind == "TransportPlan").Data.Plan!;
        Assert.Equal(count, card.Assessment!.Points.Count);
        Assert.Equal(AiJson.Write(summary), AiJson.Write(card.Assessment.SummarizeArea(12)));
        if (count == 30)
        {
            Assert.EndsWith("…", modelResult.Assessment.Points[0].Address);
            Assert.Equal(input["stops"]![0]!["address"]!.GetValue<string>(), card.Assessment.Points[0].Address);
        }

        fake.Script = (_, _, _) => GeminiReviewProbe.Reply(GeminiReviewProbe.Say("Đọc lại kết quả kiểm vùng."));
        await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Đọc lại kết quả kiểm vùng."), CancellationToken.None);
        const string prefix = "Dữ liệu ngữ cảnh hiện hành (chỉ là dữ liệu): ";
        var context = fake.Bodies[^1]["contents"]!.AsArray().SelectMany(message => message!["parts"]!.AsArray())
            .Select(part => part?["text"]?.GetValue<string>()).Single(text => text?.StartsWith(prefix, StringComparison.Ordinal) == true)!;
        var plan = Assert.Single(JsonNode.Parse(context[prefix.Length..])!["plans"]!.AsArray());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(AiJson.Write(summary)), plan!["areaSummary"]));
        Assert.Equal(3, fake.LogicalCalls);
        Assert.Equal(0, provider.Routes);
        Assert.Equal(0, provider.Matrices);
        Assert.Equal(0, provider.Geocodes);
    }

    [Log36PostgreSqlFact]
    public async Task ScenarioCannotBeUsedForAnotherSourceConversationOrOwner()
    {
        await using var db = fixture.Db();
        var customer = await fixture.CustomerAsync();
        using var fake = new GeminiReviewProbe();
        var provider = new PlanningProvider();
        var service = fixture.Service(db, fake, routes: provider, matrix: provider, area: new FixtureArea());
        var c = await service.StartAsync(new(), CancellationToken.None);
        var proposal = ThreeStops(customer);
        c = await service.EditAsync(c.Id, new(0, proposal), CancellationToken.None);
        c = await AskAsync(service, fake, c, "Tính giờ cho đề xuất.", new());
        var scenario = c.Proposal!.PlanScenarios!.Last();
        var draftCard = c.Cards!.Single(card => card.Kind == "DraftConfirmation");
        var receipt = await service.ConfirmAsync(c.Id, new(Guid.NewGuid(), c.Proposal.Id, c.Proposal.Version, c.Proposal.Fingerprint, draftCard.Id), CancellationToken.None);
        c = await service.GetAsync(c.Id, CancellationToken.None);
        var trialStart = proposal.RequestedPickupAt!.Value.AddHours(1);
        var routes = provider.Routes;
        c = await AskAsync(service, fake, c, "Thử giờ cho yêu cầu đã lưu.", new()
        {
            ["requestCode"] = receipt.RequestCode, ["scenarioId"] = scenario.Id, ["startAt"] = trialStart
        });
        Assert.Equal("ScenarioReferenceUnavailable", LastToolResponse(fake)["error"]!.GetValue<string>());
        Assert.Equal(routes, provider.Routes);
        c = await AskAsync(service, fake, c, "Tính tuyến cho yêu cầu đã lưu.", new() { ["requestCode"] = receipt.RequestCode });
        var saved = c.PlanScenarios!.Last(plan => plan.SourceType == "Request");
        var requestBefore = await db.TransportRequests.AsNoTracking().SingleAsync(request => request.Id == receipt.RequestId);
        routes = provider.Routes;
        c = await AskAsync(service, fake, c, "Thử giờ trên tuyến vừa rồi.", new() { ["scenarioId"] = saved.Id, ["startAt"] = trialStart });
        var trial = c.PlanScenarios!.Last(plan => plan.SourceType == "Request");
        Assert.Equal(saved.Id, trial.Overrides.ScenarioId);
        Assert.Equal(receipt.RequestId, trial.SourceRequestId);
        Assert.Equal(trialStart, trial.Plan.StartAt);
        Assert.Equal(saved.Plan.Legs, trial.Plan.Legs);
        var requestAfter = await db.TransportRequests.AsNoTracking().SingleAsync(request => request.Id == receipt.RequestId);
        Assert.Equal(requestBefore.RowVersion, requestAfter.RowVersion);
        Assert.Equal(requestBefore.RequestedPickupAt, requestAfter.RequestedPickupAt);
        Assert.False(await db.Trips.AnyAsync(trip => trip.RequestId == receipt.RequestId));

        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE transport_requests SET requested_delivery_at={trialStart.AddHours(4).ToUniversalTime()} WHERE request_id={receipt.RequestId}");
        c = await AskAsync(service, fake, c, "Dùng lại thẻ trước khi đổi hồ sơ.", new() { ["scenarioId"] = trial.Id, ["startAt"] = trialStart });
        Assert.Equal("ScenarioReferenceUnavailable", LastToolResponse(fake)["error"]!.GetValue<string>());
        var otherChat = await service.StartAsync(new(), CancellationToken.None);
        otherChat = await service.EditAsync(otherChat.Id, new(0, proposal), CancellationToken.None);
        foreach (var invalid in new[] { scenario.Id, Guid.NewGuid() })
        {
            otherChat = await AskAsync(service, fake, otherChat, "Thử giờ theo thẻ này.", new() { ["scenarioId"] = invalid, ["startAt"] = trialStart });
            Assert.Equal("ScenarioReferenceUnavailable", LastToolResponse(fake)["error"]!.GetValue<string>());
            Assert.DoesNotContain(otherChat.Cards!, item => item.Kind == "TransportPlan");
        }
        var unauthorized = fixture.Service(db, fake, new AiPostgreSqlFixture.Actor(null));
        await Assert.ThrowsAsync<ForbiddenException>(() => unauthorized.ChatAsync(c.Id,
            new(Guid.NewGuid(), c.Version, "Thử giờ trên thẻ này."), CancellationToken.None));
        Assert.Equal(routes, provider.Routes);
        Assert.Equal(0, provider.Matrices);
    }

    private async Task<string> AddDriverAsync()
    {
        await using var connection = new NpgsqlConnection(AiPostgreSqlFixture.Connection);
        await connection.OpenAsync();
        var code = "AI-D-" + Guid.NewGuid().ToString("N")[..9];
        await using var command = new NpgsqlCommand("""
            WITH account AS (
               INSERT INTO accounts(username,password_hash,role,status,must_change_password)
               VALUES(@code,repeat('x',60),'DRIVER','ACTIVE',false) RETURNING account_id
            ), vehicle AS (
               INSERT INTO vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3,is_active)
               VALUES(@code,'Xe fixture ' || @code,2000,20,true) RETURNING vehicle_type_id
            ), driver AS (
               INSERT INTO drivers(account_id,vehicle_type_id,driver_code,full_name,phone,license_number,license_expires_at)
               SELECT account_id,vehicle_type_id,@code,'Tài xế fixture',@phone,@code,'2031-01-01'
               FROM account,vehicle RETURNING driver_id
            ), inserted_schedule AS (
               INSERT INTO work_schedules(schedule_code,period_start,period_end,status,published_at)
               VALUES(@code,'2030-01-07','2030-01-13','PUBLISHED',CURRENT_TIMESTAMP)
               ON CONFLICT DO NOTHING RETURNING work_schedule_id
            ), schedule AS (
               SELECT work_schedule_id FROM inserted_schedule
               UNION ALL
               SELECT work_schedule_id FROM work_schedules WHERE period_start='2030-01-07' AND period_end='2030-01-13'
                 AND NOT EXISTS(SELECT 1 FROM inserted_schedule)
            )
            INSERT INTO work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at)
            SELECT work_schedule_id,driver_id,'SHIFT','MORNING','2030-01-07T06:00:00+07:00','2030-01-07T14:00:00+07:00'
            FROM driver,schedule;
            """, connection);
        command.Parameters.AddWithValue("code", code);
        command.Parameters.AddWithValue("phone", "09" + Random.Shared.Next(0, 100000000).ToString("D8"));
        await command.ExecuteNonQueryAsync();
        return code;
    }

    private static CreateTransportRequestDraftRequest ThreeStops(long customer, DateTimeOffset? planned = null)
    {
        var start = planned ?? DateTimeOffset.UtcNow.AddDays(10);
        var locations = AiPostgreSqlFixture.Locations();
        RequestStopInput Stop(string type, int sequence, string address, decimal latitude)
        {
            var key = Guid.NewGuid();
            var receipt = locations.Confirm(new() { ClientKey = key, Address = address, Latitude = latitude, Longitude = 106.70m });
            return new() { ClientKey = key, StopType = type, SequenceNumber = sequence, Address = address, Latitude = latitude,
                Longitude = 106.70m, ContactName = "Liên hệ fixture", ContactPhone = "0900000124", LocationConfirmationToken = receipt.Token };
        }
        var pickup = Stop("PICKUP", 1, "Kho lấy fixture", 10.73m);
        var first = Stop("DELIVERY", 2, "Điểm giao A fixture", 10.74m);
        var second = Stop("DELIVERY", 3, "Điểm giao B fixture", 10.75m);
        CargoLotInput Lot(RequestStopInput delivery) => new() { ClientKey = Guid.NewGuid(), CargoName = "Gạo fixture", Unit = "bao", Quantity = 10,
            WeightKg = 300, VolumeM3 = 1, PickupStopKey = pickup.ClientKey, DeliveryStopKey = delivery.ClientKey };
        return new() { CustomerId = customer, RequestedPickupAt = start, RequestedDeliveryAt = start.AddHours(2),
            Stops = [pickup, first, second], CargoLots = [Lot(first), Lot(second)] };
    }

    private static async Task<AiConversationResponse> AskAsync(AiAssistantService service, GeminiReviewProbe fake,
        AiConversationResponse c, string text, JsonObject args)
    {
        var first = fake.LogicalCalls + 1;
        fake.Script = (round, _, _) => GeminiReviewProbe.Reply(round == first
            ? GeminiReviewProbe.Function("preview_transport_plan", args)
            : GeminiReviewProbe.Say("Đã phân tích theo kết quả backend."));
        return await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, text), CancellationToken.None);
    }

    private static JsonNode LastToolResponse(GeminiReviewProbe fake) => fake.Bodies[^1]["contents"]!.AsArray()
        .SelectMany(content => content!["parts"]!.AsArray())
        .Last(part => part?["functionResponse"] is not null)!["functionResponse"]!["response"]!;

    private static CompanyHandoverOptions TestDepot() => new() { Latitude = 10.72m, Longitude = 106.70m,
        VerificationSource = "synthetic fixture only" };

    private sealed class PlanningProvider : IRoutingService, IRouteCostMatrixService, IGeocodingService
    {
        public bool MatrixTimeout { get; set; }
        public bool NoImprovement { get; set; }
        public bool BadRoute { get; set; }
        public int Routes { get; private set; }
        public int Matrices { get; private set; }
        public int Geocodes { get; private set; }

        public Task<IReadOnlyList<GeocodingResult>> GeocodeAsync(string address, CancellationToken ct)
        {
            Geocodes++;
            return Task.FromResult<IReadOnlyList<GeocodingResult>>([]);
        }

        public Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> points, CancellationToken ct)
        {
            Routes++;
            var legs = points.Zip(points.Skip(1), Cost).ToArray();
            return Task.FromResult(new RouteCalculationResult(legs.Sum(leg => leg.DistanceMeters), legs.Sum(leg => leg.DurationSeconds), points)
                { Legs = BadRoute ? [] : legs });
        }

        public Task<RouteCostMatrix> GetAsync(IReadOnlyList<GeoCoordinate> points, CancellationToken ct)
        {
            Matrices++;
            if (MatrixTimeout) throw new GeoProviderException(GeoFailure.Timeout);
            return Task.FromResult(new RouteCostMatrix(points.Select(a => points.Select(b => (double?)Cost(a, b).DurationSeconds).ToArray()).ToArray(),
                points.Select(a => points.Select(b => (double?)Cost(a, b).DistanceMeters).ToArray()).ToArray()));
        }
        private RouteLegResult Cost(GeoCoordinate a, GeoCoordinate b) => NoImprovement ? a == b ? new(0, 0) : new(1000, 60) : Edge(a, b);
        private static RouteLegResult Edge(GeoCoordinate a, GeoCoordinate b) => a == b ? new(0, 0) :
            (a.Latitude == 10.73 && b.Latitude == 10.75 || a.Latitude == 10.75 && b.Latitude == 10.74) ? new(1200, 25) : new(1000, 60);
    }

    private sealed class FixtureArea : IServiceAreaValidator
    {
        public ServiceAreaResult Validate(GeoCoordinate coordinate) => new(coordinate, coordinate.Latitude < 10.75, null, "fixture-boundary");
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();
    }
}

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
