using System.Text.Json.Nodes;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.TransportRequests;
using Logistics.Infrastructure.AiAssistant;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed partial class AiWorkflowTests
{
    [Log36PostgreSqlFact]
    public async Task SharedNamesReportExactFieldsAndKeepContactsAndCargoLinksWhileProposalIsIncomplete()
    {
        await using var db = fixture.Db(); var service = fixture.Service(db, Answer());
        var (conversation, payload) = await PreparedAsync(service);
        var edit = JsonNode.Parse(AiJson.Write(payload))!;
        edit["stops"]![0]!["contactName"] = "A";
        edit["cargoLots"]![0]!["cargoName"] = "123";
        var result = await service.EditAsync(conversation.Id, new(conversation.Proposal!.Version,
            AiJson.Read<CreateTransportRequestDraftRequest>(edit.ToJsonString())), None);
        var proposal = result.Proposal!;
        Assert.Contains(proposal.Validation.Issues, i => i.Field == "Stops[0].ContactName" && i.Message == RequestNameAttribute.Error("A", true));
        Assert.Contains(proposal.Validation.Issues, i => i.Field == "CargoLots[0].CargoName" && i.Message == RequestNameAttribute.Error("123", false));
        Assert.Equal(payload.Stops[0].ContactPhone, proposal.Payload.Stops[0].ContactPhone);
        Assert.Equal(payload.Stops[1].ContactName, proposal.Payload.Stops[1].ContactName);
        Assert.Equal(payload.CargoLots[0].PickupStopKey, proposal.Payload.CargoLots[0].PickupStopKey);
        Assert.Equal(payload.CargoLots[0].DeliveryStopKey, proposal.Payload.CargoLots[0].DeliveryStopKey);
        Assert.False(proposal.Validation.CanCreateDraft); Assert.Null(proposal.RequestId);
        await Assert.ThrowsAsync<ValidationException>(() => service.ConfirmAsync(result.Id, Confirm(proposal), None));
    }
}
