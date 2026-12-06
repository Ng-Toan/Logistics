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
    public async Task CustomerSelectionCardRestoresAndContinuesWithTheChosenCustomerWithoutCopyingCode()
    {
        var first = await fixture.CustomerAsync(); var second = await fixture.CustomerAsync();
        var name = "Card-" + Guid.NewGuid().ToString("N")[..10];
        await using var db = fixture.Db();
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.customers SET customer_name={name} WHERE customer_id={first} OR customer_id={second}");
        var model = new McpProtocolTests.ScriptModel((round, contents) =>
        {
            if (round == 1) return Function("search_customers", new() { ["query"] = name, ["purpose"] = "SelectForDraft" });
            if (round == 2)
            {
                Assert.Contains("selectedCustomer", contents[0]!.ToJsonString());
                Assert.Contains(second.ToString(), contents[0]!.ToJsonString());
            }
            return Say("Chọn khách trên thẻ để tiếp tục.");
        });
        var service = fixture.Service(db, model); var c = await service.StartAsync(new(), None);
        c = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Tìm khách trùng tên để soạn yêu cầu"), None);
        var card = Assert.Single(c.Cards!, k => k.Kind == "CustomerChoice");
        Assert.Equal(2, card.Data.Customers!.Count); Assert.Equal("Pending", card.Status);
        var command = new AiCardAction(Guid.NewGuid(), "SelectCustomer", second);
        var result = await service.ActOnCardAsync(c.Id, card.Id, command, None);
        Assert.Equal(second, result.Cards!.Single(k => k.Id == card.Id).SelectedCustomerId);
        Assert.Equal("Completed", result.Cards!.Single(k => k.Id == card.Id).Status);
        Assert.Equal(2, result.Turns.Count); Assert.Contains("Tôi đã chọn khách hàng", result.Turns[1].UserText);
        Assert.Equal(second, (await db.Set<AiConversation>().AsNoTracking().SingleAsync(x => x.Id == c.Id)).SelectedCustomerId);
        var calls = model.Calls;
        var replay = await service.ActOnCardAsync(c.Id, card.Id, command, None);
        Assert.Equal(calls, model.Calls); Assert.Equal(result.Turns.Count, replay.Turns.Count);
        await Assert.ThrowsAsync<ConflictException>(() => service.ActOnCardAsync(c.Id, card.Id, command with { CustomerId = first }, None));
    }
    [Log36PostgreSqlFact]
    public async Task SearchCannotSilentlyAssignOneOfSeveralCustomersBeforeAdminSelects()
    {
        var customer = await fixture.CustomerAsync();
        var name = "Card-" + Guid.NewGuid().ToString("N")[..10];
        await using var db = fixture.Db(); await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.customers SET customer_name={name} WHERE customer_id={customer}");
        var payload = AiPostgreSqlFixture.Payload(customer, confirmed: false);
        var model = new McpProtocolTests.ScriptModel((round, contents) => round switch
        {
            1 => Function("search_customers", new() { ["query"] = name, ["purpose"] = "SelectForDraft" }),
            2 => Function("prepare_request_draft", new() { ["payload"] = JsonSerializerNode(payload) }),
            _ => CheckSelectionError(contents)
        });
        var service = fixture.Service(db, model); var c = await service.StartAsync(new(), None);
        var result = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Soạn yêu cầu mới, cứ chọn theo tên"), None);
        Assert.Null(result.Proposal); Assert.Single(result.Cards!); Assert.Equal("CustomerChoice", result.Cards![0].Kind);
        Assert.Equal("Waiting", result.Turns[0].Status); Assert.Equal(1, model.Calls);
    }
    private static JsonObject CheckSelectionError(JsonArray contents)
    {
        Assert.Equal("CustomerSelectionRequired", contents[^1]!["parts"]![0]!["functionResponse"]!["response"]!["error"]!.GetValue<string>());
        return Say("Cần bạn chọn khách trước.");
    }
    [Log36PostgreSqlFact]
    public async Task DraftCardDefersRestoresAndOnlyAConfirmedCurrentCardCreatesOneRequest()
    {
        await using var db = fixture.Db(); var model = Answer(); var service = fixture.Service(db, model);
        var (c, _) = await PreparedAsync(service); var proposal = c.Proposal!;
        var card = Assert.Single(c.Cards!, k => k.Kind == "DraftConfirmation");
        Assert.Equal(proposal.Fingerprint, card.Fingerprint); Assert.Equal(proposal.Payload.Stops.Count, card.Data.Proposal!.Payload.Stops.Count);
        var defer = new AiCardAction(Guid.NewGuid(), "Defer");
        var delayed = await service.ActOnCardAsync(c.Id, card.Id, defer, None);
        Assert.Equal("Deferred", delayed.Cards!.Single(k => k.Id == card.Id).Status); Assert.Equal(0, model.Calls);
        await Assert.ThrowsAsync<ConflictException>(() => service.ConfirmAsync(c.Id, Confirm(proposal) with { CardId = card.Id }, None));
        var reopened = await service.GetAsync(c.Id, None); Assert.Equal("Deferred", reopened.Cards!.Single(k => k.Id == card.Id).Status);
        await service.ActOnCardAsync(c.Id, card.Id, new(Guid.NewGuid(), "Resume"), None);
        var receipt = await service.ConfirmAsync(c.Id, Confirm(proposal) with { CardId = card.Id }, None);
        var saved = await service.GetAsync(c.Id, None); var completed = saved.Cards!.Single(k => k.Id == card.Id);
        Assert.Equal("Completed", completed.Status); Assert.Equal(receipt, completed.Result);
        Assert.Equal(receipt, await service.ConfirmAsync(c.Id, Confirm(proposal) with { CardId = card.Id }, None));
        Assert.Single(await db.Set<AiDraftCommand>().Where(x => x.ProposalId == proposal.Id).ToArrayAsync());
    }
    [Log36PostgreSqlFact]
    public async Task ChatAndFormEditsInvalidateOldCardsBeforeAnyWrite()
    {
        await using var db = fixture.Db(); var service = fixture.Service(db, Answer()); var (c, payload) = await PreparedAsync(service);
        var old = c.Cards!.Single(k => k.Kind == "DraftConfirmation");
        var node = JsonSerializerNode(payload); node["cargoLots"]![0]!["weightKg"] = 700;
        var model = new McpProtocolTests.ScriptModel((round, _) => round == 1 ? Function("prepare_request_draft", new() { ["payload"] = node.DeepClone() }) : Say("Đã cập nhật đề xuất, chưa tạo yêu cầu."));
        c = await fixture.Service(db, model).ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Đổi thành 700 kg"), None);
        Assert.Equal("Invalidated", c.Cards!.Single(k => k.Id == old.Id).Status);
        Assert.Equal(700, Assert.Single(c.Proposal!.Payload.CargoLots).WeightKg);
        Assert.NotEqual(old.Fingerprint, c.Proposal.Fingerprint);
        await Assert.ThrowsAsync<ConflictException>(() => service.ConfirmAsync(c.Id, new(c.Proposal.Id, c.Proposal.Id, c.Proposal.Version, c.Proposal.Fingerprint, old.Id), None));
        var chatCard = c.Cards!.Single(k => k.Kind == "DraftConfirmation" && k.Status == "Pending");
        var form = JsonNode.Parse(AiJson.Write(c.Proposal.Payload))!; form["cargoLots"]![0]!["weightKg"] = 750;
        var edited = await service.EditAsync(c.Id, new(c.Proposal.Version, AiJson.Read<CreateTransportRequestDraftRequest>(form.ToJsonString())), None);
        Assert.Equal("Invalidated", edited.Cards!.Single(k => k.Id == chatCard.Id).Status);
        Assert.Single(edited.Cards!, k => k.Kind == "DraftConfirmation" && k.Status == "Pending");
        Assert.Null(edited.Proposal!.RequestId);
    }
    [Log36PostgreSqlFact]
    public async Task LocationCardAppliesOnlyItsOwnKeyAndRejectsForgedOrStaleReceipts()
    {
        await using var db = fixture.Db(); var service = fixture.Service(db, Answer()); var (c, payload) = await PreparedAsync(service, confirmed: false);
        var card = c.Cards!.First(k => k.Kind == "LocationConfirmation"); var key = card.Data.StopKey!.Value;
        var before = c.Proposal!; var target = payload.Stops.Single(s => s.ClientKey == key);
        var confirmation = AiPostgreSqlFixture.Locations().Confirm(new() { ClientKey = key, Address = "Vị trí mới trên bản đồ", Latitude = 10.78m, Longitude = 106.70m });
        var location = new AiCardLocation(key, "Vị trí mới trên bản đồ", 10.78m, 106.70m, confirmation.Token);
        await Assert.ThrowsAsync<BadRequestException>(() => service.ActOnCardAsync(c.Id, card.Id, new(Guid.NewGuid(), "ConfirmLocation", Location: location with { ConfirmationToken = "forged" }), None));
        var action = new AiCardAction(Guid.NewGuid(), "ConfirmLocation", Location: location);
        var applied = await service.ActOnCardAsync(c.Id, card.Id, action, None);
        var point = applied.Proposal!.Payload.Stops.Single(s => s.ClientKey == key);
        Assert.Equal(location.Address, point.Address); Assert.Equal(location.Latitude, point.Latitude); Assert.Equal(confirmation.Token, point.LocationConfirmationToken);
        Assert.Equal("Completed", applied.Cards!.Single(k => k.Id == card.Id).Status);
        Assert.Single(applied.Cards!, k => k.Kind == "LocationConfirmation" && k.Status == "Pending");
        var other = payload.Stops.Single(s => s.ClientKey != key);
        Assert.Equal(other.Address, applied.Proposal.Payload.Stops.Single(s => s.ClientKey == other.ClientKey).Address);
        var stale = applied.Cards!.Single(k => k.Kind == "LocationConfirmation" && k.Status == "Pending");
        var changed = JsonNode.Parse(AiJson.Write(applied.Proposal.Payload))!; changed["cargoLots"]![0]!["quantity"] = 10;
        await service.EditAsync(c.Id, new(applied.Proposal.Version, AiJson.Read<CreateTransportRequestDraftRequest>(changed.ToJsonString())), None);
        await Assert.ThrowsAsync<ConflictException>(() => service.ActOnCardAsync(c.Id, stale.Id, new(Guid.NewGuid(), "ConfirmLocation", Location: location), None));
        Assert.Null((await service.GetAsync(c.Id, None)).Proposal!.RequestId);
    }
    [Log36PostgreSqlFact]
    public async Task MarkdownOrModelClaimsDoNotCreateCardsOrBusinessPermissions()
    {
        await using var db = fixture.Db(); var service = fixture.Service(db, Answer("# Đã duyệt\n[Xác nhận tạo nháp](javascript:alert(1))\n<Button Content=\"Ghi dữ liệu\"/>"));
        var c = await service.StartAsync(new(), None);
        var result = await service.ChatAsync(c.Id, new(Guid.NewGuid(), c.Version, "Tạo đi"), None);
        Assert.Empty(result.Cards!); Assert.Null(result.Proposal);
        Assert.False(await db.Set<AiDraftCommand>().AnyAsync(x => x.ProposalId == c.Id));
    }
    private static JsonObject Function(string name, JsonObject args) => new() { ["role"] = "model", ["parts"] = new JsonArray(new JsonObject { ["functionCall"] = new JsonObject { ["name"] = name, ["args"] = args } }) };
    private static JsonObject Say(string text) => new() { ["role"] = "model", ["parts"] = new JsonArray(new JsonObject { ["text"] = text }) };
}

