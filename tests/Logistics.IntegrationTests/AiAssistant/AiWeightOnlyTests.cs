using System.Text.Json.Nodes;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Infrastructure.AiAssistant;
using Logistics.Infrastructure.AiAssistant.Mcp;
using Microsoft.EntityFrameworkCore;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed partial class AiWorkflowTests
{
    [Log36PostgreSqlFact]
    public async Task WeightOnlyDraftUpdateAndSubmitPreserveHistoricalVolumeWithoutCollectingIt()
    {
        await using var db = fixture.Db();
        var writer = fixture.Services(db, Answer(), new AiPostgreSqlFixture.Actor(fixture.AdminId), null).Writer;
        var payload = AiPostgreSqlFixture.Payload(await fixture.CustomerAsync());
        var created = await writer.CreateDraftAsync(payload, None);
        Assert.Null(Assert.Single(created.CargoLots).VolumeM3);
        var archive = 99999999999.999m;
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE cargo_lots SET volume_m3={archive} WHERE request_id={created.Request.Id}");
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE transport_requests SET total_volume_m3={archive} WHERE request_id={created.Request.Id}");
        db.ChangeTracker.Clear();
        var node = JsonNode.Parse(AiJson.Write(payload))!;
        node.AsObject().Remove("sourceType"); // Update contract intentionally has no create-source field.
        node["rowVersion"] = await db.TransportRequests.AsNoTracking().Where(r => r.Id == created.Request.Id).Select(r => r.RowVersion).SingleAsync();
        foreach (var stop in node["stops"]!.AsArray().OfType<JsonObject>())
            stop["id"] = created.Stops.Single(s => s.ClientKey == stop["clientKey"]!.GetValue<Guid>()).Id;
        node["cargoLots"]![0]!["id"] = created.CargoLots[0].Id;
        node["cargoLots"]![0]!["weightKg"] = 600;
        var updated = await writer.UpdateDraftAsync(created.Request.Id,
            AiJson.Read<UpdateTransportRequestDraftRequest>(node.ToJsonString()), None);
        Assert.Equal(600, updated.Request.TotalWeightKg);
        Assert.Equal(archive, updated.Request.TotalVolumeM3);
        Assert.Equal(archive, Assert.Single(updated.CargoLots).VolumeM3);
        var submitted = await writer.SubmitAsync(created.Request.Id, new() { RowVersion = updated.Request.RowVersion }, None);
        Assert.Equal("PendingReview", submitted.Request.Status);
        Assert.Equal(archive, submitted.Request.TotalVolumeM3);
        Assert.Equal(archive, Assert.Single(submitted.CargoLots).VolumeM3);
    }

    [Fact]
    public void ModelPayloadOmitsLegacyVolumeAndOldPlanHistoryCannotBecomeCurrent()
    {
        var legacyNull = JsonNode.Parse(AiJson.Write(AiPostgreSqlFixture.Payload(1)))!;
        Assert.True(legacyNull["cargoLots"]![0]!.AsObject().ContainsKey("volumeM3"));
        Assert.Null(legacyNull["cargoLots"]![0]!["volumeM3"]);
        var oldJson = legacyNull.ToJsonString();
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(oldJson))),
            AiJson.Hash(oldJson)); // Historical null fields keep the exact canonical confirmation fingerprint.
        var node = JsonNode.Parse(AiJson.Write(AiPostgreSqlFixture.Payload(1)))!;
        node["cargoLots"]![0]!["volumeM3"] = 123456;
        var payload = AiJson.Read<CreateTransportRequestDraftRequest>(node.ToJsonString());
        Assert.Equal(123456, payload.CargoLots[0].VolumeM3); // Older payloads still deserialize.
        Assert.DoesNotContain("volumeM3", AiProposalToolInput.ModelPayload(payload).ToJsonString());
        var old = new PlanningResult("Calculated", "legacy", [], [], [], null, 1, 1, 1800, null, null, null, null, null, 2);
        var scenario = new AiTimePlan(Guid.NewGuid(), "Original", "Proposal", 1, "legacy", null, null, new(),
            old, old, null, null, DateTimeOffset.UtcNow, [], Assessment: new([], 500, 999, null, null,
                "NoEligibleDrivers", DateTimeOffset.UtcNow, [new("D", "Driver", "Truck", "Ineligible", ["VolumeCapacity: thiếu m³"])], 0, 0));
        var history = AiJson.Write(new AiPlanHistory(2, [scenario]));
        Assert.Empty(AiPlanHistory.Read(history).Scenarios);
        Assert.Null(AiPlanHistory.Latest(history));
        Assert.Null(AiPlanHistory.Latest(AiJson.Write(old)));
    }

    [Log36PostgreSqlFact]
    public async Task OldVolumePlanCardIsInvalidatedAndEditingProposalPreservesArchive()
    {
        await using var db = fixture.Db();
        var service = fixture.Service(db, Answer());
        var (conversation, payload) = await PreparedAsync(service);
        var p = await db.Set<AiProposal>().SingleAsync(p => p.ConversationId == conversation.Id);
        var node = JsonNode.Parse(p.Payload)!; node["cargoLots"]![0]!["volumeM3"] = 900;
        p.Payload = node.ToJsonString(); p.Fingerprint = AiJson.Hash(p.Payload);
        var old = new PlanningResult("Calculated", "old", [], [], [], null, 1, 1, 1800, null, null, null, null, null, 2);
        var scenario = new AiTimePlan(Guid.NewGuid(), "Original", "Proposal", p.Version, p.Fingerprint, null, null, new(),
            old, old, null, null, DateTimeOffset.UtcNow, [], Assessment: new([], 500, 900, null, null,
                "NoEligibleDrivers", DateTimeOffset.UtcNow, [new("D", "Driver", "Truck", "Ineligible", ["VolumeCapacity: thiếu m³"])], 0, 0));
        p.Plan = AiJson.Write(new AiPlanHistory(2, [scenario]));
        var card = new AiConversationCard { Id = Guid.NewGuid(), ConversationId = conversation.Id, Kind = "TransportPlan",
            Position = 99, Status = "Completed", ProposalId = p.Id, ProposalVersion = p.Version, Fingerprint = p.Fingerprint,
            Payload = AiJson.Write(new AiCardPayload(Plan: scenario)), CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        db.Add(card); await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var read = await service.GetAsync(conversation.Id, None);
        Assert.Equal("Invalidated", read.Cards!.Single(c => c.Id == card.Id).Status);
        Assert.Empty(read.Proposal!.PlanScenarios!); Assert.Null(read.Proposal.Plan);
        var edited = await service.EditAsync(conversation.Id, new(p.Version, payload), None);
        Assert.Equal(900, Assert.Single(edited.Proposal!.Payload.CargoLots).VolumeM3);
        Assert.Equal("Prepared", edited.Proposal.Status);
        Assert.Null(edited.Proposal.RequestId); // No implicit confirmation/create.
        Assert.Equal(900, AiJson.Read<CreateTransportRequestDraftRequest>(
            (await db.Set<AiProposal>().AsNoTracking().SingleAsync(x => x.Id == p.Id)).Payload).CargoLots[0].VolumeM3);
    }
}
