using Logistics.Application.Abstractions.Email;
using Logistics.Application.AiAssistant;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.AiAssistant;
using Logistics.Infrastructure.Customers;
using Logistics.Infrastructure.TransportRequests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using System.Text.Json.Nodes;
using System.Text.Json;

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

public sealed partial class AiWorkflowTests
{
    private sealed class HandlingApprovalArea:IServiceAreaValidator
    { public ServiceAreaResult Validate(GeoCoordinate point)=>new(point,true,null,"handling-approval-test"); }
    private sealed class HandlingApprovalNoEmail:IEmailSender
    { public Task SendAsync(string recipient,string subject,string body,CancellationToken ct=default)=>throw new InvalidOperationException("No SMTP in approval test."); }
    [Log36PostgreSqlTheory]
    [InlineData("COMPANY","CUSTOMER")][InlineData("CUSTOMER","COMPANY")]
    public async Task StoredHandlingChoicesSurviveSubmitAndRealApproval(string pickup,string delivery)
    {
        await using var db=fixture.Db();var actor=new AiPostgreSqlFixture.Actor(fixture.AdminId);
        var services=fixture.Services(db,Answer(),actor,null);var seed=AiPostgreSqlFixture.Payload(await fixture.CustomerAsync());
        var node=JsonNode.Parse(AiJson.Write(seed))!;node["stops"]![0]!["handlingProvider"]=pickup;node["stops"]![1]!["handlingProvider"]=delivery;
        var created=await services.Writer.CreateDraftAsync(AiJson.Read<CreateTransportRequestDraftRequest>(node.ToJsonString()),None);
        var pending=await services.Writer.SubmitAsync(created.Request.Id,new(){RowVersion=created.Request.RowVersion},None);
        Assert.Equal("PendingReview",pending.Request.Status);Assert.Equal(new[]{pickup,delivery},pending.Stops.Select(s=>s.HandlingProvider));
        var customer=new CustomerService(db,new(),Options.Create(new CustomerEmailVerificationOptions()),TimeProvider.System,new HandlingApprovalNoEmail(),actor);
        var reviewer=new TransportRequestReviewService(db,new TransportRequestReadService(db,TimeProvider.System,actor),customer,new HandlingApprovalArea(),TimeProvider.System);
        await Assert.ThrowsAsync<ConflictException>(()=>reviewer.ApproveAsync(pending.Request.Id,new(){RowVersion=pending.Request.RowVersion-1},fixture.AdminId,None));
        Assert.False(await db.AuditLogs.AnyAsync(a=>a.EntityType=="TRANSPORT_REQUEST"&&a.EntityId==pending.Request.Id&&a.Action=="REQUEST_APPROVED"));
        var approved=await reviewer.ApproveAsync(pending.Request.Id,new(){RowVersion=pending.Request.RowVersion},fixture.AdminId,None);
        Assert.Equal("Approved",approved.Request.Status);Assert.True(approved.Request.RowVersion>pending.Request.RowVersion);
        Assert.Equal(new[]{pickup,delivery},approved.Stops.Select(s=>s.HandlingProvider));
        await Assert.ThrowsAsync<ConflictException>(()=>reviewer.ApproveAsync(approved.Request.Id,new(){RowVersion=approved.Request.RowVersion},fixture.AdminId,None));
        Assert.Single(await db.AuditLogs.Where(a=>a.EntityType=="TRANSPORT_REQUEST"&&a.EntityId==approved.Request.Id&&a.Action=="REQUEST_APPROVED").ToArrayAsync());
    }
}

public sealed partial class AiWorkflowTests
{
    [Log36PostgreSqlFact]
    public async Task AiHandlingPreviewUsesSharedBackendPricesAndNeverWritesARequest()
    {
        JsonNode? output=null;
        var model=new McpProtocolTests.ScriptModel((round,contents)=> {
            if(round==1)return new JsonObject{["role"]="model",["parts"]=new JsonArray(new JsonObject{["functionCall"]=new JsonObject{["name"]="preview_handling_price",["args"]=new JsonObject{["source"]="Proposal"}}})};
            output=contents[^1]!["parts"]![0]!["functionResponse"]!["response"]!.DeepClone();
            return new JsonObject{["role"]="model",["parts"]=new JsonArray(new JsonObject{["text"]="Phí dự kiến theo dữ liệu backend, chưa lập báo giá."})};
        });
        await using var db=fixture.Db();var service=fixture.Service(db,model);var c=await service.StartAsync(new(),None);var payload=AiPostgreSqlFixture.Payload(await fixture.CustomerAsync());
        var node=JsonNode.Parse(AiJson.Write(payload))!;foreach(var stop in node["stops"]!.AsArray())stop!["handlingProvider"]="COMPANY";
        c=await service.EditAsync(c.Id,new(0,AiJson.Read<CreateTransportRequestDraftRequest>(node.ToJsonString())),None);
        c=await service.ChatAsync(c.Id,new(Guid.NewGuid(),c.Version,"Tính thử phí Bốc/dỡ theo dữ kiện hiện tại"),None);
        Assert.NotNull(output);Assert.Null(output!["error"]);Assert.False(output["isQuotation"]!.GetValue<bool>());
        Assert.Equal(300000,output["basis"]!["totalVnd"]!.GetValue<decimal>());Assert.Equal(2,output["basis"]!["points"]!.AsArray().Count);
        Assert.False(await db.TransportRequests.AnyAsync(r=>r.CustomerId==payload.CustomerId));
    }
    private static System.Net.Http.HttpResponseMessage HandlingTool(string name, JsonObject args) => GeminiReviewProbe.Reply(GeminiReviewProbe.Function(name,args));
    [Log36PostgreSqlFact]
    public async Task NormalWriterRequiresChoicesAndEditsOneChoiceWithoutLosingGraph()
    {
        await using var db=fixture.Db();var services=fixture.Services(db,Answer(),new AiPostgreSqlFixture.Actor(fixture.AdminId),null);
        var start=DateTimeOffset.Parse("2030-01-01T08:00:00+07:00");var seed=WithTimes(AiPostgreSqlFixture.Payload(await fixture.CustomerAsync()),start,start.AddHours(3));var node=JsonNode.Parse(AiJson.Write(seed))!;node["stops"]![0]!["handlingProvider"]=null;
        var invalid=AiJson.Read<CreateTransportRequestDraftRequest>(node.ToJsonString());
        var ex=await Assert.ThrowsAsync<ValidationException>(()=>services.Writer.CreateDraftAsync(invalid,None));Assert.Contains("Stops[0].HandlingProvider",ex.Errors.Keys);
        var created=await services.Writer.CreateDraftAsync(seed,None);
        var planner=new Logistics.Infrastructure.Trips.TripPlanningService(db,new AiPostgreSqlFixture.Routes(),TimeProvider.System);
        var beforePlan=await planner.PreviewRequestAsync(created.Request.Id,start,None);
        var edit=JsonNode.Parse(AiJson.Write(seed))!;edit.AsObject().Remove("sourceType");edit["rowVersion"]=created.Request.RowVersion;
        for(var i=0;i<created.Stops.Count;i++)edit["stops"]![i]!["id"]=created.Stops[i].Id;
        for(var i=0;i<created.CargoLots.Count;i++)edit["cargoLots"]![i]!["id"]=created.CargoLots[i].Id;
        edit["stops"]![1]!["handlingProvider"]="COMPANY";
        var updated=await services.Writer.UpdateDraftAsync(created.Request.Id,AiJson.Read<UpdateTransportRequestDraftRequest>(edit.ToJsonString()),None);
        Assert.Equal("COMPANY",updated.Stops[1].HandlingProvider);Assert.Equal("CUSTOMER",updated.Stops[0].HandlingProvider);
        Assert.Equal(created.Stops.Select(s=>(s.Id,s.Address,s.ContactName,s.ContactPhone)),updated.Stops.Select(s=>(s.Id,s.Address,s.ContactName,s.ContactPhone)));
        Assert.Equal(created.CargoLots.Select(l=>(l.Id,l.PickupStopId,l.DeliveryStopId,l.WeightKg)),updated.CargoLots.Select(l=>(l.Id,l.PickupStopId,l.DeliveryStopId,l.WeightKg)));
        Assert.True(updated.Request.RowVersion>created.Request.RowVersion);
        var afterPlan=await planner.PreviewRequestAsync(created.Request.Id,start,None);
        Assert.NotNull(beforePlan.CompletionAt);Assert.True(beforePlan.HandlingSeconds>0);
        Assert.Equal(beforePlan.HandlingSeconds,afterPlan.HandlingSeconds);Assert.Equal(beforePlan.BufferSeconds,afterPlan.BufferSeconds);Assert.Equal(beforePlan.OccupiedUntil,afterPlan.OccupiedUntil);
        await Assert.ThrowsAsync<ConflictException>(()=>services.Writer.UpdateDraftAsync(created.Request.Id,AiJson.Read<UpdateTransportRequestDraftRequest>(edit.ToJsonString()),None));
    }
    [Log36PostgreSqlFact]
    public async Task HandlingChoicesAreAskedPerPointAndPatchedWithoutLosingContactsOrCargo()
    {
        await using var db=fixture.Db();using var model=new GeminiReviewProbe();var service=fixture.Service(db,model);
        var c=await service.StartAsync(new(),None);var seed=AiPostgreSqlFixture.Payload(await fixture.CustomerAsync());
        var node=JsonNode.Parse(AiJson.Write(seed))!;foreach(var stop in node["stops"]!.AsArray())stop!["handlingProvider"]=null;
        var payload=AiJson.Read<CreateTransportRequestDraftRequest>(node.ToJsonString());c=await service.EditAsync(c.Id,new(0,payload),None);
        var old=c.Proposal!;Assert.False(old.Validation.CanCreateDraft);
        Assert.Contains(old.Validation.Issues,i=>i.Field=="Stops[0].HandlingProvider");Assert.Contains(old.Validation.Issues,i=>i.Field=="Stops[1].HandlingProvider");
        await Assert.ThrowsAsync<ValidationException>(()=>service.ConfirmAsync(c.Id,Confirm(old),None));
        var question=Logistics.Contracts.AiAssistant.AiDraftIssuePresentation.InformationQuestion(old)!;Assert.Contains("Điểm lấy 1",question);Assert.Contains("Điểm giao 1",question);
        model.Script=(_,_,_)=>HandlingTool("update_proposal_contacts",new(){["proposalId"]=old.Id,["version"]=old.Version,["fingerprint"]=old.Fingerprint,
            ["stops"]=new JsonArray(new JsonObject{["clientKey"]=payload.Stops[0].ClientKey,["handlingProvider"]="CUSTOMER"},new JsonObject{["clientKey"]=payload.Stops[1].ClientKey,["handlingProvider"]="COMPANY"})});
        c=await service.ChatAsync(c.Id,new(Guid.NewGuid(),c.Version,"khách tự bốc ở A, công ty dỡ ở B"),None);
        var current=c.Proposal!;Assert.True(current.Validation.CanCreateDraft);Assert.NotEqual(old.Fingerprint,current.Fingerprint);
        Assert.Equal("CUSTOMER",current.Payload.Stops[0].HandlingProvider);Assert.Equal("COMPANY",current.Payload.Stops[1].HandlingProvider);
        Assert.Equal(seed.Stops.Select(s=>(s.ClientKey,s.Address,s.ContactName,s.ContactPhone,s.Latitude,s.Longitude)),current.Payload.Stops.Select(s=>(s.ClientKey,s.Address,s.ContactName,s.ContactPhone,s.Latitude,s.Longitude)));
        Assert.Equal(seed.CargoLots.Select(l=>(l.ClientKey,l.PickupStopKey,l.DeliveryStopKey,l.WeightKg)),current.Payload.CargoLots.Select(l=>(l.ClientKey,l.PickupStopKey,l.DeliveryStopKey,l.WeightKg)));
        await Assert.ThrowsAsync<ConflictException>(()=>service.ConfirmAsync(c.Id,Confirm(old),None));
        Assert.False(await db.TransportRequests.AnyAsync(r=>r.CustomerId==seed.CustomerId));
        var result=await service.ConfirmAsync(c.Id,Confirm(current),None);
        var saved=await db.RequestStops.Where(s=>s.RequestId==result.RequestId).OrderBy(s=>s.SequenceNumber).ToArrayAsync();Assert.Equal(new[]{"CUSTOMER","COMPANY"},saved.Select(s=>s.HandlingProvider));
    }
}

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
