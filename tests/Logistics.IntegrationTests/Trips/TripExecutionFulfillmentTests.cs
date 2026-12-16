using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Contracts;
using Logistics.Contracts.TransportRequests;
using Logistics.Contracts.Trips;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.TransportRequests;
using Logistics.Infrastructure.Trips;
using Microsoft.EntityFrameworkCore;
using Npgsql;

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
