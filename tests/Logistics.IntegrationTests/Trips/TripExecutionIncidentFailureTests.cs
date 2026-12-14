using System.Net;
using System.Net.Http.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Trips;
using Logistics.Contracts.Trips;
using Logistics.Contracts.Incidents;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Incidents;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Trips;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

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
        var migration=Assert.Single(catalog.Scripts,s=>s.Name=="20261211_090000_LOG_39_incident_failed_trip.sql");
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
    public Task IncidentRecoveryMigrationFreshUpgradeAndRerunPreserveHistory()=>VerifyForward("20261211_110000_LOG_39_failed_trip_location_and_stock.sql");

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
