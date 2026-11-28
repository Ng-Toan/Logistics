using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Application.Trips;
using Logistics.Contracts.Trips;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Trips;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Logistics.IntegrationTests.Trips;

public sealed partial class TripExecutionPostgreSqlTests
{
    [Log31Fact]
    public async Task DepotPolicyUpgradeShiftOriginAndManualReturnPreserveWorkEvidence()
    {
        await using var c=await Logistics.IntegrationTests.Support.Log31PostgreSql.OpenVerifiedAsync();
        Assert.Equal("test_log31_execution",await new NpgsqlCommand("SELECT current_database()",c).ExecuteScalarAsync());
        Assert.Equal("log31_test",await new NpgsqlCommand("SELECT current_user",c).ExecuteScalarAsync());
        async Task Sql(string sql)=>await new NpgsqlCommand(sql,c){CommandTimeout=90}.ExecuteNonQueryAsync();
        async Task<long> Id(string sql)=>Convert.ToInt64(await new NpgsqlCommand(sql,c).ExecuteScalarAsync());
        await Sql("DROP SCHEMA public CASCADE; CREATE SCHEMA public");
        var scripts=new MigrationCatalog().Scripts;
        var upgrade=Assert.Single(scripts,s=>s.Name.Contains("depot_chain_and_buffer_policy"));
        foreach(var s in scripts.TakeWhile(s=>s!=upgrade))await Apply(s.Sql);
        var seed=await TripExecutionSeed.CreateAsync(c);
        var day=DateTimeOffset.Parse("2030-01-07T06:00:00+07:00").ToUniversalTime();
        var trip=await Id($"INSERT INTO trips(trip_code,request_id,planned_start_at) VALUES ('{seed.Code}-t',{seed.Request},'{day.AddHours(2):O}') RETURNING trip_id");
        await Sql($"INSERT INTO trip_stops(trip_id,request_stop_id,stop_type,planned_sequence,address,latitude,longitude) SELECT {trip},request_stop_id,stop_type,sequence_number,address,latitude,longitude FROM request_stops WHERE request_id={seed.Request}");
        var historic=TripTimeCalculator.Calculate("legacy-manifest",[(1,"Pickup",100m),(2,"Delivery",100m)],
            [new(1,2,1000,600)],day.AddHours(2),null,"fixture") with { PolicyVersion=1,BufferSeconds=3600,OccupiedUntil=day.AddHours(2).AddMinutes(110) };
        await using(var cmd=new NpgsqlCommand($"UPDATE trips SET execution_start_at=@start,execution_completion_at=@finish,occupied_until=@occupied,planning_basis='legacy-manifest',planning_snapshot=@snapshot::jsonb WHERE trip_id={trip}",c))
        {
            cmd.Parameters.AddWithValue("start",historic.StartAt!);cmd.Parameters.AddWithValue("finish",historic.CompletionAt!);
            cmd.Parameters.AddWithValue("occupied",historic.OccupiedUntil!);cmd.Parameters.AddWithValue("snapshot",JsonSerializer.Serialize(historic));
            await cmd.ExecuteNonQueryAsync();
        }
        foreach(var s in scripts.SkipWhile(s=>s!=upgrade))await Apply(s.Sql);
        await using var db=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(c).Options);
        var clock=new DepotClock(day);var routes=new DepotRoutes();
        var planning=new TripPlanningService(db,routes,clock,TestDepot);
        var old=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip);
        Assert.Equal(1,old.PlanningPolicyVersion);Assert.Equal(historic.OccupiedUntil,old.OccupiedUntil);
        Assert.Null(old.DepotReturnStartedAt);Assert.False((await planning.ReadTripPlanAsync(trip,default)).IsCurrent);
        var legacyError=await Assert.ThrowsAsync<PostgresException>(()=>Sql($"UPDATE trips SET execution_start_at=execution_start_at+INTERVAL '1 minute',execution_completion_at=execution_completion_at+INTERVAL '1 minute',occupied_until=occupied_until+INTERVAL '1 minute' WHERE trip_id={trip}"));
        Assert.Equal("P3108",legacyError.SqlState);
        var vehicle=await Id($"INSERT INTO vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3) VALUES ('{seed.Code}-v','Depot fixture',2500,100) RETURNING vehicle_type_id");
        var driver=await Id($"INSERT INTO drivers(account_id,vehicle_type_id,driver_code,full_name,phone,license_number,license_expires_at) VALUES ({seed.DriverAccount},{vehicle},'{seed.Code}-d','Depot driver','0901234567','{seed.Code}-l','2031-01-01') RETURNING driver_id");
        var schedule=await Id($"INSERT INTO work_schedules(schedule_code,period_start,period_end,status,published_at) VALUES ('{seed.Code}-s','2030-01-07','2030-01-13','PUBLISHED',CURRENT_TIMESTAMP) RETURNING work_schedule_id");
        await Sql($"INSERT INTO work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at) VALUES ({schedule},{driver},'SHIFT','MORNING','2030-01-07T06:00:00+07','2030-01-07T14:00:00+07')");
        var early=(await planning.RequestCandidatesAsync(seed.Request,day.AddMinutes(30),default)).Single();
        Assert.Equal("Ineligible",early.Outcome);Assert.Equal(1800,Assert.Single(early.Connections,x=>x.Direction=="ShiftStart").ShortfallSeconds);
        Assert.Equal("Eligible",(await planning.RequestCandidatesAsync(seed.Request,day.AddHours(1),default)).Single().Outcome);
        var plan=await planning.PreviewTripAsync(trip,default);
        await planning.ApplyAsync(trip,new(old.RowVersion,plan.Basis,day.AddHours(2)),seed.Admin,default);db.ChangeTracker.Clear();
        var saved=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip);
        Assert.Equal(2,saved.PlanningPolicyVersion);Assert.Equal(1800,(saved.OccupiedUntil-saved.ExecutionCompletionAt)!.Value.TotalSeconds);
        var executionDate=DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7)).DateTime).AddDays(-2);
        while(executionDate.DayOfWeek==DayOfWeek.Sunday)executionDate=executionDate.AddDays(-1);
        var executionAt=new DateTimeOffset(executionDate.ToDateTime(new TimeOnly(6,10)),TimeSpan.FromHours(7)).ToUniversalTime();
        // An injected historical clock keeps SQL's no-future-evidence protection and avoids wall-clock/shift-boundary flakes.
        await new DirectAssignmentService(db,new DepotClock(executionAt.AddMinutes(-10)),planning).AssignAsync(trip,driver,seed.Admin,saved.RowVersion,saved.PlanningBasis!,default);db.ChangeTracker.Clear();
        var service=new TripExecutionService(db,clock,TestDepot,new ExecutionFileStore(Options.Create(new ExecutionStorageOptions()),new ContractEvidenceInspector()),routes);
        var p=await service.ReadAsync(seed.DriverAccount,trip,default);
        Assert.False(p.DepotReturn!.CanStart);
        await Assert.ThrowsAsync<ConflictException>(()=>service.CommandAsync(seed.DriverAccount,trip,"depot-return-confirm",null,new ExecutionCommand(p.RowVersion,Guid.NewGuid()),default));
        clock.Now=executionAt;p=await Cmd("start");p=await Cmd("arrive",p.Stops[0].Id);p=await Cmd("service",p.Stops[0].Id);
        var lot=p.Stops[0].Cargo[0].Id;
        p=await service.CommandAsync(seed.DriverAccount,trip,"result",p.Stops[0].Id,new StopResultInput(p.RowVersion,Guid.NewGuid(),[new(lot,0,0,"No cargo at source")]),default);
        p=await service.CommandAsync(seed.DriverAccount,trip,"result",p.Stops[1].Id,new StopResultInput(p.RowVersion,Guid.NewGuid(),[new(lot,0,0,"No cargo")],true),default);
        p=await Cmd("finish");var work=p.WorkCompletedAt;Assert.True(p.DepotReturn!.CanStart);Assert.False(p.CanWrite);
        Assert.Null((await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip)).CurrentDriverId);
        Assert.False((await db.TripAssignments.AsNoTracking().SingleAsync(a=>a.TripId==trip)).IsCurrent);
        // Real PostgreSQL race: assignment prepares a direct connection, then return starts
        // before assignment acquires its driver lock. The stale assignment must roll back.
        var b=await TripExecutionSeed.CreateAsync(c);
        var localDate=executionDate;
        var monday=localDate.AddDays(-(((int)localDate.DayOfWeek+6)%7));
        var currentSchedule=await Id($"INSERT INTO work_schedules(schedule_code,period_start,period_end,status,published_at) VALUES ('{b.Code}-s','{monday:yyyy-MM-dd}','{monday.AddDays(6):yyyy-MM-dd}','PUBLISHED',CURRENT_TIMESTAMP) RETURNING work_schedule_id");
        await Sql($"INSERT INTO work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at) VALUES ({currentSchedule},{driver},'SHIFT','MORNING','{localDate:yyyy-MM-dd}T06:00:00+07','{localDate:yyyy-MM-dd}T14:00:00+07')");
        var nextStart=clock.Now.AddMinutes(20);
        var next=await Id($"INSERT INTO trips(trip_code,request_id,planned_start_at) VALUES ('{b.Code}-t',{b.Request},'{nextStart:O}') RETURNING trip_id");
        await Sql($"INSERT INTO trip_stops(trip_id,request_stop_id,stop_type,planned_sequence,address,latitude,longitude) SELECT {next},request_stop_id,stop_type,sequence_number,address,latitude,longitude FROM request_stops WHERE request_id={b.Request}");
        var nextPlan=await planning.PreviewTripAsync(next,default);var nextTrip=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==next);
        await planning.ApplyAsync(next,new(nextTrip.RowVersion,nextPlan.Basis,nextStart),seed.Admin,default);db.ChangeTracker.Clear();
        nextTrip=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==next);
        var routeEntered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRoute=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var racingRoutes=new DepotRoutes { BeforeNextRoute=async()=>{routeEntered.SetResult();await releaseRoute.Task;} };
        var assignTask=Task.Run(async()=> {
            await using var side=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(Connection).Options);
            try {
                await new DirectAssignmentService(side,clock,new TripPlanningService(side,racingRoutes,clock,TestDepot))
                    .AssignAsync(next,driver,seed.Admin,nextTrip.RowVersion,nextTrip.PlanningBasis!,default);
                return (Exception?)null;
            } catch(Exception ex) {return ex;}
        });
        await routeEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Now=executionAt.AddMinutes(1);var returnStart=clock.Now;
        var startCommand=new ExecutionCommand(p.RowVersion,Guid.NewGuid());
        try {p=await service.CommandAsync(seed.DriverAccount,trip,"depot-return-start",null,startCommand,default);}
        finally {releaseRoute.TrySetResult();}
        Assert.IsType<ConflictException>(await assignTask.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal(0,await db.TripAssignments.CountAsync(a=>a.TripId==next));
        Assert.Equal(returnStart.AddMinutes(40),p.DepotReturn!.EstimatedAt);Assert.Null(p.DepotReturn.ReturnedAt);Assert.True(p.DepotReturn.CanConfirm);
        var version=p.RowVersion;
        p=await service.CommandAsync(seed.DriverAccount,trip,"depot-return-start",null,startCommand,default);Assert.Equal(version,p.RowVersion);
        await Assert.ThrowsAsync<ConflictException>(()=>Cmd("depot-return-start"));
        await Assert.ThrowsAsync<ForbiddenException>(()=>service.CommandAsync(seed.Admin,trip,"depot-return-confirm",null,new ExecutionCommand(p.RowVersion,Guid.NewGuid()),default));
        await Assert.ThrowsAsync<ConflictException>(()=>service.CommandAsync(seed.DriverAccount,trip,"depot-return-confirm",null,startCommand with {CommandId=Guid.NewGuid()},default));
        routes.DepotSeconds=1800;planning=new TripPlanningService(db,routes,clock,TestDepot);
        var future=(await planning.RequestCandidatesAsync(seed.Request,returnStart.AddMinutes(70),default)).Single();
        var connection=Assert.Single(future.Connections,x=>x.Direction=="Previous");
        Assert.Equal("ReturningEstimated",connection.TimeBasis);Assert.Equal("FromDepot",connection.Mode);
        Assert.Equal(1800,connection.TravelSeconds);Assert.Equal(returnStart.AddMinutes(40),connection.DepotArrivalAt);
        var nextSaved=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==next);
        var revised=await planning.CalculateAsync(await planning.LoadAsync(b.Request,next,default),returnStart.AddHours(2),default);
        await planning.ApplyAsync(next,new(nextSaved.RowVersion,revised.Basis,returnStart.AddHours(2)),seed.Admin,default);db.ChangeTracker.Clear();
        nextSaved=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==next);
        var nextCandidate=(await planning.CandidatesAsync(next,default)).Single();Assert.Equal("Eligible",nextCandidate.Outcome);
        await new DirectAssignmentService(db,clock,planning).AssignAsync(next,driver,seed.Admin,nextSaved.RowVersion,nextSaved.PlanningBasis!,nextCandidate.ChainBasis!,default);
        db.ChangeTracker.Clear();
        var staleReturnPreview=await planning.PreviewAssignedAsync(next,returnStart.AddHours(3),seed.Admin,default);
        clock.Now=returnStart.AddHours(1);var elapsed=(await planning.RequestCandidatesAsync(seed.Request,returnStart.AddMinutes(80),default)).Single();
        Assert.Contains(elapsed.Connections,x=>x.Direction=="Previous"&&x.Outcome=="Failed"&&x.TimeBasis=="ReturningEstimated");
        Assert.Null((await service.ReadAsync(seed.DriverAccount,trip,default)).DepotReturn!.ReturnedAt);
        clock.Now=returnStart.AddMinutes(45);p=await Cmd("depot-return-confirm");Assert.Equal(clock.Now,p.DepotReturn!.ReturnedAt);Assert.Equal(work,p.WorkCompletedAt);
        await Assert.ThrowsAsync<ConflictException>(()=>planning.ReplanAssignedAsync(next,new(staleReturnPreview.RowVersion,
            staleReturnPreview.AssignmentId,staleReturnPreview.Plan.Basis,returnStart.AddHours(3),Guid.NewGuid(),staleReturnPreview.PreviewBasis),seed.Admin,default));
        await Assert.ThrowsAsync<ConflictException>(()=>Cmd("depot-return-confirm"));
        Assert.Equal(2,await db.AuditLogs.CountAsync(a=>a.EntityId==trip&&(a.Action=="EXECUTION_DEPOT_RETURN_START"||a.Action=="EXECUTION_DEPOT_RETURN_CONFIRM")));
        using var factory=new TripExecutionApiFactory(planningRoutes:true);
        using var http=factory.CreateClient(new(){BaseAddress=new Uri("https://localhost")});
        http.DefaultRequestHeaders.Authorization=new("Bearer",await factory.TokenAsync(seed.DriverAccount));
        using var replayHttp=await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(http,$"/api/trip-execution/{trip}/depot-return-start",startCommand);
        Assert.Equal(System.Net.HttpStatusCode.OK,replayHttp.StatusCode);
        using var repeatedHttp=await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(http,$"/api/trip-execution/{trip}/depot-return-confirm",new ExecutionCommand(p.RowVersion,Guid.NewGuid()));
        Assert.Equal(System.Net.HttpStatusCode.Conflict,repeatedHttp.StatusCode);
        http.DefaultRequestHeaders.Authorization=new("Bearer",await factory.TokenAsync(b.DriverAccount));
        using var wrongOwner=await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(http,$"/api/trip-execution/{trip}/depot-return-confirm",new ExecutionCommand(p.RowVersion,Guid.NewGuid()));
        Assert.Equal(System.Net.HttpStatusCode.NotFound,wrongOwner.StatusCode);
        // Moving an unstarted assignment across another trip must reconnect both sides,
        // preserve the other trip's times and never leave a B -> C -> B source cycle.
        var futureClock=new DepotClock(day.AddHours(1));
        var futurePlanning=new TripPlanningService(db,routes,futureClock,TestDepot);
        var move=await futurePlanning.PreviewAssignedAsync(next,day.AddHours(2),seed.Admin,default);
        await futurePlanning.ReplanAssignedAsync(next,Replan(move,day.AddHours(2)),seed.Admin,default);db.ChangeTracker.Clear();
        var thirdSeed=await TripExecutionSeed.CreateAsync(c);
        var thirdStart=day.AddHours(5);
        var third=await Id($"INSERT INTO trips(trip_code,request_id,planned_start_at) VALUES ('{thirdSeed.Code}-t',{thirdSeed.Request},'{thirdStart:O}') RETURNING trip_id");
        await Sql($"INSERT INTO trip_stops(trip_id,request_stop_id,stop_type,planned_sequence,address,latitude,longitude) SELECT {third},request_stop_id,stop_type,sequence_number,address,latitude,longitude FROM request_stops WHERE request_id={thirdSeed.Request}");
        var thirdPlan=await futurePlanning.PreviewTripAsync(third,default);var thirdTrip=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==third);
        await futurePlanning.ApplyAsync(third,new(thirdTrip.RowVersion,thirdPlan.Basis,thirdStart),seed.Admin,default);db.ChangeTracker.Clear();
        thirdTrip=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==third);
        await new DirectAssignmentService(db,futureClock,futurePlanning).AssignAsync(third,driver,seed.Admin,thirdTrip.RowVersion,thirdTrip.PlanningBasis!,default);db.ChangeTracker.Clear();
        Assert.Equal(next,(await db.TripAssignments.AsNoTracking().SingleAsync(a=>a.TripId==third)).ConnectionSourceTripId);
        var crossed=await futurePlanning.PreviewAssignedAsync(next,day.AddHours(7),seed.Admin,default);
        Assert.Equal("Eligible",crossed.Driver.Outcome);
        Assert.Contains(crossed.Driver.ChainUpdates!,u=>u.TripId==third&&u.SourceTripId==trip);
        await futurePlanning.ReplanAssignedAsync(next,Replan(crossed,day.AddHours(7)),seed.Admin,default);db.ChangeTracker.Clear();
        Assert.Equal(third,(await db.TripAssignments.AsNoTracking().SingleAsync(a=>a.TripId==next)).ConnectionSourceTripId);
        Assert.Equal(trip,(await db.TripAssignments.AsNoTracking().SingleAsync(a=>a.TripId==third)).ConnectionSourceTripId);
        Assert.Equal(thirdStart,(await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==third)).ExecutionStartAt);
        output.WriteLine("Upgrade preserved 60min; new policy 30min; 06:30 rejected/07:00 allowed; ended assignment return, replay/stale/order/role guards; ETA never becomes actual.");
        AssignedReplanInput Replan(AssignedReplanPreview x,DateTimeOffset start)=>new(x.RowVersion,x.AssignmentId,x.Plan.Basis,start,Guid.NewGuid(),x.PreviewBasis);
        async Task<ExecutionProgress> Cmd(string action,long? stop=null)=>await service.CommandAsync(seed.DriverAccount,trip,action,stop,new ExecutionCommand(p.RowVersion,Guid.NewGuid()),default);
        async Task Apply(string sql){await using var tx=await c.BeginTransactionAsync();await new NpgsqlCommand(sql,c,tx){CommandTimeout=90}.ExecuteNonQueryAsync();await tx.CommitAsync();}
    }
    private sealed class DepotClock(DateTimeOffset now):TimeProvider {
        private DateTimeOffset current=now;
        public DateTimeOffset Now { get=>current;set=>current=new(value.UtcTicks-value.UtcTicks%10,TimeSpan.Zero); }
        public override DateTimeOffset GetUtcNow()=>Now;
    }
    private sealed class DepotRoutes:IRoutingService
    {
        public double DepotSeconds=3600;
        public Func<Task>? BeforeNextRoute;
        public async Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> points,CancellationToken ct)
        {
            var hook=BeforeNextRoute;BeforeNextRoute=null;if(hook is not null)await hook();
            var seconds=points[0].Latitude==10.9 ? 1800d : points[^1].Latitude==10.9 ? 2400d : 600d;
            // First trip example specifically needs one hour from depot; subsequent request uses 30min below.
            if(points[0].Latitude==10.9 && points[^1].Latitude==10)seconds=DepotSeconds;
            return new RouteCalculationResult(1000,seconds,points){Legs=[new RouteLegResult(1000,seconds)]};
        }
    }
}
