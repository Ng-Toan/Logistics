using System.Text.Json;
using System.Text.Json.Nodes;
using Logistics.Application.AiAssistant;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.AiAssistant;
using Microsoft.EntityFrameworkCore;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed partial class AiWorkflowTests
{
    private static DateTimeOffset FutureStart => DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddDays(20).ToUnixTimeSeconds()).ToOffset(TimeSpan.FromHours(7));
    private static CreateTransportRequestDraftRequest WithTimes(CreateTransportRequestDraftRequest payload, DateTimeOffset? start, DateTimeOffset? desired)
    {
        var node = JsonNode.Parse(AiJson.Write(payload))!;
        node["requestedPickupAt"] = start; node["requestedDeliveryAt"] = desired;
        return AiJson.Read<CreateTransportRequestDraftRequest>(node.ToJsonString());
    }
    private static McpProtocolTests.ScriptModel PreviewModel(IReadOnlyList<JsonObject> arguments, List<AiTimePlan> results, List<string>? errors = null) =>
        new((round, contents) =>
        {
            if (round > 1)
            {
                var response = contents[^1]!["parts"]![0]!["functionResponse"]!["response"]!;
                if (response["error"] is { } error) errors?.Add(error.GetValue<string>());
                else results.Add(AiJson.Read<AiTimePlan>(response.ToJsonString()));
            }
            return round <= arguments.Count
                ? new JsonObject { ["role"] = "model", ["parts"] = new JsonArray(new JsonObject { ["functionCall"] =
                    new JsonObject { ["name"] = "preview_transport_plan", ["args"] = arguments[round - 1].DeepClone() } }) }
                : new JsonObject { ["role"] = "model", ["parts"] = new JsonArray(new JsonObject { ["text"] = "Phương án thử dựa trên backend; chưa sửa hồ sơ, chưa đặt lịch, chưa được khách đồng ý." }) };
        });

    // Official regression for AlternativePlanProbe: validate actual calculator output and all business rows.
    [Log36PostgreSqlFact]
    public async Task ExistingRequestShouldAllowReadOnlyAlternativeStartAndCompareDistinctScenarios()
    {
        var start = FutureStart;
        var results = new List<AiTimePlan>(); var errors = new List<string>();
        var model = PreviewModel([new(), new() { ["startAt"] = start.AddHours(-1) }, new() { ["startAt"] = start.AddHours(1) },
            new() { ["desiredDeliveryAt"] = start.AddHours(2) }], results, errors);
        await using var db = fixture.Db();
        var routes = new AiPostgreSqlFixture.Routes();
        var service = fixture.Service(db, model, routes: routes);
        var prepared = await service.StartAsync(new(), None);
        var payload = WithTimes(AiPostgreSqlFixture.Payload(await fixture.CustomerAsync()), start, start.AddHours(1));
        prepared = await service.EditAsync(prepared.Id, new(0, payload), None);
        var created = await service.ConfirmAsync(prepared.Id, Confirm(prepared.Proposal!), None);
        var original = await db.TransportRequests.AsNoTracking().SingleAsync(r => r.Id == created.RequestId);
        var originalStops = AiJson.Write(await db.RequestStops.AsNoTracking().Where(s => s.RequestId == original.Id).OrderBy(s => s.Id).ToArrayAsync());
        var originalLots = AiJson.Write(await db.CargoLots.AsNoTracking().Where(l => l.RequestId == original.Id).OrderBy(l => l.Id).ToArrayAsync());
        var auditCount = await db.AuditLogs.CountAsync(a => a.EntityId == original.Id && a.EntityType == "TRANSPORT_REQUEST");
        var conversation = await service.StartAsync(new(original.Id, original.RowVersion), None);
        var response = await service.ChatAsync(conversation.Id, new(Guid.NewGuid(), conversation.Version,
            "Thử lấy muộn hơn một giờ xem có kịp giờ giao không, chưa sửa hồ sơ; so sánh mốc gốc và phương án lấy sớm/giao giờ khác."), None);
        Assert.Empty(errors); Assert.Equal(4, results.Count);
        Assert.Equal("Original", results[0].Kind); Assert.False(results[0].Overrides.HasOverrides);
        Assert.Equal(start, results[0].Plan.StartAt); Assert.Equal(start.AddSeconds(3660), results[0].Plan.CompletionAt);
        Logistics.Application.Trips.ITripPlanningService regular = new Logistics.Infrastructure.Trips.TripPlanningService(db, routes, TimeProvider.System);
        var ordinary = await regular.PreviewRequestAsync(original.Id, start.ToUniversalTime(), None);
        Assert.Equal(AiJson.Write(ordinary with { Basis = results[0].Plan.Basis }), AiJson.Write(results[0].Plan));
        Assert.Equal(start.AddHours(-1), results[1].Plan.StartAt); Assert.Equal(-3600, results[1].CompletionDifferenceSeconds);
        Assert.Equal(start.AddHours(1), results[2].Plan.StartAt); Assert.Equal(3600, results[2].CompletionDifferenceSeconds);
        Assert.Equal(3660, results[2].Plan.DeliveryDifferenceSeconds);
        Assert.Equal(start.AddHours(1), results[3].OriginalDesiredDeliveryAt);
        Assert.Equal(start.AddHours(2), results[3].Plan.DesiredDeliveryAt);
        Assert.Equal(-3540, results[3].Plan.DeliveryDifferenceSeconds); Assert.Equal(60, results[3].OriginalDeliveryDifferenceSeconds);
        Assert.All(results, r => { Assert.Equal(original.RowVersion, r.SourceVersion); Assert.Equal(1800, r.Plan.BufferSeconds); Assert.Equal(3600, r.Plan.HandlingSeconds); });
        Assert.Equal(4, results.Select(r => r.Id).Distinct().Count()); Assert.Equal(4, results.Select(r => r.Plan.Basis).Distinct().Count());
        Assert.Single(results.Select(r => r.SourceFingerprint).Distinct());
        Assert.Equal(results.Select(r => r.Id), response.PlanScenarios!.Select(r => r.Id));
        Assert.Equal(AiJson.Write(results[3].Plan), AiJson.Write(response.Plan)); Assert.Null(response.Proposal);
        var after = await db.TransportRequests.AsNoTracking().SingleAsync(r => r.Id == original.Id);
        Assert.Equal(original.RowVersion, after.RowVersion); Assert.Equal(original.RequestedPickupAt, after.RequestedPickupAt); Assert.Equal(original.RequestedDeliveryAt, after.RequestedDeliveryAt);
        Assert.Equal(originalStops, AiJson.Write(await db.RequestStops.AsNoTracking().Where(s => s.RequestId == original.Id).OrderBy(s => s.Id).ToArrayAsync()));
        Assert.Equal(originalLots, AiJson.Write(await db.CargoLots.AsNoTracking().Where(l => l.RequestId == original.Id).OrderBy(l => l.Id).ToArrayAsync()));
        Assert.False(await db.Trips.AnyAsync(t => t.RequestId == original.Id));
        Assert.Equal(auditCount, await db.AuditLogs.CountAsync(a => a.EntityId == original.Id && a.EntityType == "TRANSPORT_REQUEST"));
        var restored = await service.GetAsync(response.Id, None); Assert.Equal(4, restored.PlanScenarios!.Count);
    }

    [Log36PostgreSqlFact]
    public async Task ProposalTrialDoesNotMutatePayloadAndEditingInvalidatesEveryScenario()
    {
        var start = FutureStart; var plans = new List<AiTimePlan>();
        await using var db = fixture.Db(); var service = fixture.Service(db, PreviewModel([new(), new() { ["startAt"] = start.AddHours(1) }], plans));
        var c = await service.StartAsync(new(), None);
        var payload = WithTimes(AiPostgreSqlFixture.Payload(await fixture.CustomerAsync()), start, start.AddHours(5));
        c = await service.EditAsync(c.Id, new(0, payload), None); var before = c.Proposal!;
        var response = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Thử lấy trễ một giờ, giữ nguyên đề xuất"), None);
        Assert.Equal(2, plans.Count); Assert.Equal(start.AddHours(1), response.Proposal!.Plan!.StartAt);
        Assert.Equal(before.Version, response.Proposal.Version); Assert.Equal(before.Fingerprint, response.Proposal.Fingerprint);
        Assert.Equal(AiJson.Write(before.Payload), AiJson.Write(response.Proposal.Payload)); Assert.Equal(2, response.Proposal.PlanScenarios!.Count);
        var edited = await service.EditAsync(c.Id, new(before.Version, WithTimes(payload, start.AddHours(2), start.AddHours(5))), None);
        Assert.Null(edited.Proposal!.Plan); Assert.Empty(edited.Proposal.PlanScenarios!);
        await Assert.ThrowsAsync<ConflictException>(() => service.ConfirmAsync(c.Id, Confirm(before), None));
    }

    [Log36PostgreSqlFact]
    public async Task MissingAnchorsAndUnconfirmedCoordinatesRemainExplicitInTrialResults()
    {
        foreach (var confirmed in new[] { true, false })
        {
            var plans = new List<AiTimePlan>();
            await using var db = fixture.Db(); var service = fixture.Service(db, PreviewModel([new(), new() { ["startAt"] = FutureStart }], plans));
            var (c, _) = await PreparedAsync(service, confirmed);
            var result = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Tính thời lượng, sau đó thử giờ bắt đầu cụ thể"), None);
            Assert.Equal(2, plans.Count);
            if (confirmed)
            {
                Assert.Equal("Calculated", plans[0].Plan.Outcome); Assert.Null(plans[0].Plan.StartAt);
                Assert.Contains(plans[0].Plan.Issues, i => i.Code == "NoAnchor"); Assert.NotNull(plans[1].Plan.StartAt);
                Assert.Contains(plans[1].Plan.Issues, i => i.Code == "NoDesiredDelivery");
            }
            else { Assert.All(plans, p => { Assert.Equal("InsufficientData", p.Plan.Outcome); Assert.Null(p.Plan.CompletionAt); }); }
            Assert.Null(result.Proposal!.RequestId);
        }
    }

    [Log36PostgreSqlFact]
    public async Task SourceChangesWhileRoutingRejectResultAndHideOldScenarios()
    {
        await using var setup = fixture.Db(); var service = fixture.Service(setup, Answer());
        var (prepared, _) = await PreparedAsync(service);
        var created = await service.ConfirmAsync(prepared.Id, Confirm(prepared.Proposal!), None);
        var original = await setup.TransportRequests.AsNoTracking().SingleAsync(r => r.Id == created.RequestId);
        var c = await service.StartAsync(new(), None);
        var initialPlans = new List<AiTimePlan>();
        c = await fixture.Service(setup, PreviewModel([new() { ["requestCode"] = original.RequestCode }], initialPlans)).ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Tính theo hồ sơ"), None);
        var gate = new GatedRoute(); var errors = new List<string>();
        await using var previewDb = fixture.Db();
        var pending = fixture.Service(previewDb, PreviewModel([new() { ["requestCode"] = original.RequestCode, ["startAt"] = FutureStart }], [], errors), routes: gate)
            .ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Thử giờ khác"), None);
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await using var change = fixture.Db();
            await change.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.transport_requests SET requested_delivery_at={FutureStart.AddHours(4).ToUniversalTime()} WHERE request_id={original.Id}");
        }
        finally { gate.Release.TrySetResult(); }
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal("Conflict", Assert.Single(errors)); Assert.Null(result.Plan); Assert.Empty(result.PlanScenarios!);
        Assert.Empty((await service.GetAsync(c.Id, None)).PlanScenarios!);
    }

    [Log36PostgreSqlFact]
    public async Task PreviewContextDoesNotGrantStaffDriverOrAnotherOwnerAccess()
    {
        await using var db = fixture.Db(); var model = PreviewModel([new()], []);
        var service = fixture.Service(db, model); var (c, _) = await PreparedAsync(service);
        foreach (var role in new[] { AccountRole.Staff, AccountRole.Driver })
            await Assert.ThrowsAsync<ForbiddenException>(() => fixture.Service(db, model, new(fixture.AdminId, role)).ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Thử giờ"), None));
        var driver = new Account { Username = "ai-plan-" + Guid.NewGuid().ToString("N")[..10], PasswordHash = new string('x', 60),
            Role = AccountRole.Driver, Status = AccountStatus.Active, MustChangePassword = false, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        db.Add(driver); await db.SaveChangesAsync();
        db.Add(new AiConversation { Id = Guid.NewGuid(), AdminId = driver.Id, Title = "Foreign fixture", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        var foreign = await db.Set<AiConversation>().SingleAsync(x => x.AdminId == driver.Id);
        await Assert.ThrowsAsync<NotFoundException>(() => service.ChatAsync(foreign.Id, new(Guid.NewGuid(), foreign.Version, "Thử giờ"), None));
        Assert.Equal(0, model.Calls);
    }

    private sealed class GatedRoute : IRoutingService
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> coordinates, CancellationToken ct)
        {
            Entered.TrySetResult(); await Release.Task.WaitAsync(ct);
            return new(1000, 60, coordinates) { Legs = [new(1000, 60)] };
        }
    }
}
