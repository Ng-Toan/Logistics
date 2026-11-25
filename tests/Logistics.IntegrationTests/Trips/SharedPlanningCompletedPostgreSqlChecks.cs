using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Trips;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Logistics.IntegrationTests.Trips;

public sealed partial class SharedPlanningPostgreSqlTests
{
    private static async Task VerifyCompletedConnections(DbContextOptions<LogisticsDbContext> options,NpgsqlConnection connection,
        long driver,long adminId,Func<Task<(string Code,long Admin,long DriverAccount,long Request)>> seed)
    {
        // Past recorded events relative to PostgreSQL's clock; service clock is frozen at the original planning moment.
        var day=DateTimeOffset.Parse("2026-11-23T06:00:00+07:00").ToUniversalTime();
        var clock=new CompletionClock(day);
        var routes=new CompletionRoutes();
        async Task<Trip> Plan(DateTimeOffset start,bool previous=false)
        {
            var data=await seed();
            if(previous)
                await new NpgsqlCommand($"UPDATE request_stops SET latitude=CASE stop_type WHEN 'PICKUP' THEN 10.80 ELSE 10.81 END,longitude=106.69 WHERE request_id={data.Request}",connection).ExecuteNonQueryAsync();
            await using var context=new LogisticsDbContext(options);
            var detail=await new TripManagementService(context,clock).CreateAsync(new(data.Request,start,start.AddHours(1),true,"Synthetic fixture contact"),adminId,default);
            var planning=new TripPlanningService(context,routes,clock);
            var preview=await planning.PreviewTripAsync(detail.Trip.Id,default);
            await planning.ApplyAsync(detail.Trip.Id,new(detail.Trip.RowVersion,preview.Basis,start),adminId,default);
            return await context.Trips.AsNoTracking().SingleAsync(t=>t.Id==detail.Trip.Id);
        }
        var prior=await Plan(day.AddMinutes(10),true);
        // Publish a real fixture shift for the recorded day. Existing 2030 schedules remain unrelated future work.
        await new NpgsqlCommand($"INSERT INTO work_schedules(schedule_code,period_start,period_end,status,published_at) VALUES ('COMPLETION-20261123','2026-11-23','2026-11-29','PUBLISHED',CURRENT_TIMESTAMP); INSERT INTO work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at) SELECT work_schedule_id,{driver},'SHIFT','MORNING','2026-11-23T06:00:00+07:00','2026-11-23T14:00:00+07:00' FROM work_schedules WHERE schedule_code='COMPLETION-20261123'",connection).ExecuteNonQueryAsync();
        await using(var command=new NpgsqlCommand("INSERT INTO trip_assignments(trip_id,driver_id,assigned_at,started_at,is_current) VALUES (@trip,@driver,@assigned,@start,true)",connection))
        {
            command.Parameters.AddWithValue("trip",prior.Id); command.Parameters.AddWithValue("driver",driver);
            command.Parameters.AddWithValue("assigned",day); command.Parameters.AddWithValue("start",day.AddMinutes(10));
            await command.ExecuteNonQueryAsync();
        }
        foreach(var kind in new[]{"PICKUP","DELIVERY"})
        {
            await using var command=new NpgsqlCommand("UPDATE trip_stops SET status='FAILED',failure_reason='Synthetic terminal visit',actual_sequence=planned_sequence,arrived_at=@arrival,completed_at=@end WHERE trip_id=@trip AND stop_type=@kind",connection);
            command.Parameters.AddWithValue("arrival",day.AddMinutes(kind=="PICKUP" ? 10 : 55));
            command.Parameters.AddWithValue("end",day.AddMinutes(kind=="PICKUP" ? 30 : 60));
            command.Parameters.AddWithValue("trip",prior.Id); command.Parameters.AddWithValue("kind",kind); await command.ExecuteNonQueryAsync();
        }
        await using(var command=new NpgsqlCommand("UPDATE trips SET actual_start_at=@start,completed_at=@end,status='AWAITING_RECONCILIATION' WHERE trip_id=@trip",connection))
        { command.Parameters.AddWithValue("start",day.AddMinutes(10)); command.Parameters.AddWithValue("end",day.AddHours(1)); command.Parameters.AddWithValue("trip",prior.Id); await command.ExecuteNonQueryAsync(); }
        Assert.True((bool)(await new NpgsqlCommand($"SELECT has_actual_completion({prior.Id},{driver})",connection).ExecuteScalarAsync())!);
        clock.Now=day.AddMinutes(65); routes.TransferSeconds=1800;
        var early=await Plan(day.AddMinutes(100)); // 07:40; old buffer lasts until 08:00.
        await using(var context=new LogisticsDbContext(options))
            Assert.Equal("Eligible",(await new TripPlanningService(context,routes,clock).CandidatesAsync(early.Id,default)).Single().Outcome);
        // PostgreSQL itself must not retain the completed Trip's unused buffer.
        await using(var tx=await connection.BeginTransactionAsync())
        {
            await new NpgsqlCommand($"INSERT INTO trip_assignments(trip_id,driver_id,is_current) VALUES ({early.Id},{driver},true)",connection,tx).ExecuteNonQueryAsync();
            await tx.RollbackAsync();
        }
        await using(var command=new NpgsqlCommand("UPDATE trip_assignments SET is_current=false,ended_at=@end WHERE trip_id=@trip; UPDATE trips SET status='COMPLETED' WHERE trip_id=@trip",connection))
        { command.Parameters.AddWithValue("end",day.AddHours(1)); command.Parameters.AddWithValue("trip",prior.Id); await command.ExecuteNonQueryAsync(); }
        clock.Now=day.AddMinutes(90); routes.TransferSeconds=7200;
        var target=await Plan(day.AddMinutes(130)); // 08:10, only 70 minutes after actual completion.
        await using(var context=new LogisticsDbContext(options))
        {
            var planning=new TripPlanningService(context,routes,clock);
            var tripResult=(await planning.CandidatesAsync(target.Id,default)).Single();
            var requestResult=(await planning.RequestCandidatesAsync(target.RequestId,target.ExecutionStartAt,default)).Single();
            Assert.Equal("Ineligible",tripResult.Outcome);Assert.Equal(tripResult.Outcome,requestResult.Outcome);
            var tripCondition=Assert.Single(tripResult.Conditions!,c=>c.Code=="ConnectionTime" && c.Resources.Any(r=>r.Id==prior.Id));
            var requestCondition=Assert.Single(requestResult.Conditions!,c=>c.Code=="ConnectionTime" && c.Resources.Any(r=>r.Id==prior.Id));
            Assert.Equal(tripCondition.Message,requestCondition.Message);Assert.Equal("Failed",tripCondition.Outcome);
            Assert.Equal(prior.TripCode,Assert.Single(tripCondition.Resources).Code);Assert.Contains("thiếu 50 phút",tripCondition.Message);
            var rejected=await Assert.ThrowsAsync<BadRequestException>(()=>new DirectAssignmentService(context,clock,planning)
                .AssignAsync(target.Id,driver,adminId,target.RowVersion,target.PlanningBasis!,default));
            Assert.Contains(tripCondition.Message,rejected.Message);
            await planning.ApplyAsync(target.Id,new(target.RowVersion,target.PlanningBasis!,day.AddHours(3)),adminId,default);
            target=await context.Trips.AsNoTracking().SingleAsync(t=>t.Id==target.Id);
            var result=(await planning.CandidatesAsync(target.Id,default)).Single();
            Assert.Equal("Eligible",result.Outcome);
            var previous=Assert.Single(result.Connections,c=>c.Direction=="Previous");
            Assert.Equal(7200,previous.AvailableSeconds); Assert.Equal("ActualCompletion",previous.TimeBasis);
        }
        // A concurrent source change after preflight introduces an uncached segment. No provider call in the transaction.
        routes.BeforeTransfer=async()=>
            await new NpgsqlCommand($"UPDATE trip_stops SET latitude=10.82 WHERE trip_id={prior.Id} AND stop_type='DELIVERY'",connection).ExecuteNonQueryAsync();
        await using(var context=new LogisticsDbContext(options))
        {
            var planning=new TripPlanningService(context,routes,clock);
            await Assert.ThrowsAsync<ConflictException>(()=>new DirectAssignmentService(context,clock,planning)
                .AssignAsync(target.Id,driver,adminId,target.RowVersion,target.PlanningBasis!,default));
            Assert.False(await context.TripAssignments.AnyAsync(a=>a.TripId==target.Id));
            Assert.False(await context.AuditLogs.AnyAsync(a=>a.EntityId==target.Id && a.Action=="TRIP_ASSIGNED"));
        }
        // Completion/endpoint correction uses the very same Driver row lock as dispatch.
        await using(var gate=new NpgsqlConnection("Host=127.0.0.1;Port=55430;Database=test_log30_planning;Username=log30_test;Password=log30-test-only"))
        {
            await gate.OpenAsync(); await using var tx=await gate.BeginTransactionAsync();
            await new NpgsqlCommand($"SELECT 1 FROM drivers WHERE driver_id={driver} FOR UPDATE",gate,tx).ExecuteNonQueryAsync();
            await using var other=new NpgsqlConnection("Host=127.0.0.1;Port=55430;Database=test_log30_planning;Username=log30_test;Password=log30-test-only");
            await other.OpenAsync(); await new NpgsqlCommand("SET lock_timeout='250ms'",other).ExecuteNonQueryAsync();
            var failure=await Assert.ThrowsAsync<PostgresException>(()=>new NpgsqlCommand($"UPDATE trip_stops SET latitude=10.83 WHERE trip_id={prior.Id} AND stop_type='DELIVERY'",other).ExecuteNonQueryAsync());
            Assert.Equal("55P03",failure.SqlState); await tx.RollbackAsync();
        }
        await using(var context=new LogisticsDbContext(options))
        {
            var planning=new TripPlanningService(context,routes,clock);
            await new DirectAssignmentService(context,clock,planning).AssignAsync(target.Id,driver,adminId,target.RowVersion,target.PlanningBasis!,default);
            Assert.Single(await context.TripAssignments.Where(a=>a.TripId==target.Id).ToArrayAsync());
        }
    }
    private sealed class CompletionClock(DateTimeOffset now) : TimeProvider
    { public DateTimeOffset Now=now; public override DateTimeOffset GetUtcNow()=>Now; }
    private sealed class CompletionRoutes : IRoutingService
    {
        public double TransferSeconds=7200; public Func<Task>? BeforeTransfer;
        public async Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> points,CancellationToken token)
        {
            var transfer=points[0].Latitude>=10.81 && points[^1].Latitude<10.1;
            if(transfer && BeforeTransfer is { } callback){ BeforeTransfer=null; await callback(); }
            var seconds=transfer ? TransferSeconds : 600;
            return new RouteCalculationResult(1000,seconds,points) { Legs=[new(1000,seconds)] };
        }
    }
}
