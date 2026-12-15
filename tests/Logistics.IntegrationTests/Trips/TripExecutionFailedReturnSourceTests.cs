using System.Net;
using System.Net.Http.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Realtime;
using Logistics.Contracts.Trips;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Realtime;
using Logistics.Infrastructure.Trips;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.IntegrationTests.Trips;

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
