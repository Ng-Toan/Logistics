using System.Text.Json.Nodes;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Infrastructure.AiAssistant;
using Microsoft.EntityFrameworkCore;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed partial class AiWorkflowTests
{
    [Log36PostgreSqlFact]
    public async Task ThreeLocationConfirmationsRefreshTheSameCardsAndKeepDraftConfirmationExplicit()
    {
        await using var db = fixture.Db(); var model = Answer(); var service = fixture.Service(db, model);
        var c = await service.StartAsync(new(), None);
        var node = JsonNode.Parse(AiJson.Write(AiPostgreSqlFixture.Payload(await fixture.CustomerAsync(), confirmed: false)))!;
        var second = node["stops"]![0]!.DeepClone(); var key = Guid.NewGuid();
        second["clientKey"] = key; second["sequenceNumber"] = 2; second["address"] = "Second pickup fixture";
        node["stops"]![1]!["sequenceNumber"] = 3; node["stops"]!.AsArray().Insert(1, second);
        var lot = node["cargoLots"]![0]!.DeepClone(); lot["clientKey"] = Guid.NewGuid(); lot["pickupStopKey"] = key;
        node["cargoLots"]!.AsArray().Add(lot);
        c = await service.EditAsync(c.Id, new(0, AiJson.Read<CreateTransportRequestDraftRequest>(node.ToJsonString())), None);
        var initial = c.Cards!.Where(k => k.Kind is "DraftConfirmation" or "LocationConfirmation").ToArray();
        Assert.Equal(4, initial.Length);
        var draft = initial.Single(k => k.Kind == "DraftConfirmation"); var oldProposal = c.Proposal!;
        AiCardAction? firstAction = null; Guid firstCard = default;
        foreach (var (card, index) in initial.Where(k => k.Kind == "LocationConfirmation").Select((card, i) => (card, i)))
        {
            var stopKey = card.Data.StopKey!.Value; var address = "Confirmed fixture " + index;
            var receipt = AiPostgreSqlFixture.Locations().Confirm(new() { ClientKey = stopKey, Address = address, Latitude = 10.78m, Longitude = 106.7m });
            var action = new AiCardAction(Guid.NewGuid(), "ConfirmLocation", Location: new(stopKey, address, 10.78m, 106.7m, receipt.Token));
            if (index == 0) { firstAction = action; firstCard = card.Id; }
            c = await service.ActOnCardAsync(c.Id, card.Id, action, None);
            Assert.Equal(initial.Select(k => k.Id).Order(), c.Cards!.Select(k => k.Id).Order());
            Assert.Equal(index + 1, c.Cards!.Count(k => k.Kind == "LocationConfirmation" && k.Status == "Completed"));
            Assert.Equal(2 - index, c.Cards!.Count(k => k.Kind == "LocationConfirmation" && k.Status == "Pending"));
            var currentDraft = c.Cards!.Single(k => k.Id == draft.Id);
            Assert.Equal(c.Proposal!.Version, currentDraft.ProposalVersion);
            Assert.Equal(c.Proposal.Version, currentDraft.Data.Proposal!.Version);
            Assert.Null(c.Proposal.RequestId);
        }
        var version = c.Version;
        c = await service.ActOnCardAsync(c.Id, firstCard, firstAction!, None);
        Assert.Equal(version, c.Version); Assert.Equal(0, model.Calls);
        Assert.Equal(4, await db.Set<AiConversationCard>().CountAsync(k => k.ConversationId == c.Id));
        await Assert.ThrowsAsync<ConflictException>(() => service.ConfirmAsync(c.Id,
            new(Guid.NewGuid(), oldProposal.Id, oldProposal.Version, oldProposal.Fingerprint, draft.Id), None));
        var reopened = await service.GetAsync(c.Id, None);
        Assert.Equal(3, reopened.Cards!.Count(k => k.Kind == "LocationConfirmation" && k.Status == "Completed"));
        var result = await service.ConfirmAsync(c.Id, new(Guid.NewGuid(), c.Proposal!.Id, c.Proposal.Version, c.Proposal.Fingerprint, draft.Id), None);
        Assert.Equal(result.RequestId, (await service.GetAsync(c.Id, None)).Proposal!.RequestId);
        Assert.Equal(3, (await service.GetAsync(c.Id, None)).Cards!.Count(k => k.Kind == "LocationConfirmation" && k.Status == "Completed"));
    }

    [Log36PostgreSqlFact]
    public async Task LocationConfirmationSurvivesUnrelatedEditButChangingItsAddressRequiresConfirmationAgain()
    {
        await using var db = fixture.Db(); var service = fixture.Service(db, Answer());
        var (c, _) = await PreparedAsync(service, confirmed: false);
        var card = c.Cards!.First(k => k.Kind == "LocationConfirmation"); var key = card.Data.StopKey!.Value;
        var receipt = AiPostgreSqlFixture.Locations().Confirm(new() { ClientKey = key, Address = "Confirmed fixture", Latitude = 10.78m, Longitude = 106.7m });
        c = await service.ActOnCardAsync(c.Id, card.Id, new(Guid.NewGuid(), "ConfirmLocation", Location: new(key, "Confirmed fixture", 10.78m, 106.7m, receipt.Token)), None);
        var edit = JsonNode.Parse(AiJson.Write(c.Proposal!.Payload))!; edit["cargoLots"]![0]!["weightKg"] = 700;
        c = await service.EditAsync(c.Id, new(c.Proposal.Version, AiJson.Read<CreateTransportRequestDraftRequest>(edit.ToJsonString())), None);
        Assert.Equal("Completed", c.Cards!.Single(k => k.Id == card.Id).Status);
        edit = JsonNode.Parse(AiJson.Write(c.Proposal!.Payload))!;
        var stop = edit["stops"]!.AsArray().Single(s => s!["clientKey"]!.GetValue<Guid>() == key)!;
        stop["address"] = "Changed fixture"; stop["locationConfirmationToken"] = null;
        c = await service.EditAsync(c.Id, new(c.Proposal.Version, AiJson.Read<CreateTransportRequestDraftRequest>(edit.ToJsonString())), None);
        Assert.Equal("Invalidated", c.Cards!.Single(k => k.Id == card.Id).Status);
        Assert.Single(c.Cards!, k => k.Kind == "LocationConfirmation" && k.Status == "Pending" && k.Data.StopKey == key);
        Assert.Null(c.Proposal!.RequestId);
    }
}
