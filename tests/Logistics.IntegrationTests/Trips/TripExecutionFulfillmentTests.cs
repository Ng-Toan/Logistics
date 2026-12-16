using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Contracts;
using Logistics.Contracts.TransportRequests;
using Logistics.Contracts.Trips;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.TransportRequests;
using Logistics.Infrastructure.Trips;
using Logistics.IntegrationTests.Support;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using System.Data.Common;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net;
using System.Text.Json;

namespace Logistics.IntegrationTests.Trips;

public sealed partial class TripExecutionPostgreSqlTests
{
    private static Task<RequestFulfillment> Progress(ReturnSourceFixture f,long request)=>new RequestFulfillmentService(f.Db,f.Clock).ReadAsync(request);
    private static Task<long> RequestFor(ReturnSourceFixture f,long trip)=>f.Db.Trips.AsNoTracking().Where(t=>t.Id==trip).Select(t=>t.RequestId).SingleAsync();
    private static async Task<ExecutionProgress> FulfillmentRun(ReturnSourceFixture f,long trip,decimal delivered,decimal? collected=null,bool firstLotOnly=false,decimal? deliveredWeight=null,decimal? collectedWeight=null,bool finishWork=true)
    {
        var p=await f.Service.ReadAsync(f.DriverAccount,trip,default);
        if(p.CanStart)p=await f.CommandAsync(trip,"start");else Assert.NotNull(p.DepartedAt);
        foreach(var stop in p.Stops.ToArray())
        {
            if(stop.SkippedNoCargo)continue;
            p=await f.CommandAsync(trip,"arrive",stop.Id);p=await f.CommandAsync(trip,"service",stop.Id);
            await f.Sql($"INSERT INTO attachments(entity_type,entity_id,file_name,content_type,file_size_bytes,file_hash,storage_path,uploaded_by_account_id) VALUES ('TRIP_STOP',{stop.Id},'fixture.png','image/png',1,repeat('b',64),'FULFILL-{trip}-{stop.Id}',{f.DriverAccount})");
            var rows=stop.Cargo.Select((c,i)=>new CargoActual(c.Id,stop.Kind=="Pickup"?collected??c.ExpectedQuantity:firstLotOnly&&i>0?c.ExpectedQuantity:delivered,
                stop.Kind=="Pickup"?collectedWeight??collected??c.ExpectedWeightKg:firstLotOnly&&i>0?c.ExpectedWeightKg:deliveredWeight??delivered,"Synthetic fulfillment evidence")).ToArray();
            p=await f.Service.CommandAsync(f.DriverAccount,trip,"result",stop.Id,new StopResultInput(p.RowVersion,Guid.NewGuid(),rows),default);
        }
        if(p.WorkCompletedAt!=null||!finishWork)return p;
        p=await f.CommandAsync(trip,"company-arrive");
        await f.Sql($"INSERT INTO attachments(entity_type,entity_id,file_name,content_type,file_size_bytes,file_hash,storage_path,uploaded_by_account_id) VALUES ('RETURN_HANDOVER',{p.Handover!.Id},'fixture.png','image/png',1,repeat('b',64),'FULFILL-{trip}-warehouse',{f.DriverAccount})");
        var held=p.Stops.SelectMany(s=>s.Cargo).GroupBy(c=>c.Id).Select(g=>g.First()).Where(c=>c.CollectedQuantity>c.DeliveredQuantity)
            .Select(c=>new CargoActual(c.Id,c.CollectedQuantity-c.DeliveredQuantity,c.CollectedWeightKg-c.DeliveredWeightKg,"Synthetic remainder")).ToArray();
        return await f.Service.CommandAsync(f.DriverAccount,trip,"handover",null,new HandoverInput(p.RowVersion,Guid.NewGuid(),held),default);
    }
    private static async Task CloseOperationally(ReturnSourceFixture f,long trip)
    {
        var p=await f.Service.ReadAsync(f.DriverAccount,trip,default);
        if(p.Handover is {Status:"HandedOver"} h)
            await f.Service.CommandAsync(f.Admin,trip,"confirm-handover",null,new HandoverInput(p.RowVersion,Guid.NewGuid(),h.Items),default);
        var ops=new TripOperationsService(f.Db,f.Clock,TestDepot);var check=await ops.CheckAsync(trip,default);Assert.Empty(check.Issues);
        var command=new ExecutionCommand(check.RowVersion,Guid.NewGuid());await ops.CompleteAsync(trip,command,f.Admin,default);
        var request=await RequestFor(f,trip);var version=(await Progress(f,request)).RootRowVersion;
        await ops.CompleteAsync(trip,command,f.Admin,default);Assert.Equal(version,(await Progress(f,request)).RootRowVersion);
    }
    private static async Task<(long Request,long Trip)> Supplement(ReturnSourceFixture f,long sourceTrip)
    {
        var ops=new TripOperationsService(f.Db,f.Clock,TestDepot);var s=(await ops.SourcesAsync(default)).Single(s=>s.TripId==sourceTrip);
        var draft=await ops.CreateAsync(new(Guid.NewGuid(),s.RequestId,[new(s.ItemId,s.RowVersion,s.AvailableQuantity,s.AvailableWeightKg!.Value)],PickupContactName:"Fixture warehouse",PickupContactPhone:"0901234567"),f.Admin,default);
        Assert.Null(Assert.Single(draft.Items!).VolumeM3);
        var ready=await ops.ReadyAsync(draft.RequestId,new(draft.RowVersion,Guid.NewGuid()),f.Admin,default);var start=f.Clock.Now.AddHours(2);
        var created=await new TripManagementService(f.Db,f.Clock).CreateAsync(new(ready.RequestId,start,start.AddHours(1),true,"Fixture agreed time"),f.Admin,default);
        var plan=await f.Planning.PreviewTripAsync(created.Trip.Id,default);await f.Planning.ApplyAsync(created.Trip.Id,new(created.Trip.RowVersion,plan.Basis,start),f.Admin,default);
        var row=await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==created.Trip.Id);var candidate=(await f.Planning.CandidatesAsync(row.Id,default)).Single(c=>c.DriverId==f.Driver);
        Assert.Equal("Eligible",candidate.Outcome);
        await new DirectAssignmentService(f.Db,f.Clock,f.Planning).AssignAsync(row.Id,f.Driver,f.Admin,row.RowVersion,row.PlanningBasis!,candidate.ChainBasis!,default);
        f.Clock.Now=start;return(ready.RequestId,row.Id);
    }

    [Log31Fact] public async Task FulfillmentStartIsAtomicVersionedAndReplayDoesNotDuplicateStateAudit()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10);var request=await RequestFor(f,trip);f.Clock.Now=f.Day.AddHours(2);
        var before=await Progress(f,request);Assert.False(before.RootStarted);Assert.Equal("DISPATCHED",before.RootStatus);
        Assert.Equal("P1240",(await Assert.ThrowsAsync<PostgresException>(()=>f.Sql($"UPDATE transport_requests SET status='COMPLETED' WHERE request_id={request}"))).SqlState);
        var p=await f.Service.ReadAsync(f.DriverAccount,trip,default);var command=new ExecutionCommand(p.RowVersion,Guid.NewGuid());
        var originalPlan=await f.Db.Trips.AsNoTracking().Where(t=>t.Id==trip).Select(t=>new{t.PlanningBasis,t.PlanningSnapshot}).SingleAsync();
        await f.Sql("CREATE FUNCTION fulfillment_audit_failure() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN IF NEW.action=''REQUEST_FULFILLMENT_STATUS'' THEN RAISE EXCEPTION ''fixture audit failure''; END IF; RETURN NEW; END'; CREATE TRIGGER fulfillment_audit_failure BEFORE INSERT ON audit_logs FOR EACH ROW EXECUTE FUNCTION fulfillment_audit_failure()");
        await Assert.ThrowsAnyAsync<Exception>(()=>f.Service.CommandAsync(f.DriverAccount,trip,"start",null,command,default));f.Db.ChangeTracker.Clear();
        Assert.Equal("DISPATCHED",(await Progress(f,request)).RootStatus);Assert.Null((await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip)).ActualStartAt);
        Assert.False(await f.Db.IdempotencyRequests.AnyAsync(i=>i.IdempotencyKey==command.CommandId.ToString("N")));
        await f.Sql("DROP TRIGGER fulfillment_audit_failure ON audit_logs;DROP FUNCTION fulfillment_audit_failure()");
        await f.Service.CommandAsync(f.DriverAccount,trip,"start",null,command,default);var started=await Progress(f,request);Assert.Equal("IN_PROGRESS",started.RootStatus);Assert.True(started.RootStarted);
        Assert.True((await f.Planning.ReadTripPlanAsync(trip,default)).IsCurrent);
        var planBefore=await f.Db.Trips.AsNoTracking().Where(t=>t.Id==trip).Select(t=>new{t.PlanningBasis,t.PlanningSnapshot}).SingleAsync();
        Assert.Equal(originalPlan,planBefore);
        await using(var edit=await f.Db.Database.BeginTransactionAsync())
        {
            await f.Sql($"UPDATE transport_requests SET requested_delivery_at=now()+interval '1 day' WHERE request_id={request}");
            Assert.False((await f.Planning.ReadTripPlanAsync(trip,default)).IsCurrent);await edit.RollbackAsync();
        }
        Assert.True((await f.Planning.ReadTripPlanAsync(trip,default)).IsCurrent);
        Assert.Equal(planBefore,await f.Db.Trips.AsNoTracking().Where(t=>t.Id==trip).Select(t=>new{t.PlanningBasis,t.PlanningSnapshot}).SingleAsync());
        await f.Service.CommandAsync(f.DriverAccount,trip,"start",null,command,default);Assert.Equal(started.RootRowVersion,(await Progress(f,request)).RootRowVersion);
        Assert.Equal(2,await f.Db.AuditLogs.CountAsync(a=>a.Action=="REQUEST_FULFILLMENT_STATUS"&&a.EntityId==request));
    }
    [Log31Fact] public async Task FulfillmentFullDeliveryRequiresAdminAndDoesNotCloseOrRecordMoneyOrChangeContract()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10);var request=await RequestFor(f,trip);f.Clock.Now=f.Day.AddHours(2);
        var paymentCount=await f.Db.PaymentTransactions.CountAsync();var contract=await f.Db.Contracts.AsNoTracking().SingleAsync(c=>c.RequestId==request);
        var payload=contract.CustomerSnapshot.RootElement.GetRawText();var quote=await f.Db.Quotations.AsNoTracking().SingleAsync(q=>q.Id==contract.QuotationId);
        await FulfillmentRun(f,trip,10);var pending=await Progress(f,request);Assert.True(pending.RootObligationsComplete);Assert.False(pending.RootTripsCompleted);Assert.Equal("IN_PROGRESS",pending.RootStatus);Assert.False(pending.CanAssessFinalCollection);
        await CloseOperationally(f,trip);var done=await Progress(f,request);Assert.True(done.TransportCompleted);Assert.True(done.CanAssessFinalCollection);Assert.Equal("COMPLETED",done.RootStatus);Assert.Empty(done.CollectionBlockers);
        Assert.Equal(paymentCount,await f.Db.PaymentTransactions.CountAsync());Assert.Equal(ContractStatus.Active,(await f.Db.Contracts.AsNoTracking().SingleAsync(c=>c.Id==contract.Id)).Status);
        Assert.Equal(payload,(await f.Db.Contracts.AsNoTracking().SingleAsync(c=>c.Id==contract.Id)).CustomerSnapshot.RootElement.GetRawText());Assert.Equal(quote.Status,(await f.Db.Quotations.AsNoTracking().SingleAsync(q=>q.Id==quote.Id)).Status);
        Assert.Equal("P1240",(await Assert.ThrowsAsync<PostgresException>(()=>f.Sql($"UPDATE transport_requests SET status='CLOSED' WHERE request_id={request}"))).SqlState);
        var common=new RequestFulfillmentService(f.Db,f.Clock);await Assert.ThrowsAsync<InvalidOperationException>(()=>common.ReadForUpdateAsync(request));
        await using(var tx=await f.Db.Database.BeginTransactionAsync())
        {
            var locked=await common.ReadForUpdateAsync(request);Assert.True(locked.CanAssessFinalCollection);Assert.Equal(contract.Id,locked.CurrentContractId);Assert.Equal(request,locked.RequestId);
            await tx.RollbackAsync();
        }
    }
    [Log31Fact] public async Task FulfillmentTenSevenThreeAndFurtherRedeliveryNeverIncreaseOriginalObligation()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var a=await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10);var root=await RequestFor(f,a);f.Clock.Now=f.Day.AddHours(2);
        await FulfillmentRun(f,a,7);await CloseOperationally(f,a);var first=await Progress(f,root);
        Assert.Equal("IN_PROGRESS",first.RootStatus);var line=Assert.Single(first.RootLines);Assert.Equal(10,line.Quantity);Assert.Equal(7,line.DeliveredQuantity);Assert.Equal(3,line.AtWarehouseQuantity);Assert.Equal(3,line.RemainingQuantity);
        var b=await Supplement(f,a);var organized=await Progress(f,root);Assert.Equal(3,Assert.Single(organized.RootLines).OrganizedQuantity);Assert.Equal(0,Assert.Single(organized.RootLines).AtWarehouseQuantity);
        await f.CommandAsync(b.Trip,"start");organized=await Progress(f,root);Assert.Equal(3,Assert.Single(organized.RootLines).OrganizedQuantity);Assert.Equal(0,Assert.Single(organized.RootLines).UncollectedQuantity);
        await FulfillmentRun(f,b.Trip,2);await CloseOperationally(f,b.Trip);Assert.Equal("IN_PROGRESS",(await Progress(f,root)).RootStatus);
        var c=await Supplement(f,b.Trip);await FulfillmentRun(f,c.Trip,1);var beforeAdmin=await Progress(f,root);Assert.True(beforeAdmin.RootObligationsComplete);Assert.False(beforeAdmin.RootTripsCompleted);Assert.Equal("IN_PROGRESS",beforeAdmin.RootStatus);
        await CloseOperationally(f,c.Trip);var final=await Progress(f,root);line=Assert.Single(final.RootLines);Assert.Equal(10,line.Quantity);Assert.Equal(10,line.DeliveredQuantity);Assert.Equal(0,line.RemainingQuantity);Assert.Equal("COMPLETED",final.RootStatus);
        Assert.Equal(new[]{"Partial","Partial","Full"},final.Executions.Where(e=>e.TripId.HasValue).Select(e=>e.DeliveryOutcome));
        await using var factory=new TripExecutionApiFactory();using var http=factory.CreateClient();
        http.DefaultRequestHeaders.Authorization=new("Bearer",await factory.TokenAsync(f.Admin));
        var rows=await http.GetFromJsonAsync<System.Text.Json.JsonElement[]>("/api/admin/final-payments?state=waiting");
        Assert.Equal(root,Assert.Single(rows!).GetProperty("requestId").GetInt64());
        Assert.Equal(HttpStatusCode.NotFound,(await http.GetAsync($"/api/admin/final-payments/{b.Request}")).StatusCode);
        var branch=await Progress(f,b.Request);Assert.True(branch.ScopeObligationsComplete);Assert.Equal(3,Assert.Single(branch.ScopeLines).Quantity);Assert.Equal(10,Assert.Single(branch.RootLines).Quantity);
    }
    [Log31Fact] public async Task FulfillmentTenSevenThenFullThreeStillWaitsForSecondAdminClose()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var a=await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10);var root=await RequestFor(f,a);f.Clock.Now=f.Day.AddHours(2);
        await FulfillmentRun(f,a,7);await CloseOperationally(f,a);var b=await Supplement(f,a);await FulfillmentRun(f,b.Trip,3);
        var progress=await Progress(f,b.Request);Assert.True(progress.ScopeObligationsComplete);Assert.False(progress.ScopeTripsCompleted);Assert.False(progress.TransportCompleted);Assert.Equal("Full",progress.Executions.Single(e=>e.TripId==b.Trip).DeliveryOutcome);
        await CloseOperationally(f,b.Trip);Assert.Equal("COMPLETED",(await Progress(f,root)).RootStatus);
        Assert.Equal("Partial",(await new TripManagementService(f.Db,f.Clock).GetAsync(a,default)).Trip.DeliveryOutcome);
    }
    [Log31Fact] public async Task FulfillmentShortPickupAndUncollectedDraftRemainOutstandingWithoutDoubleCounting()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10);var root=await RequestFor(f,trip);f.Clock.Now=f.Day.AddHours(2);
        await FulfillmentRun(f,trip,7,collected:7);await CloseOperationally(f,trip);var p=await Progress(f,root);var lot=Assert.Single(p.RootLines);Assert.Equal(3,lot.UncollectedQuantity);Assert.False(p.TransportCompleted);
        var child=await f.Id($"INSERT INTO transport_requests(request_code,customer_id,parent_request_id,request_type,source_type,status,created_by_account_id) SELECT 'UNCOLLECTED-FIXTURE',customer_id,request_id,'REDELIVERY','MANUAL','DRAFT',{f.Admin} FROM transport_requests WHERE request_id={root} RETURNING request_id");
        var pickup=await f.Id($"INSERT INTO request_stops(request_id,stop_type,sequence_number,contact_name,contact_phone,address,latitude,longitude,location_confirmed_at) SELECT {child},stop_type,sequence_number,contact_name,contact_phone,address,latitude,longitude,location_confirmed_at FROM request_stops WHERE request_id={root} AND stop_type='PICKUP' RETURNING request_stop_id");
        var delivery=await f.Id($"INSERT INTO request_stops(request_id,stop_type,sequence_number,contact_name,contact_phone,address,latitude,longitude,location_confirmed_at) SELECT {child},stop_type,sequence_number,contact_name,contact_phone,address,latitude,longitude,location_confirmed_at FROM request_stops WHERE request_id={root} AND stop_type='DELIVERY' RETURNING request_stop_id");
        await f.Sql($"INSERT INTO cargo_lots(request_id,pickup_stop_id,delivery_stop_id,cargo_code,cargo_name,quantity,unit,weight_kg,volume_m3,origin_cargo_lot_id,supplement_source) SELECT {child},{pickup},{delivery},cargo_code,cargo_name,3,unit,3,1,cargo_lot_id,'UNCOLLECTED' FROM cargo_lots WHERE request_id={root}");
        lot=Assert.Single((await Progress(f,root)).RootLines);Assert.Equal(3,lot.OrganizedQuantity);Assert.Equal(0,lot.UncollectedQuantity);Assert.Equal(3,lot.RemainingQuantity);Assert.Equal(10,lot.Quantity);
        // This branch has no supported cancellation service yet; retain its existing commercial guard.
        Assert.Equal("P1010",(await Assert.ThrowsAsync<PostgresException>(()=>f.Sql($"UPDATE transport_requests SET status='CANCELLED',cancelled_at=now(),cancellation_reason='Synthetic cancellation' WHERE request_id={child}"))).SqlState);
        p=await Progress(f,root);Assert.Equal(3,Assert.Single(p.RootLines).OrganizedQuantity);Assert.Equal(3,Assert.Single(p.RootLines).RemainingQuantity);Assert.Equal("IN_PROGRESS",p.RootStatus);
    }
    [Log31Fact] public async Task FulfillmentMultipleLotsCannotCompensateForOneMissingLot()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await f.AssignAsync(f.Day.AddHours(2),twoLots:true,manifestQuantity:10);var root=await RequestFor(f,trip);f.Clock.Now=f.Day.AddHours(2);
        await FulfillmentRun(f,trip,7,firstLotOnly:true);await CloseOperationally(f,trip);var p=await Progress(f,root);
        Assert.Equal(2,p.RootLines.Count);Assert.Equal(new[]{0m,3m},p.RootLines.Select(l=>l.RemainingQuantity).Order());Assert.All(p.RootLines,l=>Assert.Equal(10,l.Quantity));Assert.False(p.RootObligationsComplete);Assert.Equal("IN_PROGRESS",p.RootStatus);
    }
    [Log31Fact] public async Task FulfillmentUpgradePreservesLegacyLabelsAndReconcilesOnlyProvenEvidence()
    {
        await using var f=await ReturnSourceFixture.CreateAsync(beforeFulfillment:true);var trip=await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10);var request=await RequestFor(f,trip);f.Clock.Now=f.Day.AddHours(2);
        await FulfillmentRun(f,trip,7);await CloseOperationally(f,trip);
        await f.Sql($"UPDATE transport_requests SET status='COMPLETED' WHERE request_id={request}");
        var count=await f.Db.AuditLogs.CountAsync();await f.ApplyAsync(new MigrationCatalog().Scripts.Single(s=>s.Name.Contains("service_fulfillment")));
        Assert.Equal(count,await f.Db.AuditLogs.CountAsync());var historical=await Progress(f,request);Assert.Equal("COMPLETED",historical.RootStatus);Assert.False(historical.CanAssessFinalCollection);Assert.True(historical.NeedsStatusReconciliation);
        var command=new ReconcileRequestFulfillment(historical.RequestRowVersion,Guid.NewGuid(),historical.Basis,"Reviewed synthetic legacy evidence");
        var service=new RequestFulfillmentService(f.Db,f.Clock);var after=await service.ReconcileAsync(request,command,f.Admin);Assert.Equal("IN_PROGRESS",after.RootStatus);
        var audits=await f.Db.AuditLogs.CountAsync();await service.ReconcileAsync(request,command,f.Admin);Assert.Equal(audits,await f.Db.AuditLogs.CountAsync());
        await Assert.ThrowsAsync<ConflictException>(()=>service.ReconcileAsync(request,command with{CommandId=Guid.NewGuid()},f.Admin));
    }
    [Log31Fact] public async Task FulfillmentDraftResizeCancellationAndMalformedRootDoNotEraseObligations()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10);var root=await RequestFor(f,trip);f.Clock.Now=f.Day.AddHours(2);
        await FulfillmentRun(f,trip,7);await CloseOperationally(f,trip);
        var ops=new TripOperationsService(f.Db,f.Clock,TestDepot);var s=Assert.Single(await ops.SourcesAsync(default));var draft=await ops.CreateAsync(new(Guid.NewGuid(),root,[new(s.ItemId,s.RowVersion,2,2,1)],PickupContactName:"Warehouse",PickupContactPhone:"0901234567"),f.Admin,default);
        draft=await ops.ResizeAsync(draft.RequestId,new(draft.RowVersion,Guid.NewGuid(),[new(s.ItemId,s.RowVersion,1,1,1)]),f.Admin,default);
        var line=Assert.Single((await Progress(f,root)).RootLines);Assert.Equal(3,line.RemainingQuantity);Assert.Equal(1,line.OrganizedQuantity);Assert.Equal(2,line.AtWarehouseQuantity);
        await f.Sql($"UPDATE request_stops SET address='Different destination fixture' WHERE request_id={draft.RequestId} AND stop_type='DELIVERY'");
        Assert.Contains("WarehouseSourceNeedsReview",(await Progress(f,root)).Issues);
        draft=await ops.ReadAsync(draft.RequestId,default);
        await Assert.ThrowsAsync<ConflictException>(()=>ops.ReadyAsync(draft.RequestId,new(draft.RowVersion,Guid.NewGuid()),f.Admin,default));
        await ops.CancelAsync(draft.RequestId,new(draft.RowVersion,Guid.NewGuid(),"Synthetic cancellation"),f.Admin,default);line=Assert.Single((await Progress(f,root)).RootLines);Assert.Equal(3,line.AtWarehouseQuantity);Assert.Equal(3,line.RemainingQuantity);
        Assert.Contains((await Progress(f,root)).Executions,e=>e.RequestId==draft.RequestId&&e.RequestStatus=="CANCELLED");
        var next=await Supplement(f,trip);await FulfillmentRun(f,next.Trip,3);await CloseOperationally(f,next.Trip);
        var fulfilled=await Progress(f,root);Assert.True(fulfilled.TransportCompleted);Assert.Contains(fulfilled.Executions,e=>e.RequestId==draft.RequestId&&e.RequestStatus=="CANCELLED");
        var bad=await f.Id($"INSERT INTO transport_requests(request_code,customer_id,parent_request_id,request_type,source_type,status,created_by_account_id) SELECT 'CYCLE-FIXTURE',customer_id,request_id,'REDELIVERY','MANUAL','DRAFT',{f.Admin} FROM transport_requests WHERE request_id={root} RETURNING request_id");
        await f.Sql($"UPDATE transport_requests SET parent_request_id=request_id WHERE request_id={bad}");var unknown=await Progress(f,bad);Assert.Null(unknown.RootRequestId);Assert.Contains("InvalidRootChain",unknown.Issues);Assert.False(unknown.CanAssessFinalCollection);
    }
    [Log31Fact] public async Task FulfillmentHttpContractsStaffScopePaginationAndBatchedReadsAgree()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10);var root=await RequestFor(f,trip);f.Clock.Now=f.Day.AddHours(2);await FulfillmentRun(f,trip,7);await CloseOperationally(f,trip);
        await using var app=new TripExecutionApiFactory();using var http=app.CreateClient();http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",await app.TokenAsync(f.Admin));
        var progress=(await http.GetFromJsonAsync<RequestFulfillment>($"/api/transport-requests/{root}/fulfillment"))!;
        var contracts=(await http.GetFromJsonAsync<ContractPage>("/api/contracts?page=1"))!;var contract=contracts.Items.Single(c=>c.RequestId==root);Assert.Equal(progress.Basis,contract.Fulfillment!.Basis);Assert.Equal("ACTIVE",contract.Status);Assert.True(contract.ValidPaidAmount>0);Assert.Equal("IN_PROGRESS",contract.Fulfillment.RootStatus);
        var detail=(await http.GetFromJsonAsync<ContractDetail>($"/api/contracts/{contract.Id}"))!;Assert.Equal(progress.Basis,detail.Contract.Fulfillment!.Basis);
        var counter=new ListSqlCounter();await using var measured=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(Connection).AddInterceptors(counter).Options);
        var reader=new TransportRequestReadService(measured,f.Clock);await reader.GetPageAsync(new(){Page=1,PageSize=1});var small=counter.Count;counter.Count=0;await reader.GetPageAsync(new(){Page=1,PageSize=100});Assert.Equal(small,counter.Count);Assert.InRange(small,1,3);
        var otherRoot=await f.Db.TransportRequests.AsNoTracking().Where(r=>r.RequestType==TransportRequestType.Normal&&r.Id!=root).Select(r=>r.Id).FirstAsync();counter.Count=0;
        var batch=await new RequestFulfillmentService(measured,f.Clock).ReadManyAsync([root,otherRoot]);Assert.Equal(2,batch.Count);Assert.Equal(progress.Basis,batch[root].Basis);Assert.Equal(2,counter.Count);
        http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",await app.TokenAsync(f.DriverAccount));Assert.Equal(HttpStatusCode.Forbidden,(await http.GetAsync($"/api/transport-requests/{root}/fulfillment")).StatusCode);
        var staff=await f.Id("INSERT INTO accounts(username,password_hash,role,status,must_change_password) VALUES ('fulfillment-staff',repeat('x',60),'STAFF','ACTIVE',false) RETURNING account_id");
        var scoped=new RequestFulfillmentService(f.Db,f.Clock,new FulfillmentStaff(staff));await Assert.ThrowsAsync<NotFoundException>(()=>scoped.ReadAsync(root));
        await f.Sql($"UPDATE transport_requests SET created_by_account_id={staff} WHERE request_id={root}");Assert.Equal(root,(await scoped.ReadAsync(root)).RootRequestId);
        await Assert.ThrowsAsync<NotFoundException>(()=>scoped.ReadManyAsync([root,otherRoot]));
        await Assert.ThrowsAsync<ForbiddenException>(()=>scoped.ReconcileAsync(root,new(progress.RequestRowVersion,Guid.NewGuid(),progress.Basis,"Fixture"),staff));
    }
    private sealed record FulfillmentStaff(long Id):Logistics.Application.Staff.IStaffWorkflowActor
    {public long? AccountId=>Id;public AccountRole? Role=>AccountRole.Staff;}

    [Log31Fact] public async Task FulfillmentFullQuantityWithMissingKilogramsNeedsReviewAndCannotComplete()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10);var root=await RequestFor(f,trip);f.Clock.Now=f.Day.AddHours(2);
        await FulfillmentRun(f,trip,10,deliveredWeight:9,collectedWeight:9);await CloseOperationally(f,trip);
        var p=await Progress(f,root);var line=Assert.Single(p.RootLines);Assert.Equal(0,line.RemainingQuantity);Assert.Equal(1,line.RemainingWeightKg);
        Assert.Equal("IN_PROGRESS",p.RootStatus);Assert.Contains("QuantityWeightEvidenceNeedsReview",p.Issues);Assert.False(p.CanAssessFinalCollection);
    }

    [Log31Fact] public async Task FulfillmentConcurrentAdminCloseReplaysUnderOneRootWithoutDuplicateAudit()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10);var root=await RequestFor(f,trip);f.Clock.Now=f.Day.AddHours(2);await FulfillmentRun(f,trip,10);
        var check=await new TripOperationsService(f.Db,f.Clock,TestDepot).CheckAsync(trip,default);var command=new ExecutionCommand(check.RowVersion,Guid.NewGuid());
        async Task Close()
        {
            await using var c=await Logistics.IntegrationTests.Support.Log31PostgreSql.OpenVerifiedAsync();await using var db=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(c).Options);
            await new TripOperationsService(db,f.Clock,TestDepot).CompleteAsync(trip,command,f.Admin,default);
        }
        await using(var held=await f.Connection.BeginTransactionAsync())
        {
            await new NpgsqlCommand($"SELECT 1 FROM transport_requests WHERE request_id={root} FOR UPDATE",f.Connection,held).ExecuteScalarAsync();
            var a=Close();var b=Close();await Task.Delay(150);Assert.False(a.IsCompleted);Assert.False(b.IsCompleted);await held.CommitAsync();await Task.WhenAll(a,b);
        }
        Assert.True((await Progress(f,root)).TransportCompleted);Assert.Equal(1,await f.Db.AuditLogs.CountAsync(a=>a.EntityId==trip&&a.Action=="TRIP_OPERATIONALLY_COMPLETED"));
        Assert.Equal(3,await f.Db.AuditLogs.CountAsync(a=>a.EntityId==root&&a.Action=="REQUEST_FULFILLMENT_STATUS"));
    }
    [Log31Fact] public async Task FulfillmentUpgradeKeepsInconsistentWarehouseEvidenceAndBlocksFalseCompletion()
    {
        await using var f=await ReturnSourceFixture.CreateAsync(beforeWarehouseBalance:true);var trip=await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10);var root=await RequestFor(f,trip);f.Clock.Now=f.Day.AddHours(2);
        await FulfillmentRun(f,trip,7);await CloseOperationally(f,trip);var ops=new TripOperationsService(f.Db,f.Clock,TestDepot);var s=Assert.Single(await ops.SourcesAsync(default));
        var draft=await ops.CreateAsync(new(Guid.NewGuid(),root,[new(s.ItemId,s.RowVersion,1,1,1)],PickupContactName:"Warehouse",PickupContactPhone:"0901234567"),f.Admin,default);
        await f.Sql($"UPDATE cargo_lots SET quantity=3,weight_kg=2 WHERE request_id={draft.RequestId}; UPDATE transport_requests SET status='COMPLETED' WHERE request_id={root}");
        var catalog=new MigrationCatalog();
        var boundary=Assert.Single(catalog.Scripts,s=>s.Name=="20261203_180000_LOG_33_warehouse_reservation_balance.sql");
        foreach(var script in catalog.Scripts.SkipWhile(s=>s.Name!=boundary.Name))await f.ApplyAsync(script);
        var p=await Progress(f,root);Assert.Contains("WarehouseSourceNeedsReview",p.Issues);Assert.False(p.CanAssessFinalCollection);Assert.Equal("COMPLETED",p.RootStatus);
        Assert.Equal(3,(await ops.ReadAsync(draft.RequestId,default)).Items![0].Quantity);
        await Assert.ThrowsAsync<ConflictException>(()=>new RequestFulfillmentService(f.Db,f.Clock).ReconcileAsync(root,new(p.RequestRowVersion,Guid.NewGuid(),p.Basis,"Incomplete source"),f.Admin));
        await ops.ResizeAsync(draft.RequestId,new(draft.RowVersion,Guid.NewGuid(),[new(s.ItemId,s.RowVersion,1,1,1)]),f.Admin,default);
        p=await Progress(f,root);Assert.Empty(p.Issues);Assert.Equal("IN_PROGRESS",p.RootStatus);Assert.Equal(3,Assert.Single(p.RootLines).RemainingQuantity);
    }
}

public sealed partial class TripExecutionPostgreSqlTests
{
    private static async Task<(string Status,long Version,int Audits,int Commands)> ReconcileState(ReturnSourceFixture f,long request)
    {
        var row=await f.Db.TransportRequests.AsNoTracking().SingleAsync(r=>r.Id==request);
        return(row.Status.ToString(),row.RowVersion,await f.Db.AuditLogs.CountAsync(),await f.Db.IdempotencyRequests.CountAsync());
    }

    [Log31Fact]
    public async Task FulfillmentReconcileLockTimeoutIs409AndSameCommandSucceedsAfterReleaseWithoutDuplicateWrites()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();
        var request=await RequestFor(f,await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10));
        var progress=await Progress(f,request);
        var command=new ReconcileRequestFulfillment(progress.RequestRowVersion,Guid.NewGuid(),progress.Basis,"Kiểm tra cạnh tranh bằng dữ liệu tổng hợp");
        var before=await ReconcileState(f,request);
        await using var app=new TripExecutionApiFactory();using var http=app.CreateClient();
        http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",await app.TokenAsync(f.Admin));
        var path=$"/api/transport-requests/{request}/fulfillment/reconcile";
        await using(var held=await f.Connection.BeginTransactionAsync())
        {
            await new NpgsqlCommand($"SELECT 1 FROM transport_requests WHERE request_id={request} FOR UPDATE",f.Connection,held).ExecuteScalarAsync();
            var response=await http.PostAsJsonAsync(path,command);
            Assert.Equal(HttpStatusCode.Conflict,response.StatusCode);
            var error=await response.Content.ReadAsStringAsync();
            Assert.Contains("tải lại",System.Text.RegularExpressions.Regex.Unescape(error));
            Assert.DoesNotContain("55P03",error);Assert.DoesNotContain("Npgsql",error);
            await held.RollbackAsync();
        }
        Assert.Equal(before,await ReconcileState(f,request));
        Assert.Null(f.Db.Database.CurrentTransaction);
        var fresh=(await http.GetFromJsonAsync<RequestFulfillment>($"/api/transport-requests/{request}/fulfillment"))!;
        Assert.Equal(command.Basis,fresh.Basis);Assert.Equal(command.RowVersion,fresh.RequestRowVersion);
        // No commit occurred: the same command can be deliberately confirmed after re-reading.
        Assert.Equal(HttpStatusCode.OK,(await http.PostAsJsonAsync(path,command)).StatusCode);
        var committed=await ReconcileState(f,request);
        Assert.Equal(before.Audits+1,committed.Audits);Assert.Equal(before.Commands+1,committed.Commands);
        Assert.Equal(HttpStatusCode.OK,(await http.PostAsJsonAsync(path,command)).StatusCode);
        Assert.Equal(committed,await ReconcileState(f,request));
        Assert.Equal(1,await f.Db.IdempotencyRequests.CountAsync(i=>i.IdempotencyKey==command.CommandId.ToString("N")));
    }

    [Log31Fact]
    public async Task FulfillmentReconcileWrappedWriteConflictsRollbackAndUnrelatedDatabaseErrorStays500()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();
        var request=await RequestFor(f,await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10));
        await using var app=new TripExecutionApiFactory();using var http=app.CreateClient();
        http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",await app.TokenAsync(f.Admin));
        var path=$"/api/transport-requests/{request}/fulfillment/reconcile";
        foreach(var code in new[]{"55P03","40P01","40001","23514"})
        {
            var p=await Progress(f,request);
            var command=new ReconcileRequestFulfillment(p.RequestRowVersion,Guid.NewGuid(),p.Basis,"Synthetic write conflict");
            var before=await ReconcileState(f,request);
            // Exercise real PostgreSQL transaction failure at EF SaveChanges (wrapped in DbUpdateException).
            // These codes are injected deterministically, not a claim of scheduling a natural deadlock.
            await f.Sql($"CREATE FUNCTION reconcile_write_failure() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN IF NEW.action=''REQUEST_FULFILLMENT_RECONCILED'' THEN RAISE EXCEPTION ''synthetic regression'' USING ERRCODE=''{code}''; END IF; RETURN NEW; END'; CREATE TRIGGER reconcile_write_failure BEFORE INSERT ON audit_logs FOR EACH ROW EXECUTE FUNCTION reconcile_write_failure()");
            try
            {
                var response=await http.PostAsJsonAsync(path,command);
                Assert.Equal(code=="23514"?HttpStatusCode.InternalServerError:HttpStatusCode.Conflict,response.StatusCode);
                Assert.Equal(before,await ReconcileState(f,request));
                Assert.False(await f.Db.IdempotencyRequests.AnyAsync(i=>i.IdempotencyKey==command.CommandId.ToString("N")));
            }
            finally{await f.Sql("DROP TRIGGER reconcile_write_failure ON audit_logs; DROP FUNCTION reconcile_write_failure()");}
            Assert.Equal(HttpStatusCode.OK,(await http.PostAsJsonAsync(path,command)).StatusCode);
            var committed=await ReconcileState(f,request);
            Assert.Equal(HttpStatusCode.OK,(await http.PostAsJsonAsync(path,command)).StatusCode);
            Assert.Equal(committed,await ReconcileState(f,request));
        }
    }

    [Log31Fact]
    public async Task FulfillmentReadForUpdateContractLockConflictRequiresCallerRollbackThenRecovers()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();
        var request=await RequestFor(f,await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10));
        var contract=(await Progress(f,request)).CurrentContractId;Assert.NotNull(contract);
        await using var connection=await Logistics.IntegrationTests.Support.Log31PostgreSql.OpenVerifiedAsync();
        await using var db=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(connection).Options);
        var service=new RequestFulfillmentService(db,f.Clock);
        await using(var held=await f.Connection.BeginTransactionAsync())
        {
            await new NpgsqlCommand($"SELECT 1 FROM contracts WHERE contract_id={contract} FOR UPDATE",f.Connection,held).ExecuteScalarAsync();
            await using(var tx=await db.Database.BeginTransactionAsync())
            {
                var error=await Assert.ThrowsAsync<ConflictException>(()=>service.ReadForUpdateAsync(request));
                Assert.Equal("55P03",Assert.IsType<PostgresException>(error.InnerException).SqlState);
                await tx.RollbackAsync(); // The caller owns this transaction, including failure cleanup.
            }
            await held.RollbackAsync();
        }
        Assert.Null(db.Database.CurrentTransaction);
        await using var retry=await db.Database.BeginTransactionAsync();
        Assert.Equal(request,(await service.ReadForUpdateAsync(request)).RequestId);
        await retry.RollbackAsync();
    }

    [Log31Fact]
    public async Task FulfillmentReconcileHttpValidationVersionBasisAndPermissionsRemainEnforced()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();
        var request=await RequestFor(f,await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10));
        var p=await Progress(f,request);var before=await ReconcileState(f,request);
        var valid=new ReconcileRequestFulfillment(p.RequestRowVersion,Guid.NewGuid(),p.Basis,"Synthetic validation");
        await using var app=new TripExecutionApiFactory();using var http=app.CreateClient();
        var path=$"/api/transport-requests/{request}/fulfillment/reconcile";
        http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",await app.TokenAsync(f.DriverAccount));
        Assert.Equal(HttpStatusCode.Forbidden,(await http.PostAsJsonAsync(path,valid)).StatusCode);
        http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",await app.TokenAsync(f.Admin));
        foreach(var bad in new[]{valid with{CommandId=Guid.Empty},valid with{Basis=" "},valid with{Reason=" "},valid with{Reason=new string('x',1001)}})
            Assert.Equal(HttpStatusCode.BadRequest,(await http.PostAsJsonAsync(path,bad)).StatusCode);
        foreach(var stale in new[]{valid with{RowVersion=p.RequestRowVersion+1},valid with{Basis="stale-basis"}})
            Assert.Equal(HttpStatusCode.Conflict,(await http.PostAsJsonAsync(path,stale)).StatusCode);
        // Preserve P1240 and reject malformed root evidence without any partial command.
        var malformed=await f.Id($"INSERT INTO transport_requests(request_code,customer_id,parent_request_id,request_type,source_type,status,created_by_account_id) SELECT 'RECONCILE-CYCLE',customer_id,request_id,'REDELIVERY','MANUAL','DRAFT',{f.Admin} FROM transport_requests WHERE request_id={request} RETURNING request_id");
        await f.Sql($"UPDATE transport_requests SET parent_request_id=request_id WHERE request_id={malformed}");
        Assert.Equal(HttpStatusCode.Conflict,(await http.PostAsJsonAsync($"/api/transport-requests/{malformed}/fulfillment/reconcile",valid)).StatusCode);
        var after=await ReconcileState(f,request);Assert.Equal(before.Audits,after.Audits);Assert.Equal(before.Commands,after.Commands);
    }
}

public sealed partial class TripExecutionPostgreSqlTests
{
    [Log31Fact]
    public async Task FulfillmentDispatchAssignmentIsAtomicAndAuditedAndKeepsSavedPlanCurrent()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var seed=await TripExecutionSeed.CreateAsync(f.Connection);
        var start=f.Day.AddHours(2);var service=new TripManagementService(f.Db,f.Clock);
        Assert.Equal(TransportRequestStatus.ReadyForDispatch,(await f.Db.TransportRequests.AsNoTracking().SingleAsync(r=>r.Id==seed.Request)).Status);
        var created=await service.CreateAsync(new(seed.Request,start,start.AddHours(1),true,"Synthetic agreed start"),f.Admin,default);
        Assert.Equal("READY_FOR_DISPATCH",(await Progress(f,seed.Request)).RootStatus);
        var preview=await f.Planning.PreviewTripAsync(created.Trip.Id,default);
        await f.Planning.ApplyAsync(created.Trip.Id,new(created.Trip.RowVersion,preview.Basis,start),f.Admin,default);
        f.Db.ChangeTracker.Clear();var trip=await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==created.Trip.Id);
        var tracked=await f.Db.TransportRequests.SingleAsync(r=>r.Id==seed.Request);
        var candidate=(await f.Planning.CandidatesAsync(trip.Id,default)).Single(c=>c.DriverId==f.Driver);Assert.Equal("Eligible",candidate.Outcome);
        var assign=new DirectAssignmentService(f.Db,f.Clock,f.Planning);
        await Assert.ThrowsAsync<ForbiddenException>(()=>assign.AssignAsync(trip.Id,f.Driver,f.DriverAccount,trip.RowVersion,trip.PlanningBasis!,candidate.ChainBasis!,default));
        await Assert.ThrowsAsync<ConflictException>(()=>assign.AssignAsync(trip.Id,f.Driver,f.Admin,trip.RowVersion-1,trip.PlanningBasis!,candidate.ChainBasis!,default));
        var auditCount=await f.Db.AuditLogs.CountAsync();
        await f.Sql("CREATE FUNCTION dispatch_audit_failure() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN IF NEW.action=''REQUEST_FULFILLMENT_STATUS'' THEN RAISE EXCEPTION ''synthetic dispatch rollback''; END IF; RETURN NEW; END'; CREATE TRIGGER dispatch_audit_failure BEFORE INSERT ON audit_logs FOR EACH ROW EXECUTE FUNCTION dispatch_audit_failure()");
        try
        {
            await Assert.ThrowsAsync<PostgresException>(()=>assign.AssignAsync(trip.Id,f.Driver,f.Admin,trip.RowVersion,trip.PlanningBasis!,candidate.ChainBasis!,default));
            f.Db.ChangeTracker.Clear();
            Assert.Equal("READY_FOR_DISPATCH",(await Progress(f,seed.Request)).RootStatus);
            Assert.False(await f.Db.TripAssignments.AnyAsync(a=>a.TripId==trip.Id));Assert.Equal(auditCount,await f.Db.AuditLogs.CountAsync());
            Assert.Equal(trip.RowVersion,(await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip.Id)).RowVersion);
        }
        finally{await f.Sql("DROP TRIGGER dispatch_audit_failure ON audit_logs;DROP FUNCTION dispatch_audit_failure()");}
        tracked=await f.Db.TransportRequests.SingleAsync(r=>r.Id==seed.Request);
        await assign.AssignAsync(trip.Id,f.Driver,f.Admin,trip.RowVersion,trip.PlanningBasis!,candidate.ChainBasis!,default);
        var dispatched=await Progress(f,seed.Request);Assert.Equal("DISPATCHED",dispatched.RootStatus);Assert.True(dispatched.RootDispatched);Assert.False(dispatched.RootStarted);
        Assert.Equal(TransportRequestStatus.Dispatched,tracked.Status);Assert.Equal(dispatched.RootRowVersion,tracked.RowVersion);
        Assert.False(dispatched.CanAssessFinalCollection);Assert.True((await f.Planning.ReadTripPlanAsync(trip.Id,default)).IsCurrent);
        var committedAudits=await f.Db.AuditLogs.CountAsync();
        await Assert.ThrowsAsync<BadRequestException>(()=>assign.AssignAsync(trip.Id,f.Driver,f.Admin,trip.RowVersion,trip.PlanningBasis!,candidate.ChainBasis!,default));
        Assert.Equal(1,await f.Db.TripAssignments.CountAsync(a=>a.TripId==trip.Id));Assert.Equal(committedAudits,await f.Db.AuditLogs.CountAsync());
        Assert.Equal("P1240",(await Assert.ThrowsAsync<PostgresException>(()=>f.Sql($"UPDATE transport_requests SET status='READY_FOR_DISPATCH' WHERE request_id={seed.Request}"))).SqlState);
        f.Clock.Now=start;await f.CommandAsync(trip.Id,"start");Assert.Equal("IN_PROGRESS",(await Progress(f,seed.Request)).RootStatus);
        Assert.True((await f.Planning.ReadTripPlanAsync(trip.Id,default)).IsCurrent);
        Assert.Equal(trip.PlanningBasis,(await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip.Id)).PlanningBasis);
    }

    [Log31Fact]
    public async Task FulfillmentDispatchUpgradePreservesHistoricalRowsAndReconcilesWithVersionBasisAndReplay()
    {
        await using var f=await ReturnSourceFixture.CreateAsync(beforeDispatched:true);
        var request=await RequestFor(f,await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10));
        var old=await Progress(f,request);Assert.Equal("READY_FOR_DISPATCH",old.RootStatus);
        var beforeAudit=await f.Db.AuditLogs.CountAsync();
        await f.ApplyAsync(new MigrationCatalog().Scripts.Single(s=>s.Name.Contains("request_dispatched_status")));
        var pending=await Progress(f,request);Assert.Equal(old.RootRowVersion,pending.RootRowVersion);Assert.Equal("READY_FOR_DISPATCH",pending.RootStatus);
        Assert.Equal(beforeAudit,await f.Db.AuditLogs.CountAsync());Assert.True(pending.RootDispatched);Assert.True(pending.NeedsStatusReconciliation);
        var input=new ReconcileRequestFulfillment(pending.RequestRowVersion,Guid.NewGuid(),pending.Basis,"Đối chiếu phân công lịch sử tổng hợp");
        var service=new RequestFulfillmentService(f.Db,f.Clock);
        await Assert.ThrowsAsync<ConflictException>(()=>service.ReconcileAsync(request,input with{RowVersion=input.RowVersion-1},f.Admin));
        await Assert.ThrowsAsync<ConflictException>(()=>service.ReconcileAsync(request,input with{Basis="old"},f.Admin));
        var result=await service.ReconcileAsync(request,input,f.Admin);Assert.Equal("DISPATCHED",result.RootStatus);Assert.False(result.NeedsStatusReconciliation);
        var audited=await f.Db.AuditLogs.CountAsync();await service.ReconcileAsync(request,input,f.Admin);Assert.Equal(audited,await f.Db.AuditLogs.CountAsync());
    }

    private static Task AddFinalReceipt(ReturnSourceFixture f,long contract)=>f.Sql($"""
        INSERT INTO payment_transactions(contract_id,purpose,status,amount_comparison_status,expected_amount,paid_amount,paid_at,provider_reference)
        SELECT c.contract_id,'FINAL_PAYMENT','SUCCESS','EXACT',c.total_amount-paid.amount,c.total_amount-paid.amount,now(),'synthetic-final-'||c.contract_id
        FROM contracts c CROSS JOIN LATERAL(SELECT COALESCE(sum(p.paid_amount),0) AS amount FROM payment_transactions p WHERE p.contract_id=c.contract_id AND p.status='SUCCESS' AND p.amount_comparison_status='EXACT' AND p.paid_amount=p.expected_amount AND p.paid_at IS NOT NULL AND p.provider_reference IS NOT NULL AND p.provider_reference<>'') paid
        WHERE c.contract_id={contract}
        """);

    [Log31Fact]
    public async Task FulfillmentPaymentBoundaryRequiresTransportAndActualReceiptsAndRollsBackWithCaller()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10);var request=await RequestFor(f,trip);
        var service=new RequestFulfillmentService(f.Db,f.Clock);var before=await Progress(f,request);var contract=before.CurrentContractId!.Value;
        var payments=await f.Db.PaymentTransactions.CountAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(()=>service.CloseAfterPaymentAsync(request,before.RootRowVersion,before.Basis,f.Admin));
        await using(var tx=await f.Db.Database.BeginTransactionAsync())
        {
            await AddFinalReceipt(f,contract);
            await Assert.ThrowsAsync<ConflictException>(()=>service.CloseAfterPaymentAsync(request,before.RootRowVersion,before.Basis,f.Admin));
            await tx.RollbackAsync();
        }
        Assert.Equal(payments,await f.Db.PaymentTransactions.CountAsync());Assert.Equal("DISPATCHED",(await Progress(f,request)).RootStatus);
        f.Clock.Now=f.Day.AddHours(2);await FulfillmentRun(f,trip,10);await CloseOperationally(f,trip);
        var done=await Progress(f,request);Assert.True(done.CanAssessFinalCollection);Assert.Equal("COMPLETED",done.RootStatus);
        await using(var tx=await f.Db.Database.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<ConflictException>(()=>service.CloseAfterPaymentAsync(request,done.RootRowVersion,done.Basis,f.Admin));
            await Assert.ThrowsAsync<ForbiddenException>(()=>service.CloseAfterPaymentAsync(request,done.RootRowVersion,done.Basis,f.DriverAccount));
            await AddFinalReceipt(f,contract);
            await Assert.ThrowsAsync<ConflictException>(()=>service.CloseAfterPaymentAsync(request,done.RootRowVersion-1,done.Basis,f.Admin));
            Assert.Equal("CLOSED",(await service.CloseAfterPaymentAsync(request,done.RootRowVersion,done.Basis,f.Admin)).RootStatus);
            await tx.RollbackAsync();
        }
        f.Db.ChangeTracker.Clear();Assert.Equal("COMPLETED",(await Progress(f,request)).RootStatus);Assert.Equal(payments,await f.Db.PaymentTransactions.CountAsync());
        Assert.False(await f.Db.AuditLogs.AnyAsync(a=>a.Action=="REQUEST_CLOSED_AFTER_PAYMENT"));
        await using(var tx=await f.Db.Database.BeginTransactionAsync())
        {
            await AddFinalReceipt(f,contract);
            Assert.Equal("CLOSED",(await service.CloseAfterPaymentAsync(request,done.RootRowVersion,done.Basis,f.Admin)).RootStatus);await tx.CommitAsync();
        }
        await using(var replay=await f.Db.Database.BeginTransactionAsync())
        {
            Assert.Equal("CLOSED",(await service.CloseAfterPaymentAsync(request,done.RootRowVersion,done.Basis,f.Admin)).RootStatus);await replay.CommitAsync();
        }
        Assert.Equal(1,await f.Db.AuditLogs.CountAsync(a=>a.Action=="REQUEST_CLOSED_AFTER_PAYMENT"));Assert.Equal(payments+1,await f.Db.PaymentTransactions.CountAsync());
        Assert.Equal(ContractStatus.Active,(await f.Db.Contracts.AsNoTracking().SingleAsync(c=>c.Id==contract)).Status);
    }
}

public sealed partial class TripExecutionPostgreSqlTests
{
    [Log31Fact]
    public async Task Log33RejectsBothOneSidedRemaindersBeforePersistingAndAllowsRetry()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();
        var trip=await f.AssignAsync(f.Day.AddHours(2),twoLots:true);f.Clock.Now=f.Day.AddHours(2);
        var p=await f.CommandAsync(trip,"start");
        foreach(var stop in p.Stops.ToArray())
        {
            p=await f.CommandAsync(trip,"arrive",stop.Id);p=await f.CommandAsync(trip,"service",stop.Id);
            await f.Sql($"INSERT INTO attachments(entity_type,entity_id,file_name,content_type,file_size_bytes,file_hash,storage_path,uploaded_by_account_id) VALUES ('TRIP_STOP',{stop.Id},'fixture.png','image/png',1,repeat('a',64),'LOG33-remainder-{stop.Id}',{f.DriverAccount})");
            var lot=stop.Cargo.Last();
            var valid=new CargoActual(stop.Cargo.First().Id,10,100,"Fixture");
            if(stop.Kind=="Pickup")
            {
                p=await f.Service.CommandAsync(f.DriverAccount,trip,"result",stop.Id,new StopResultInput(p.RowVersion,Guid.NewGuid(),[valid,new(lot.Id,10,100,"Fixture pickup")]),default);
                continue;
            }
            var audit=await f.Db.AuditLogs.CountAsync();
            await using var app=new TripExecutionApiFactory();using var client=app.CreateClient();
            client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",await app.TokenAsync(f.DriverAccount));
            foreach(var (quantity,kg) in new[]{(10,90),(6,100)})
            {
                var rejected=new StopResultInput(p.RowVersion,Guid.NewGuid(),[valid,new(lot.Id,quantity,kg,"Fixture delivery")]);
                var error=await Assert.ThrowsAsync<BadRequestException>(()=>f.Service.CommandAsync(f.DriverAccount,trip,"result",stop.Id,rejected,default));
                Assert.Contains(lot.Code,error.Message);
                using var response=await client.PostAsJsonAsync($"/api/trip-execution/{trip}/stops/{stop.Id}/result",rejected);
                Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);
                Assert.Contains(lot.Code,await response.Content.ReadAsStringAsync());
                Assert.Equal(p.RowVersion,await f.Db.Trips.Where(t=>t.Id==trip).Select(t=>t.RowVersion).SingleAsync());
                Assert.Equal(audit,await f.Db.AuditLogs.CountAsync());
                Assert.False(await f.Db.StopCargoResults.AnyAsync(r=>r.TripStopId==stop.Id));
                var sql=await Assert.ThrowsAsync<PostgresException>(()=>f.Sql($"INSERT INTO stop_cargo_results(trip_stop_id,cargo_lot_id,expected_quantity,expected_weight_kg,actual_quantity,actual_weight_kg,result_status,note) VALUES ({stop.Id},{lot.Id},100,100,{quantity},{kg},'PARTIAL','Fixture')"));
                Assert.Equal("P3102",sql.SqlState);
            }
            var save=new StopResultInput(p.RowVersion,Guid.NewGuid(),[valid,new(lot.Id,6,60,"Fixture delivery")]);
            p=await f.Service.CommandAsync(f.DriverAccount,trip,"result",stop.Id,save,default);
            Assert.Equal(p.RowVersion,(await f.Service.CommandAsync(f.DriverAccount,trip,"result",stop.Id,save,default)).RowVersion);
            p=await f.CommandAsync(trip,"company-arrive");
            await f.Sql($"INSERT INTO attachments(entity_type,entity_id,file_name,content_type,file_size_bytes,file_hash,storage_path,uploaded_by_account_id) VALUES ('RETURN_HANDOVER',{p.Handover!.Id},'fixture.png','image/png',1,repeat('a',64),'LOG33-remainder-handover',{f.DriverAccount})");
            p=await f.Service.CommandAsync(f.DriverAccount,trip,"handover",null,new HandoverInput(p.RowVersion,Guid.NewGuid(),[new(lot.Id,4,40,"Fixture")]),default);
            Assert.Equal(40,p.Handover!.Items.Single().WeightKg);
            await f.Service.CommandAsync(f.Admin,trip,"confirm-handover",null,new HandoverInput(p.RowVersion,Guid.NewGuid(),p.Handover.Items),default);
            var operations=new TripOperationsService(f.Db,f.Clock,TestDepot);
            var check=await operations.CheckAsync(trip,default);
            await operations.CompleteAsync(trip,new(check.RowVersion,Guid.NewGuid()),f.Admin,default);
            var source=Assert.Single(await operations.SourcesAsync(default));
            Assert.Equal(40,source.AvailableWeightKg);
            await operations.CreateAsync(new(Guid.NewGuid(),source.RequestId,[new(source.ItemId,source.RowVersion,4,40,1)],PickupContactName:"Kho Fixture",PickupContactPhone:"0901234567"),f.Admin,default);
        }
    }

    [Log31Fact]
    public async Task Log33RemainderUpgradePreservesHistoricalMismatchAndBlocksCompletion()
    {
        await using var f=await ReturnSourceFixture.CreateAsync(beforeRemainder:true);
        var trip=await f.AssignAsync(f.Day.AddHours(2));f.Clock.Now=f.Day.AddHours(2);
        var p=await f.CommandAsync(trip,"start");
        var pickup=p.Stops[0];var delivery=p.Stops[1];var lot=pickup.Cargo.Single();
        async Task ServiceStop(long stop)
        {
            await f.CommandAsync(trip,"arrive",stop);
            p=await f.CommandAsync(trip,"service",stop);
            await f.Sql($"INSERT INTO attachments(entity_type,entity_id,file_name,content_type,file_size_bytes,file_hash,storage_path,uploaded_by_account_id) VALUES ('TRIP_STOP',{stop},'fixture.png','image/png',1,repeat('a',64),'LOG33-legacy-{stop}',{f.DriverAccount})");
        }
        await ServiceStop(pickup.Id);
        await f.Service.CommandAsync(f.DriverAccount,trip,"result",pickup.Id,new StopResultInput(p.RowVersion,Guid.NewGuid(),[new(lot.Id,10,100,"Fixture")]),default);
        await ServiceStop(delivery.Id);
        await f.Sql($"INSERT INTO stop_cargo_results(trip_stop_id,cargo_lot_id,expected_quantity,expected_weight_kg,actual_quantity,actual_weight_kg,result_status,note) VALUES ({delivery.Id},{lot.Id},100,100,10,90,'PARTIAL','Historical mismatch fixture')");
        await f.Sql($"UPDATE trip_stops SET status='PARTIAL',completed_at=service_started_at,failure_reason='Historical mismatch fixture' WHERE trip_stop_id={delivery.Id}");
        await f.ApplyAsync(new MigrationCatalog().Scripts.Single(s=>s.Name.Contains("cargo_remainder_consistency")));
        var operations=new TripOperationsService(f.Db,f.Clock,TestDepot);
        var check=await operations.CheckAsync(trip,default);
        Assert.Contains(check.Issues,issue=>issue.Contains(lot.Code)&&issue.Contains("không nhất quán"));
        Assert.False(check.CanComplete);
        Assert.Contains(lot.Code,(await Assert.ThrowsAsync<ConflictException>(()=>f.CommandAsync(trip,"finish"))).Message);
        Assert.Empty(await operations.SourcesAsync(default));
        Assert.Equal(90,await f.Db.StopCargoResults.Where(r=>r.TripStopId==delivery.Id).Select(r=>r.ActualWeightKg).SingleAsync());
    }

    private sealed class ListSqlCounter : DbCommandInterceptor
    {
        public int Count;
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken=default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }
    }

    [Log31Fact]
    public async Task Log33TripListUsesFourQueriesAtOneAndTwelveTripsAndMatchesDetail()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();
        var trip=await f.AssignAsync(f.Day.AddHours(2));f.Clock.Now=f.Day.AddHours(2);await f.CompleteAsync(trip);
        var counter=new ListSqlCounter();
        await using var db=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(Connection).AddInterceptors(counter).Options);
        var management=new TripManagementService(db,f.Clock);
        var first=Assert.Single(await management.ListAsync(default));
        Assert.Equal(4,counter.Count);
        Assert.Equal("None",first.DeliveryOutcome);Assert.NotNull(first.PerformedDriverName);Assert.True(first.HasAssignmentHistory);
        for(var i=0;i<11;i++)
        {
            var seed=await TripExecutionSeed.CreateAsync(f.Connection);
            await f.Sql($"INSERT INTO trips(trip_code,request_id,planned_start_at) VALUES ('{seed.Code}-list',{seed.Request},'{f.Day.AddHours(4):O}')");
        }
        counter.Count=0;
        var rows=await management.ListAsync(default);
        Assert.Equal(12,rows.Count);Assert.Equal(4,counter.Count);
        Assert.All(rows.Where(r=>r.Id!=trip),r=>{Assert.Equal("Unknown",r.DeliveryOutcome);Assert.False(r.HasAssignmentHistory);});
        output.WriteLine("TripManagementService.ListAsync: 4 SQL queries at 1 trip; 4 SQL queries at 12 trips.");
        foreach(var row in rows)
        {
            var detail=(await management.GetAsync(row.Id,default)).Trip;
            Assert.Equal(detail.DeliveryOutcome,row.DeliveryOutcome);
            Assert.Equal(detail.PerformedDriverName,row.PerformedDriverName);
            Assert.Equal(detail.WorkCompletedAt,row.WorkCompletedAt);
            Assert.Equal(detail.HasAssignmentHistory,row.HasAssignmentHistory);
        }
        var staffId=await f.Id("INSERT INTO accounts(username,password_hash,role,status,must_change_password) VALUES ('LOG33-list-staff',repeat('x',60),'STAFF','ACTIVE',false) RETURNING account_id");
        await f.Sql($"UPDATE transport_requests SET created_by_account_id={staffId} WHERE request_id={first.RequestId}");
        counter.Count=0;
        var staffManagement=new TripManagementService(db,f.Clock,new ListStaff(staffId));
        Assert.Equal(trip,Assert.Single(await staffManagement.ListAsync(default)).Id);
        Assert.Equal(1,counter.Count);
        await Assert.ThrowsAsync<NotFoundException>(()=>staffManagement.GetAsync(rows.First(r=>r.Id!=trip).Id,default));
    }

    private sealed record ListStaff(long Id):Logistics.Application.Staff.IStaffWorkflowActor
    {
        public long? AccountId=>Id;
        public AccountRole? Role=>AccountRole.Staff;
    }
    [Log31Fact]public async Task Log33ZeroPickupCloseIsOperationalOnlyAndReplayDoesNotDuplicateAudit()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await f.AssignAsync(f.Day.AddHours(2));f.Clock.Now=f.Day.AddHours(2);
        var progress=await f.CompleteAsync(trip);f.Db.ChangeTracker.Clear();var service=new TripOperationsService(f.Db,f.Clock,TestDepot);
        var check=await service.CheckAsync(trip,default);Assert.Empty(check.Issues);Assert.Equal("None",check.DeliveryOutcome);Assert.Equal("Source driver",check.PerformedDriverName);
        var sqlClose=await Assert.ThrowsAsync<PostgresException>(()=>f.Sql($"UPDATE trips SET status='COMPLETED',completed_at=clock_timestamp() WHERE trip_id={trip}"));Assert.Equal("P0001",sqlClose.SqlState);
        var command=new ExecutionCommand(check.RowVersion,Guid.NewGuid());var closed=await service.CompleteAsync(trip,command,f.Admin,default);
        Assert.Equal(progress.WorkCompletedAt,closed.WorkCompletedAt);Assert.NotNull(closed.CompletedAt);Assert.Equal(f.Admin,closed.CompletedByAccountId);
        await service.CompleteAsync(trip,command,f.Admin,default);Assert.Equal(1,await f.Db.AuditLogs.CountAsync(a=>a.EntityId==trip&&a.Action=="TRIP_OPERATIONALLY_COMPLETED"));
        Assert.Empty(await f.Db.TripReconciliations.Where(r=>r.TripId==trip).ToListAsync());
        await Assert.ThrowsAsync<ConflictException>(()=>service.CompleteAsync(trip,new(check.RowVersion,Guid.NewGuid()),f.Admin,default));
        await Assert.ThrowsAsync<ForbiddenException>(()=>service.CompleteAsync(trip,command,f.DriverAccount,default));
        var read=await f.Service.ReadAsync(f.DriverAccount,trip,default);Assert.Equal("Completed",read.Status);Assert.Equal("None",read.DeliveryOutcome);Assert.True(read.DepotReturn!.CanStart);
    }
    [Log31Fact]public async Task Log33PartialWarehouseReservationReadyCreateAndCancellationStayConsistent()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await f.AssignAsync(f.Day.AddHours(2));f.Clock.Now=f.Day.AddHours(2);
        var p=await Partial(f,trip);f.Db.ChangeTracker.Clear();var service=new TripOperationsService(f.Db,f.Clock,TestDepot);
        var blocked=await service.CheckAsync(trip,default);Assert.NotEmpty(blocked.Issues);Assert.Equal("Partial",blocked.DeliveryOutcome);
        var source=(await service.SourcesAsync(default)).Single();Assert.Equal("HandedOver",source.Status);Assert.Equal(4,source.WeightKg);
        Assert.Null(source.ConfirmedQuantity);Assert.Equal(0,source.AvailableQuantity);
        var denied=new CreateRedelivery(Guid.NewGuid(),source.RequestId,[new(source.ItemId,source.RowVersion,2,2,1)],PickupContactName:"Fixture depot contact",PickupContactPhone:"0901234567");
        await Assert.ThrowsAsync<ConflictException>(()=>service.CreateAsync(denied,f.Admin,default));f.Db.ChangeTracker.Clear();
        p=await f.Service.CommandAsync(f.Admin,trip,"confirm-handover",null,new HandoverInput(p.RowVersion,Guid.NewGuid(),p.Handover!.Items),default);
        f.Db.ChangeTracker.Clear();source=(await service.SourcesAsync(default)).Single();var input=new CreateRedelivery(Guid.NewGuid(),source.RequestId,[new(source.ItemId,source.RowVersion,2,2,1)],PickupContactName:"Fixture depot contact",PickupContactPhone:"0901234567");
        var draft=await service.CreateAsync(input,f.Admin,default);var replay=await service.CreateAsync(input,f.Admin,default);Assert.Equal(draft.RequestId,replay.RequestId);
        source=(await service.SourcesAsync(default)).Single();Assert.Equal(2,source.AvailableQuantity);Assert.Equal(2,source.AvailableWeightKg);
        var resize=new ResizeRedelivery(draft.RowVersion,Guid.NewGuid(),[new(source.ItemId,source.RowVersion,1,1,1)]);
        var oldVersion=draft.RowVersion;draft=await service.ResizeAsync(draft.RequestId,resize,f.Admin,default);await service.ResizeAsync(draft.RequestId,resize,f.Admin,default);
        Assert.Equal(3,(await service.SourcesAsync(default)).Single().AvailableQuantity);
        await Assert.ThrowsAsync<ConflictException>(()=>service.ResizeAsync(draft.RequestId,resize with{CommandId=Guid.NewGuid(),RowVersion=oldVersion},f.Admin,default));
        var cancel=new RedeliveryAction(draft.RowVersion,Guid.NewGuid(),"Customer postponed before execution");await service.CancelAsync(draft.RequestId,cancel,f.Admin,default);await service.CancelAsync(draft.RequestId,cancel,f.Admin,default);Assert.Equal(4,(await service.SourcesAsync(default)).Single().AvailableQuantity);
        var next=await service.CreateAsync(input with{CommandId=Guid.NewGuid()},f.Admin,default);var ready=await service.ReadyAsync(next.RequestId,new(next.RowVersion,Guid.NewGuid()),f.Admin,default);
        var management=new TripManagementService(f.Db,f.Clock);Assert.Contains(await management.EligibleRequestsAsync(default),r=>r.Id==ready.RequestId);
        var preview=await management.PreviewAsync(ready.RequestId,default);Assert.Equal(source.RequestId,(await f.Db.TransportRequests.AsNoTracking().SingleAsync(r=>r.Id==ready.RequestId)).ParentRequestId);
        var created=await management.CreateAsync(new(ready.RequestId,f.Clock.Now.AddHours(2),f.Clock.Now.AddHours(3),true,"Agreed new time"),f.Admin,default);Assert.Equal("WaitingAssignment",created.Trip.Status);Assert.Null(created.Trip.CurrentDriverId);
        await Assert.ThrowsAsync<ConflictException>(()=>management.CreateAsync(new(ready.RequestId,f.Clock.Now.AddHours(2),f.Clock.Now.AddHours(3),true,"Agreed"),f.Admin,default));
        var closedCheck=await service.CheckAsync(trip,default);Assert.Empty(closedCheck.Issues);await service.CompleteAsync(trip,new(closedCheck.RowVersion,Guid.NewGuid()),f.Admin,default);
        Assert.Equal("Partial",(await service.CheckAsync(trip,default)).DeliveryOutcome);Assert.Equal(2,(await service.SourcesAsync(default)).Single().AvailableQuantity);
        Assert.Equal(2,preview.CargoLots.Single().Quantity);
        f.Db.ChangeTracker.Clear();var plan=await f.Planning.PreviewTripAsync(created.Trip.Id,default);
        await f.Planning.ApplyAsync(created.Trip.Id,new(created.Trip.RowVersion,plan.Basis,f.Clock.Now.AddHours(2)),f.Admin,default);
        var row=await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==created.Trip.Id);var candidate=(await f.Planning.CandidatesAsync(row.Id,default)).Single(c=>c.DriverId==f.Driver);
        Assert.True(candidate.Outcome=="Eligible",System.Text.Json.JsonSerializer.Serialize(candidate));await new DirectAssignmentService(f.Db,f.Clock,f.Planning).AssignAsync(row.Id,f.Driver,f.Admin,row.RowVersion,row.PlanningBasis!,candidate.ChainBasis!,default);
        var latestRequest=await service.ReadAsync(ready.RequestId,default);await Assert.ThrowsAsync<ConflictException>(()=>service.CancelAsync(ready.RequestId,new(latestRequest.RowVersion,Guid.NewGuid(),"Cannot release current assignment"),f.Admin,default));
        f.Clock.Now=f.Clock.Now.AddHours(2);var child=await Partial(f,row.Id,1,2);
        child=await f.Service.CommandAsync(f.Admin,row.Id,"confirm-handover",null,new HandoverInput(child.RowVersion,Guid.NewGuid(),child.Handover!.Items),default);f.Db.ChangeTracker.Clear();
        latestRequest=await service.ReadAsync(ready.RequestId,default);await Assert.ThrowsAsync<ConflictException>(()=>service.CancelAsync(ready.RequestId,new(latestRequest.RowVersion,Guid.NewGuid(),"Cannot release executed cargo"),f.Admin,default));
        var allSources=await service.SourcesAsync(default);Assert.Equal(3,allSources.Sum(s=>s.AvailableQuantity));var second=allSources.Single(s=>s.TripId==row.Id);
        var grandchild=await service.CreateAsync(new(Guid.NewGuid(),second.RequestId,[new(second.ItemId,second.RowVersion,1,1,1)],PickupContactName:"Depot contact fixture",PickupContactPhone:"0901234567"),f.Admin,default);
        await service.ReadyAsync(grandchild.RequestId,new(grandchild.RowVersion,Guid.NewGuid()),f.Admin,default);Assert.Equal("Partial",(await service.CheckAsync(trip,default)).DeliveryOutcome);
    }
    [Log31Fact]public async Task Log33WarehouseQuantityAndWeightCannotBeOverreservedBySqlOrConcurrentAdmins()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await f.AssignAsync(f.Day.AddHours(2));f.Clock.Now=f.Day.AddHours(2);var p=await Partial(f,trip);
        await f.Service.CommandAsync(f.Admin,trip,"confirm-handover",null,new HandoverInput(p.RowVersion,Guid.NewGuid(),p.Handover!.Items),default);f.Db.ChangeTracker.Clear();
        var service=new TripOperationsService(f.Db,f.Clock,TestDepot);var source=(await service.SourcesAsync(default)).Single();
        async Task<bool> Reserve(){await using var db=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(Connection).Options);try{await new TripOperationsService(db,f.Clock,TestDepot).CreateAsync(new(Guid.NewGuid(),source.RequestId,[new(source.ItemId,source.RowVersion,3,3,1)],PickupContactName:"Fixture depot contact",PickupContactPhone:"0901234567"),f.Admin,default);return true;}catch(Exception e) when(e is DbUpdateException or ConflictException){return false;}}
        var results=await Task.WhenAll(Reserve(),Reserve());Assert.Single(results,r=>r);source=(await service.SourcesAsync(default)).Single();Assert.Equal(1,source.AvailableQuantity);Assert.Equal(1,source.AvailableWeightKg);
        var claimed=await f.Db.CargoLots.AsNoTracking().SingleAsync(c=>c.OriginCargoLotId!=null);
        Assert.Equal("P0001",(await Assert.ThrowsAsync<PostgresException>(()=>f.Sql($"UPDATE cargo_lots SET weight_kg=5 WHERE cargo_lot_id={claimed.Id}"))).SqlState);
        Assert.Equal("P1240",(await Assert.ThrowsAsync<PostgresException>(()=>f.Sql($"UPDATE cargo_lots SET quantity=5 WHERE cargo_lot_id={claimed.Id}"))).SqlState);
        Assert.Equal(3,await f.Db.CargoLots.AsNoTracking().Where(c=>c.Id==claimed.Id).Select(c=>c.WeightKg).SingleAsync());
        await Assert.ThrowsAnyAsync<Exception>(()=>service.CreateAsync(new(Guid.NewGuid(),source.RequestId,[new(source.ItemId,source.RowVersion,1,2,1)],PickupContactName:"Fixture depot contact",PickupContactPhone:"0901234567"),f.Admin,default));f.Db.ChangeTracker.Clear();
        Assert.Equal(1,(await service.SourcesAsync(default)).Single().AvailableQuantity);
    }
    [Log31Fact]public async Task Log33ForwardMigrationPreservesHistoricalConditionAndUnknownWeight()
    {
        await using var c=await Logistics.IntegrationTests.Support.Log31PostgreSql.OpenVerifiedAsync();await new NpgsqlCommand("DROP SCHEMA public CASCADE;CREATE SCHEMA public",c).ExecuteNonQueryAsync();
        var scripts=new MigrationCatalog().Scripts;
        var boundary=Assert.Single(scripts,s=>s.Name=="20261202_160000_LOG_33_operational_close_and_redelivery.sql");
        var history=scripts.TakeWhile(s=>s.Name!=boundary.Name).ToArray();
        foreach(var script in history){await using var tx=await c.BeginTransactionAsync();await new NpgsqlCommand(script.Sql,c,tx){CommandTimeout=90}.ExecuteNonQueryAsync();await tx.CommitAsync();}
        // An actual pre-upgrade trip can be seeded without the new EF model.
        var seed=await TripExecutionSeed.CreateAsync(c);var forward=scripts.Skip(history.Length);foreach(var script in forward){await using var tx=await c.BeginTransactionAsync();await new NpgsqlCommand(script.Sql,c,tx){CommandTimeout=90}.ExecuteNonQueryAsync();await tx.CommitAsync();}
        Assert.Equal(1L,await new NpgsqlCommand("SELECT count(*) FROM information_schema.columns WHERE table_name='return_handover_items' AND column_name='legacy_condition' AND is_nullable='YES'",c).ExecuteScalarAsync());
        Assert.Equal(1L,await new NpgsqlCommand($"SELECT count(*) FROM transport_requests WHERE request_id={seed.Request}",c).ExecuteScalarAsync());
        Assert.Equal(0L,await new NpgsqlCommand("SELECT count(*) FROM trips WHERE completed_by_account_id IS NOT NULL",c).ExecuteScalarAsync());
    }
    [Log31Fact]public async Task Log33HttpAdminReadAndWriteChecksRejectDriverStaffAndStaleVersion()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await f.AssignAsync(f.Day.AddHours(2));f.Clock.Now=f.Day.AddHours(2);await f.CompleteAsync(trip);
        await using var app=new TripExecutionApiFactory();using var enabled=app.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>s.AddSingleton<Microsoft.Extensions.Options.IOptions<Logistics.Application.Staff.StaffWorkflowOptions>>(Microsoft.Extensions.Options.Options.Create(new Logistics.Application.Staff.StaffWorkflowOptions{Enabled=true}))));using var http=enabled.CreateClient();
        var staff=await f.Id($"INSERT INTO accounts(username,password_hash,role,status,must_change_password) VALUES ('LOG33-STAFF',repeat('x',60),'STAFF','ACTIVE',false) RETURNING account_id");
        foreach(var actor in new[]{f.DriverAccount,staff}){http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",await app.TokenAsync(actor));Assert.Equal(HttpStatusCode.Forbidden,(await http.GetAsync($"/api/trip-operations/{trip}/check")).StatusCode);Assert.Equal(HttpStatusCode.Forbidden,(await http.PostAsJsonAsync($"/api/trip-operations/{trip}/complete",new ExecutionCommand(0,Guid.NewGuid()))).StatusCode);}
        http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",await app.TokenAsync(f.Admin));Assert.Equal(HttpStatusCode.OK,(await http.GetAsync($"/api/trip-operations/{trip}/check")).StatusCode);Assert.Equal(HttpStatusCode.Conflict,(await http.PostAsJsonAsync($"/api/trip-operations/{trip}/complete",new ExecutionCommand(0,Guid.NewGuid()))).StatusCode);
    }
    [Log31Fact]public async Task Log33FullDeliveryNeedsNoHandoverAndShortPickupDoesNotBecomeFull()
    {
        foreach(var collected in new[]{100m,80m}){
            await using var f=await ReturnSourceFixture.CreateAsync();var trip=await f.AssignAsync(f.Day.AddHours(2));f.Clock.Now=f.Day.AddHours(2);
            var p=await Partial(f,trip,collected,collected);Assert.Null(p.Handover);Assert.NotNull(p.WorkCompletedAt);
            var service=new TripOperationsService(f.Db,f.Clock,TestDepot);var check=await service.CheckAsync(trip,default);Assert.Empty(check.Issues);Assert.Equal(collected==100?"Full":"Partial",check.DeliveryOutcome);
            var management=new TripManagementService(f.Db,f.Clock);
            var listed=Assert.Single(await management.ListAsync(default));
            Assert.Equal(check.DeliveryOutcome,listed.DeliveryOutcome);
            Assert.Equal((await management.GetAsync(trip,default)).Trip.DeliveryOutcome,listed.DeliveryOutcome);
            Assert.Null(listed.CurrentDriverName);
            Assert.Equal(check.PerformedDriverName,listed.PerformedDriverName);
            await service.CompleteAsync(trip,new(check.RowVersion,Guid.NewGuid()),f.Admin,default);Assert.Empty(await service.SourcesAsync(default));
        }
    }
    private sealed class LegacyHandoverModel(Microsoft.EntityFrameworkCore.Infrastructure.ModelCustomizerDependencies dependencies):LegacyPreLog37Model(dependencies)
    {
        public override void Customize(ModelBuilder builder,DbContext context){base.Customize(builder,context);builder.Entity<Logistics.Domain.Entities.ReturnHandoverItem>().Ignore(i=>i.WeightKg);builder.Entity<Logistics.Domain.Entities.ReturnHandoverItem>().Property<string>("HistoricalCondition").HasColumnName("condition");}
    }
    [Log31Fact]public async Task Log33UpgradeKeepsDamagedArchiveAndRequiresSeparateMeasuredWeight()
    {
        await using var f=await ReturnSourceFixture.CreateAsync(beforeOperations:true);await f.Db.DisposeAsync();
        f.Db=new(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(Connection).AddInterceptors(f.LegacyProgress).ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCustomizer,LegacyHandoverModel>().Options);
        f.Db.SavingChanges+=(_,_)=>{foreach(var entry in f.Db.ChangeTracker.Entries<Logistics.Domain.Entities.ReturnHandoverItem>().Where(e=>e.State==EntityState.Added))entry.Property("HistoricalCondition").CurrentValue="DAMAGED";};
        var trip=await f.AssignAsync(f.Day.AddHours(2));f.Clock.Now=f.Day.AddHours(2);var p=await Partial(f,trip,6,10,5);
        await f.Service.CommandAsync(f.Admin,trip,"confirm-handover",null,new HandoverInput(p.RowVersion,Guid.NewGuid(),p.Handover!.Items),default);
        foreach(var migration in new MigrationCatalog().Scripts.SkipWhile(s=>s.Name!="20261202_160000_LOG_33_operational_close_and_redelivery.sql"))await f.ApplyAsync(migration);await f.Db.DisposeAsync();f.Db=new(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(Connection).Options);
        var service=new TripOperationsService(f.Db,f.Clock,TestDepot);var source=(await service.SourcesAsync(default)).Single();Assert.Null(source.WeightKg);
        var command=new WarehouseWeightMeasurement(source.RowVersion,Guid.NewGuid(),5,"Synthetic scale measurement, measured after upgrade");
        await Assert.ThrowsAsync<BadRequestException>(()=>service.MeasureAsync(source.ItemId,command with{CommandId=Guid.NewGuid(),WeightKg=5.0001m},f.Admin,default));
        await service.MeasureAsync(source.ItemId,command,f.Admin,default);await service.MeasureAsync(source.ItemId,command,f.Admin,default);
        Assert.Equal(5,(await service.SourcesAsync(default)).Single().WeightKg);
        Assert.Equal("DAMAGED",await new NpgsqlCommand("SELECT legacy_condition FROM return_handover_items",f.Connection).ExecuteScalarAsync());Assert.Equal(1L,await new NpgsqlCommand("SELECT count(*) FROM warehouse_source_measurements",f.Connection).ExecuteScalarAsync());
    }
    [Log31Fact]public async Task Log33FullCountWithLowerActualKgIsPartialAndDoesNotInventWarehouseCargo()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await f.AssignAsync(f.Day.AddHours(2));f.Clock.Now=f.Day.AddHours(2);
        var progress=await Partial(f,trip,100,100,90,90);Assert.Null(progress.Handover);Assert.Equal("Partial",progress.DeliveryOutcome);
        var service=new TripOperationsService(f.Db,f.Clock,TestDepot);var check=await service.CheckAsync(trip,default);Assert.Empty(check.Issues);Assert.Equal("Partial",check.DeliveryOutcome);
        await service.CompleteAsync(trip,new(check.RowVersion,Guid.NewGuid()),f.Admin,default);Assert.Empty(await service.SourcesAsync(default));
    }
    [Log31Fact]public async Task Log33OperationalClosePreservesOpenDepotReturnAndDriverConfirmation()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await f.AssignAsync(f.Day.AddHours(2));f.Clock.Now=f.Day.AddHours(2);await f.CompleteAsync(trip);
        var returning=await f.CommandAsync(trip,"depot-return-start");Assert.NotNull(returning.DepotReturn!.StartedAt);Assert.Null(returning.DepotReturn.ReturnedAt);
        var service=new TripOperationsService(f.Db,f.Clock,TestDepot);var check=await service.CheckAsync(trip,default);Assert.Empty(check.Issues);await service.CompleteAsync(trip,new(check.RowVersion,Guid.NewGuid()),f.Admin,default);
        var after=await f.Service.ReadAsync(f.DriverAccount,trip,default);Assert.Equal("Completed",after.Status);Assert.True(after.DepotReturn!.CanConfirm);Assert.Null(after.DepotReturn.ReturnedAt);Assert.Equal(returning.DepotReturn.EstimatedAt,after.DepotReturn.EstimatedAt);
        f.Clock.Now=f.Clock.Now.AddMinutes(20);var confirmed=await f.CommandAsync(trip,"depot-return-confirm");Assert.NotNull(confirmed.DepotReturn!.ReturnedAt);Assert.Equal(returning.WorkCompletedAt,confirmed.WorkCompletedAt);
    }
    private static async Task<ExecutionProgress> Partial(ReturnSourceFixture f,long trip,decimal delivered=6,decimal collected=10,decimal? deliveredWeight=null,decimal? collectedWeight=null)
    {
        var p=await f.CommandAsync(trip,"start");var lot=p.Stops[0].Cargo.Single().Id;
        foreach(var stop in p.Stops.ToArray()){
            p=await f.CommandAsync(trip,"arrive",stop.Id);p=await f.CommandAsync(trip,"service",stop.Id);
            await f.Sql($"INSERT INTO attachments(entity_type,entity_id,file_name,content_type,file_size_bytes,file_hash,storage_path,uploaded_by_account_id) VALUES ('TRIP_STOP',{stop.Id},'fixture.png','image/png',1,repeat('a',64),'LOG33-{trip}-{stop.Id}',{f.DriverAccount})");
            p=await f.Service.CommandAsync(f.DriverAccount,trip,"result",stop.Id,new StopResultInput(p.RowVersion,Guid.NewGuid(),[new(lot,stop.Kind=="Pickup"?collected:delivered,stop.Kind=="Pickup"?collectedWeight??collected:deliveredWeight??delivered,"Partial delivery fixture")]),default);
        }
        if(p.WorkCompletedAt!=null)return p;
        p=await f.CommandAsync(trip,"company-arrive");await f.Sql($"INSERT INTO attachments(entity_type,entity_id,file_name,content_type,file_size_bytes,file_hash,storage_path,uploaded_by_account_id) VALUES ('RETURN_HANDOVER',{p.Handover!.Id},'fixture.png','image/png',1,repeat('a',64),'LOG33-{trip}-handover',{f.DriverAccount})");
        return await f.Service.CommandAsync(f.DriverAccount,trip,"handover",null,new HandoverInput(p.RowVersion,Guid.NewGuid(),[new(lot,collected-delivered,(collectedWeight??collected)-(deliveredWeight??delivered),"Remainder returned")]),default);
    }
}

public sealed partial class TripExecutionPostgreSqlTests
{
    [Log31Fact]
    public async Task WeightOnlyRedeliveryResizePreservesArchiveAndReadyIgnoresMissingVolume()
    {
        await using var f=await WarehouseFixture();var service=new TripOperationsService(f.Db,f.Clock,TestDepot);
        var source=Assert.Single(await service.SourcesAsync(default));
        var draft=await service.CreateAsync(Reservation(source,2,2),f.Admin,default);
        Assert.Null(Assert.Single(draft.Items!).VolumeM3);
        await f.Sql($"UPDATE cargo_lots SET volume_m3=999 WHERE request_id={draft.RequestId}");
        await f.Sql($"UPDATE transport_requests SET total_volume_m3=999 WHERE request_id={draft.RequestId}");
        f.Db.ChangeTracker.Clear();
        draft=await service.ReadAsync(draft.RequestId,default);
        var resized=await service.ResizeAsync(draft.RequestId,new(draft.RowVersion,Guid.NewGuid(),
            [draft.Items![0] with { Quantity=1,WeightKg=1,VolumeM3=null }]),f.Admin,default);
        Assert.Equal(999,Assert.Single(resized.Items!).VolumeM3);
        Assert.Equal(999,await f.Db.TransportRequests.AsNoTracking().Where(r=>r.Id==draft.RequestId).Select(r=>r.TotalVolumeM3).SingleAsync());
        // Also exercise the ready transition with genuinely absent volume.
        await f.Sql($"UPDATE cargo_lots SET volume_m3=NULL WHERE request_id={draft.RequestId}");f.Db.ChangeTracker.Clear();
        var refreshed=await service.ReadAsync(draft.RequestId,default);
        var ready=await service.ReadyAsync(draft.RequestId,new(refreshed.RowVersion,Guid.NewGuid()),f.Admin,default);
        Assert.Equal("ReadyForDispatch",ready.Status);Assert.Null(Assert.Single(ready.Items!).VolumeM3);
        var balance=Assert.Single(await service.SourcesAsync(default));Assert.Equal(3,balance.AvailableQuantity);Assert.Equal(3,balance.AvailableWeightKg);
    }
    private static CreateRedelivery Reservation(WarehouseSource s,decimal q,decimal kg,string name="Fixture depot contact")=>
        new(Guid.NewGuid(),s.RequestId,[new(s.ItemId,s.RowVersion,q,kg)],PickupContactName:name,PickupContactPhone:"0901234567");
    private static async Task<ReturnSourceFixture> WarehouseFixture(bool beforeBalance=false)
    {
        var f=await ReturnSourceFixture.CreateAsync(beforeWarehouseBalance:beforeBalance);
        var trip=await f.AssignAsync(f.Day.AddHours(2));f.Clock.Now=f.Day.AddHours(2);
        var p=await Partial(f,trip);
        await f.Service.CommandAsync(f.Admin,trip,"confirm-handover",null,new HandoverInput(p.RowVersion,Guid.NewGuid(),p.Handover!.Items),default);
        f.Db.ChangeTracker.Clear();return f;
    }
    private static async Task<long[]> ReservationCounts(ReturnSourceFixture f)=>[
        await f.Db.TransportRequests.LongCountAsync(),await f.Db.RequestStops.LongCountAsync(),
        await f.Db.CargoLots.LongCountAsync(),await f.Db.AuditLogs.LongCountAsync(),await f.Db.IdempotencyRequests.LongCountAsync()];

    [Log31Fact] public async Task Log33WarehouseCreateRejectsOneSidedBalancesAtomically()
    {
        await using var f=await WarehouseFixture();var service=new TripOperationsService(f.Db,f.Clock,TestDepot);
        var source=Assert.Single(await service.SourcesAsync(default));var before=await ReservationCounts(f);
        foreach(var (q,w) in new[]{(4m,2m),(2m,4m)})
        {
            var error=await Assert.ThrowsAsync<ConflictException>(()=>service.CreateAsync(Reservation(source,q,w),f.Admin,default));
            Assert.Contains("số dư",error.Message);Assert.Contains($"#{(await f.Db.ReturnHandoverItems.AsNoTracking().SingleAsync()).CargoLotId}",error.Message);
            Assert.Equal(before,await ReservationCounts(f));
            var current=Assert.Single(await service.SourcesAsync(default));Assert.Equal(4,current.AvailableQuantity);Assert.Equal(4,current.AvailableWeightKg);
        }
    }
    [Log31Fact] public async Task Log33WarehouseResizeRejectsOneSidedBalancesWithoutChangingDraftOrVersion()
    {
        await using var f=await WarehouseFixture();var service=new TripOperationsService(f.Db,f.Clock,TestDepot);
        var source=Assert.Single(await service.SourcesAsync(default));var draft=await service.CreateAsync(Reservation(source,2,2),f.Admin,default);
        var before=await ReservationCounts(f);
        foreach(var (q,w) in new[]{(4m,2m),(2m,4m)})
        {
            await Assert.ThrowsAsync<ConflictException>(()=>service.ResizeAsync(draft.RequestId,new(draft.RowVersion,Guid.NewGuid(),[draft.Items![0] with{Quantity=q,WeightKg=w}]),f.Admin,default));
            var current=await service.ReadAsync(draft.RequestId,default);Assert.Equal(draft.RowVersion,current.RowVersion);Assert.Equal(draft.Items,current.Items);
            Assert.Equal(before,await ReservationCounts(f));
        }
        await Assert.ThrowsAsync<ConflictException>(()=>service.ResizeAsync(draft.RequestId,new(0,Guid.NewGuid(),draft.Items!),f.Admin,default));
        await Assert.ThrowsAsync<ForbiddenException>(()=>service.CreateAsync(Reservation(source,1,1),f.DriverAccount,default));
        Assert.Equal(before,await ReservationCounts(f));
    }
    [Log31Fact] public async Task Log33WarehouseAllowsFullSplitAndNonProportionalReservationsAndCancelReplay()
    {
        foreach(var mode in new[]{"full","split","non-proportional"})
        {
            await using var f=await WarehouseFixture();var service=new TripOperationsService(f.Db,f.Clock,TestDepot);
            var source=Assert.Single(await service.SourcesAsync(default));
            var input=Reservation(source,mode=="full"?4:1,mode=="full"?4:mode=="split"?1:2);
            var draft=await service.CreateAsync(input,f.Admin,default);Assert.Equal(draft.RequestId,(await service.CreateAsync(input,f.Admin,default)).RequestId);
            if(mode=="split")await service.CreateAsync(Reservation(source,3,3),f.Admin,default);
            var reserved=Assert.Single(await service.SourcesAsync(default));
            Assert.Equal(mode=="non-proportional"?3:0,reserved.AvailableQuantity);Assert.Equal(mode=="non-proportional"?2:0,reserved.AvailableWeightKg);
            var cancel=new RedeliveryAction(draft.RowVersion,Guid.NewGuid(),"Synthetic cancellation");
            await service.CancelAsync(draft.RequestId,cancel,f.Admin,default);var counts=await ReservationCounts(f);
            await service.CancelAsync(draft.RequestId,cancel,f.Admin,default);Assert.Equal(counts,await ReservationCounts(f));
            var after=Assert.Single(await service.SourcesAsync(default));Assert.Equal(mode=="split"?1:4,after.AvailableQuantity);Assert.Equal(mode=="split"?1:4,after.AvailableWeightKg);
        }
    }
    [Log31Fact] public async Task Log33WarehouseConcurrentAdminsCannotLeaveOneSidedRemainder()
    {
        await using var f=await WarehouseFixture();var service=new TripOperationsService(f.Db,f.Clock,TestDepot);
        var source=Assert.Single(await service.SourcesAsync(default));
        // The schema permits one Admin account; use two independent authenticated sessions.
        var second=f.Admin;
        async Task<bool> Reserve(decimal q,decimal kg,long actor)
        {
            await using var c=await Log31PostgreSql.OpenVerifiedAsync();await using var db=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(c).Options);
            try{await new TripOperationsService(db,f.Clock,TestDepot).CreateAsync(Reservation(source,q,kg),actor,default);return true;}
            catch(ConflictException){return false;}
        }
        // Both creators must wait for the existing parent lock, then serialize their source checks.
        await using(var tx=await f.Connection.BeginTransactionAsync())
        {
            await new NpgsqlCommand($"SELECT 1 FROM transport_requests WHERE request_id={source.RequestId} FOR UPDATE",f.Connection,tx).ExecuteScalarAsync();
            var a=Reserve(1,2,f.Admin);var b=Reserve(3,1,second);
            await Task.Delay(150);Assert.False(a.IsCompleted);Assert.False(b.IsCompleted);await tx.CommitAsync();
            Assert.Single(await Task.WhenAll(a,b),x=>x);
        }
        var current=Assert.Single(await service.SourcesAsync(default));Assert.True(WarehouseRedeliveryRules.ValidBalance(current.AvailableQuantity,current.AvailableWeightKg!.Value));
        Assert.Single(await f.Db.TransportRequests.AsNoTracking().Where(r=>r.ParentRequestId==source.RequestId).ToListAsync());
    }
    [Log31Fact] public async Task Log33WarehouseDirectSqlCannotCreateOneSidedRemainder()
    {
        await using var f=await WarehouseFixture();var service=new TripOperationsService(f.Db,f.Clock,TestDepot);
        var source=Assert.Single(await service.SourcesAsync(default));await service.CreateAsync(Reservation(source,2,2),f.Admin,default);
        var lot=await f.Db.CargoLots.AsNoTracking().SingleAsync(c=>c.OriginCargoLotId!=null);var before=await ReservationCounts(f);
        foreach(var expression in new[]{"quantity=4","weight_kg=4"})
            Assert.Equal("P1240",(await Assert.ThrowsAsync<PostgresException>(()=>f.Sql($"UPDATE cargo_lots SET {expression} WHERE cargo_lot_id={lot.Id}"))).SqlState);
        foreach(var (q,w) in new[]{(2,1),(1,2)})
            Assert.Equal("P1240",(await Assert.ThrowsAsync<PostgresException>(()=>f.Sql($"INSERT INTO cargo_lots(request_id,pickup_stop_id,delivery_stop_id,cargo_code,cargo_name,unit,quantity,weight_kg,volume_m3,origin_cargo_lot_id,supplement_source) SELECT request_id,pickup_stop_id,delivery_stop_id,cargo_code||'-SQL',cargo_name,unit,{q},{w},1,origin_cargo_lot_id,supplement_source FROM cargo_lots WHERE cargo_lot_id={lot.Id}"))).SqlState);
        Assert.Equal(before,await ReservationCounts(f));var current=await f.Db.CargoLots.AsNoTracking().SingleAsync(c=>c.Id==lot.Id);Assert.Equal(2,current.Quantity);Assert.Equal(2,current.WeightKg);
        await f.Sql($"UPDATE transport_requests SET deleted_at=now(),deleted_by_account_id={f.Admin} WHERE request_id={lot.RequestId}");
        var other=await service.CreateAsync(Reservation(source,2,1),f.Admin,default);
        Assert.Equal("P1240",(await Assert.ThrowsAsync<PostgresException>(()=>f.Sql($"UPDATE transport_requests SET deleted_at=NULL,deleted_by_account_id=NULL WHERE request_id={lot.RequestId}"))).SqlState);
        Assert.NotNull(await f.Db.TransportRequests.AsNoTracking().Where(r=>r.Id==lot.RequestId).Select(r=>r.DeletedAt).SingleAsync());
        var remaining=Assert.Single(await service.SourcesAsync(default));Assert.Equal(2,remaining.AvailableQuantity);Assert.Equal(3,remaining.AvailableWeightKg);
        await service.CancelAsync(other.RequestId,new(other.RowVersion,Guid.NewGuid(),"Release synthetic reservation"),f.Admin,default);
        await f.Sql($"UPDATE transport_requests SET deleted_at=NULL,deleted_by_account_id=NULL WHERE request_id={lot.RequestId}");
        remaining=Assert.Single(await service.SourcesAsync(default));Assert.Equal(2,remaining.AvailableQuantity);Assert.Equal(2,remaining.AvailableWeightKg);
    }
    [Log31Fact] public async Task Log33WarehouseUpgradePreservesBadDataBlocksGatesAndAllowsDraftRepairOrCancellation()
    {
        foreach(var repair in new[]{true,false})
        {
            await using var f=await WarehouseFixture(beforeBalance:true);var service=new TripOperationsService(f.Db,f.Clock,TestDepot);
            var source=Assert.Single(await service.SourcesAsync(default));var draft=await service.CreateAsync(Reservation(source,2,2),f.Admin,default);
            // Reproduce the reviewed defect using the actual old SQL guards, before the forward migration.
            await f.Sql($"UPDATE cargo_lots SET quantity=4 WHERE request_id={draft.RequestId}");
            if(!repair)draft=await service.ReadyAsync(draft.RequestId,new(draft.RowVersion,Guid.NewGuid()),f.Admin,default);
            var before=await ReservationCounts(f);await f.ApplyAsync(new MigrationCatalog().Scripts.Single(s=>s.Name.Contains("warehouse_reservation_balance")));
            Assert.Equal(before,await ReservationCounts(f));Assert.Equal(4,(await service.ReadAsync(draft.RequestId,default)).Items![0].Quantity);
            Assert.Equal(false,await new NpgsqlCommand($"SELECT public.log33_warehouse_manifest_ready({draft.RequestId})",f.Connection).ExecuteScalarAsync());
            if(repair)
            {
                await Assert.ThrowsAsync<ConflictException>(()=>service.ReadyAsync(draft.RequestId,new(draft.RowVersion,Guid.NewGuid()),f.Admin,default));
                Assert.Equal("P1240",(await Assert.ThrowsAsync<PostgresException>(()=>f.Sql($"UPDATE transport_requests SET status='READY_FOR_DISPATCH' WHERE request_id={draft.RequestId}"))).SqlState);
                draft=await service.ResizeAsync(draft.RequestId,new(draft.RowVersion,Guid.NewGuid(),[draft.Items![0] with{Quantity=2}]),f.Admin,default);
                Assert.Equal(2,draft.Items![0].Quantity);Assert.Equal("ReadyForDispatch",(await service.ReadyAsync(draft.RequestId,new(draft.RowVersion,Guid.NewGuid()),f.Admin,default)).Status);
            }
            else
            {
                var management=new TripManagementService(f.Db,f.Clock);
                Assert.DoesNotContain(await management.EligibleRequestsAsync(default),r=>r.Id==draft.RequestId);
                await Assert.ThrowsAsync<NotFoundException>(()=>management.PreviewAsync(draft.RequestId,default));
                await Assert.ThrowsAsync<ConflictException>(()=>management.CreateAsync(new(draft.RequestId,f.Clock.Now.AddHours(2),f.Clock.Now.AddHours(3),true,"Synthetic timing"),f.Admin,default));
                await Assert.ThrowsAsync<PostgresException>(()=>f.Sql($"INSERT INTO trips(trip_code,request_id,planned_start_at,planned_end_at) VALUES ('BAD-BALANCE',{draft.RequestId},now()+interval '2 hours',now()+interval '3 hours')"));
                await service.CancelAsync(draft.RequestId,new(draft.RowVersion,Guid.NewGuid(),"Reconcile invalid reservation"),f.Admin,default);
                var after=Assert.Single(await service.SourcesAsync(default));Assert.Equal(4,after.AvailableQuantity);Assert.Equal(4,after.AvailableWeightKg);
            }
        }
    }
    [Log31Fact] public async Task Log33WarehouseContactHttpAndServiceValidateTrimmedNameBeforeAnyWrite()
    {
        await using var f=await WarehouseFixture();var service=new TripOperationsService(f.Db,f.Clock,TestDepot);var source=Assert.Single(await service.SourcesAsync(default));
        await using var app=new TripExecutionApiFactory();using var http=app.CreateClient();http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",await app.TokenAsync(f.Admin));
        var before=await ReservationCounts(f);
        foreach(var name in new[]{new string('N',151),"   "})
        {
            var input=Reservation(source,1,1,name);using var response=await http.PostAsJsonAsync("/api/trip-operations/redeliveries",input);
            Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);
            using var error=JsonDocument.Parse(await response.Content.ReadAsStringAsync());Assert.True(error.RootElement.GetProperty("errors").TryGetProperty("PickupContactName",out _));
            Assert.Contains("PickupContactName",(await Assert.ThrowsAsync<ValidationException>(()=>service.CreateAsync(input,f.Admin,default))).Errors.Keys);
            Assert.Equal(before,await ReservationCounts(f));
        }
        using var ok=await http.PostAsJsonAsync("/api/trip-operations/redeliveries",Reservation(source,1,1,"  "+new string('N',150)+"  "));
        Assert.Equal(HttpStatusCode.OK,ok.StatusCode);var saved=(await ok.Content.ReadFromJsonAsync<RedeliverySaved>())!;
        var contact=await f.Db.RequestStops.AsNoTracking().Where(s=>s.RequestId==saved.RequestId&&s.StopType==Logistics.Domain.Enums.StopType.Pickup).Select(s=>s.ContactName).SingleAsync();Assert.Equal(new string('N',150),contact);
    }
    [Log31Fact] public async Task Log33WarehouseUpgradeBlocksAssignmentOfExistingInconsistentTrip()
    {
        await using var f=await WarehouseFixture(beforeBalance:true);var service=new TripOperationsService(f.Db,f.Clock,TestDepot);
        var source=Assert.Single(await service.SourcesAsync(default));var draft=await service.CreateAsync(Reservation(source,2,2),f.Admin,default);
        await f.Sql($"UPDATE cargo_lots SET quantity=4 WHERE request_id={draft.RequestId}");
        var ready=await service.ReadyAsync(draft.RequestId,new(draft.RowVersion,Guid.NewGuid()),f.Admin,default);
        var management=new TripManagementService(f.Db,f.Clock);var start=f.Clock.Now.AddHours(2);
        var created=await management.CreateAsync(new(ready.RequestId,start,start.AddHours(1),true,"Synthetic timing"),f.Admin,default);
        var plan=await f.Planning.PreviewTripAsync(created.Trip.Id,default);
        await f.Planning.ApplyAsync(created.Trip.Id,new(created.Trip.RowVersion,plan.Basis,start),f.Admin,default);
        var row=await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==created.Trip.Id);
        var candidate=(await f.Planning.CandidatesAsync(row.Id,default)).Single(c=>c.DriverId==f.Driver);Assert.Equal("Eligible",candidate.Outcome);
        await f.ApplyAsync(new MigrationCatalog().Scripts.Single(s=>s.Name.Contains("warehouse_reservation_balance")));
        var assignment=new DirectAssignmentService(f.Db,f.Clock,f.Planning);
        // The migration changes eligibility and may remove provider-derived chain evidence.
        // An evaluation from before the migration must fail the stale-basis guard first.
        var stale=await Assert.ThrowsAsync<ConflictException>(()=>assignment.AssignAsync(row.Id,f.Driver,f.Admin,row.RowVersion,row.PlanningBasis!,candidate.ChainBasis!,default));
        Assert.Equal("Căn cứ hành trình đã thay đổi. Hãy tải lại đánh giá trước khi phân công.",stale.Message);
        await AssertUnassignedAndUnchanged();

        // Refresh both planning/concurrency inputs and this exact driver's evaluation so
        // this attempt reaches the business gate rather than another stale-input guard.
        var refreshed=await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==row.Id);
        var candidates=await f.Planning.CandidatesAsync(row.Id,default);
        Assert.DoesNotContain(candidates,c=>c.Outcome=="Eligible");
        var rejected=candidates.Single(c=>c.DriverId==f.Driver);
        Assert.Equal("Ineligible",rejected.Outcome);
        var warehouse=Assert.Single(rejected.Conditions!,c=>c.Code=="WarehouseSource");
        Assert.Equal("Failed",warehouse.Outcome);
        Assert.Contains(rejected.Issues,i=>i.Code=="WarehouseSource"&&i.Message==warehouse.Message);
        Assert.False(string.IsNullOrWhiteSpace(rejected.ChainBasis));
        Assert.NotEqual(candidate.ChainBasis,rejected.ChainBasis);
        var invalid=await Assert.ThrowsAsync<BadRequestException>(()=>assignment.AssignAsync(row.Id,f.Driver,f.Admin,refreshed.RowVersion,refreshed.PlanningBasis!,rejected.ChainBasis!,default));
        Assert.Equal(string.Join("; ",rejected.Issues.Select(i=>i.Message)),invalid.Message);
        Assert.Contains(warehouse.Message,invalid.Message);
        await AssertUnassignedAndUnchanged();
        var error=await Assert.ThrowsAsync<PostgresException>(()=>f.Sql($"INSERT INTO trip_assignments(trip_id,driver_id,is_current) VALUES ({row.Id},{f.Driver},true)"));
        Assert.Equal("P0001",error.SqlState);await AssertUnassignedAndUnchanged();
        var current=await service.ReadAsync(draft.RequestId,default);
        await service.CancelAsync(draft.RequestId,new(current.RowVersion,Guid.NewGuid(),"Reconcile unassigned legacy trip"),f.Admin,default);
        var released=Assert.Single(await service.SourcesAsync(default));
        Assert.Equal(4,released.AvailableQuantity);Assert.Equal(4,released.AvailableWeightKg);
        Assert.False(await f.Db.TripAssignments.AnyAsync(a=>a.TripId==row.Id));

        async Task AssertUnassignedAndUnchanged()
        {
            Assert.False(await f.Db.TripAssignments.AnyAsync(a=>a.TripId==row.Id));
            var unchanged=await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==row.Id);
            Assert.Equal(row.Status,unchanged.Status);Assert.Equal(row.CurrentDriverId,unchanged.CurrentDriverId);
            Assert.Null(unchanged.CurrentDriverId);Assert.Equal(row.ActualStartAt,unchanged.ActualStartAt);
            Assert.Equal(row.RowVersion,unchanged.RowVersion);Assert.Equal(row.PlanningBasis,unchanged.PlanningBasis);
        }
    }
    [Log31Fact] public async Task Log33WarehouseConcurrentSqlUpdatesRecheckAfterSourceLock()
    {
        await using var f=await WarehouseFixture();var service=new TripOperationsService(f.Db,f.Clock,TestDepot);
        var source=Assert.Single(await service.SourcesAsync(default));var a=await service.CreateAsync(Reservation(source,1,1),f.Admin,default);var b=await service.CreateAsync(Reservation(source,1,1),f.Admin,default);
        async Task<bool> ResizeSql(long id,string values)
        {
            await using var c=await Log31PostgreSql.OpenVerifiedAsync();
            try{await new NpgsqlCommand($"UPDATE cargo_lots SET {values} WHERE request_id={id}",c).ExecuteNonQueryAsync();return true;}
            catch(PostgresException e) when(e.SqlState=="P1240"){return false;}
        }
        await using(var tx=await f.Connection.BeginTransactionAsync())
        {
            await new NpgsqlCommand("SELECT 1 FROM cargo_lots WHERE origin_cargo_lot_id IS NULL FOR UPDATE",f.Connection,tx).ExecuteScalarAsync();
            var first=ResizeSql(a.RequestId,"quantity=2.5,weight_kg=1");var second=ResizeSql(b.RequestId,"quantity=1.5,weight_kg=2");
            await Task.Delay(150);Assert.False(first.IsCompleted);Assert.False(second.IsCompleted);await tx.CommitAsync();
            Assert.Single(await Task.WhenAll(first,second),x=>x);
        }
        var current=Assert.Single(await service.SourcesAsync(default));Assert.True(WarehouseRedeliveryRules.ValidBalance(current.AvailableQuantity,current.AvailableWeightKg!.Value));
    }
}
