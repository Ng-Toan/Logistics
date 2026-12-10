using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Trips;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Trips;
using Logistics.IntegrationTests.Support;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Logistics.IntegrationTests.Trips;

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
