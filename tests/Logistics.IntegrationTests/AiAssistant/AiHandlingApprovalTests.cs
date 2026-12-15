using System.Text.Json.Nodes;
using Logistics.Application.Abstractions.Email;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.AiAssistant;
using Logistics.Infrastructure.Customers;
using Logistics.Infrastructure.TransportRequests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
namespace Logistics.IntegrationTests.AiAssistant;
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
