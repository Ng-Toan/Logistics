using System.Text.Json.Nodes;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.TransportRequests;
using Logistics.Infrastructure.AiAssistant;
using Microsoft.EntityFrameworkCore;
namespace Logistics.IntegrationTests.AiAssistant;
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
