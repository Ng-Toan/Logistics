using Logistics.Application.Common.Exceptions;
using Logistics.Application.Trips;
using Logistics.Contracts.Incidents;
using Logistics.Contracts.Realtime;
using Logistics.Contracts.TransportRequests;
using Logistics.Contracts.Trips;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Incidents;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Realtime;
using Logistics.Infrastructure.TransportRequests;
using Logistics.Infrastructure.Trips;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using System.Net.Http.Json;
using System.Net;

namespace Logistics.IntegrationTests.Trips;

public sealed partial class TripExecutionPostgreSqlTests
{
    private static IncidentService FailureIncidents(ReturnSourceFixture f)=>new(f.Db,f.Clock,
        new ExecutionFileStore(Options.Create(new ExecutionStorageOptions()),new ContractEvidenceInspector()));
    private static async Task<(long Trip,IncidentResponse Incident)> FailureTrip(ReturnSourceFixture f,string continuation="CANNOT_CONTINUE")
    {
        var trip=await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10);
        f.Clock.Now=f.Day.AddHours(2);await f.CommandAsync(trip,"start");
        var incident=await FailureIncidents(f).CreateAsync(f.DriverAccount,
            new(trip,null,"VEHICLE_BREAKDOWN","Fixture cannot continue",continuation,null,Guid.NewGuid()),default);
        Assert.Equal(TripStatus.InProgress,await f.Db.Trips.AsNoTracking().Where(t=>t.Id==trip).Select(t=>t.Status).SingleAsync());
        return(trip,incident);
    }
    private static TripOperationsService FailureOps(ReturnSourceFixture f)=>new(f.Db,f.Clock,TestDepot);

    [Log31Fact]
    public async Task IncidentFailureRequiresAdminAndSameTripCannotContinueAndKeepsReportIndependent()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();
        var (trip,report)=await FailureTrip(f,"UNKNOWN");var ops=FailureOps(f);
        var check=await ops.FailureCheckAsync(trip,default);Assert.False(check.CanFail);
        var command=new FailTripCommand(check.RowVersion,Guid.NewGuid(),report.Id);
        await Assert.ThrowsAsync<ForbiddenException>(()=>ops.FailAsync(trip,command,f.DriverAccount,default));
        await Assert.ThrowsAsync<ConflictException>(()=>ops.FailAsync(trip,command,f.Admin,default));
        var allowed=await FailureIncidents(f).CreateAsync(f.DriverAccount,new(trip,null,"OTHER","Cannot continue","CANNOT_CONTINUE",null,Guid.NewGuid(),true),default);
        check=await ops.FailureCheckAsync(trip,default);Assert.True(check.CanFail);
        await Assert.ThrowsAsync<ConflictException>(()=>ops.FailAsync(trip,new(check.RowVersion-1,Guid.NewGuid(),allowed.Id),f.Admin,default));
        await Assert.ThrowsAsync<ConflictException>(()=>ops.FailAsync(trip,new(check.RowVersion,Guid.NewGuid(),long.MaxValue),f.Admin,default));
        var failed=await ops.FailAsync(trip,new(check.RowVersion,Guid.NewGuid(),allowed.Id),f.Admin,default);
        Assert.Equal("Failed",failed.Status);Assert.Equal(f.Admin,failed.FailedByAccountId);Assert.Equal(allowed.Id,failed.FailureIncidentId);
        Assert.NotNull(failed.FailedAt);Assert.Equal("Open",(await FailureIncidents(f).GetAsync(f.Admin,allowed.Id,default)).Status);
        Assert.Empty(await f.Db.TripAssignments.Where(a=>a.TripId==trip&&a.IsCurrent).ToListAsync());
        var entity=await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip);
        Assert.Null(entity.CurrentDriverId);Assert.Null(entity.WorkCompletedAt);Assert.Null(entity.CustomerCompletedAt);Assert.Null(entity.CompletedAt);
        var history=await new TripManagementService(f.Db,f.Clock).GetAsync(trip,default);
        Assert.NotNull(history.Trip.PerformedDriverName);Assert.Equal("None",history.Trip.DeliveryOutcome);
        var progress=await f.Service.ReadAsync(f.DriverAccount,trip,default);Assert.False(progress.CanWrite);Assert.False(progress.CanStart);
        Assert.Equal("Failed",progress.Status);Assert.All(progress.Stops,s=>Assert.Null(s.CompletedAt));
        var root=await Progress(f,entity.RequestId);Assert.Equal("IN_PROGRESS",root.RootStatus);Assert.Equal("IncidentInterrupted",root.ExecutionProgressCode);
        Assert.Equal(10,Assert.Single(root.RootLines).UncollectedQuantity);Assert.Equal(0,Assert.Single(root.RootLines).AtWarehouseQuantity);
        Assert.Empty(root.Issues);Assert.False(root.CanAssessFinalCollection);Assert.True(root.CurrentContractActive);
    }

    [Log31Fact]
    public async Task IncidentFailureReplayRaceAndLateDriverCommandsCannotReopenOrDuplicateTermination()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var (trip,incident)=await FailureTrip(f);var check=await FailureOps(f).FailureCheckAsync(trip,default);
        var command=new FailTripCommand(check.RowVersion,Guid.NewGuid(),incident.Id);
        await f.Sql($"INSERT INTO gps_locations(trip_id,driver_id,latitude,longitude,source,recorded_at) VALUES ({trip},{f.Driver},10.9,106.7,'REAL',now())");
        var gpsCount=await f.Id($"SELECT count(*) FROM gps_locations WHERE trip_id={trip}");
        async Task<TripFailureCheck> Fail(FailTripCommand input)
        {
            await using var db=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(Connection).Options);
            return await new TripOperationsService(db,f.Clock,TestDepot).FailAsync(trip,input,f.Admin,default);
        }
        var results=await Task.WhenAll(Fail(command),Fail(command));Assert.All(results,r=>Assert.Equal("Failed",r.Status));
        Assert.Equal(results[0].FailedAt,results[1].FailedAt);
        Assert.Equal(1,await f.Db.AuditLogs.CountAsync(a=>a.EntityId==trip&&a.Action=="TRIP_FAILED_AFTER_INCIDENT"));
        await Assert.ThrowsAsync<ConflictException>(()=>Fail(command with{CommandId=Guid.NewGuid()}));
        await Assert.ThrowsAsync<ConflictException>(()=>Fail(command with{IncidentId=long.MaxValue}));
        var stopped=await f.Service.ReadAsync(f.DriverAccount,trip,default);
        foreach(var action in new[]{"start","arrive","service","finish"})
            Assert.NotNull(await Record.ExceptionAsync(()=>f.Service.CommandAsync(f.DriverAccount,trip,action,stopped.Stops[0].Id,new ExecutionCommand(stopped.RowVersion,Guid.NewGuid()),default)));
        Assert.False((await f.Service.ReadGpsJourneyAsync(f.DriverAccount,trip,default)).CanSend);
        Assert.Equal("P1130",(await Assert.ThrowsAsync<PostgresException>(()=>f.Sql($"INSERT INTO gps_locations(trip_id,driver_id,latitude,longitude,source,recorded_at) VALUES ({trip},{f.Driver},10.9,106.7,'REAL',now())"))).SqlState);
        Assert.Equal("P1240",(await Assert.ThrowsAsync<PostgresException>(()=>f.Sql($"UPDATE trips SET status='IN_PROGRESS' WHERE trip_id={trip}"))).SqlState);
        Assert.Equal(gpsCount,await f.Id($"SELECT count(*) FROM gps_locations WHERE trip_id={trip}"));
    }

    [Log31Fact]
    public async Task IncidentFailureHttpRejectsDriverAndWrongTripAndAllowsAdmin()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var (trip,incident)=await FailureTrip(f);var check=await FailureOps(f).FailureCheckAsync(trip,default);
        using var app=new TripExecutionApiFactory();using var http=app.CreateClient();
        http.DefaultRequestHeaders.Authorization=new("Bearer",await app.TokenAsync(f.DriverAccount));
        var command=new FailTripCommand(check.RowVersion,Guid.NewGuid(),incident.Id);
        Assert.Equal(HttpStatusCode.Forbidden,(await http.PostAsJsonAsync($"/api/trip-operations/{trip}/fail",command)).StatusCode);
        http.DefaultRequestHeaders.Authorization=new("Bearer",await app.TokenAsync(f.Admin));
        Assert.Equal(HttpStatusCode.OK,(await http.PostAsJsonAsync($"/api/trip-operations/{trip}/fail",command)).StatusCode);
        Assert.Equal(HttpStatusCode.OK,(await http.PostAsJsonAsync($"/api/trip-operations/{trip}/fail",command)).StatusCode);
    }

    [Log31Fact]
    public async Task IncidentFailureRejectsCanContinueOtherTripAndUnstartedOrCompletedStates()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var (trip,report)=await FailureTrip(f,"CAN_CONTINUE");
        var ops=FailureOps(f);var check=await ops.FailureCheckAsync(trip,default);
        Assert.False(check.CanFail);await Assert.ThrowsAsync<ConflictException>(()=>ops.FailAsync(trip,new(check.RowVersion,Guid.NewGuid(),report.Id),f.Admin,default));
        // A real CANNOT_CONTINUE from another trip cannot authorize this one.
        await MaintenanceDriver(f);
        var (other,foreign)=await FailureTrip(f);check=await ops.FailureCheckAsync(trip,default);
        await Assert.ThrowsAsync<ConflictException>(()=>ops.FailAsync(trip,new(check.RowVersion,Guid.NewGuid(),foreign.Id),f.Admin,default));
        await FulfillmentRun(f,other,10);await CloseOperationally(f,other);
        check=await ops.FailureCheckAsync(other,default);Assert.False(check.CanFail);
        await Assert.ThrowsAsync<ConflictException>(()=>ops.FailAsync(other,new(check.RowVersion,Guid.NewGuid(),foreign.Id),f.Admin,default));
        var waiting=await f.AssignAsync(f.Clock.Now.AddHours(2));check=await ops.FailureCheckAsync(waiting,default);
        Assert.False(check.CanFail);await Assert.ThrowsAsync<ConflictException>(()=>ops.FailAsync(waiting,new(check.RowVersion,Guid.NewGuid(),foreign.Id),f.Admin,default));
    }

    [Log31Fact]
    public async Task IncidentFailureRacesDriverArrivalWithOneVersionAndRollsBackAuditFailure()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var (trip,report)=await FailureTrip(f);var ops=FailureOps(f);
        var check=await ops.FailureCheckAsync(trip,default);
        await f.Sql("CREATE FUNCTION failure_audit_reject() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN IF NEW.action=''TRIP_FAILED_AFTER_INCIDENT'' THEN RAISE EXCEPTION ''Synthetic failure''; END IF; RETURN NEW; END';CREATE TRIGGER failure_audit_reject BEFORE INSERT ON audit_logs FOR EACH ROW EXECUTE FUNCTION failure_audit_reject()");
        await Assert.ThrowsAnyAsync<Exception>(()=>ops.FailAsync(trip,new(check.RowVersion,Guid.NewGuid(),report.Id),f.Admin,default));
        Assert.Equal(TripStatus.InProgress,await f.Db.Trips.AsNoTracking().Where(t=>t.Id==trip).Select(t=>t.Status).SingleAsync());
        Assert.True(await f.Db.TripAssignments.AnyAsync(a=>a.TripId==trip&&a.IsCurrent));
        await f.Sql("DROP TRIGGER failure_audit_reject ON audit_logs;DROP FUNCTION failure_audit_reject()");f.Db.ChangeTracker.Clear();
        var stop=(await f.Service.ReadAsync(f.DriverAccount,trip,default)).Stops[0];
        async Task<Exception?> Race(bool fail)
        {
            await using var db=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(Connection).Options);
            return await Record.ExceptionAsync(async()=>
            {
                if(fail)await new TripOperationsService(db,f.Clock,TestDepot).FailAsync(trip,new(check.RowVersion,Guid.NewGuid(),report.Id),f.Admin,default);
                else await f.NewService(db).CommandAsync(f.DriverAccount,trip,"arrive",stop.Id,new ExecutionCommand(check.RowVersion,Guid.NewGuid()),default);
            });
        }
        var results=await Task.WhenAll(Race(true),Race(false));Assert.Single(results,e=>e==null);Assert.Single(results,e=>e!=null);
        Assert.InRange(await f.Db.AuditLogs.CountAsync(a=>a.EntityId==trip&&a.Action=="TRIP_FAILED_AFTER_INCIDENT"),0,1);
    }

    [Log31Fact]
    public async Task IncidentFailureWithPartialDeliveryKeepsCargoAndAllowsOnlyVerifiedWarehouseRedeliveryThenPayment()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var (trip,incident)=await FailureTrip(f);
        // Existing execution and remainder writer, with a real partial delivery.
        await FulfillmentRun(f,trip,7,finishWork:false);
        var ops=FailureOps(f);var check=await ops.FailureCheckAsync(trip,default);
        await ops.FailAsync(trip,new(check.RowVersion,Guid.NewGuid(),incident.Id),f.Admin,default);
        var p=await f.Service.ReadAsync(f.DriverAccount,trip,default);
        Assert.Equal("Partial",p.DeliveryOutcome);Assert.Null(p.WorkCompletedAt);
        Assert.True(p.CanHandover);Assert.False(p.CanWrite);
        var rootId=await RequestFor(f,trip);var root=await Progress(f,rootId);
        Assert.Equal(7,Assert.Single(root.RootLines).DeliveredQuantity);Assert.False(root.CanAssessFinalCollection);
        Assert.Equal(3,Assert.Single(root.RootLines).OnVehicleQuantity);
        Assert.Empty(await ops.SourcesAsync(default));
        p=await f.CommandAsync(trip,"company-arrive");
        await f.Sql($"INSERT INTO attachments(entity_type,entity_id,file_name,content_type,file_size_bytes,file_hash,storage_path,uploaded_by_account_id) VALUES ('RETURN_HANDOVER',{p.Handover!.Id},'fixture.png','image/png',1,repeat('b',64),'FAILURE-handover',{f.DriverAccount})");
        var lot=p.Stops[0].Cargo.Single();var held=new[]{new CargoActual(lot.Id,3,3,"Failure fixture exact return")};
        p=await f.Service.CommandAsync(f.DriverAccount,trip,"handover",null,new HandoverInput(p.RowVersion,Guid.NewGuid(),held),default);
        var pending=Assert.Single(await ops.SourcesAsync(default));Assert.Equal(0,pending.AvailableQuantity);
        await Assert.ThrowsAsync<ConflictException>(()=>ops.CreateAsync(new(Guid.NewGuid(),rootId,[new(pending.ItemId,pending.RowVersion,3,3)],PickupContactName:"Warehouse",PickupContactPhone:"0901234567"),f.Admin,default));
        p=await f.Service.CommandAsync(f.Admin,trip,"confirm-handover",null,new HandoverInput(p.RowVersion,Guid.NewGuid(),held),default);
        Assert.Equal("Failed",p.Status);Assert.Null(p.WorkCompletedAt);
        var source=Assert.Single(await ops.SourcesAsync(default));Assert.Equal(3,source.AvailableQuantity);
        root=await Progress(f,rootId);Assert.False(root.TransportCompleted);Assert.False(root.CanAssessFinalCollection);Assert.Empty(root.Issues);
        // A different active driver may perform the supplement; no invented location for the failed driver.
        await MaintenanceDriver(f);
        var child=await Supplement(f,trip);await FulfillmentRun(f,child.Trip,1,finishWork:false);
        root=await Progress(f,rootId);Assert.Equal("RedeliveryInProgress",root.ExecutionProgressCode);
        using var app=new TripExecutionApiFactory();using var http=app.CreateClient();
        http.DefaultRequestHeaders.Authorization=new("Bearer",await app.TokenAsync(f.Admin));
        await MaintenanceHttpAgreement(f,http,rootId,"IN_PROGRESS");
        var childIncident=await FailureIncidents(f).CreateAsync(f.DriverAccount,new(child.Trip,null,"OTHER","Supplement interrupted","CANNOT_CONTINUE",null,Guid.NewGuid()),default);
        check=await ops.FailureCheckAsync(child.Trip,default);
        await ops.FailAsync(child.Trip,new(check.RowVersion,Guid.NewGuid(),childIncident.Id),f.Admin,default);
        root=await Progress(f,rootId);Assert.Equal("IncidentInterrupted",root.ExecutionProgressCode);
        await MaintenanceHttpAgreement(f,http,rootId,"IN_PROGRESS");
        Assert.Equal(2,Assert.Single(root.RootLines).OnVehicleQuantity);Assert.False(root.CanAssessFinalCollection);
        p=await f.CommandAsync(child.Trip,"company-arrive");
        Assert.False(p.DepotReturn!.CanConfirm); // Cargo requires the established handover path.
        await f.Sql($"INSERT INTO attachments(entity_type,entity_id,file_name,content_type,file_size_bytes,file_hash,storage_path,uploaded_by_account_id) VALUES ('RETURN_HANDOVER',{p.Handover!.Id},'fixture.png','image/png',1,repeat('b',64),'FAILURE-child-handover',{f.DriverAccount})");
        var childHeld=new[]{new CargoActual(p.Stops[0].Cargo.Single().Id,2,2,"Exact supplement return")};
        p=await f.Service.CommandAsync(f.DriverAccount,child.Trip,"handover",null,new HandoverInput(p.RowVersion,Guid.NewGuid(),childHeld),default);
        await f.Service.CommandAsync(f.Admin,child.Trip,"confirm-handover",null,new HandoverInput(p.RowVersion,Guid.NewGuid(),childHeld),default);
        await MaintenanceDriver(f);
        var retry=await Supplement(f,child.Trip);await f.CommandAsync(retry.Trip,"start");
        root=await Progress(f,rootId);Assert.Equal("RedeliveryInProgress",root.ExecutionProgressCode);
        await MaintenanceHttpAgreement(f,http,rootId,"IN_PROGRESS");
        Assert.Contains(root.Executions,e=>e.TripId==child.Trip&&e.TripStatus=="FAILED");
        await FulfillmentRun(f,retry.Trip,2);await CloseOperationally(f,retry.Trip);
        var history=await ops.RecordsAsync(default);
        var lastRecord=Assert.Single(history,r=>r.RequestId==retry.Request);
        Assert.Equal(rootId,lastRecord.RootRequestId);Assert.Equal(child.Request,lastRecord.ParentRequestId);Assert.Equal(child.Trip,lastRecord.SourceTripId);Assert.Equal(retry.Trip,lastRecord.TripId);
        root=await Progress(f,rootId);Assert.True(root.TransportCompleted);Assert.Equal("COMPLETED",root.RootStatus);Assert.True(root.CanAssessFinalCollection);
        Assert.Contains(root.Executions,e=>e.TripId==trip&&e.TripStatus=="FAILED"&&e.OperationallyCompleted);
        await f.Sql($"INSERT INTO payment_transactions(contract_id,purpose,provider,status,expected_amount,paid_amount,paid_at,amount_comparison_status,confirmed_by_account_id,command_id) VALUES ({root.CurrentContractId},'FINAL_PAYMENT','MANUAL','SUCCESS',50,50,now(),'EXACT',{f.Admin},'{Guid.NewGuid()}')");
        await using(var tx=await f.Db.Database.BeginTransactionAsync())
        {
            await new Logistics.Infrastructure.TransportRequests.RequestFulfillmentService(f.Db,f.Clock)
                .CloseAfterPaymentAsync(rootId,root.RootRowVersion,root.Basis,f.Admin,default);
            await tx.CommitAsync();
        }
        Assert.Equal("CLOSED",(await Progress(f,rootId)).RootStatus);
    }

    [Log31Fact]
    public async Task IncidentFailureMigrationFreshUpgradeRerunPreservesJournalAndExistingCannotContinueReport()
    {
        await using var f=await ReturnSourceFixture.CreateAsync(beforeLog39:true);var catalog=new MigrationCatalog();
        var migration=Assert.Single(catalog.Scripts,s=>s.Name=="20261216_090000_LOG_39_incident_failed_trip.sql");
        Assert.True(Array.IndexOf(catalog.Scripts.ToArray(),migration)<catalog.Scripts.Count-1);
        var (trip,incident)=await FailureTrip(f);
        await f.ApplyAsync(migration);
        Assert.Equal(TripStatus.InProgress,await f.Db.Trips.AsNoTracking().Where(t=>t.Id==trip).Select(t=>t.Status).SingleAsync());
        Assert.Null((await FailureOps(f).FailureCheckAsync(trip,default)).FailedAt);
        Assert.Equal("Open",(await FailureIncidents(f).GetAsync(f.Admin,incident.Id,default)).Status);
        // Full bootstrap/upgrade/rerun and AI/LOG35 preservation are also covered by VerifyForward.
        await VerifyForward(migration.Name);
    }

    [Log31Fact]
    public async Task IncidentFailureBeforePickupUsesOriginalSourceWithoutWarehouseAndSupplementCompletesRoot()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var (trip,incident)=await FailureTrip(f);
        var ops=FailureOps(f);var check=await ops.FailureCheckAsync(trip,default);
        await ops.FailAsync(trip,new(check.RowVersion,Guid.NewGuid(),incident.Id),f.Admin,default);
        var source=Assert.Single(await ops.SourcesAsync(default));Assert.Equal("Uncollected",source.SourceKind);
        Assert.Equal(10,source.AvailableQuantity);Assert.NotEqual(CompanyHandoverOptions.Address,source.PickupAddress);
        Assert.Empty(await f.Db.ReturnHandovers.ToListAsync());
        var command=new CreateRedelivery(Guid.NewGuid(),source.RequestId,[new(source.ItemId,source.RowVersion,10,10,SourceKind:"Uncollected")],PickupContactName:"Original source",PickupContactPhone:"0901234567",ConfirmOriginalStock:true);
        var draft=await ops.CreateAsync(command,f.Admin,default);Assert.Equal(draft.RequestId,(await ops.CreateAsync(command,f.Admin,default)).RequestId);
        Assert.Equal(0,(await ops.SourcesAsync(default)).Single().AvailableQuantity);
        await Assert.ThrowsAsync<ConflictException>(()=>ops.CreateAsync(command with{CommandId=Guid.NewGuid()},f.Admin,default));
        var ready=await ops.ReadyAsync(draft.RequestId,new(draft.RowVersion,Guid.NewGuid()),f.Admin,default);
        var originalPickup=await f.Db.RequestStops.AsNoTracking().SingleAsync(s=>s.RequestId==source.RequestId&&s.StopType==StopType.Pickup);
        var childPickup=await f.Db.RequestStops.AsNoTracking().SingleAsync(s=>s.RequestId==ready.RequestId&&s.StopType==StopType.Pickup);
        Assert.Equal(originalPickup.Address,childPickup.Address);Assert.Equal(originalPickup.Latitude,childPickup.Latitude);
        await MaintenanceDriver(f);
        var start=f.Clock.Now.AddHours(2);
        var created=await new TripManagementService(f.Db,f.Clock).CreateAsync(new(ready.RequestId,start,start.AddHours(1),true,"Fixture original pickup"),f.Admin,default);
        var plan=await f.Planning.PreviewTripAsync(created.Trip.Id,default);
        await f.Planning.ApplyAsync(created.Trip.Id,new(created.Trip.RowVersion,plan.Basis,start),f.Admin,default);
        var current=await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==created.Trip.Id);
        var candidate=(await f.Planning.CandidatesAsync(created.Trip.Id,default)).Single(d=>d.DriverId==f.Driver);
        await new DirectAssignmentService(f.Db,f.Clock,f.Planning).AssignAsync(current.Id,f.Driver,f.Admin,current.RowVersion,current.PlanningBasis!,candidate.ChainBasis!,default);
        f.Clock.Now=start;await FulfillmentRun(f,current.Id,10);await CloseOperationally(f,current.Id);
        var progress=await Progress(f,source.RequestId);Assert.Empty(progress.Issues);Assert.True(progress.TransportCompleted);Assert.Equal("COMPLETED",progress.RootStatus);
        Assert.Equal(TripStatus.Failed,await f.Db.Trips.AsNoTracking().Where(t=>t.Id==trip).Select(t=>t.Status).SingleAsync());
    }

    [Log31Fact]
    public async Task IncidentFailureAfterPickupBeforeDeliveryReturnsCargoWithoutInventingDeliveryVisit()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var (trip,incident)=await FailureTrip(f);
        var p=await f.Service.ReadAsync(f.DriverAccount,trip,default);var pickup=p.Stops[0];var lot=pickup.Cargo.Single();
        await f.CommandAsync(trip,"arrive",pickup.Id);p=await f.CommandAsync(trip,"service",pickup.Id);
        await f.Sql($"INSERT INTO attachments(entity_type,entity_id,file_name,content_type,file_size_bytes,file_hash,storage_path,uploaded_by_account_id) VALUES ('TRIP_STOP',{pickup.Id},'fixture.png','image/png',1,repeat('b',64),'FAIL-pickup',{f.DriverAccount})");
        p=await f.Service.CommandAsync(f.DriverAccount,trip,"result",pickup.Id,new StopResultInput(p.RowVersion,Guid.NewGuid(),[new(lot.Id,10,10,"Fixture pickup")]),default);
        var ops=FailureOps(f);var check=await ops.FailureCheckAsync(trip,default);await ops.FailAsync(trip,new(check.RowVersion,Guid.NewGuid(),incident.Id),f.Admin,default);
        p=await f.CommandAsync(trip,"company-arrive");
        await f.Sql($"INSERT INTO attachments(entity_type,entity_id,file_name,content_type,file_size_bytes,file_hash,storage_path,uploaded_by_account_id) VALUES ('RETURN_HANDOVER',{p.Handover!.Id},'fixture.png','image/png',1,repeat('b',64),'FAIL-return',{f.DriverAccount})");
        var rows=new[]{new CargoActual(lot.Id,10,10,"Return after incident")};
        p=await f.Service.CommandAsync(f.DriverAccount,trip,"handover",null,new HandoverInput(p.RowVersion,Guid.NewGuid(),rows),default);
        p=await f.Service.CommandAsync(f.Admin,trip,"confirm-handover",null,new HandoverInput(p.RowVersion,Guid.NewGuid(),rows),default);
        var delivery=p.Stops.Single(s=>s.Kind=="Delivery");Assert.Null(delivery.ArrivedAt);Assert.Null(delivery.CompletedAt);Assert.Equal("Pending",delivery.Status);
        Assert.Equal(10,Assert.Single(await ops.SourcesAsync(default)).AvailableQuantity);
        var root=await Progress(f,await RequestFor(f,trip));Assert.Empty(root.Issues);Assert.False(root.CanAssessFinalCollection);
        Assert.Equal(10,Assert.Single(root.RootLines).AtWarehouseQuantity);Assert.Equal(0,Assert.Single(root.RootLines).DeliveredQuantity);
    }

    [Log31Fact]
    public async Task IncidentFailureDoesNotInventDepotLocationOrAllowPreassignedNextDeparture()
    {
        await using var f=await ReturnSourceFixture.CreateAsync(futurePlans:true);
        // Preassign future work while the service clock is real/past, then start
        // the first trip now. Do not bypass the overdue-unfinished planning guard.
        f.Clock.Now=DateTimeOffset.UtcNow.AddSeconds(-2);
        var first=await f.AssignAsync(f.Day.AddHours(2));
        var next=await f.AssignAsync(f.Day.AddHours(5));
        f.Clock.Now=DateTimeOffset.UtcNow.AddSeconds(-1);await f.CommandAsync(first,"start");
        var incident=await FailureIncidents(f).CreateAsync(f.DriverAccount,new(first,null,"OTHER","Cannot continue","CANNOT_CONTINUE",null,Guid.NewGuid()),default);
        var ops=FailureOps(f);var check=await ops.FailureCheckAsync(first,default);
        await ops.FailAsync(first,new(check.RowVersion,Guid.NewGuid(),incident.Id),f.Admin,default);
        var candidate=(await f.Planning.CandidatesAsync(next,default)).Single(d=>d.DriverId==f.Driver);
        Assert.Contains(candidate.Conditions!,c=>c.Outcome=="InsufficientData"&&c.Code=="ActualCompletionData");
        Assert.NotNull(await Record.ExceptionAsync(()=>f.CommandAsync(next,"start")));
        Assert.Equal(TripStatus.Assigned,await f.Db.Trips.AsNoTracking().Where(t=>t.Id==next).Select(t=>t.Status).SingleAsync());
        Assert.Equal(TripStatus.Failed,await f.Db.Trips.AsNoTracking().Where(t=>t.Id==first).Select(t=>t.Status).SingleAsync());
        var progress=await f.Service.ReadAsync(f.DriverAccount,first,default);
        Assert.True(progress.DepotReturn!.CanConfirm);Assert.False(progress.DepotReturn.CanStart);
        Assert.Contains("thực tế",progress.DepotReturn.UnavailableReason);
        var confirm=new ExecutionCommand(progress.RowVersion,Guid.NewGuid());
        progress=await f.Service.CommandAsync(f.DriverAccount,first,"depot-return-confirm",null,confirm,default);
        Assert.Equal("Failed",progress.Status);Assert.Null(progress.WorkCompletedAt);Assert.NotNull(progress.DepotReturn!.ReturnedAt);
        await f.Service.CommandAsync(f.DriverAccount,first,"depot-return-confirm",null,confirm,default);
        Assert.Equal(1,await f.Id($"SELECT count(*) FROM failed_trip_depot_arrivals WHERE trip_id={first}"));
        Assert.Empty(await f.Db.ReturnHandovers.ToListAsync());
        // This successor is already assigned: use its actual assigned-plan preview,
        // rather than the unassigned-candidate endpoint whose TripState gate blocks routing.
        var nextRow=await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==next);
        candidate=(await f.Planning.PreviewAssignedAsync(next,nextRow.ExecutionStartAt!.Value,f.Admin,default)).Driver;
        Assert.Equal("Eligible",candidate.Outcome);
        Assert.DoesNotContain(candidate.Conditions!,c=>c.Code=="ActualCompletionData"&&c.Outcome=="InsufficientData");
        Assert.Contains(candidate.Conditions!,c=>c.Code=="ConnectionTime"&&c.Outcome=="Passed");
        Assert.Contains(candidate.Connections,c=>c.TripId==first&&c.Direction=="Previous"&&c.FromLatitude==TestDepot.Value.Latitude&&c.TravelSeconds>0);
        // Recheck actual shift/calendar at departure rather than trusting a pre-failure assignment.
        var confirmedNow=f.Clock.Now;f.Clock.Now=f.Day.AddDays(5);
        await Assert.ThrowsAsync<ConflictException>(()=>f.CommandAsync(next,"start"));
        f.Clock.Now=confirmedNow;
        await f.CommandAsync(next,"start");
        Assert.Equal(TripStatus.InProgress,await f.Db.Trips.AsNoTracking().Where(t=>t.Id==next).Select(t=>t.Status).SingleAsync());
    }

    [Log31Fact]
    public Task IncidentRecoveryMigrationFreshUpgradeAndRerunPreserveHistory()=>VerifyForward("20261216_090001_LOG_39_failed_trip_location_and_stock.sql");

    [Log31Fact]
    public async Task IncidentFailureAfterZeroPickupCanConfirmLocationWithoutFakeHandoverOrCompletion()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var (trip,incident)=await FailureTrip(f);
        var progress=await f.Service.ReadAsync(f.DriverAccount,trip,default);var pickup=progress.Stops[0];
        await f.CommandAsync(trip,"arrive",pickup.Id);progress=await f.CommandAsync(trip,"service",pickup.Id);
        await f.Sql($"INSERT INTO attachments(entity_type,entity_id,file_name,content_type,file_size_bytes,file_hash,storage_path,uploaded_by_account_id) VALUES ('TRIP_STOP',{pickup.Id},'fixture.png','image/png',1,repeat('b',64),'FAIL-zero-pickup',{f.DriverAccount})");
        await f.Service.CommandAsync(f.DriverAccount,trip,"result",pickup.Id,new StopResultInput(progress.RowVersion,Guid.NewGuid(),[new(pickup.Cargo.Single().Id,0,0,"No cargo available")]),default);
        var check=await FailureOps(f).FailureCheckAsync(trip,default);
        await FailureOps(f).FailAsync(trip,new(check.RowVersion,Guid.NewGuid(),incident.Id),f.Admin,default);
        var p=await f.Service.ReadAsync(f.DriverAccount,trip,default);
        Assert.True(p.DepotReturn!.CanConfirm);
        await Assert.ThrowsAsync<ForbiddenException>(()=>f.Service.CommandAsync(f.Admin,trip,"depot-return-confirm",null,new ExecutionCommand(p.RowVersion,Guid.NewGuid()),default));
        await f.Service.CommandAsync(f.DriverAccount,trip,"depot-return-confirm",null,new ExecutionCommand(p.RowVersion,Guid.NewGuid()),default);
        Assert.Empty(await f.Db.ReturnHandovers.ToListAsync());
        var t=await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip);
        Assert.Equal(TripStatus.Failed,t.Status);Assert.Null(t.WorkCompletedAt);Assert.Null(t.CompletedAt);
        Assert.NotNull((await FailureOps(f).FailureCheckAsync(trip,default)).FailedAt);
    }

    [Log31Fact]
    public async Task UncollectedResizeInvalidatesStockAndPreservesReservationsVersionsReplayAndCancellation()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var (trip,incident)=await FailureTrip(f);var ops=FailureOps(f);
        var check=await ops.FailureCheckAsync(trip,default);await ops.FailAsync(trip,new(check.RowVersion,Guid.NewGuid(),incident.Id),f.Admin,default);
        var source=Assert.Single(await ops.SourcesAsync(default));
        var draft=await ops.CreateAsync(new(Guid.NewGuid(),source.RequestId,[new(source.ItemId,source.RowVersion,5,5,SourceKind:"Uncollected")],PickupContactName:"Source",PickupContactPhone:"0901234567",ConfirmOriginalStock:true),f.Admin,default);
        Assert.True(draft.OriginalStockConfirmed);
        foreach(var quantity in new[]{3m,7m})
        {
            var resize=new ResizeRedelivery(draft.RowVersion,Guid.NewGuid(),[draft.Items!.Single() with{Quantity=quantity,WeightKg=quantity}]);
            draft=await ops.ResizeAsync(draft.RequestId,resize,f.Admin,default);
            Assert.False(draft.OriginalStockConfirmed);
            Assert.Equal(draft.RowVersion,(await ops.ResizeAsync(draft.RequestId,resize,f.Admin,default)).RowVersion);
            Assert.Equal(quantity,Assert.Single(await ops.SourcesAsync(default)).ReservedQuantity);
            Assert.Null(await f.Db.CargoLots.AsNoTracking().Where(c=>c.RequestId==draft.RequestId).Select(c=>c.SupplierStockConfirmedAt).SingleAsync());
            await Assert.ThrowsAsync<ConflictException>(()=>ops.ResizeAsync(draft.RequestId,resize with{CommandId=Guid.NewGuid()},f.Admin,default));
        }
        await Assert.ThrowsAsync<ConflictException>(()=>ops.ResizeAsync(draft.RequestId,new(draft.RowVersion,Guid.NewGuid(),[draft.Items!.Single() with{Quantity=11,WeightKg=11}]),f.Admin,default));
        await Assert.ThrowsAsync<ConflictException>(()=>ops.ReadyAsync(draft.RequestId,new(draft.RowVersion,Guid.NewGuid()),f.Admin,default));
        Assert.False(await TripManagementService.WarehouseManifestReadyAsync(f.Db,draft.RequestId,default));
        var cancelCommand=new RedeliveryAction(draft.RowVersion,Guid.NewGuid(),"Fixture releases resized draft");
        var canceled=await ops.CancelAsync(draft.RequestId,cancelCommand,f.Admin,default);
        Assert.Equal("Cancelled",canceled.Status);Assert.Equal(0,Assert.Single(await ops.SourcesAsync(default)).ReservedQuantity);
        Assert.Equal(canceled.RowVersion,(await ops.CancelAsync(draft.RequestId,cancelCommand,f.Admin,default)).RowVersion);
        draft=await ops.CreateAsync(new(Guid.NewGuid(),source.RequestId,[new(source.ItemId,source.RowVersion,7,7,SourceKind:"Uncollected")],PickupContactName:"Source",PickupContactPhone:"0901234567",ConfirmOriginalStock:true),f.Admin,default);
        draft=await ops.ResizeAsync(draft.RequestId,new(draft.RowVersion,Guid.NewGuid(),[draft.Items!.Single() with{Quantity=6,WeightKg=6}]),f.Admin,default);
        var readyCommand=new RedeliveryAction(draft.RowVersion,Guid.NewGuid(),ConfirmOriginalStock:true);
        var ready=await ops.ReadyAsync(draft.RequestId,readyCommand,f.Admin,default);Assert.True(ready.OriginalStockConfirmed);
        Assert.Equal(ready.RowVersion,(await ops.ReadyAsync(draft.RequestId,readyCommand,f.Admin,default)).RowVersion);
        Assert.Equal(6,Assert.Single(await ops.SourcesAsync(default)).ReservedQuantity);
    }

    [Log31Fact]
    public async Task UncollectedUsesOriginalPickupWithUnconfiguredDepotAndRejectsMissingOriginalEvidence()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var (trip,incident)=await FailureTrip(f);var ops=FailureOps(f);
        var check=await ops.FailureCheckAsync(trip,default);await ops.FailAsync(trip,new(check.RowVersion,Guid.NewGuid(),incident.Id),f.Admin,default);
        var source=Assert.Single(await ops.SourcesAsync(default));
        var noDepot=new TripOperationsService(f.Db,f.Clock,Options.Create(new CompanyHandoverOptions()));
        var command=new CreateRedelivery(Guid.NewGuid(),source.RequestId,[new(source.ItemId,source.RowVersion,3,3,SourceKind:"Uncollected")],PickupContactName:"Source",PickupContactPhone:"0901234567",ConfirmOriginalStock:true);
        var draft=await noDepot.CreateAsync(command,f.Admin,default);
        var actual=await f.Db.RequestStops.AsNoTracking().SingleAsync(s=>s.RequestId==draft.RequestId&&s.StopType==StopType.Pickup);
        var original=await f.Db.RequestStops.AsNoTracking().SingleAsync(s=>s.Id==source.PickupStopId);
        Assert.Equal((original.Address,original.Latitude,original.Longitude,original.ContactName,original.ContactPhone,original.LocationConfirmedAt),
            (actual.Address,actual.Latitude,actual.Longitude,actual.ContactName,actual.ContactPhone,actual.LocationConfirmedAt));
        var unverified=new TripOperationsService(f.Db,f.Clock,Options.Create(new CompanyHandoverOptions{Latitude=10.8m,Longitude=106.7m}));
        Assert.Equal("Draft",(await unverified.CreateAsync(command with{CommandId=Guid.NewGuid()},f.Admin,default)).Status);
        await f.Sql($"UPDATE request_stops SET location_confirmed_at=NULL WHERE request_stop_id={original.Id}");
        var before=await f.Db.TransportRequests.CountAsync();
        var error=await Assert.ThrowsAsync<ConflictException>(()=>noDepot.CreateAsync(command with{CommandId=Guid.NewGuid()},f.Admin,default));
        Assert.Contains("Điểm lấy gốc",error.Message);Assert.Equal(before,await f.Db.TransportRequests.CountAsync());
    }

    [Log31Fact]
    public async Task WarehouseReturnStillRequiresVerifiedDepotAndCreatesNoDraftOnFailure()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10);
        f.Clock.Now=f.Day.AddHours(2);await FulfillmentRun(f,trip,7);await CloseOperationally(f,trip);
        var source=Assert.Single(await FailureOps(f).SourcesAsync(default));var before=await f.Db.TransportRequests.CountAsync();
        var ops=new TripOperationsService(f.Db,f.Clock,Options.Create(new CompanyHandoverOptions()));
        var error=await Assert.ThrowsAsync<ConflictException>(()=>ops.CreateAsync(new(Guid.NewGuid(),source.RequestId,[new(source.ItemId,source.RowVersion,3,3)],PickupContactName:"Warehouse",PickupContactPhone:"0901234567"),f.Admin,default));
        Assert.Contains("Kho đã xác minh",error.Message);Assert.Equal(before,await f.Db.TransportRequests.CountAsync());
    }

    [Log31Fact]
    public async Task IncidentFailureKeepsReleasedWarehouseCommandHashesAndReplayAcrossAddedSourceOptions()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10);
        f.Clock.Now=f.Day.AddHours(2);await FulfillmentRun(f,trip,7);await CloseOperationally(f,trip);
        var ops=FailureOps(f);var source=Assert.Single(await ops.SourcesAsync(default));
        var command=new CreateRedelivery(Guid.NewGuid(),source.RequestId,[new(source.ItemId,source.RowVersion,3,3)],PickupContactName:"Warehouse",PickupContactPhone:"0901234567");
        // Released payload shape, before SourceKind/ConfirmOriginalStock existed.
        var legacy=new {command.CommandId,command.ParentRequestId,Items=new[]{new{SourceItemId=source.ItemId,SourceVersion=source.RowVersion,Quantity=3m,WeightKg=3m,VolumeM3=(decimal?)null}},
            command.RequestedDeliveryAt,command.PickupContactName,command.PickupContactPhone};
        var hash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(legacy)));
        var draft=await ops.CreateAsync(command,f.Admin,default);
        var stored=await f.Db.IdempotencyRequests.AsNoTracking().SingleAsync(i=>i.AccountId==f.Admin&&i.IdempotencyKey==command.CommandId.ToString("N"));
        Assert.Equal(hash,stored.RequestHash);
        Assert.Equal(draft.RequestId,(await ops.CreateAsync(command,f.Admin,default)).RequestId);
        Assert.Equal(1,await f.Db.AuditLogs.CountAsync(a=>a.EntityId==draft.RequestId&&a.Action=="REDELIVERY_CREATED"));
        var readyCommand=new RedeliveryAction(draft.RowVersion,Guid.NewGuid());
        var legacyReady=new{readyCommand.RowVersion,readyCommand.CommandId,readyCommand.Reason};
        var readyHash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(legacyReady)));
        var ready=await ops.ReadyAsync(draft.RequestId,readyCommand,f.Admin,default);
        stored=await f.Db.IdempotencyRequests.AsNoTracking().SingleAsync(i=>i.AccountId==f.Admin&&i.IdempotencyKey==readyCommand.CommandId.ToString("N"));
        Assert.Equal(readyHash,stored.RequestHash);Assert.Equal(ready.RowVersion,(await ops.ReadyAsync(draft.RequestId,readyCommand,f.Admin,default)).RowVersion);
        var cancelCommand=new RedeliveryAction(ready.RowVersion,Guid.NewGuid(),"Warehouse legacy reservation release");
        var canceled=await ops.CancelAsync(draft.RequestId,cancelCommand,f.Admin,default);
        Assert.Equal(canceled.RowVersion,(await ops.CancelAsync(draft.RequestId,cancelCommand,f.Admin,default)).RowVersion);
        Assert.Equal(0,Assert.Single(await ops.SourcesAsync(default)).ReservedQuantity);
    }
}

public sealed partial class TripExecutionPostgreSqlTests
{
    private static async Task<long> AdminFailedCargo(ReturnSourceFixture f,bool driverPending=false)
    {
        var (trip,report)=await FailureTrip(f);await FulfillmentRun(f,trip,7,finishWork:false);
        var check=await FailureOps(f).FailureCheckAsync(trip,default);
        await FailureOps(f).FailAsync(trip,new(check.RowVersion,Guid.NewGuid(),report.Id),f.Admin,default);
        if(driverPending)await f.CommandAsync(trip,"company-arrive");return trip;
    }
    private static AdminHandoverInput AdminInput(ExecutionProgress p)=>new(p.RowVersion,Guid.NewGuid(),
        p.Stops.SelectMany(s=>s.Cargo).GroupBy(c=>c.Id).Select(g=>g.First()).Where(c=>c.CollectedQuantity>c.DeliveredQuantity)
        .Select(c=>new CargoActual(c.Id,c.CollectedQuantity-c.DeliveredQuantity,0,"Actual company receipt")).ToArray(),"Company received cargo while Driver cannot operate");

    [Log31Fact]
    public async Task AdminHandoverInactiveDriverUsesExistingPendingAndWarehouseConfirmationWithoutLocatingDriver()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await AdminFailedCargo(f,true);using var storage=new IncidentStorage();
        var service=new TripExecutionService(f.Db,f.Clock,TestDepot,storage.Store(),f.Routes);
        using var app=new TripExecutionApiFactory(storageRoot:storage.Root);using var http=app.CreateClient();http.DefaultRequestHeaders.Authorization=new("Bearer",await app.TokenAsync(f.Admin));
        var p=await service.ReadAsync(f.Admin,trip,default);var original=p.Handover!.Id;
        await f.Sql($"UPDATE drivers SET employment_status='ON_LEAVE' WHERE driver_id={f.Driver}; UPDATE accounts SET status='LOCKED' WHERE account_id={f.DriverAccount}");
        var prepare=AdminInput(p);
        p=await service.CommandAsync(f.Admin,trip,"admin-company-arrive",null,prepare,default);
        Assert.Equal(original,p.Handover!.Id);Assert.Equal("ADMIN",p.Handover.RecordedSource);
        Assert.Equal(original,(await service.CommandAsync(f.Admin,trip,"admin-company-arrive",null,prepare,default)).Handover!.Id);
        using var form=new MultipartFormDataContent();var content=new ByteArrayContent(IncidentPng());content.Headers.ContentType=new("image/png");form.Add(content,"file","receipt.png");
        var response=await http.PostAsync($"/api/trip-execution/{trip}/admin-evidence",form);Assert.Equal(HttpStatusCode.OK,response.StatusCode);
        var file=(await response.Content.ReadFromJsonAsync<ExecutionFile>())!;
        Assert.Equal(f.Admin,await f.Db.Attachments.Where(a=>a.Id==file.Id).Select(a=>a.UploadedByAccountId).SingleAsync());
        var record=AdminInput(p);
        await Assert.ThrowsAsync<BadRequestException>(()=>service.CommandAsync(f.Admin,trip,"admin-handover",null,record with{Reason=" "},default));
        await Assert.ThrowsAsync<BadRequestException>(()=>service.CommandAsync(f.Admin,trip,"admin-handover",null,record with{Items=[record.Items.Single() with{CargoLotId=long.MaxValue}]},default));
        await Assert.ThrowsAsync<ConflictException>(()=>service.CommandAsync(f.Admin,trip,"admin-handover",null,record with{RowVersion=p.RowVersion-1},default));
        await Assert.ThrowsAsync<BadRequestException>(()=>service.CommandAsync(f.Admin,trip,"admin-handover",null,record with{Items=[record.Items.Single() with{Quantity=4}]},default));
        p=await service.CommandAsync(f.Admin,trip,"admin-handover",null,record,default);
        Assert.Equal("Failed",p.Status);Assert.Null(p.WorkCompletedAt);Assert.Equal(f.Admin,p.Handover!.RecordedByAccountId);
        Assert.NotNull(p.Handover.RecordedByName);Assert.NotNull(p.Handover.RecordedAt);Assert.Equal(record.Reason,p.Handover.RecordedReason);
        Assert.Equal(3,Assert.Single(p.Handover.Items).WeightKg);
        Assert.Equal(p.RowVersion,(await service.CommandAsync(f.Admin,trip,"admin-handover",null,record,default)).RowVersion);
        await Assert.ThrowsAsync<ConflictException>(()=>service.UploadAsync(f.Admin,trip,null,"receipt.png","image/png",IncidentPng(3),default));Assert.Single(Directory.GetFiles(storage.Root));
        Assert.Equal(0,Assert.Single(await FailureOps(f).SourcesAsync(default)).AvailableQuantity);
        Assert.Null(await FailedTripLocation.ReadAsync(f.Db,trip,f.Driver,default));
        Assert.False(await f.Db.Database.SqlQuery<bool>($"SELECT public.log39_driver_departure_ready({f.Driver},0) AS \"Value\"").SingleAsync());
        await Assert.ThrowsAsync<ForbiddenException>(()=>service.ReadAsync(f.DriverAccount,trip,default));
        await f.Sql($"UPDATE accounts SET status='ACTIVE' WHERE account_id={f.DriverAccount}");
        var read=await service.ReadAsync(f.DriverAccount,trip,default);Assert.Equal("ADMIN",read.Handover!.RecordedSource);Assert.False(read.CanHandover);
        p=await service.CommandAsync(f.Admin,trip,"confirm-handover",null,new HandoverInput(p.RowVersion,Guid.NewGuid(),p.Handover.Items),default);
        Assert.Equal(3,Assert.Single(await FailureOps(f).SourcesAsync(default)).AvailableQuantity);
        Assert.Null(await FailedTripLocation.ReadAsync(f.Db,trip,f.Driver,default));
        await f.Sql($"UPDATE drivers SET employment_status='ACTIVE' WHERE driver_id={f.Driver}");
        read=await service.ReadAsync(f.DriverAccount,trip,default);Assert.True(read.DepotReturn!.CanConfirm);Assert.Null(read.DepotReturn.ReturnedAt);
        await service.CommandAsync(f.DriverAccount,trip,"depot-return-confirm",null,new ExecutionCommand(read.RowVersion,Guid.NewGuid()),default);
        Assert.NotNull(await FailedTripLocation.ReadAsync(f.Db,trip,f.Driver,default));
        Assert.Equal(1,await f.Db.ReturnHandovers.CountAsync(h=>h.TripId==trip));
        Assert.Null((await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip)).CompletedAt);
        await MaintenanceDriver(f);var child=await Supplement(f,trip);await FulfillmentRun(f,child.Trip,3);await CloseOperationally(f,child.Trip);
        var root=await Progress(f,await RequestFor(f,trip));Assert.True(root.TransportCompleted);Assert.True(root.CanAssessFinalCollection);Assert.Equal("COMPLETED",root.RootStatus);
        await MaintenanceHttpAgreement(f,http,root.RootRequestId!.Value,"COMPLETED");
        // Same signed-root/payment guard as LOG-34: the supplement has no independent payment.
        await f.Sql($"INSERT INTO payment_transactions(contract_id,purpose,provider,status,expected_amount,paid_amount,paid_at,amount_comparison_status,confirmed_by_account_id,command_id) VALUES ({root.CurrentContractId},'FINAL_PAYMENT','MANUAL','SUCCESS',50,50,now(),'EXACT',{f.Admin},'{Guid.NewGuid()}')");
        await using(var tx=await f.Db.Database.BeginTransactionAsync())
        {
            await new RequestFulfillmentService(f.Db,f.Clock).CloseAfterPaymentAsync(root.RootRequestId.Value,root.RootRowVersion,root.Basis,f.Admin,default);
            await tx.CommitAsync();
        }
        var closed=await Progress(f,root.RootRequestId.Value);Assert.Equal("CLOSED",closed.RootStatus);Assert.Equal("Completed",closed.ExecutionProgressCode);Assert.True(closed.CurrentContractActive);
        var failed=await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip);Assert.Equal(TripStatus.Failed,failed.Status);Assert.Null(failed.WorkCompletedAt);Assert.Null(failed.CompletedAt);
    }

    [Log31Fact]
    public async Task AdminHandoverRejectsWrongRoleStateEmptyCargoAndUnsupportedOrdinaryOperations()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var (trip,report)=await FailureTrip(f);
        var p=await f.Service.ReadAsync(f.Admin,trip,default);
        await Assert.ThrowsAsync<ConflictException>(()=>f.Service.CommandAsync(f.Admin,trip,"admin-company-arrive",null,AdminInput(p),default));
        await Assert.ThrowsAsync<ForbiddenException>(()=>f.Service.CommandAsync(f.DriverAccount,trip,"admin-company-arrive",null,AdminInput(p),default));
        await Assert.ThrowsAsync<ForbiddenException>(()=>f.Service.CommandAsync(f.Admin,trip,"company-arrive",null,new ExecutionCommand(p.RowVersion,Guid.NewGuid()),default));
        using var app=new TripExecutionApiFactory();using var http=app.CreateClient();http.DefaultRequestHeaders.Authorization=new("Bearer",await app.TokenAsync(f.DriverAccount));
        Assert.Equal(HttpStatusCode.Forbidden,(await http.PostAsJsonAsync($"/api/trip-execution/{trip}/admin-company-arrive",AdminInput(p))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,(await http.GetAsync("/api/trip-operations/redeliveries")).StatusCode);
        http.DefaultRequestHeaders.Authorization=new("Bearer",await app.TokenAsync(f.Admin));
        Assert.Equal(HttpStatusCode.Forbidden,(await http.PostAsJsonAsync($"/api/trip-execution/{trip}/start",new ExecutionCommand(p.RowVersion,Guid.NewGuid()))).StatusCode);
        var check=await FailureOps(f).FailureCheckAsync(trip,default);await FailureOps(f).FailAsync(trip,new(check.RowVersion,Guid.NewGuid(),report.Id),f.Admin,default);
        p=await f.Service.ReadAsync(f.Admin,trip,default);
        await Assert.ThrowsAsync<ConflictException>(()=>f.Service.CommandAsync(f.Admin,trip,"admin-company-arrive",null,AdminInput(p),default));
        Assert.Empty(await f.Db.ReturnHandovers.ToArrayAsync());Assert.Empty(await f.Db.ReturnHandoverItems.ToArrayAsync());
    }

    [Log31Fact]
    public async Task AdminAndDriverConcurrentHandoverProduceOneReceiptAndOneRecordingAudit()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await AdminFailedCargo(f,true);using var storage=new IncidentStorage();
        var service=new TripExecutionService(f.Db,f.Clock,TestDepot,storage.Store(),f.Routes);var p=await service.ReadAsync(f.Admin,trip,default);
        await service.UploadAsync(f.Admin,trip,null,"receipt.png","image/png",IncidentPng(),default);
        var admin=AdminInput(p);var driver=new HandoverInput(p.RowVersion,Guid.NewGuid(),admin.Items);
        async Task<Exception?> Run(bool isAdmin)
        {
            await using var db=UploadDb();var s=new TripExecutionService(db,f.Clock,TestDepot,storage.Store(),f.Routes);
            return await Record.ExceptionAsync(()=>s.CommandAsync(isAdmin?f.Admin:f.DriverAccount,trip,isAdmin?"admin-handover":"handover",null,isAdmin?(object)admin:driver,default));
        }
        var results=await Task.WhenAll(Run(true),Run(false));Assert.Single(results,e=>e==null);Assert.IsType<ConflictException>(Assert.Single(results,e=>e!=null));
        p=await service.ReadAsync(f.Admin,trip,default);Assert.Equal(3,Assert.Single(p.Handover!.Items).Quantity);
        Assert.Equal(1,await f.Db.ReturnHandovers.CountAsync(h=>h.TripId==trip));
        Assert.Equal(1,await f.Db.AuditLogs.CountAsync(a=>a.EntityId==trip&&(a.Action=="EXECUTION_ADMIN_HANDOVER"||a.Action=="EXECUTION_HANDOVER")));
        Assert.Equal(p.Handover.RecordedSource=="DRIVER",await FailedTripLocation.ReadAsync(f.Db,trip,f.Driver,default)!=null);
        await Assert.ThrowsAsync<ConflictException>(()=>service.CommandAsync(f.Admin,trip,"admin-company-arrive",null,AdminInput(p),default));
    }

    [Log31Fact]
    public async Task AdminHandoverPhotoFailureCancellationAndLostCommitPreserveOwnedFilesAndAttribution()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await AdminFailedCargo(f,true);using var storage=new IncidentStorage();
        var service=new TripExecutionService(f.Db,f.Clock,TestDepot,storage.Store(),f.Routes);
        var first=await service.UploadAsync(f.Admin,trip,null,"receipt.png","image/png",IncidentPng(),default);var prior=Assert.Single(Directory.GetFiles(storage.Root));
        foreach(var cancel in new[]{false,true})
        {
            await using var db=UploadDb(new UploadFailure(storage.Root,cancel));var failing=new TripExecutionService(db,f.Clock,TestDepot,storage.Store(),f.Routes);
            if(cancel)await Assert.ThrowsAsync<OperationCanceledException>(()=>failing.UploadAsync(f.Admin,trip,null,"receipt.png","image/png",IncidentPng(1),default));
            else await Assert.ThrowsAsync<InvalidOperationException>(()=>failing.UploadAsync(f.Admin,trip,null,"receipt.png","image/png",IncidentPng(1),default));
            Assert.Equal(prior,Assert.Single(Directory.GetFiles(storage.Root)));Assert.Equal(1,await f.Db.Attachments.CountAsync(a=>a.EntityType==AttachmentEntityType.ReturnHandover));
        }
        await using(var db=UploadDb(new LostCommitAcknowledgement()))
            await Assert.ThrowsAsync<IOException>(()=>new TripExecutionService(db,f.Clock,TestDepot,storage.Store(),f.Routes).UploadAsync(f.Admin,trip,null,"receipt.png","image/png",IncidentPng(2),default));
        Assert.Equal(2,Directory.GetFiles(storage.Root).Length);
        var retry=await service.UploadAsync(f.Admin,trip,null,"receipt.png","image/png",IncidentPng(2),default);
        Assert.Equal(2,Directory.GetFiles(storage.Root).Length);Assert.Equal(f.Admin,await f.Db.Attachments.Where(a=>a.Id==retry.Id).Select(a=>a.UploadedByAccountId).SingleAsync());
        Assert.Equal(IncidentPng(),(await service.DownloadAsync(f.DriverAccount,trip,first.Id,default)).Bytes);
    }

    [Log31Fact]
    public async Task AdminHandoverPhotoLimitsAndConcurrentDuplicateCreateNoUnusedFiles()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await AdminFailedCargo(f,true);using var storage=new IncidentStorage();
        async Task<ExecutionFile> Upload(int variant)
        {await using var db=UploadDb();return await new TripExecutionService(db,f.Clock,TestDepot,storage.Store(),f.Routes).UploadAsync(f.Admin,trip,null,"receipt.png","image/png",IncidentPng(variant),default);}
        var pair=await Task.WhenAll(Upload(1),Upload(1));Assert.Equal(pair[0].Id,pair[1].Id);Assert.Single(Directory.GetFiles(storage.Root));
        for(var i=2;i<=10;i++)await Upload(i);
        await Assert.ThrowsAsync<BadRequestException>(()=>Upload(11));Assert.Equal(10,Directory.GetFiles(storage.Root).Length);
        Assert.Equal(10,await f.Db.Attachments.CountAsync(a=>a.EntityType==AttachmentEntityType.ReturnHandover));
        Assert.Equal(pair[0].Id,(await Upload(1)).Id);
    }

    [Log31Fact]
    public async Task RootScopePaginatesBeforeFilteringAndRedeliveryHistorySurvivesConsumedAndCancelledSources()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var (trip,report)=await FailureTrip(f);var ops=FailureOps(f);
        var check=await ops.FailureCheckAsync(trip,default);await ops.FailAsync(trip,new(check.RowVersion,Guid.NewGuid(),report.Id),f.Admin,default);
        var s=Assert.Single(await ops.SourcesAsync(default));
        CreateRedelivery Input(decimal q)=>new(Guid.NewGuid(),s.RequestId,[new(s.ItemId,s.RowVersion,q,q,SourceKind:"Uncollected")],PickupContactName:"Original",PickupContactPhone:"0901234567",ConfirmOriginalStock:true);
        var canceled=await ops.CreateAsync(Input(5),f.Admin,default);await ops.CancelAsync(canceled.RequestId,new(canceled.RowVersion,Guid.NewGuid(),"Historical draft"),f.Admin,default);
        var draft=await ops.CreateAsync(Input(10),f.Admin,default);Assert.Equal(0,Assert.Single(await ops.SourcesAsync(default)).AvailableQuantity);
        var read=new TransportRequestReadService(f.Db,f.Clock);
        var roots=await f.Db.TransportRequests.AsNoTracking().Where(r=>r.DeletedAt==null&&r.RequestType==TransportRequestType.Normal&&r.ParentRequestId==null).OrderByDescending(r=>r.CreatedAt).ThenByDescending(r=>r.Id).Select(r=>r.Id).ToArrayAsync();
        var seen=new List<long>();for(var page=1;page<=roots.Length;page++)
        {var result=await read.GetPageAsync(new(){Scope="Roots",Page=page,PageSize=1});Assert.Equal(roots.Length,result.TotalCount);Assert.Equal("Normal",Assert.Single(result.Items).RequestType);seen.Add(result.Items[0].Id);}
        Assert.Equal(roots,seen);
        Assert.Equal(0,(await read.GetPageAsync(new(){Scope="Roots",Search=draft.RequestCode})).TotalCount);
        Assert.Equal(draft.RequestId,Assert.Single((await read.GetPageAsync(new(){Search=draft.RequestCode})).Items).Id);
        Assert.Equal(2,(await read.GetPageAsync(new(){Scope="Redeliveries"})).TotalCount);
        Assert.Equal(0,(await read.GetPageAsync(new(){Scope="Roots",Status="Cancelled"})).TotalCount);
        var records=await ops.RecordsAsync(default);Assert.Equal(2,records.Count);Assert.Contains(records,r=>r.RequestId==canceled.RequestId&&r.Status=="Cancelled");
        Assert.All(records,r=>{Assert.Equal(s.RequestId,r.ParentRequestId);Assert.Equal(s.RequestId,r.RootRequestId);Assert.NotNull(r.RootRequestCode);});
        var detail=await read.GetByIdAsync(draft.RequestId);Assert.Equal(s.RequestId,detail.Request.Fulfillment!.RootRequestId);
        Assert.Equal("Redelivery",detail.Request.RequestType);
        await Assert.ThrowsAsync<BadRequestException>(()=>read.GetPageAsync(new(){Scope="invalid"}));
    }

    [Log31Fact]
    public async Task AdminHandoverMigrationFreshUpgradeRerunPreservesEarlierJournal()
    {
        await using(var f=await ReturnSourceFixture.CreateAsync(beforeAdminHandover:true))
        {
            var trip=await AdminFailedCargo(f,true);var p=await f.Service.ReadAsync(f.DriverAccount,trip,default);
            await f.Sql($"INSERT INTO attachments(entity_type,entity_id,file_name,content_type,file_size_bytes,file_hash,storage_path,uploaded_by_account_id) VALUES ('RETURN_HANDOVER',{p.Handover!.Id},'legacy.png','image/png',1,repeat('a',64),'legacy-receipt',{f.DriverAccount})");
            await f.Service.CommandAsync(f.DriverAccount,trip,"handover",null,new HandoverInput(p.RowVersion,Guid.NewGuid(),AdminInput(p).Items),default);
            var before=(string)(await new Npgsql.NpgsqlCommand($"SELECT to_jsonb(h)::text FROM return_handovers h WHERE trip_id={trip}",f.Connection).ExecuteScalarAsync())!;
            await f.ApplyAsync(new Logistics.Infrastructure.Persistence.Migrations.MigrationCatalog().Scripts.Single(s=>s.Name=="20261216_090002_LOG_39_admin_failed_handover.sql"));
            var after=(string)(await new Npgsql.NpgsqlCommand($"SELECT (to_jsonb(h)-'recorded_source'-'recorded_by_account_id'-'recorded_reason'-'recorded_at')::text FROM return_handovers h WHERE trip_id={trip}",f.Connection).ExecuteScalarAsync())!;
            Assert.Equal(before,after);p=await f.Service.ReadAsync(f.DriverAccount,trip,default);Assert.Equal("DRIVER",p.Handover!.RecordedSource);Assert.Null(p.Handover.RecordedByAccountId);
            Assert.NotNull(await FailedTripLocation.ReadAsync(f.Db,trip,f.Driver,default));
        }
        await VerifyForward("20261216_090002_LOG_39_admin_failed_handover.sql");
    }

    [Log31Fact]
    public async Task AdminHandoverPhotoTotalBytesAndInvalidContentRejectBeforeCreatingFiles()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await AdminFailedCargo(f,true);using var storage=new IncidentStorage();
        var service=new TripExecutionService(f.Db,f.Clock,TestDepot,storage.Store(),f.Routes);
        foreach(var (variant,length) in new[]{(1,4_000_000),(2,4_000_000),(3,2_000_000)})await service.UploadAsync(f.Admin,trip,null,"receipt.png","image/png",IncidentPng(variant,length),default);
        await Assert.ThrowsAsync<BadRequestException>(()=>service.UploadAsync(f.Admin,trip,null,"receipt.png","image/png",IncidentPng(4,1_000_000),default));
        await Assert.ThrowsAsync<BadRequestException>(()=>service.UploadAsync(f.Admin,trip,null,"receipt.png","image/png",IncidentPng(5,5_000_001),default));
        await Assert.ThrowsAsync<BadRequestException>(()=>service.UploadAsync(f.Admin,trip,null,"receipt.png","image/png",[1,2,3],default));
        Assert.Equal(3,Directory.GetFiles(storage.Root).Length);Assert.Equal(10_000_000,await f.Db.Attachments.Where(a=>a.EntityType==AttachmentEntityType.ReturnHandover).SumAsync(a=>a.FileSizeBytes));
    }

    [Log31Fact]
    public async Task AdminPendingRequiresDriversOwnArrivalBeforeDriverHandoverCanBecomeLocationEvidence()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await AdminFailedCargo(f);using var storage=new IncidentStorage();
        var service=new TripExecutionService(f.Db,f.Clock,TestDepot,storage.Store(),f.Routes);var p=await service.ReadAsync(f.Admin,trip,default);
        p=await service.CommandAsync(f.Admin,trip,"admin-company-arrive",null,AdminInput(p),default);var id=p.Handover!.Id;
        var file=await service.UploadAsync(f.Admin,trip,null,"receipt.png","image/png",IncidentPng(),default);
        var input=new HandoverInput(p.RowVersion,Guid.NewGuid(),AdminInput(p).Items);
        await Assert.ThrowsAsync<ConflictException>(()=>service.CommandAsync(f.DriverAccount,trip,"handover",null,input,default));
        Assert.Null(await FailedTripLocation.ReadAsync(f.Db,trip,f.Driver,default));
        p=await service.CommandAsync(f.DriverAccount,trip,"company-arrive",null,new ExecutionCommand(p.RowVersion,Guid.NewGuid()),default);
        Assert.Equal(id,p.Handover!.Id);Assert.Equal("DRIVER",p.Handover.RecordedSource);
        p=await service.CommandAsync(f.DriverAccount,trip,"handover",null,new HandoverInput(p.RowVersion,Guid.NewGuid(),input.Items),default);
        Assert.NotNull(await FailedTripLocation.ReadAsync(f.Db,trip,f.Driver,default));Assert.Equal(1,await f.Db.ReturnHandovers.CountAsync(h=>h.TripId==trip));
        Assert.Equal(f.Admin,await f.Db.Attachments.Where(a=>a.Id==file.Id).Select(a=>a.UploadedByAccountId).SingleAsync());
        Assert.Equal(1,await f.Db.AuditLogs.CountAsync(a=>a.EntityId==trip&&a.Action=="EXECUTION_ADMIN_COMPANY_ARRIVE"));
        Assert.Equal(1,await f.Db.AuditLogs.CountAsync(a=>a.EntityId==trip&&a.Action=="EXECUTION_COMPANY_ARRIVE"));
    }
}

public sealed partial class TripExecutionPostgreSqlTests
{
    [Log31Fact]
    public Task FailedHistoryWithoutRedeliveryAllowsLatestDeliveredWorkToStartReturnGpsAndConfirm()
        => RunFailedHistoryAllowsLatestDeliveredWorkToStartReturnGpsAndConfirmAsync(redelivery: false, adminReceipt: false);

    [Log31Fact]
    public Task FailedHistoryWithDriverRedeliveryAllowsLatestDeliveredWorkToStartReturnGpsAndConfirm()
        => RunFailedHistoryAllowsLatestDeliveredWorkToStartReturnGpsAndConfirmAsync(redelivery: true, adminReceipt: false);

    [Log31Fact]
    public Task FailedHistoryWithAdminHandoverAllowsLatestDeliveredWorkToStartReturnGpsAndConfirm()
        => RunFailedHistoryAllowsLatestDeliveredWorkToStartReturnGpsAndConfirmAsync(redelivery: true, adminReceipt: true);

    private async Task RunFailedHistoryAllowsLatestDeliveredWorkToStartReturnGpsAndConfirmAsync(bool redelivery,bool adminReceipt)
    {
        await using var f=await ReturnSourceFixture.CreateAsync();
        var (failed,incident)=await FailureTrip(f);
        if(redelivery)await FulfillmentRun(f,failed,7,finishWork:false);
        var check=await FailureOps(f).FailureCheckAsync(failed,default);
        await FailureOps(f).FailAsync(failed,new(check.RowVersion,Guid.NewGuid(),incident.Id),f.Admin,default);
        f.Clock.Now+=TimeSpan.FromMinutes(1);
        if(redelivery)
        {
            var p=await f.Service.ReadAsync(f.DriverAccount,failed,default);
            p=adminReceipt
                ? await f.Service.CommandAsync(f.Admin,failed,"admin-company-arrive",null,AdminInput(p),default)
                : await f.CommandAsync(failed,"company-arrive");
            await f.Sql($"INSERT INTO attachments(entity_type,entity_id,file_name,content_type,file_size_bytes,file_hash,storage_path,uploaded_by_account_id) VALUES ('RETURN_HANDOVER',{p.Handover!.Id},'fixture.png','image/png',1,repeat('b',64),'FAILED-RETURN-fixture',{f.DriverAccount})");
            var held=new[]{new CargoActual(p.Stops[0].Cargo.Single().Id,3,3,"Actual driver handover")};
            p=adminReceipt
                ? await f.Service.CommandAsync(f.Admin,failed,"admin-handover",null,AdminInput(p),default)
                : await f.Service.CommandAsync(f.DriverAccount,failed,"handover",null,new HandoverInput(p.RowVersion,Guid.NewGuid(),held),default);
            await f.Service.CommandAsync(f.Admin,failed,"confirm-handover",null,new HandoverInput(p.RowVersion,Guid.NewGuid(),held),default);
            if(adminReceipt)
            {
                Assert.Null(await FailedTripLocation.ReadAsync(f.Db,failed,f.Driver,default));
                Assert.False(await f.Db.Database.SqlQuery<bool>($"SELECT public.log39_driver_departure_ready({f.Driver},0) AS \"Value\"").SingleAsync());
                await f.CommandAsync(failed,"depot-return-confirm");
            }
        }
        else await f.CommandAsync(failed,"depot-return-confirm");
        Assert.NotNull(await FailedTripLocation.ReadAsync(f.Db,failed,f.Driver,default));
        long latest;
        if(redelivery)latest=(await Supplement(f,failed)).Trip;
        else
        {
            var start=f.Clock.Now.AddHours(2);latest=await f.AssignAsync(start,manifestQuantity:10);f.Clock.Now=start;
        }
        var finished=await FulfillmentRun(f,latest,redelivery?3:10);
        Assert.Equal("AwaitingReconciliation",finished.Status);
        Assert.NotNull(finished.WorkCompletedAt);
        Assert.True(finished.DepotReturn!.CanStart);
        Assert.Null(await f.TrySqlReturnAsync(latest));
        Assert.False(await f.Db.Database.SqlQuery<bool>($"SELECT public.is_current_depot_return_source({latest},{long.MaxValue}) AS \"Value\"").SingleAsync());
        await Assert.ThrowsAsync<ForbiddenException>(()=>f.Service.CommandAsync(f.Admin,latest,"depot-return-start",null,new ExecutionCommand(finished.RowVersion,Guid.NewGuid()),default));
        var stranger=await TripExecutionSeed.CreateAsync(f.Connection);
        await Assert.ThrowsAsync<NotFoundException>(()=>f.Service.CommandAsync(stranger.DriverAccount,latest,"depot-return-start",null,new ExecutionCommand(finished.RowVersion,Guid.NewGuid()),default));
        await Assert.ThrowsAsync<ConflictException>(()=>f.Service.CommandAsync(f.DriverAccount,latest,"depot-return-start",null,new ExecutionCommand(finished.RowVersion-1,Guid.NewGuid()),default));
        Assert.False((await f.Service.ReadGpsJourneyAsync(f.DriverAccount,latest,default)).CanSend);
        using var app=new TripExecutionApiFactory(planningRoutes:true);
        using var timedApp=app.WithWebHostBuilder(b=>b.ConfigureTestServices(s=>s.AddSingleton<TimeProvider>(f.Clock)));
        using var http=timedApp.CreateClient();http.DefaultRequestHeaders.Authorization=new("Bearer",await app.TokenAsync(f.DriverAccount));
        var startCommand=new ExecutionCommand(finished.RowVersion,Guid.NewGuid());
        var response=await http.PostAsJsonAsync($"/api/trip-execution/{latest}/depot-return-start",startCommand);
        Assert.Equal(HttpStatusCode.OK,response.StatusCode);
        var started=(await response.Content.ReadFromJsonAsync<ExecutionProgress>())!;
        Assert.Equal(f.Clock.Now,started.DepotReturn!.StartedAt);
        Assert.Equal(HttpStatusCode.OK,(await http.PostAsJsonAsync($"/api/trip-execution/{latest}/depot-return-start",startCommand)).StatusCode);
        var flag=new SimulationSwitch();var service=SimService(f,flag);
        var journey=await service.ReadGpsJourneyAsync(f.DriverAccount,latest,default);
        Assert.True(journey.CanSend);Assert.Equal("DepotReturn",journey.Segment!.Kind);
        var gps=new RealtimeTripService(f.Db,f.Clock,flag,TestDepot);
        await gps.RecordLocationAsync(f.DriverAccount,new(latest,10m,106m,10,true,f.Clock.Now,Guid.NewGuid(),journey.Basis),default);
        f.Clock.Now+=TimeSpan.FromSeconds(31);
        await gps.RecordLocationAsync(f.DriverAccount,new(latest,10m,106m,10,false,f.Clock.Now,Guid.NewGuid()),default);
        var monitor=new SimulationMonitoringService(f.Db,flag,service,f.Clock);
        Assert.Equal(latest,(await monitor.SnapshotAsync(f.Admin,default)).Drivers.Single(d=>d.DriverId==f.Driver).TripId);
        output.WriteLine(await f.Db.Database.SqlQuery<string>($"""
            SELECT jsonb_build_object('clock',{f.Clock.Now},'databaseClock',clock_timestamp(),
             'started',t.depot_return_started_at,'workEnd',t.work_completed_at,'source',t.work_end_source,
             'completion',public.has_actual_completion(t.trip_id,t.depot_return_driver_id),
             'unresolved',public.company_work_unresolved(t.trip_id),
             'current',public.is_current_depot_return_source(t.trip_id,t.depot_return_driver_id))::text AS "Value"
            FROM public.trips t WHERE trip_id={latest}
            """).SingleAsync());
        var returned=await f.CommandAsync(latest,"depot-return-confirm");
        Assert.NotNull(returned.DepotReturn!.ReturnedAt);
        Assert.Equal(started.DepotReturn!.StartedAt,returned.DepotReturn.StartedAt);
        Assert.Equal(started.DepotReturn.EstimatedAt,returned.DepotReturn.EstimatedAt);
        Assert.False((await service.ReadGpsJourneyAsync(f.DriverAccount,latest,default)).CanSend);
        await Assert.ThrowsAsync<ForbiddenException>(()=>gps.RecordLocationAsync(f.DriverAccount,new(latest,10m,106m,10,false,f.Clock.Now,Guid.NewGuid()),default));
        var old=await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==failed);
        Assert.Equal(TripStatus.Failed,old.Status);Assert.NotNull((await FailureOps(f).FailureCheckAsync(failed,default)).FailedAt);Assert.Null(old.WorkCompletedAt);Assert.Null(old.CompletedAt);
        Assert.Equal(redelivery?1:0,await f.Db.ReturnHandovers.CountAsync(h=>h.TripId==failed));
        Assert.Equal(1,await f.Db.AuditLogs.CountAsync(a=>a.EntityId==latest&&a.Action=="EXECUTION_DEPOT_RETURN_START"));
    }

    [Log31Fact]
    public async Task FailedHistoryTerminationDoesNotInventPositionAndMultiplePredecessorsDoNotBlockNewWork()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();
        var failedTrips=new List<long>();
        foreach(var hour in new[]{2,4})
        {
            var start=f.Day.AddHours(hour);var trip=await f.AssignAsync(start,manifestQuantity:10);f.Clock.Now=start;
            await f.CommandAsync(trip,"start");
            var incident=await FailureIncidents(f).CreateAsync(f.DriverAccount,new(trip,null,"OTHER","Historical failure","CANNOT_CONTINUE",null,Guid.NewGuid()),default);
            var check=await FailureOps(f).FailureCheckAsync(trip,default);
            var failed=await FailureOps(f).FailAsync(trip,new(check.RowVersion,Guid.NewGuid(),incident.Id),f.Admin,default);
            Assert.Equal(failed.FailedAt,await FailedTripLocation.ReadHistoricalEndAsync(f.Db,trip,f.Driver,default));
            Assert.Null(await FailedTripLocation.ReadAsync(f.Db,trip,f.Driver,default));
            Assert.False(await f.Db.Database.SqlQuery<bool>($"SELECT public.log39_driver_departure_ready({f.Driver},0) AS \"Value\"").SingleAsync());
            // Termination alone is not a position and cannot authorize departure.
            f.Clock.Now+=TimeSpan.FromMinutes(1);await f.CommandAsync(trip,"depot-return-confirm");failedTrips.Add(trip);
        }
        var latest=await f.AssignAsync(f.Day.AddHours(6),manifestQuantity:10);f.Clock.Now=f.Day.AddHours(6);
        var p=await FulfillmentRun(f,latest,10);
        Assert.True(p.DepotReturn!.CanStart);Assert.Null(await f.TrySqlReturnAsync(latest));
        Assert.Empty(await f.Db.ReturnHandovers.ToArrayAsync());
        Assert.Equal(2,await f.Db.Trips.CountAsync(t=>failedTrips.Contains(t.Id)&&t.Status==TripStatus.Failed&&t.WorkCompletedAt==null&&t.CompletedAt==null));
    }

    [Log31Fact]
    public async Task FailedHistoryBasisChangesDuringProviderRejectReturnWithoutSavingAudit()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var (failed,incident)=await FailureTrip(f);
        var check=await FailureOps(f).FailureCheckAsync(failed,default);
        await FailureOps(f).FailAsync(failed,new(check.RowVersion,Guid.NewGuid(),incident.Id),f.Admin,default);
        f.Clock.Now+=TimeSpan.FromMinutes(1);await f.CommandAsync(failed,"depot-return-confirm");
        var start=f.Clock.Now.AddHours(1);var latest=await f.AssignAsync(start,manifestQuantity:10);f.Clock.Now=start;
        var p=await FulfillmentRun(f,latest,10);Assert.True(p.DepotReturn!.CanStart);
        // A new future assignment is valid in isolation, but changes the history snapshot
        // used by the in-flight route request. Do not commit its stale basis.
        f.Routes.BeforeRoute=async()=>{await f.AssignAsync(f.Clock.Now.AddHours(3));};
        await Assert.ThrowsAsync<ConflictException>(()=>f.Service.CommandAsync(f.DriverAccount,latest,"depot-return-start",null,new ExecutionCommand(p.RowVersion,Guid.NewGuid()),default));
        Assert.Null((await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==latest)).DepotReturnStartedAt);
        Assert.Equal(0,await f.Db.AuditLogs.CountAsync(a=>a.EntityId==latest&&a.Action=="EXECUTION_DEPOT_RETURN_START"));
    }

    [Log31Fact]
    public Task FailedHistoryReturnMigrationFreshUpgradeRerunPreservesJournalAndData()=>VerifyForward("20261216_090003_LOG_39_failed_history_depot_return.sql");

    [Log31Fact]
    public async Task FailedHistoryGpsProviderRejectsChangedBasisWithoutReplacingSavedReturn()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var (failed,incident)=await FailureTrip(f);
        var check=await FailureOps(f).FailureCheckAsync(failed,default);
        await FailureOps(f).FailAsync(failed,new(check.RowVersion,Guid.NewGuid(),incident.Id),f.Admin,default);
        f.Clock.Now+=TimeSpan.FromMinutes(1);await f.CommandAsync(failed,"depot-return-confirm");
        var start=f.Clock.Now.AddHours(1);var latest=await f.AssignAsync(start,manifestQuantity:10);f.Clock.Now=start;
        await FulfillmentRun(f,latest,10);await f.CommandAsync(latest,"depot-return-start");
        var before=await f.Db.Trips.AsNoTracking().Where(t=>t.Id==latest).Select(t=>new{
            t.WorkEndLatitude,t.WorkEndLongitude,t.DepotReturnDriverId,t.DepotReturnStartedAt,t.DepotReturnEstimatedAt,t.DepotReturnRouteSeconds}).SingleAsync();
        var flag=new SimulationSwitch();var service=SimService(f,flag);
        var initial=await service.ReadGpsJourneyAsync(f.DriverAccount,latest,default);
        f.Routes.BeforeRoute=async()=>{await f.AssignAsync(f.Clock.Now.AddHours(3));};
        await Assert.ThrowsAsync<ConflictException>(()=>service.ReadGpsJourneyAsync(f.DriverAccount,latest,default));
        var gps=new RealtimeTripService(f.Db,f.Clock,flag,TestDepot);
        await Assert.ThrowsAsync<ForbiddenException>(()=>gps.RecordLocationAsync(f.DriverAccount,new(latest,10m,106m,10,true,f.Clock.Now,Guid.NewGuid(),initial.Basis),default));
        Assert.Empty(await f.Db.GpsLocations.Where(g=>g.TripId==latest).ToArrayAsync());
        f.Routes.BeforeRoute=()=>throw new InvalidOperationException("Confirmation must not recalculate a saved route.");
        await f.CommandAsync(latest,"depot-return-confirm");
        Assert.Equal(before,await f.Db.Trips.AsNoTracking().Where(t=>t.Id==latest).Select(t=>new{
            t.WorkEndLatitude,t.WorkEndLongitude,t.DepotReturnDriverId,t.DepotReturnStartedAt,t.DepotReturnEstimatedAt,t.DepotReturnRouteSeconds}).SingleAsync());
    }
}
