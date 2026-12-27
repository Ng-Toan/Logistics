using Logistics.Application.Common.Exceptions;
using Logistics.Application.Realtime;
using Logistics.Application.Trips;
using Logistics.Contracts.Trips;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Trips;
using Logistics.IntegrationTests.Geospatial;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using System.Data.Common;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net;
using System.Text.Json;

namespace Logistics.IntegrationTests.Trips;

// Run only against the disposable database created by Run-Log27Tests.ps1.
public sealed class Log27PostgreSqlFactAttribute : FactAttribute
{
    public Log27PostgreSqlFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("LOGISTICS_LOG27_DISPOSABLE") != "1")
            Skip = "Run tests/Run-Log27Tests.ps1 to provision a disposable PostgreSQL database.";
    }
}

public sealed class TripManagementPostgreSqlTests
{
    [Log27PostgreSqlFact]
    public async Task CreateIsAtomicUniqueAndKeepsRequestReady()
    {
        var connectionString = Environment.GetEnvironmentVariable("LOGISTICS_LOG27_TEST_DATABASE")
            ?? throw new InvalidOperationException("Missing dedicated LOG-27 test database.");
        var settings = new NpgsqlConnectionStringBuilder(connectionString);
        if (settings.Database != "test_log27_trip")
            throw new InvalidOperationException("LOG-27 tests require test_log27_trip.");
        await using var connection = new NpgsqlConnection(settings.ConnectionString);
        await connection.OpenAsync();
        NpgsqlTransaction? setupTransaction = null;
        await using (var verify = new NpgsqlCommand("SELECT current_database()", connection))
            Assert.Equal("test_log27_trip", await verify.ExecuteScalarAsync());

        var code = "L27" + Guid.NewGuid().ToString("N")[..12];
        async Task<long> Insert(string sql, params (string Name, object Value)[] parameters)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            if (setupTransaction is not null) command.Transaction = setupTransaction;
            foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }
        var adminId = await Insert("""
            INSERT INTO accounts(username,password_hash,role,status,must_change_password)
            VALUES (@name,repeat('x',60),'ADMIN','ACTIVE',false) RETURNING account_id
            """, ("name", code + "-admin"));
        var driverAccountId = await Insert("""
            INSERT INTO accounts(username,password_hash,role,status,must_change_password)
            VALUES (@name,repeat('x',60),'DRIVER','ACTIVE',false) RETURNING account_id
            """, ("name", code + "-driver"));
        var customerId = await Insert("""
            INSERT INTO customers(customer_code,customer_name,customer_type,phone,email,email_verified_at)
            VALUES (@code,'LOG27 Test','INDIVIDUAL','0901234567',@email,CURRENT_TIMESTAMP)
            RETURNING customer_id
            """, ("code", code + "-customer"), ("email", code + "@example.invalid"));
        var requestId = await Insert("""
            INSERT INTO transport_requests(request_code,customer_id,source_type,status,approved_at,total_weight_kg,
                requested_pickup_at,requested_delivery_at)
            VALUES (@code,@customer,'MANUAL','READY_FOR_DISPATCH',CURRENT_TIMESTAMP,10,
                CURRENT_TIMESTAMP - INTERVAL '1 day', CURRENT_TIMESTAMP + INTERVAL '2 days')
            RETURNING request_id
            """, ("code", code + "-request"), ("customer", customerId));
        async Task<long> Stop(string kind, int sequence) => await Insert("""
            INSERT INTO request_stops(request_id,stop_type,sequence_number,contact_name,contact_phone,address,latitude,longitude,location_confirmed_at)
            VALUES (@request,@kind,@sequence,'LOG27 Contact','0901234567','Test address',10,106,CURRENT_TIMESTAMP)
            RETURNING request_stop_id
            """, ("request", requestId), ("kind", kind), ("sequence", sequence));
        var pickup = await Stop("PICKUP", 1);
        var delivery = await Stop("DELIVERY", 2);
        await Insert("""
            INSERT INTO cargo_lots(request_id,pickup_stop_id,delivery_stop_id,cargo_code,cargo_name,quantity,unit,weight_kg,volume_m3)
            VALUES (@request,@pickup,@delivery,@code,'Test cargo',1,'BOX',10,1)
            RETURNING cargo_lot_id
            """, ("request", requestId), ("pickup", pickup), ("delivery", delivery), ("code", code + "-cargo"));
        await TripManagementRegressionChecks.MissingFinanceIsBlocked(settings.ConnectionString, requestId, adminId);
        var pricing = await Insert("""
            INSERT INTO pricing_rules(rule_code,price_per_kg,effective_from)
            VALUES (@code,100,CURRENT_TIMESTAMP) RETURNING pricing_rule_id
            """, ("code", code + "-pricing"));
        var quotation = await Insert("""
            INSERT INTO quotations(quotation_number,request_id,pricing_rule_id,version_number,status,subtotal_amount,total_amount,valid_until)
            VALUES (@code,@request,@pricing,1,'ACCEPTED',100,100,CURRENT_TIMESTAMP + INTERVAL '2 days')
            RETURNING quotation_id
            """, ("code", code + "-quotation"), ("request", requestId), ("pricing", pricing));
        var contract = await Insert("""
            INSERT INTO contracts(contract_number,request_id,quotation_id,version_number,status,customer_snapshot,
                total_amount,deposit_percentage,deposit_amount,remaining_amount)
            VALUES (@code,@request,@quotation,1,'PENDING_CONFIRMATION','{}',100,50,50,50)
            RETURNING contract_id
            """, ("code", code + "-contract"), ("request", requestId), ("quotation", quotation));
        await Insert("""
            INSERT INTO current_contracts(request_id,contract_id)
            VALUES (@request,@contract) RETURNING contract_id
            """, ("request", requestId), ("contract", contract));
        var evidenceSet = await Insert("""
            INSERT INTO contract_document_sets(contract_id,purpose,created_at,created_by)
            VALUES (@contract,'SIGNED_EVIDENCE',CURRENT_TIMESTAMP,@admin) RETURNING id
            """, ("contract", contract), ("admin", adminId));
        await Insert("""
            INSERT INTO contract_document_files(position,set_id,contract_id,storage_key,original_name,
                content_type,byte_length,sha256,uploaded_at,uploaded_by)
            VALUES (1,@set,@contract,@key,'synthetic.pdf','application/pdf',1,@hash,CURRENT_TIMESTAMP,@admin)
            RETURNING id
            """, ("set", evidenceSet), ("contract", contract), ("key", code + "-evidence"),
                ("hash", new string('a', 64)), ("admin", adminId));
        await Insert("""
            UPDATE contract_document_sets SET frozen_at=CURRENT_TIMESTAMP,frozen_by=@admin
            WHERE id=@set RETURNING id
            """, ("set", evidenceSet), ("admin", adminId));
        var acceptedAt = DateTimeOffset.UtcNow;
        await Insert("""
            UPDATE contracts SET accepted_at=@accepted WHERE contract_id=@contract RETURNING contract_id
            """, ("accepted", acceptedAt), ("contract", contract));
        await Insert("""
            INSERT INTO contract_signing_records(contract_id,evidence_set_id,recorded_by,recorded_at,
                completed_signing_at,pages_and_signatures_confirmed)
            VALUES (@contract,@set,@admin,@accepted,@accepted,true) RETURNING id
            """, ("contract", contract), ("set", evidenceSet), ("admin", adminId),
                ("accepted", acceptedAt));
        await using (var activation = await connection.BeginTransactionAsync())
        {
            setupTransaction = activation;
            await Insert("""
                UPDATE contracts SET status='ACTIVE' WHERE contract_id=@contract RETURNING contract_id
                """, ("contract", contract));
            await Insert("""
                INSERT INTO contract_email_jobs(contract_id,protected_payload,available_at,created_at)
                VALUES (@contract,'SYNTHETIC-NOT-AN-EMAIL',CURRENT_TIMESTAMP,CURRENT_TIMESTAMP) RETURNING id
                """, ("contract", contract));
            await activation.CommitAsync();
            setupTransaction = null;
        }
        await TripManagementRegressionChecks.MissingFinanceIsBlocked(settings.ConnectionString, requestId, adminId);
        await Insert("""
            INSERT INTO payment_transactions(contract_id,purpose,status,amount_comparison_status,
                expected_amount,paid_amount,paid_at,provider_reference)
            VALUES (@contract,'DEPOSIT','SUCCESS','EXACT',50,50,CURRENT_TIMESTAMP,@reference)
            RETURNING payment_transaction_id
            """, ("contract", contract), ("reference", code));

        var options = new DbContextOptionsBuilder<LogisticsDbContext>()
            .UseNpgsql(settings.ConnectionString).Options;
        await using var db = new LogisticsDbContext(options);
        var service = new TripManagementService(db, TimeProvider.System);
        await using var week = await Logistics.IntegrationTests.Support.ScheduleWeekReservation.CreateAsync(db);
        var start = new DateTimeOffset(week.Week.ToDateTime(new TimeOnly(7, 0)), TimeSpan.FromHours(7)).ToUniversalTime();
        Assert.Contains(await service.EligibleRequestsAsync(CancellationToken.None), r => r.Id == requestId);
        var preview = await service.PreviewAsync(requestId, CancellationToken.None);
        Assert.Equal(2, preview.Stops.Count);
        Assert.Single(preview.CargoLots);
        await Assert.ThrowsAsync<BadRequestException>(() => service.CreateAsync(
            new CreateTripRequest(requestId, start, start), adminId, CancellationToken.None));
        await Assert.ThrowsAsync<BadRequestException>(() => service.CreateAsync(
            new CreateTripRequest(requestId, DateTimeOffset.UtcNow.AddMinutes(-1), start), adminId, CancellationToken.None));
        await Assert.ThrowsAsync<BadRequestException>(() => service.CreateAsync(
            new CreateTripRequest(0, start, start.AddHours(1)), adminId, CancellationToken.None));
        await Assert.ThrowsAsync<ForbiddenException>(() => service.CreateAsync(
            new CreateTripRequest(requestId, start, start.AddHours(1)), driverAccountId, CancellationToken.None));
        await Assert.ThrowsAsync<BadRequestException>(() => service.CreateAsync(
            new CreateTripRequest(requestId, start, start.AddHours(1)), adminId, CancellationToken.None));
        await Assert.ThrowsAsync<BadRequestException>(() => service.CreateAsync(
            new CreateTripRequest(requestId, start, start.AddHours(1), true, "  "), adminId, CancellationToken.None));
        await using var contenderDb = new LogisticsDbContext(options);
        var contenderService = new TripManagementService(contenderDb, TimeProvider.System);
        var input = new CreateTripRequest(requestId, start, start.AddHours(3), true, "Đã liên hệ khách hàng");
        await TripManagementRegressionChecks.BeforeCreate(settings.ConnectionString, connection, requestId, adminId, input);
        var first = service.CreateAsync(input, adminId, CancellationToken.None);
        var second = contenderService.CreateAsync(input, adminId, CancellationToken.None);
        try { await Task.WhenAll(first, second); }
        catch (ConflictException) { }
        Assert.True(first.IsCompletedSuccessfully ^ second.IsCompletedSuccessfully);
        var failed = first.IsFaulted ? first : second;
        Assert.IsType<ConflictException>(failed.Exception!.InnerException);
        var created = (first.IsCompletedSuccessfully ? first : second).Result;

        Assert.Equal("WaitingAssignment", created.Trip.Status);
        Assert.Equal(2, created.Stops.Count);
        Assert.Single(created.CargoLots);
        Assert.Null(await db.Trips.Where(t => t.Id == created.Trip.Id)
            .Select(t => t.CurrentDriverId).SingleAsync());
        Assert.Equal(TransportRequestStatus.ReadyForDispatch,
            await db.TransportRequests.Where(r => r.Id == requestId).Select(r => r.Status).SingleAsync());
        await Assert.ThrowsAsync<ConflictException>(() => service.CreateAsync(
            new CreateTripRequest(requestId, start, start.AddHours(3)), adminId, CancellationToken.None));
        Assert.Single(await db.Trips.Where(t => t.RequestId == requestId).ToListAsync());
        Assert.DoesNotContain(await service.EligibleRequestsAsync(CancellationToken.None), r => r.Id == requestId);
        await Assert.ThrowsAsync<ConflictException>(() => service.PreviewAsync(requestId, CancellationToken.None));
        Assert.Contains(await service.ListAsync(CancellationToken.None), t => t.Id == created.Trip.Id);
        Assert.Equal(created.Trip.Id, (await service.GetAsync(created.Trip.Id, CancellationToken.None)).Trip.Id);

        await TripManagementRegressionChecks.AfterCreate(settings.ConnectionString, connection, created, adminId);
        await using var editDb = new LogisticsDbContext(options);
        var editService = new TripManagementService(editDb, TimeProvider.System);
        var edited = await editService.UpdateTimeAsync(created.Trip.Id,
            new UpdateTripTimeRequest(start.AddHours(1), start.AddHours(4), created.Trip.RowVersion),
            adminId, CancellationToken.None);
        Assert.Equal(start.AddHours(1).ToUnixTimeMilliseconds(),
            edited.Trip.PlannedStartAt.ToUnixTimeMilliseconds());
        await Assert.ThrowsAsync<BadRequestException>(() => editService.UpdateTimeAsync(created.Trip.Id,
            new UpdateTripTimeRequest(start.AddHours(2), start.AddHours(1), edited.Trip.RowVersion),
            adminId, CancellationToken.None));
        await Assert.ThrowsAsync<ForbiddenException>(() => editService.UpdateTimeAsync(created.Trip.Id,
            new UpdateTripTimeRequest(start.AddHours(2), start.AddHours(5), edited.Trip.RowVersion),
            driverAccountId, CancellationToken.None));
        await using var staleDb = new LogisticsDbContext(options);
        await Assert.ThrowsAsync<ConflictException>(() => new TripManagementService(staleDb, TimeProvider.System)
            .UpdateTimeAsync(created.Trip.Id,
                new UpdateTripTimeRequest(start.AddHours(2), start.AddHours(5), created.Trip.RowVersion),
                adminId, CancellationToken.None));
        await TripManagementRegressionChecks.EditRacesOffer(settings.ConnectionString, connection, edited,
            adminId, driverAccountId, code, week.Week);
    }
}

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

    private sealed class AssignmentClock(DateTimeOffset current) : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = current.ToUniversalTime();
        public override DateTimeOffset GetUtcNow() => Current.ToUniversalTime();
    }

    private static async Task VerifyAssignmentNotification(string connectionString, long assignmentId, long driverId)
    {
        var publisher = new AssignmentPublisher();
        var clock = new AssignmentClock(DateTimeOffset.UtcNow);
        await using var services = new ServiceCollection()
            .AddDbContext<LogisticsDbContext>(o => o.UseNpgsql(connectionString))
            .AddSingleton<IRealtimeEventPublisher>(publisher).BuildServiceProvider();
        var worker = new Logistics.Api.Realtime.DirectAssignmentOutboxWorker(
            services.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Logistics.Api.Realtime.DirectAssignmentOutboxWorker>.Instance,
            clock);
        var deferred = await worker.ProcessOneAsync(default);
        Assert.Equal(Logistics.Api.Realtime.DirectAssignmentProcessResult.Deferred, deferred);
        await using var check = new LogisticsDbContext(Options(connectionString));
        Assert.Equal(1, await check.Database.SqlQuery<long>($"SELECT count(*) AS \"Value\" FROM public.direct_assignment_outbox WHERE assignment_id={assignmentId} AND published_at IS NULL AND attempt_count=1").SingleAsync());
        publisher.Fail = false;
        Assert.Equal(Logistics.Api.Realtime.DirectAssignmentProcessResult.Empty, await worker.ProcessOneAsync(default));
        clock.Current = clock.Current.AddSeconds(5);
        var published = await worker.ProcessOneAsync(default);
        Assert.Equal(Logistics.Api.Realtime.DirectAssignmentProcessResult.Published, published);
        Assert.Equal(assignmentId, publisher.Delivered!.AssignmentId);
        Assert.Equal(driverId, publisher.Delivered.DriverId);
        Assert.Equal(0, await check.Database.SqlQuery<long>($"SELECT count(*) AS \"Value\" FROM public.direct_assignment_outbox WHERE assignment_id={assignmentId} AND published_at IS NULL").SingleAsync());
        Assert.Equal(Logistics.Api.Realtime.DirectAssignmentProcessResult.Empty, await worker.ProcessOneAsync(default));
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
