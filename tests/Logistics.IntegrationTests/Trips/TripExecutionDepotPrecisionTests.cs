using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Contracts.Trips;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Trips;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Logistics.IntegrationTests.Trips;

public sealed partial class TripExecutionPostgreSqlTests
{
    private static Task<ReturnSourceFixture> PrecisionFixtureAsync()=>ReturnSourceFixture.CreateAsync(precisionDatabase:true);
    private sealed class PrecisionRoute(double seconds,bool malformed=false):IRoutingService
    {
        public Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> points,CancellationToken ct)=>
            Task.FromResult(new RouteCalculationResult(1000,seconds,points){Legs=malformed?[]:[new(1000,seconds)]});
    }
    private static TripExecutionService PrecisionService(ReturnSourceFixture f,double seconds,bool malformed=false)=>new(f.Db,f.Clock,TestDepot,
        new ExecutionFileStore(Options.Create(new ExecutionStorageOptions()),new ContractEvidenceInspector()),new PrecisionRoute(seconds,malformed));

    [Log31Fact]
    public async Task DepotReturnFractionalDurationSurvivesPostgreSqlRoundTrip()
    {
        await using var f=await PrecisionFixtureAsync();
        var trip=await f.AssignAsync(f.Day.AddHours(2));f.Clock.Now=f.Day.AddHours(2);
        var ready=await f.CompleteAsync(trip);f.Clock.Now=f.Clock.Now.AddTicks(7);
        const double seconds=1.0000006;
        var ticks=f.Clock.Now.UtcTicks;var started=new DateTimeOffset(ticks-ticks%10,TimeSpan.Zero);
        await using(var probe=new NpgsqlCommand("SELECT @started::timestamptz, @estimate::timestamptz, @started::timestamptz+make_interval(secs=>@seconds::double precision), @started::timestamptz>=work_completed_at, @seconds::double precision>=0 AND @seconds::double precision<'Infinity'::double precision, EXISTS(SELECT 1 FROM drivers WHERE driver_id=@driver), @estimate::timestamptz=@started::timestamptz+make_interval(secs=>@seconds::double precision) FROM trips WHERE trip_id=@trip",f.Connection))
        {
            probe.Parameters.AddWithValue("started",started);probe.Parameters.AddWithValue("estimate",started.AddSeconds(seconds));probe.Parameters.AddWithValue("seconds",seconds);probe.Parameters.AddWithValue("driver",f.Driver);probe.Parameters.AddWithValue("trip",trip);
            await using var reader=await probe.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());
            output.WriteLine($"Npgsql round-trip: start={reader.GetDateTime(0):O}; legacy ETA={reader.GetDateTime(1):O}; PostgreSQL ETA={reader.GetDateTime(2):O}; work-order={reader.GetBoolean(3)}, finite-duration={reader.GetBoolean(4)}, driver-exists={reader.GetBoolean(5)}, legacy-ETA-equal={reader.GetBoolean(6)}; depot=verified synthetic 10.9/106.7 with nonempty basis.");
            Assert.True(reader.GetBoolean(3));Assert.True(reader.GetBoolean(4));Assert.True(reader.GetBoolean(5));Assert.False(reader.GetBoolean(6));
        }
        var command=new ExecutionCommand(ready.RowVersion,Guid.NewGuid());
        try{await PrecisionService(f,seconds).CommandAsync(f.DriverAccount,trip,"depot-return-start",null,command,default);}
        catch(DbUpdateException e)
        {
            output.WriteLine($"Save rejected: {(e.InnerException as PostgresException)?.SqlState}/{(e.InnerException as PostgresException)?.ConstraintName}");
            f.Db.ChangeTracker.Clear();Assert.Null((await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip)).DepotReturnStartedAt);
            Assert.False(await f.Db.IdempotencyRequests.AnyAsync(i=>i.IdempotencyKey==command.CommandId.ToString("N")));
            Assert.False(await f.Db.AuditLogs.AnyAsync(a=>a.EntityId==trip&&a.Action=="EXECUTION_DEPOT_RETURN_START"));throw;
        }
        await AssertSavedPrecision(f,trip,seconds);
    }
    [Log31Fact]
    public async Task DepotReturnIntegerFractionalAndMicrosecondBoundariesStartConfirmAndReplay()
    {
        foreach(var seconds in new[]{0d,1d,3600d,0.00000049,0.0000005,0.00000051,0.0000009,1.0000004,1.0000005,1.0000006,3600.1234567})
        {
            await using var f=await PrecisionFixtureAsync();var trip=await f.AssignAsync(f.Day.AddHours(2));f.Clock.Now=f.Day.AddHours(2);
            var ready=await DeliverAllAsync(f,trip);Assert.NotNull(ready.WorkCompletedAt);Assert.Null(ready.Handover);Assert.True(ready.DepotReturn!.CanStart);
            f.Clock.Now=f.Clock.Now.AddTicks(7);
            var service=PrecisionService(f,seconds);var command=new ExecutionCommand(ready.RowVersion,Guid.NewGuid());
            var started=await service.CommandAsync(f.DriverAccount,trip,"depot-return-start",null,command,default);
            var replay=await service.CommandAsync(f.DriverAccount,trip,"depot-return-start",null,command,default);Assert.Equal(started.RowVersion,replay.RowVersion);
            await AssertSavedPrecision(f,trip,seconds);
            f.Clock.Now=started.DepotReturn!.EstimatedAt!.Value.AddMinutes(1);
            var confirm=new ExecutionCommand(started.RowVersion,Guid.NewGuid());
            var returned=await service.CommandAsync(f.DriverAccount,trip,"depot-return-confirm",null,confirm,default);
            var confirmedReplay=await service.CommandAsync(f.DriverAccount,trip,"depot-return-confirm",null,confirm,default);
            Assert.Equal(returned.RowVersion,confirmedReplay.RowVersion);Assert.NotNull(returned.DepotReturn!.ReturnedAt);await AssertSavedPrecision(f,trip,seconds);
            Assert.Equal(1,await f.Db.AuditLogs.CountAsync(a=>a.EntityId==trip&&a.Action=="EXECUTION_DEPOT_RETURN_START"));
            Assert.Equal(1,await f.Db.AuditLogs.CountAsync(a=>a.EntityId==trip&&a.Action=="EXECUTION_DEPOT_RETURN_CONFIRM"));
            Assert.Equal(1,await f.Db.IdempotencyRequests.CountAsync(i=>i.IdempotencyKey==command.CommandId.ToString("N")));
            output.WriteLine($"duration={seconds:R}: delivered -> started -> Npgsql round-trip -> returned; command replay unchanged; one start/confirm audit each.");
        }
    }
    private static async Task<ExecutionProgress> DeliverAllAsync(ReturnSourceFixture f,long trip)
    {
        var p=await f.CommandAsync(trip,"start");
        foreach(var stop in p.Stops)
        {
            f.Clock.Now+=TimeSpan.FromMinutes(1);p=await f.CommandAsync(trip,"arrive",stop.Id);
            f.Clock.Now+=TimeSpan.FromMinutes(1);p=await f.CommandAsync(trip,"service",stop.Id);
            await f.Sql($"INSERT INTO attachments(entity_type,entity_id,file_name,content_type,file_size_bytes,file_hash,storage_path,uploaded_by_account_id) VALUES ('TRIP_STOP',{stop.Id},'fixture.png','image/png',1,repeat('a',64),'precision-{Guid.NewGuid():N}',{f.DriverAccount})");
            f.Clock.Now+=TimeSpan.FromMinutes(1);var lot=stop.Cargo.Single();
            p=await f.Service.CommandAsync(f.DriverAccount,trip,"result",stop.Id,new StopResultInput(p.RowVersion,Guid.NewGuid(),[new(lot.Id,lot.ExpectedQuantity,lot.ExpectedWeightKg,null)]),default);
        }
        return p;
    }
    [Log31Fact]
    public async Task DepotReturnInvalidDurationsOrProviderShapeNeverWritePartialState()
    {
        await using var f=await PrecisionFixtureAsync();var trip=await f.AssignAsync(f.Day.AddHours(2));f.Clock.Now=f.Day.AddHours(2);var ready=await DeliverAllAsync(f,trip);
        foreach(var (seconds,malformed) in new[]{(-1d,false),(double.NaN,false),(double.PositiveInfinity,false),(double.NegativeInfinity,false),(double.MaxValue,false),(1d,true)})
        {
            var command=new ExecutionCommand(ready.RowVersion,Guid.NewGuid());var service=PrecisionService(f,seconds,malformed);
            var error=await Assert.ThrowsAsync<ConflictException>(()=>service.CommandAsync(f.DriverAccount,trip,"depot-return-start",null,command,default));
            Assert.Contains("tuyến",error.Message);await AssertNotWritten(f,trip,ready.RowVersion,command.CommandId);
        }
    }
    [Log31Fact]
    public async Task DepotReturnRightsVersionsClockAndMissingDepotOrRouteRemainGuarded()
    {
        await using var f=await PrecisionFixtureAsync();var trip=await f.AssignAsync(f.Day.AddHours(2));f.Clock.Now=f.Day.AddHours(2);
        var assigned=await f.Service.ReadAsync(f.DriverAccount,trip,default);
        await Assert.ThrowsAsync<ConflictException>(()=>PrecisionService(f,1).CommandAsync(f.DriverAccount,trip,"depot-return-start",null,new ExecutionCommand(assigned.RowVersion,Guid.NewGuid()),default));
        var ready=await DeliverAllAsync(f,trip);var service=PrecisionService(f,1);
        var checks=new List<(long Actor,TripExecutionService Service,ExecutionCommand Command,Type Error)>
        {
            (f.DriverAccount,service,new(ready.RowVersion-1,Guid.NewGuid()),typeof(ConflictException)),
            (f.Admin,service,new(ready.RowVersion,Guid.NewGuid()),typeof(ForbiddenException)),
            (f.DriverAccount,new(f.Db,f.Clock,Options.Create(new Logistics.Application.Trips.CompanyHandoverOptions()),new ExecutionFileStore(Options.Create(new ExecutionStorageOptions()),new ContractEvidenceInspector()),new PrecisionRoute(1)),new(ready.RowVersion,Guid.NewGuid()),typeof(ConflictException)),
            (f.DriverAccount,new(f.Db,f.Clock,TestDepot,new ExecutionFileStore(Options.Create(new ExecutionStorageOptions()),new ContractEvidenceInspector())),new(ready.RowVersion,Guid.NewGuid()),typeof(ConflictException))
        };
        var other=await TripExecutionSeed.CreateAsync(f.Connection);checks.Add((other.DriverAccount,service,new(ready.RowVersion,Guid.NewGuid()),typeof(NotFoundException)));
        foreach(var test in checks)
        {
            var error=await Record.ExceptionAsync(()=>test.Service.CommandAsync(test.Actor,trip,"depot-return-start",null,test.Command,default));Assert.NotNull(error);Assert.Equal(test.Error,error.GetType());await AssertNotWritten(f,trip,ready.RowVersion,test.Command.CommandId);
        }
        f.Clock.Now=ready.WorkCompletedAt!.Value.AddTicks(-10);var early=new ExecutionCommand(ready.RowVersion,Guid.NewGuid());
        await Assert.ThrowsAsync<ConflictException>(()=>service.CommandAsync(f.DriverAccount,trip,"depot-return-start",null,early,default));await AssertNotWritten(f,trip,ready.RowVersion,early.CommandId);
    }
    [Log31Fact]
    public async Task DepotReturnUnexpectedDatabaseFailureRollsBackTripAuditAndIdempotency()
    {
        await using var f=await PrecisionFixtureAsync();var trip=await f.AssignAsync(f.Day.AddHours(2));f.Clock.Now=f.Day.AddHours(2);var ready=await DeliverAllAsync(f,trip);
        await f.Sql("CREATE FUNCTION fixture_reject_return_audit() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF NEW.action='EXECUTION_DEPOT_RETURN_START' THEN RAISE EXCEPTION USING ERRCODE='23514',CONSTRAINT='fixture_depot_audit_failure',MESSAGE='Synthetic audit failure'; END IF; RETURN NEW; END $$; CREATE TRIGGER fixture_reject_return_audit BEFORE INSERT ON audit_logs FOR EACH ROW EXECUTE FUNCTION fixture_reject_return_audit();");
        var command=new ExecutionCommand(ready.RowVersion,Guid.NewGuid());var service=PrecisionService(f,1.0000006);
        var error=await Assert.ThrowsAsync<DbUpdateException>(()=>service.CommandAsync(f.DriverAccount,trip,"depot-return-start",null,command,default));
        Assert.Equal("fixture_depot_audit_failure",Assert.IsType<PostgresException>(error.InnerException).ConstraintName);await AssertNotWritten(f,trip,ready.RowVersion,command.CommandId);
        await f.Sql("DROP TRIGGER fixture_reject_return_audit ON audit_logs; DROP FUNCTION fixture_reject_return_audit();");
        await service.CommandAsync(f.DriverAccount,trip,"depot-return-start",null,command,default);await AssertSavedPrecision(f,trip,1.0000006);
    }
    private static async Task AssertNotWritten(ReturnSourceFixture f,long trip,long version,Guid command)
    {
        f.Db.ChangeTracker.Clear();var row=await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip);Assert.Null(row.DepotReturnStartedAt);Assert.Null(row.DepotReturnEstimatedAt);Assert.Null(row.DepotReturnDriverId);Assert.Equal(version,row.RowVersion);
        Assert.Null(row.DepotReturnedAt);Assert.Null(row.DepotReturnRouteSeconds);Assert.Null(row.DepotLatitude);Assert.Null(row.DepotLongitude);Assert.Null(row.DepotLocationSource);
        Assert.False(await f.Db.IdempotencyRequests.AnyAsync(i=>i.IdempotencyKey==command.ToString("N")));Assert.False(await f.Db.AuditLogs.AnyAsync(a=>a.EntityId==trip&&a.Action=="EXECUTION_DEPOT_RETURN_START"));
    }
    [Log31Fact]
    public async Task DepotReturnPrecisionRetainsDirectAndViaDepotChainGuards()
    {
        foreach(var viaDepot in new[]{false,true})
        {
            await using var f=await PrecisionFixtureAsync();var a=await f.AssignAsync(f.Day.AddHours(2));f.Clock.Now=f.Day.AddHours(2);await DeliverAllAsync(f,a);
            var bStart=f.Clock.Now.AddMinutes(viaDepot?180:20);var b=await f.AssignAsync(bStart);
            Assert.Equal(viaDepot?"ViaDepot":"Direct",(await f.Db.TripAssignments.AsNoTracking().SingleAsync(x=>x.TripId==b)).ConnectionMode);
            var service=PrecisionService(f,1.0000006);var current=await service.ReadAsync(f.DriverAccount,a,default);
            if(viaDepot)
            {
                var started=await service.CommandAsync(f.DriverAccount,a,"depot-return-start",null,new ExecutionCommand(current.RowVersion,Guid.NewGuid()),default);
                f.Clock.Now=bStart;await Assert.ThrowsAsync<ConflictException>(()=>f.CommandAsync(b,"start"));
                await service.CommandAsync(f.DriverAccount,a,"depot-return-confirm",null,new ExecutionCommand(started.RowVersion,Guid.NewGuid()),default);
            }
            else await Assert.ThrowsAsync<ConflictException>(()=>service.CommandAsync(f.DriverAccount,a,"depot-return-start",null,new ExecutionCommand(current.RowVersion,Guid.NewGuid()),default));
            f.Clock.Now=bStart;await DeliverAllAsync(f,b);
            var old=await service.ReadAsync(f.DriverAccount,a,default);Assert.False(old.DepotReturn!.CanStart);Assert.False(old.DepotReturn.CanConfirm);
            var latest=await service.ReadAsync(f.DriverAccount,b,default);Assert.True(latest.DepotReturn!.CanStart);
            await service.CommandAsync(f.DriverAccount,b,"depot-return-start",null,new ExecutionCommand(latest.RowVersion,Guid.NewGuid()),default);await AssertSavedPrecision(f,b,1.0000006);
        }
    }
    private static async Task AssertSavedPrecision(ReturnSourceFixture f,long trip,double seconds)
    {
        f.Db.ChangeTracker.Clear();var saved=await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip);
        Assert.Equal(seconds,saved.DepotReturnRouteSeconds);Assert.NotNull(saved.DepotReturnStartedAt);Assert.Equal(f.Driver,saved.DepotReturnDriverId);
        await using var check=new NpgsqlCommand("SELECT depot_return_started_at>=work_completed_at, depot_return_estimated_at=depot_return_started_at+make_interval(secs=>depot_return_route_seconds), depot_return_route_seconds>=0 AND depot_return_route_seconds<'Infinity'::double precision, depot_latitude BETWEEN -90 AND 90 AND depot_longitude BETWEEN -180 AND 180 AND NOT(depot_latitude=0 AND depot_longitude=0), length(btrim(depot_location_source))>0, depot_returned_at IS NULL OR depot_returned_at>=depot_return_started_at FROM trips WHERE trip_id=@trip",f.Connection);
        check.Parameters.AddWithValue("trip",trip);await using var row=await check.ExecuteReaderAsync();Assert.True(await row.ReadAsync());for(var i=0;i<6;i++)Assert.True(row.GetBoolean(i),$"Constraint component {i} failed after Npgsql round-trip.");
    }
}
