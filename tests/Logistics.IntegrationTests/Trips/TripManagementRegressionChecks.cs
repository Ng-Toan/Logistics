using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Trips;
using Logistics.Application.Realtime;
using Logistics.Contracts.Trips;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Trips;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Logistics.IntegrationTests.Trips;

// Called only by the guarded, disposable LOG-27 fixture. These are not payment tests.
internal static class TripManagementRegressionChecks
{
    private static DbContextOptions<LogisticsDbContext> Options(string connection, params IInterceptor[] interceptors)
        => new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(connection).AddInterceptors(interceptors).Options;

    private static async Task<long> Count(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    public static async Task MissingFinanceIsBlocked(string connectionString, long requestId, long adminId)
    {
        await using var db = new LogisticsDbContext(Options(connectionString));
        var start = DateTimeOffset.UtcNow.AddDays(1);
        await Assert.ThrowsAsync<ConflictException>(() => new TripManagementService(db, TimeProvider.System)
            .CreateAsync(new(requestId,start,start.AddHours(2),true,"Synthetic contact"),adminId,default));
        Assert.False(await db.Trips.AsNoTracking().AnyAsync(t=>t.RequestId==requestId));
    }

    public static async Task BeforeCreate(string connectionString, NpgsqlConnection connection,
        long requestId, long adminId, CreateTripRequest input)
    {
        foreach (var table in new[] {"audit_logs", "trip_stops", "transport_requests"})
        {
            var auditBefore = await Count(connection,"SELECT count(*) FROM audit_logs");
            await using var blocker = new NpgsqlConnection(connectionString);
            await blocker.OpenAsync();
            await using var held = await blocker.BeginTransactionAsync();
            var sql = table == "transport_requests"
                ? $"SELECT 1 FROM transport_requests WHERE request_id={requestId} FOR UPDATE"
                : $"LOCK TABLE {table} IN ACCESS EXCLUSIVE MODE";
            await using (var command=new NpgsqlCommand(sql,blocker,held)) await command.ExecuteNonQueryAsync();
            try
            {
                await using var db = new LogisticsDbContext(Options(connectionString));
                var error=await Assert.ThrowsAsync<ConflictException>(()=>new TripManagementService(db,TimeProvider.System)
                    .CreateAsync(input,adminId,default));
                Assert.Contains(ExceptionChain(error),e=>e is PostgresException {SqlState:"55P03"});
                // Real routing, JWT and exception handler; only Trip service uses the disposable PostgreSQL context.
                using var auth = new GeoApiTests.GeoFactory();
                using var factory = auth.WithWebHostBuilder(builder=>builder.ConfigureTestServices(services=>
                {
                    services.AddScoped(_=>new TripTestContext(connectionString));
                    services.AddScoped<ITripManagementService>(sp=>new TripManagementService(sp.GetRequiredService<TripTestContext>().Db,TimeProvider.System));
                }));
                using var client=factory.CreateClient();
                Assert.Equal(adminId,auth.Admin.Id);
                var token=factory.Services.GetRequiredService<Logistics.Application.Authentication.Abstractions.IJwtTokenService>()
                    .CreateAccessToken(auth.Admin,false).Token;
                client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",token);
                using var response=await client.PostAsJsonAsync("/api/trips",input);
                Assert.Equal(HttpStatusCode.Conflict,response.StatusCode);
            }
            finally { await held.RollbackAsync(); }
            Assert.Equal(0,await Count(connection,$"SELECT count(*) FROM trips WHERE request_id={requestId}"));
            Assert.Equal(0,await Count(connection,"SELECT count(*) FROM trip_stops"));
            Assert.Equal(auditBefore,await Count(connection,"SELECT count(*) FROM audit_logs"));
        }

        foreach(var state in new[]{"55P03","40P01","40001"})
        foreach(var depth in new[]{0,1,2})
        {
            Exception failure=new PostgresException("Synthetic concurrency", "ERROR","ERROR",state);
            if(depth>0) failure=new DbUpdateException("Synthetic SaveChanges",failure);
            if(depth>1) failure=new InvalidOperationException("Synthetic execution strategy",failure);
            await using var db=new LogisticsDbContext(Options(connectionString,new SaveFailure(failure)));
            var error=await Assert.ThrowsAsync<ConflictException>(()=>new TripManagementService(db,TimeProvider.System).CreateAsync(input,adminId,default));
            Assert.Same(failure,error.InnerException);
        }
        foreach(var failure in new Exception[]{new InvalidOperationException("Unrelated"),new DbUpdateException("Unrelated",new PostgresException("Other SQL failure","ERROR","ERROR","P0001"))})
        {
            await using var db=new LogisticsDbContext(Options(connectionString,new SaveFailure(failure)));
            Assert.Same(failure,await Record.ExceptionAsync(()=>new TripManagementService(db,TimeProvider.System).CreateAsync(input,adminId,default)));
        }
        await using var previewDb=new LogisticsDbContext(Options(connectionString));
        var preview=await new TripManagementService(previewDb,TimeProvider.System).PreviewAsync(requestId,default);
        AssertNoFinanceFields(preview);
    }

    public static async Task AfterCreate(string connectionString, NpgsqlConnection connection,
        TripDetailResponse detail, long adminId)
    {
        Assert.True(detail.CanEditPlannedTime);
        AssertNoFinanceFields(detail);
        var input=new UpdateTripTimeRequest(detail.Trip.PlannedStartAt.AddHours(1),detail.Trip.PlannedEndAt.AddHours(1),detail.Trip.RowVersion);
        var auditBefore=await Count(connection,"SELECT count(*) FROM audit_logs");
        await using(var blocker=new NpgsqlConnection(connectionString))
        {
            await blocker.OpenAsync();
            await using var held=await blocker.BeginTransactionAsync();
            await using(var cmd=new NpgsqlCommand("LOCK TABLE audit_logs IN ACCESS EXCLUSIVE MODE",blocker,held)) await cmd.ExecuteNonQueryAsync();
            try
            {
                await using var db=new LogisticsDbContext(Options(connectionString));
                var error=await Assert.ThrowsAsync<ConflictException>(()=>new TripManagementService(db,TimeProvider.System).UpdateTimeAsync(detail.Trip.Id,input,adminId,default));
                Assert.Contains(ExceptionChain(error),e=>e is PostgresException {SqlState:"55P03"});
            }
            finally { await held.RollbackAsync(); }
        }
        await using var check=new LogisticsDbContext(Options(connectionString,new RejectFinanceReads()));
        var actual=await new TripManagementService(check,TimeProvider.System).GetAsync(detail.Trip.Id,default);
        Assert.Equal(detail.Trip.RowVersion,actual.Trip.RowVersion);
        Assert.Equal(detail.Trip.PlannedStartAt,actual.Trip.PlannedStartAt);
        Assert.Equal(detail.Trip.PlannedEndAt,actual.Trip.PlannedEndAt);
        Assert.Equal(auditBefore,await Count(connection,"SELECT count(*) FROM audit_logs"));
        foreach(var state in new[]{"55P03","40P01","40001"})
        {
            var failure=new InvalidOperationException("Synthetic execution strategy",
                new DbUpdateException("Synthetic SaveChanges",new PostgresException("Synthetic concurrency","ERROR","ERROR",state)));
            await using var db=new LogisticsDbContext(Options(connectionString,new SaveFailure(failure)));
            var error=await Assert.ThrowsAsync<ConflictException>(()=>new TripManagementService(db,TimeProvider.System)
                .UpdateTimeAsync(detail.Trip.Id,input,adminId,default));
            Assert.Same(failure,error.InnerException);
        }
        // A concurrency-shaped failure only in the response read must not become a rolled-back 409.
        await using(var db=new LogisticsDbContext(Options(connectionString,new FailPostCommitRead())))
        {
            var failure=await Record.ExceptionAsync(()=>new TripManagementService(db,TimeProvider.System).UpdateTimeAsync(detail.Trip.Id,
                new(detail.Trip.PlannedStartAt,detail.Trip.PlannedEndAt,detail.Trip.RowVersion),adminId,default));
            Assert.NotNull(failure);
            Assert.IsNotType<ConflictException>(failure);
            Assert.Contains(ExceptionChain(failure!),e=>e is PostgresException {SqlState:"55P03"});
        }
        Assert.Equal(auditBefore+1,await Count(connection,"SELECT count(*) FROM audit_logs"));
    }

    private static IEnumerable<Exception> ExceptionChain(Exception error)
    {
        for(Exception? current=error;current is not null;current=current.InnerException) yield return current;
    }

    public static async Task EditRacesOffer(string connectionString,NpgsqlConnection connection,TripDetailResponse detail,
        long adminId,long driverAccountId,string code,DateOnly week)
    {
        async Task<long> Insert(string sql,params (string Name,object Value)[] parameters)
        {
            await using var cmd=new NpgsqlCommand(sql,connection);
            foreach(var p in parameters)cmd.Parameters.AddWithValue(p.Name,p.Value);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }
        var vehicle=await Insert("""
            INSERT INTO vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3)
            VALUES (@code,'LOG27 test vehicle',100,100) RETURNING vehicle_type_id
            """,("code",code+"-vehicle"));
        var driver=await Insert("""
            INSERT INTO drivers(account_id,vehicle_type_id,driver_code,full_name,phone,license_number,license_expires_at)
            VALUES (@account,@vehicle,@code,'LOG27 test driver','0901234567',@code,@expiry) RETURNING driver_id
            """,("account",driverAccountId),("vehicle",vehicle),("code",code+"-driver"),("expiry",week.AddYears(1)));
        var schedule=await Insert("""
            INSERT INTO work_schedules(schedule_code,period_start,period_end,status,published_at)
            VALUES (@code,@start,@end,'PUBLISHED',CURRENT_TIMESTAMP) RETURNING work_schedule_id
            """,("code",code+"-schedule"),("start",week),("end",week.AddDays(6)));
        var shiftStart=new DateTimeOffset(week.ToDateTime(new TimeOnly(6,0)),TimeSpan.FromHours(7)).ToUniversalTime();
        await Insert("""
            INSERT INTO work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at)
            VALUES (@schedule,@driver,'SHIFT','MORNING',@start,@end) RETURNING work_schedule_entry_id
            """,("schedule",schedule),("driver",driver),("start",shiftStart),("end",shiftStart.AddHours(8)));
        await using(var preparation=new LogisticsDbContext(Options(connectionString)))
        {
            var planning=new TripPlanningService(preparation,new PlanningRoutes(),TimeProvider.System);
            var preview=await planning.PreviewTripAsync(detail.Trip.Id,default);
            await planning.ApplyAsync(detail.Trip.Id,new(detail.Trip.RowVersion,preview.Basis,detail.Trip.PlannedStartAt),adminId,default);
            detail=await new TripManagementService(preparation,TimeProvider.System).GetAsync(detail.Trip.Id,default);
        }
        var editGate=new TripLockGate(pause:true);
        var offerGate=new TripLockGate(pause:false);
        await using var editDb=new LogisticsDbContext(Options(connectionString,editGate));
        await using var offerDb=new LogisticsDbContext(Options(connectionString,offerGate));
        var offers = new DirectAssignmentService(offerDb,TimeProvider.System,new(offerDb,new PlanningRoutes(),TimeProvider.System));
        var planBasis=(await offerDb.Trips.AsNoTracking().SingleAsync(t=>t.Id==detail.Trip.Id)).PlanningBasis!;
        var edit=new TripManagementService(editDb,TimeProvider.System).UpdateTimeAsync(detail.Trip.Id,
            new(detail.Trip.PlannedStartAt.AddHours(1),detail.Trip.PlannedEndAt.AddHours(1),detail.Trip.RowVersion),adminId,default);
        await editGate.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var offer=offers.AssignAsync(detail.Trip.Id,driver,adminId,detail.Trip.RowVersion,planBasis,default);
        try
        {
            await offerGate.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(offer.IsCompleted);
        }
        finally {editGate.Release.TrySetResult();}
        var edited=await edit;
        await Assert.ThrowsAsync<ConflictException>(()=>offer);
        long offered;
        await using(var retry=new LogisticsDbContext(Options(connectionString)))
        {
            var planning=new TripPlanningService(retry,new PlanningRoutes(),TimeProvider.System);
            var preview=await planning.PreviewTripAsync(detail.Trip.Id,default);
            await planning.ApplyAsync(detail.Trip.Id,new(edited.Trip.RowVersion,preview.Basis,edited.Trip.PlannedStartAt),adminId,default);
            var current=await retry.Trips.AsNoTracking().SingleAsync(t=>t.Id==detail.Trip.Id);
            offered=await new DirectAssignmentService(retry,TimeProvider.System,planning).AssignAsync(current.Id,driver,adminId,current.RowVersion,current.PlanningBasis!,default);
        }
        await using var check=new LogisticsDbContext(Options(connectionString));
        var stored=await check.TripAssignments.AsNoTracking().SingleAsync(o=>o.Id==offered);
        Assert.Null(stored.AssignmentOfferId); Assert.Equal(driver, stored.DriverId);
        var service=new TripManagementService(check,TimeProvider.System);
        var fresh=await service.GetAsync(detail.Trip.Id,default);
        Assert.False(fresh.CanEditPlannedTime);
        await Assert.ThrowsAsync<ConflictException>(()=>service.UpdateTimeAsync(detail.Trip.Id,
            new(edited.Trip.PlannedStartAt,edited.Trip.PlannedEndAt,fresh.Trip.RowVersion),adminId,default));
        await VerifyAssignmentNotification(connectionString, stored.Id, driver);
    }

    private static async Task VerifyAssignmentNotification(string connectionString, long assignmentId, long driverId)
    {
        var publisher = new AssignmentPublisher();
        await using var services = new ServiceCollection()
            .AddDbContext<LogisticsDbContext>(o => o.UseNpgsql(connectionString))
            .AddSingleton<IRealtimeEventPublisher>(publisher).BuildServiceProvider();
        var worker = new Logistics.Api.Realtime.DirectAssignmentOutboxWorker(
            services.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Logistics.Api.Realtime.DirectAssignmentOutboxWorker>.Instance);
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.ProcessOneAsync(default));
        await using var check = new LogisticsDbContext(Options(connectionString));
        Assert.Equal(1, await check.Database.SqlQuery<long>($"SELECT count(*) AS \"Value\" FROM public.direct_assignment_outbox WHERE assignment_id={assignmentId} AND published_at IS NULL").SingleAsync());
        publisher.Fail = false;
        await worker.ProcessOneAsync(default);
        Assert.Equal(assignmentId, publisher.Delivered!.AssignmentId);
        Assert.Equal(driverId, publisher.Delivered.DriverId);
        Assert.Equal(0, await check.Database.SqlQuery<long>($"SELECT count(*) AS \"Value\" FROM public.direct_assignment_outbox WHERE assignment_id={assignmentId} AND published_at IS NULL").SingleAsync());
        await worker.ProcessOneAsync(default);
        Assert.Equal(1, publisher.Deliveries);
    }

    private sealed class AssignmentPublisher : IRealtimeEventPublisher
    {
        public bool Fail = true;
        public int Deliveries;
        public Logistics.Contracts.Realtime.DriverAssigned? Delivered;
        public Task PublishLocationAsync(Logistics.Contracts.Realtime.DriverLocationUpdated update, CancellationToken token) => Task.CompletedTask;
        public Task PublishTripStatusAsync(Logistics.Contracts.Realtime.TripStatusUpdated update, CancellationToken token) => Task.CompletedTask;
        public Task PublishDriverAssignedAsync(long accountId, Logistics.Contracts.Realtime.DriverAssigned update, CancellationToken token)
        {
            if (Fail) throw new InvalidOperationException("Synthetic delivery failure");
            Delivered = update; Deliveries++; return Task.CompletedTask;
        }
    }
    private sealed class PlanningRoutes : Logistics.Application.Geospatial.IRoutingService
    {
        public Task<Logistics.Application.Geospatial.RouteCalculationResult> CalculateAsync(IReadOnlyList<Logistics.Domain.ValueObjects.GeoCoordinate> coordinates,CancellationToken token)
            => Task.FromResult(new Logistics.Application.Geospatial.RouteCalculationResult(1000,600,coordinates)
                { Legs=[new Logistics.Application.Geospatial.RouteLegResult(1000,600)] });
    }
    private sealed class TripLockGate(bool pause) : DbCommandInterceptor
    {
        public TaskCompletionSource Arrived {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        private static bool IsTripLock(DbCommand command)=>command.CommandText.Contains("FROM public.trips",StringComparison.Ordinal)
            && command.CommandText.Contains("FOR UPDATE",StringComparison.Ordinal);
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,CommandEventData eventData,
            InterceptionResult<DbDataReader> result,CancellationToken cancellationToken=default)
        {
            if(!pause && IsTripLock(command))Arrived.TrySetResult();
            return ValueTask.FromResult(result);
        }
        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,CommandExecutedEventData eventData,
            DbDataReader result,CancellationToken cancellationToken=default)
        {
            if(pause && IsTripLock(command))
            {
                Arrived.TrySetResult();
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(15),cancellationToken);
            }
            return result;
        }
    }
    private static void AssertNoFinanceFields<T>(T response)
    {
        var json=JsonSerializer.SerializeToElement(response,new JsonSerializerOptions(JsonSerializerDefaults.Web));
        foreach(var name in new[]{"contractNumber","contractStatus","depositStatus"}) Assert.False(json.TryGetProperty(name,out _));
    }
    private sealed class TripTestContext(string connection) : IDisposable
    {
        public LogisticsDbContext Db {get;}=new(Options(connection));
        public void Dispose()=>Db.Dispose();
    }
    private sealed class SaveFailure(Exception failure) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,InterceptionResult<int> result,CancellationToken cancellationToken=default)
            => throw failure;
    }
    private sealed class RejectFinanceReads : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,CommandEventData eventData,InterceptionResult<DbDataReader> result,CancellationToken cancellationToken=default)
        {
            Assert.DoesNotContain("contracts",command.CommandText,StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("payment_transactions",command.CommandText,StringComparison.OrdinalIgnoreCase);
            return ValueTask.FromResult(result);
        }
    }
    private sealed class FailPostCommitRead : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,CommandEventData eventData,
            InterceptionResult<DbDataReader> result,CancellationToken cancellationToken=default)
        {
            if(command.Transaction is null && command.CommandText.Contains("FROM trips",StringComparison.OrdinalIgnoreCase))
                throw new PostgresException("Synthetic response-read timeout","ERROR","ERROR","55P03");
            return ValueTask.FromResult(result);
        }
    }
}
