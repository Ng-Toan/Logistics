using Logistics.Application.Geospatial;
using Logistics.Contracts.Trips;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Trips;
using Logistics.IntegrationTests.Trips;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Logistics.Application.Common.Exceptions;
using Logistics.Domain.Enums;
using System.Net.Http.Json;
using System.Net;

namespace Logistics.IntegrationTests.Trips;

public sealed partial class TripExecutionPostgreSqlTests
{
    [Log31Fact]
    public async Task PendingCompanyHandoverMustNotBeEvaluatedAsFreeAtPlannedCustomerEnd()
    {
        const string cs="Host=127.0.0.1;Port=55431;Database=test_log31_execution;Username=log31_test;Password=log31-test-only";
        await using var c=await Logistics.IntegrationTests.Support.Log31PostgreSql.OpenVerifiedAsync();
        Assert.Equal("test_log31_execution",await new NpgsqlCommand("SELECT current_database()",c).ExecuteScalarAsync());
        await new NpgsqlCommand("DROP SCHEMA public CASCADE; CREATE SCHEMA public",c).ExecuteNonQueryAsync();
        foreach(var script in new Logistics.Infrastructure.Persistence.Migrations.MigrationCatalog().Scripts) { await using var tx=await c.BeginTransactionAsync(); await new NpgsqlCommand(script.Sql,c,tx){CommandTimeout=90}.ExecuteNonQueryAsync();await tx.CommitAsync(); }
        var a=await TripExecutionSeed.CreateAsync(c);
        var b=await TripExecutionSeed.CreateAsync(c);
        async Task<long> Scalar(string sql)=>Convert.ToInt64(await new NpgsqlCommand(sql,c).ExecuteScalarAsync());
        async Task Sql(string sql)=>await new NpgsqlCommand(sql,c).ExecuteNonQueryAsync();
        var v=await Scalar($"INSERT INTO vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3) VALUES ('{a.Code}-v','{a.Code}-vehicle',1000,100) RETURNING vehicle_type_id");
        var d=await Scalar($"INSERT INTO drivers(account_id,vehicle_type_id,driver_code,full_name,phone,license_number,license_expires_at) VALUES ({a.DriverAccount},{v},'{a.Code}-d','Review fixture','{Random.Shared.NextInt64(100000000000,999999999999)}','{a.Code}-license','2031-01-01') RETURNING driver_id");
        var schedule=await Scalar($"INSERT INTO work_schedules(schedule_code,period_start,period_end,status,published_at) SELECT '{a.Code}-s','2030-01-07','2030-01-13','PUBLISHED',CURRENT_TIMESTAMP WHERE NOT EXISTS(SELECT 1 FROM work_schedules WHERE period_start='2030-01-07'); SELECT work_schedule_id FROM work_schedules WHERE period_start='2030-01-07'");
        await Sql($"INSERT INTO work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at) VALUES ({schedule},{d},'SHIFT','MORNING','2030-01-07T06:00:00+07','2030-01-07T14:00:00+07')");
        async Task<long> Trip(long request,string code,string start,string end)
        {
            var id=await Scalar($"INSERT INTO trips(trip_code,request_id,planned_start_at,planned_end_at) VALUES ('{code}',{request},'{start}','{end}') RETURNING trip_id");
            await Sql($"INSERT INTO trip_stops(trip_id,request_stop_id,stop_type,planned_sequence,address,latitude,longitude) SELECT {id},request_stop_id,stop_type,sequence_number,address,latitude,longitude FROM request_stops WHERE request_id={request}");
            return id;
        }
        var first=await Trip(a.Request,a.Code+"-t","2030-01-07T07:00:00+07","2030-01-07T08:00:00+07");
        var second=await Trip(b.Request,b.Code+"-t","2030-01-07T10:00:00+07","2030-01-07T11:00:00+07");
        await using var db=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(cs).Options);
        var planning=new TripPlanningService(db,new Routes(),TimeProvider.System,TestDepot);
        async Task Apply(long trip,DateTimeOffset start)
        {
            var preview=await planning.PreviewTripAsync(trip,default);
            var t=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip);
            await planning.ApplyAsync(trip,new(t.RowVersion,preview.Basis,start.ToUniversalTime()),a.Admin,default);db.ChangeTracker.Clear();
        }
        await Apply(first,DateTimeOffset.Parse("2030-01-07T07:00:00+07:00"));
        var saved=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==first);
        await new DirectAssignmentService(db,TimeProvider.System,planning).AssignAsync(first,d,a.Admin,saved.RowVersion,saved.PlanningBasis!,default);db.ChangeTracker.Clear();
        await Apply(second,DateTimeOffset.Parse("2030-01-07T10:00:00+07:00"));
        var secondSaved=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==second);
        Assert.Equal("Eligible",(await planning.CandidatesAsync(second,default)).Single(x=>x.DriverId==d).Outcome);
        await new DirectAssignmentService(db,TimeProvider.System,planning).AssignAsync(second,d,a.Admin,secondSaved.RowVersion,secondSaved.PlanningBasis!,default);db.ChangeTracker.Clear();
        var oldAssignment=await db.TripAssignments.AsNoTracking().SingleAsync(x=>x.TripId==second&&x.IsCurrent);
        var desired=(await db.TransportRequests.AsNoTracking().SingleAsync(x=>x.Id==b.Request)).RequestedDeliveryAt;
        var replan=await planning.PreviewAssignedAsync(second,DateTimeOffset.Parse("2030-01-07T11:00:00+07:00"),a.Admin,default);
        Assert.Equal("Eligible",replan.Driver.Outcome);
        var change=new AssignedReplanInput(replan.RowVersion,replan.AssignmentId,replan.Plan.Basis,replan.Plan.StartAt!.Value,Guid.NewGuid(),replan.PreviewBasis);
        await planning.ReplanAssignedAsync(second,change,a.Admin,default);
        await planning.ReplanAssignedAsync(second,change,a.Admin,default);db.ChangeTracker.Clear();
        var changed=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==second);
        Assert.Equal(replan.Plan.StartAt,changed.PlannedStartAt);Assert.Equal(replan.Plan.StartAt,changed.ExecutionStartAt);
        Assert.Equal(replan.Plan.CompletionAt,changed.PlannedEndAt);Assert.Equal(replan.Plan.OccupiedUntil,changed.OccupiedUntil);
        Assert.Equal(oldAssignment.Id,(await db.TripAssignments.SingleAsync(x=>x.TripId==second&&x.IsCurrent)).Id);
        Assert.Equal(desired,(await db.TransportRequests.AsNoTracking().SingleAsync(x=>x.Id==b.Request)).RequestedDeliveryAt);
        Assert.Equal(1,await db.AuditLogs.CountAsync(x=>x.EntityId==second&&x.Action=="TRIP_ASSIGNED_REPLANNED"));
        await Assert.ThrowsAsync<ConflictException>(()=>planning.ReplanAssignedAsync(second,change with { CommandId=Guid.NewGuid() },a.Admin,default));
        await Assert.ThrowsAsync<ForbiddenException>(()=>planning.PreviewAssignedAsync(second,change.StartAt,a.DriverAccount,default));
        var outside=await planning.PreviewAssignedAsync(second,DateTimeOffset.Parse("2030-01-07T13:45:00+07:00"),a.Admin,default);
        Assert.NotEqual("Eligible",outside.Driver.Outcome);Assert.Contains(outside.Driver.Issues,x=>x.Code=="Shift");
        var overlap=await planning.PreviewAssignedAsync(second,DateTimeOffset.Parse("2030-01-07T07:30:00+07:00"),a.Admin,default);
        Assert.Contains(overlap.Driver.Issues,x=>x.Code=="Overlap");
        await Sql($"UPDATE drivers SET license_expires_at='2029-12-31' WHERE driver_id={d}");
        var expired=await planning.PreviewAssignedAsync(second,change.StartAt,a.Admin,default);
        Assert.Contains(expired.Driver.Issues,x=>x.Code=="License");
        await Sql($"UPDATE drivers SET license_expires_at='2031-01-01' WHERE driver_id={d}");
        using var httpFactory=new TripExecutionApiFactory(planningRoutes:true);
        using var adminHttp=httpFactory.CreateClient(new(){BaseAddress=new Uri("https://localhost"),AllowAutoRedirect=false});
        adminHttp.DefaultRequestHeaders.Authorization=new("Bearer",await httpFactory.TokenAsync(a.Admin));
        using var httpPreview=await adminHttp.PostAsJsonAsync($"/api/trips/{second}/assigned-plan-preview",new PlanningInput(change.StartAt.AddMinutes(5)));
        Assert.Equal(HttpStatusCode.OK,httpPreview.StatusCode);
        var httpPlan=(await httpPreview.Content.ReadFromJsonAsync<AssignedReplanPreview>())!;
        using var httpSave=await adminHttp.PutAsJsonAsync($"/api/trips/{second}/assigned-plan",new AssignedReplanInput(httpPlan.RowVersion,httpPlan.AssignmentId,httpPlan.Plan.Basis,httpPlan.Plan.StartAt!.Value,Guid.NewGuid(),httpPlan.PreviewBasis));
        Assert.Equal(HttpStatusCode.OK,httpSave.StatusCode);
        using var driverHttp=httpFactory.CreateClient(new(){BaseAddress=new Uri("https://localhost"),AllowAutoRedirect=false});
        driverHttp.DefaultRequestHeaders.Authorization=new("Bearer",await httpFactory.TokenAsync(a.DriverAccount));
        var driverRead=await driverHttp.GetFromJsonAsync<ExecutionProgress>($"/api/trip-execution/{second}");
        Assert.Equal(httpPlan.Plan.StartAt,driverRead!.PlannedStartAt);Assert.Equal(httpPlan.Plan.CompletionAt,driverRead.PlannedCompletionAt);
        var currentPreview=await planning.PreviewAssignedAsync(second,change.StartAt,a.Admin,default);
        await Assert.ThrowsAsync<ConflictException>(()=>new TripPlanningService(db,new CompanyConnectionRoute(601),TimeProvider.System,TestDepot)
            .ReplanAssignedAsync(second,new(currentPreview.RowVersion,currentPreview.AssignmentId,currentPreview.Plan.Basis,change.StartAt,Guid.NewGuid(),currentPreview.PreviewBasis),a.Admin,default));
        var racePreview=await planning.PreviewAssignedAsync(first,DateTimeOffset.Parse("2030-01-07T07:15:00+07:00"),a.Admin,default);
        async Task<Exception?> Race(bool start)
        {
            await using var isolated=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(cs).Options);
            try {
                if(start)await NewExecution(isolated).CommandAsync(a.DriverAccount,first,"start",null,new ExecutionCommand(racePreview.RowVersion,Guid.NewGuid()),default);
                else await new TripPlanningService(isolated,new Routes(),TimeProvider.System,TestDepot).ReplanAssignedAsync(first,
                    new(racePreview.RowVersion,racePreview.AssignmentId,racePreview.Plan.Basis,racePreview.Plan.StartAt!.Value,Guid.NewGuid(),racePreview.PreviewBasis),a.Admin,default);
                return null;
            } catch(Exception e){return e;}
        }
        var raced=await Task.WhenAll(Race(true),Race(false));
        Assert.Single(raced,x=>x==null);Assert.Single(raced,x=>x is ConflictException);
        db.ChangeTracker.Clear();var started=await db.Trips.AsNoTracking().SingleAsync(x=>x.Id==first);
        if(started.ActualStartAt==null)await NewExecution(db).CommandAsync(a.DriverAccount,first,"start",null,new ExecutionCommand(started.RowVersion,Guid.NewGuid()),default);
        var lot=await Scalar($"SELECT cargo_lot_id FROM cargo_lots WHERE request_id={a.Request}");
        var pickup=await Scalar($"SELECT trip_stop_id FROM trip_stops WHERE trip_id={first} AND stop_type='PICKUP'");
        var delivery=await Scalar($"SELECT trip_stop_id FROM trip_stops WHERE trip_id={first} AND stop_type='DELIVERY'");
        foreach(var s in new[]{pickup,delivery})
            await Sql($"INSERT INTO attachments(entity_type,entity_id,file_name,content_type,file_size_bytes,file_hash,storage_path,uploaded_by_account_id) VALUES ('TRIP_STOP',{s},'review.png','image/png',1,repeat('a',64),'{a.Code}-{s}-fixture-only.bin',{a.DriverAccount})");
        await Sql($"INSERT INTO stop_cargo_results(trip_stop_id,cargo_lot_id,expected_quantity,actual_quantity,expected_weight_kg,actual_weight_kg,result_status,note) VALUES ({pickup},{lot},100,100,100,100,'FULL','review')");
        await Sql($"UPDATE trip_stops SET status='COMPLETED',arrived_at=CURRENT_TIMESTAMP,service_started_at=CURRENT_TIMESTAMP,completed_at=CURRENT_TIMESTAMP,actual_sequence=1 WHERE trip_stop_id={pickup}");
        await Sql($"INSERT INTO stop_cargo_results(trip_stop_id,cargo_lot_id,expected_quantity,actual_quantity,expected_weight_kg,actual_weight_kg,result_status,note) VALUES ({delivery},{lot},100,50,100,50,'PARTIAL','50 remain')");
        await Sql($"UPDATE trip_stops SET status='PARTIAL',arrived_at=CURRENT_TIMESTAMP,service_started_at=CURRENT_TIMESTAMP,completed_at=CURRENT_TIMESTAMP,actual_sequence=2 WHERE trip_stop_id={delivery}");
        await Sql($"UPDATE trips SET customer_completed_at=(SELECT max(completed_at) FROM trip_stops WHERE trip_id={first}) WHERE trip_id={first}");
        // All customer stops are done, before company arrival: do not use the old customer endpoint.
        await AssertBlocked();
        await Sql($"INSERT INTO return_handovers(trip_id,driver_id,status,arrived_at,company_address,company_latitude,company_longitude,location_source) VALUES ({first},{d},'PENDING',CURRENT_TIMESTAMP,'Review company',10.9,106.7,'synthetic review only')");
        await AssertBlocked();
        var late=new TripPlanningService(db,new Routes(),new FixedClock(DateTimeOffset.Parse("2030-01-07T09:00:00+07:00")),TestDepot);
        var latePreview=await late.PreviewAssignedAsync(second,change.StartAt,a.Admin,default);
        Assert.Contains(latePreview.Driver.Issues,x=>x.Code=="CompanyWorkUnresolved");
        await Assert.ThrowsAsync<BadRequestException>(()=>planning.ReplanAssignedAsync(second,new(latePreview.RowVersion,latePreview.AssignmentId,latePreview.Plan.Basis,change.StartAt,Guid.NewGuid(),latePreview.PreviewBasis),a.Admin,default));
        await Assert.ThrowsAsync<ConflictException>(()=>planning.PreviewAssignedAsync(first,change.StartAt,a.Admin,default));
        var guard=await Assert.ThrowsAsync<PostgresException>(()=>Sql($"INSERT INTO trip_assignments(trip_id,driver_id,is_current) VALUES ({second},{d},true)"));
        Assert.Equal("P3106",guard.SqlState);
        var handoverId=await Scalar($"SELECT return_handover_id FROM return_handovers WHERE trip_id={first}");
        await Sql($"INSERT INTO attachments(entity_type,entity_id,file_name,content_type,file_size_bytes,file_hash,storage_path,uploaded_by_account_id) VALUES ('RETURN_HANDOVER',{handoverId},'fixture.png','image/png',1,repeat('a',64),'{a.Code}-handover-fixture-only.bin',{a.DriverAccount})");
        db.ChangeTracker.Clear();
        var execution=NewExecution(db);
        var progress=await execution.ReadAsync(a.DriverAccount,first,default);
        progress=await execution.CommandAsync(a.DriverAccount,first,"handover",null,new HandoverInput(progress.RowVersion,Guid.NewGuid(),[new(lot,50,0,"remainder","Intact")]),default);
        Assert.Equal("HandedOver",progress.Handover!.Status);Assert.Null(progress.Handover.ConfirmedAt);
        var ready=await planning.PreviewAssignedAsync(second,change.StartAt,a.Admin,default);
        Assert.Equal("Eligible",ready.Driver.Outcome);
        // Completion happened now; this candidate is in a new shift in 2030, which starts at depot.
        var connection=Assert.Single(ready.Driver.Connections,x=>x.Direction=="ShiftStart");
        Assert.Equal("DepotShiftStart",connection.TimeBasis);
        Assert.Equal(10.9m,connection.FromLatitude);Assert.Equal(106.7m,connection.FromLongitude);
        var longRoute=new TripPlanningService(db,new CompanyConnectionRoute(),TimeProvider.System,TestDepot);
        var insufficient=await longRoute.PreviewAssignedAsync(second,change.StartAt,a.Admin,default);
        Assert.Contains(insufficient.Driver.Issues,x=>x.Code=="ConnectionTime");
        async Task AssertBlocked()
        {
            var p=await planning.PreviewAssignedAsync(second,change.StartAt,a.Admin,default);
            Assert.NotEqual("Eligible",p.Driver.Outcome);
            Assert.Contains(p.Driver.Issues,x=>x.Code=="CompanyWorkUnresolved");
            Assert.Contains(p.Driver.Connections,x=>x.TripId==first&&x.TimeBasis=="CompanyWorkUnresolved"&&x.FromLatitude==null&&x.DepartureAt==null);
            Assert.Equal(true,await new NpgsqlCommand($"SELECT public.company_work_unresolved({first})",c).ExecuteScalarAsync());
        }
        TripExecutionService NewExecution(LogisticsDbContext context)=>new(context,TimeProvider.System,
            Microsoft.Extensions.Options.Options.Create(new Logistics.Application.Trips.CompanyHandoverOptions()),
            new ExecutionFileStore(Microsoft.Extensions.Options.Options.Create(new ExecutionStorageOptions()),new Logistics.Infrastructure.Contracts.ContractEvidenceInspector()));
    }
    private sealed class FixedClock(DateTimeOffset now):TimeProvider { public override DateTimeOffset GetUtcNow()=>now.ToUniversalTime(); }
    private sealed class CompanyConnectionRoute(double normalSeconds=600):IRoutingService
    {
        public Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> points,CancellationToken ct)
        {
            var seconds=points[0].Latitude==10.9 ? 10_000_000_000d : normalSeconds;
            return Task.FromResult(new RouteCalculationResult(1000,seconds,points){Legs=[new RouteLegResult(1000,seconds)]});
        }
    }
}
