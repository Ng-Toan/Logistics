using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Trips;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Trips;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Data.Common;
using Npgsql;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
namespace Logistics.IntegrationTests.Trips;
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
    private sealed class LegacyHandoverModel(Microsoft.EntityFrameworkCore.Infrastructure.ModelCustomizerDependencies dependencies):Microsoft.EntityFrameworkCore.Infrastructure.ModelCustomizer(dependencies)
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
