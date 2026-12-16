using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Application.Trips;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Trips;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Logistics.IntegrationTests.Trips;

public sealed class Log30PostgreSqlFactAttribute : FactAttribute
{
    public Log30PostgreSqlFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("LOGISTICS_LOG30_DISPOSABLE") != "1")
            Skip = "Requires the dedicated LOG-30 disposable PostgreSQL container.";
    }
}

public sealed partial class SharedPlanningPostgreSqlTests
{
    [Log30PostgreSqlFact]
    public async Task FreshBootstrapKeepsTripManagementTimeRaceAndOutboxRegression()
    {
        const string testConnection="Host=127.0.0.1;Port=55430;Database=test_log27_trip;Username=log30_test;Password=log30-test-only";
        await using(var admin=new NpgsqlConnection("Host=127.0.0.1;Port=55430;Database=test_log30_planning;Username=log30_test;Password=log30-test-only"))
        {
            await admin.OpenAsync();
            await new NpgsqlCommand("DROP DATABASE IF EXISTS test_log27_trip WITH (FORCE); CREATE DATABASE test_log27_trip",admin).ExecuteNonQueryAsync();
        }
        await using(var connection=new NpgsqlConnection(testConnection))
        {
            await connection.OpenAsync();
            foreach(var script in new MigrationCatalog().Scripts)
            {
                await using var tx=await connection.BeginTransactionAsync();
                await new NpgsqlCommand(script.Sql,connection,tx) { CommandTimeout=90 }.ExecuteNonQueryAsync();
                await tx.CommitAsync();
            }
        }
        Environment.SetEnvironmentVariable("LOGISTICS_LOG27_TEST_DATABASE",testConnection);
        Environment.SetEnvironmentVariable("LOGISTICS_LOG27_DISPOSABLE","1");
        await new TripManagementPostgreSqlTests().CreateIsAtomicUniqueAndKeepsRequestReady();
    }

    [Log30PostgreSqlFact]
    public async Task UpgradePreservesLegacyThenPlanningAssignmentAndConcurrencyUseExplicitIntervals()
    {
        const string connectionString="Host=127.0.0.1;Port=55430;Database=test_log30_planning;Username=log30_test;Password=log30-test-only";
        var settings = new NpgsqlConnectionStringBuilder(connectionString);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        Assert.Equal("test_log30_planning",await new NpgsqlCommand("SELECT current_database()",connection).ExecuteScalarAsync());
        await new NpgsqlCommand("DROP SCHEMA public CASCADE; CREATE SCHEMA public",connection).ExecuteNonQueryAsync();
        var catalog=new MigrationCatalog();
        foreach(var script in catalog.Scripts.Where(s=>!s.Name.Contains("LOG_30")))
        {
            await using var migrationTx=await connection.BeginTransactionAsync();
            await new NpgsqlCommand(script.Sql,connection,migrationTx) { CommandTimeout=90 }.ExecuteNonQueryAsync();
            await migrationTx.CommitAsync();
        }
        NpgsqlTransaction? setupTransaction=null;
        async Task<(string Code,long Admin,long DriverAccount,long Request)> SeedRequest()
        {
        var code = "L30" + Guid.NewGuid().ToString("N")[..12];
        async Task<long> Insert(string sql, params (string Name, object Value)[] parameters)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            if (setupTransaction is not null) command.Transaction = setupTransaction;
            foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }
        var adminId = await Insert("""
            INSERT INTO accounts(username,password_hash,role,status,must_change_password)
            SELECT @name,repeat('x',60),'ADMIN','ACTIVE',false WHERE NOT EXISTS(SELECT 1 FROM accounts WHERE role='ADMIN'); SELECT account_id FROM accounts WHERE role='ADMIN'
            """, ("name", code + "-admin"));
        var driverAccountId = await Insert("""
            INSERT INTO accounts(username,password_hash,role,status,must_change_password)
            VALUES (@name,repeat('x',60),'DRIVER','ACTIVE',false) RETURNING account_id
            """, ("name", code + "-driver"));
        var customerId = await Insert("""
            INSERT INTO customers(customer_code,customer_name,customer_type,phone,email,email_verified_at)
            VALUES (@code,'LOG30 Test','INDIVIDUAL','0901234567',@email,CURRENT_TIMESTAMP)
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
            VALUES (@request,@kind,@sequence,'LOG30 Contact','0901234567','Test address',10,106,CURRENT_TIMESTAMP)
            RETURNING request_stop_id
            """, ("request", requestId), ("kind", kind), ("sequence", sequence));
        var pickup = await Stop("PICKUP", 1);
        var delivery = await Stop("DELIVERY", 2);
        await Insert("""
            INSERT INTO cargo_lots(request_id,pickup_stop_id,delivery_stop_id,cargo_code,cargo_name,quantity,unit,weight_kg,volume_m3)
            VALUES (@request,@pickup,@delivery,@code,'Test cargo',1,'BOX',10,1)
            RETURNING cargo_lot_id
            """, ("request", requestId), ("pickup", pickup), ("delivery", delivery), ("code", code + "-cargo"));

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

        await Insert("""
            INSERT INTO payment_transactions(contract_id,purpose,status,amount_comparison_status,
                expected_amount,paid_amount,paid_at,provider_reference)
            VALUES (@contract,'DEPOSIT','SUCCESS','EXACT',50,50,CURRENT_TIMESTAMP,@reference)
            RETURNING payment_transaction_id
            """, ("contract", contract), ("reference", code));



            return (code,adminId,driverAccountId,requestId);
        }
        var (code,adminId,driverAccountId,requestId)=await SeedRequest();
        async Task<long> Insert(string sql,params (string Name,object Value)[] parameters)
        {
            await using var command=new NpgsqlCommand(sql,connection);
            foreach(var p in parameters)command.Parameters.AddWithValue(p.Name,p.Value);
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }
        var legacyStart=DateTimeOffset.Parse("2030-01-07T13:00:00+07:00").ToUniversalTime();
        var tripId=await Insert("INSERT INTO trips(trip_code,request_id,planned_start_at,planned_end_at,created_by_account_id) VALUES (@code,@request,@start,@end,@admin) RETURNING trip_id",
            ("code",code+"-trip"),("request",requestId),("start",legacyStart),("end",legacyStart.AddHours(3)),("admin",adminId));
        await Insert("INSERT INTO trip_stops(trip_id,request_stop_id,stop_type,planned_sequence,address,latitude,longitude) SELECT @trip,request_stop_id,stop_type,sequence_number,address,latitude,longitude FROM request_stops WHERE request_id=@request RETURNING trip_stop_id",("trip",tripId),("request",requestId));
        foreach(var script in catalog.Scripts.Where(s=>s.Name.Contains("LOG_30")))
        {
            await using var migrationTx=await connection.BeginTransactionAsync();
            await new NpgsqlCommand(script.Sql,connection,migrationTx).ExecuteNonQueryAsync();
            await migrationTx.CommitAsync();
        }
        var vehicle=await Insert("INSERT INTO vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3) VALUES (@code,'LOG30 test vehicle',100,100) RETURNING vehicle_type_id",("code",code+"-vehicle"));
        var driver=await Insert("INSERT INTO drivers(account_id,vehicle_type_id,driver_code,full_name,phone,license_number,license_expires_at) VALUES (@account,@vehicle,@code,'LOG30 test driver','0901234567',@code,'2031-01-01') RETURNING driver_id",("account",driverAccountId),("vehicle",vehicle),("code",code+"-driver"));
        var schedule=await Insert("INSERT INTO work_schedules(schedule_code,period_start,period_end,status,published_at) VALUES (@code,'2030-01-07','2030-01-13','PUBLISHED',CURRENT_TIMESTAMP) RETURNING work_schedule_id",("code",code+"-schedule"));
        var shift=await Insert("INSERT INTO work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at) VALUES (@schedule,@driver,'SHIFT','MORNING','2030-01-07T06:00:00+07:00','2030-01-07T14:00:00+07:00') RETURNING work_schedule_entry_id",("schedule",schedule),("driver",driver));
        var options=new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(connectionString).Options;
        await using var db=new LogisticsDbContext(options);
        var planning=new TripPlanningService(db,new Routes(),TimeProvider.System);
        var legacy=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==tripId);
        Assert.Null(legacy.ExecutionStartAt); Assert.Equal(legacyStart.AddHours(3),legacy.PlannedEndAt);
        Assert.Equal("InsufficientData",(await planning.CandidatesAsync(tripId,default)).Single().Outcome);
        var preview=await planning.PreviewTripAsync(tripId,default);
        Assert.Equal("Calculated",preview.Outcome);
        Assert.Equal(legacyStart.AddMinutes(50),preview.CompletionAt);
        Assert.Equal(legacyStart.AddMinutes(110),preview.OccupiedUntil);
        Assert.Empty(await db.TripAssignments.ToListAsync());
        await Assert.ThrowsAsync<ConflictException>(()=>planning.ApplyAsync(tripId,new(legacy.RowVersion,"stale",legacyStart),adminId,default));
        await planning.ApplyAsync(tripId,new(legacy.RowVersion,preview.Basis,legacyStart),adminId,default);
        var saved=await planning.ReadTripPlanAsync(tripId,default);
        Assert.True(saved.IsCurrent); Assert.Equal(preview.CompletionAt,saved.Plan!.CompletionAt);
        var candidates=await planning.CandidatesAsync(tripId,default);
        Assert.Equal("Eligible",candidates.Single().Outcome);
        var current=await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==tripId);
        Assert.Equal(legacy.PlannedEndAt,current.PlannedEndAt);
        await new NpgsqlCommand("UPDATE accounts SET status='LOCKED' WHERE account_id="+driverAccountId,connection).ExecuteNonQueryAsync();
        await using(var unavailable=new LogisticsDbContext(options))
            await Assert.ThrowsAsync<BadRequestException>(()=>new DirectAssignmentService(unavailable,TimeProvider.System,new(unavailable,new Routes(),TimeProvider.System))
                .AssignAsync(tripId,driver,adminId,current.RowVersion,current.PlanningBasis!,default));
        await new NpgsqlCommand("UPDATE accounts SET status='ACTIVE' WHERE account_id="+driverAccountId,connection).ExecuteNonQueryAsync();
        // Two independent connections compete for the exact same Trip.
        async Task<Exception?> Assign()
        {
            await using var other=new LogisticsDbContext(options);
            var service=new DirectAssignmentService(other,TimeProvider.System,new(other,new Routes(),TimeProvider.System));
            return await Record.ExceptionAsync(()=>service.AssignAsync(tripId,driver,adminId,current.RowVersion,current.PlanningBasis!,default));
        }
        var results=await Task.WhenAll(Assign(),Assign());
        Assert.Single(results,e=>e is null);
        Assert.Single(results,e=>e is not null);
        Assert.Single(await db.TripAssignments.AsNoTracking().ToListAsync());
        Assert.Single(await planning.HistoryAsync(tripId,default));
        Assert.Equal(1,await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM public.direct_assignment_outbox").SingleAsync());
        Assert.Equal(1,await db.AuditLogs.CountAsync(a=>a.Action=="TRIP_ASSIGNED"));
        // Shift ends at 14:00, explicit execution ends 13:50; reserve ends 14:50.
        await using(var tx=await connection.BeginTransactionAsync())
        {
            await new NpgsqlCommand("SELECT public.assert_driver_schedule_coverage("+driver+")",connection,tx).ExecuteNonQueryAsync();
            await tx.RollbackAsync();
        }
        await Assert.ThrowsAsync<PostgresException>(async()=>
            await new NpgsqlCommand("UPDATE trips SET execution_completion_at=execution_completion_at+INTERVAL '1 minute',occupied_until=occupied_until+INTERVAL '1 minute' WHERE trip_id="+tripId,connection).ExecuteNonQueryAsync());
        await VerifyAdditionalCases(options,connection,driver,adminId,tripId,legacyStart,SeedRequest);
        Assert.Equal(Logistics.Domain.Enums.TripStatus.Assigned,(await db.Trips.AsNoTracking().SingleAsync(t=>t.Id==tripId)).Status);
    }

    private static async Task VerifyAdditionalCases(DbContextOptions<LogisticsDbContext> options,NpgsqlConnection connection,
        long driver,long adminId,long originalTripId,DateTimeOffset originalStart,
        Func<Task<(string Code,long Admin,long DriverAccount,long Request)>> seed)
    {
        async Task<Logistics.Domain.Entities.Trip> Plan(DateTimeOffset at)
        {
            var data=await seed();
            await using var context=new LogisticsDbContext(options);
            var management=new TripManagementService(context,TimeProvider.System);
            var created=await management.CreateAsync(new(data.Request,at,at.AddHours(1),true,"Synthetic customer contact"),adminId,default);
            var planning=new TripPlanningService(context,new Routes(),TimeProvider.System);
            var preview=await planning.PreviewTripAsync(created.Trip.Id,default);
            await planning.ApplyAsync(created.Trip.Id,new(created.Trip.RowVersion,preview.Basis,at),adminId,default);
            return await context.Trips.AsNoTracking().SingleAsync(t=>t.Id==created.Trip.Id);
        }
        // Buffer overlap is reported even when execution intervals are adjacent.
        var bufferTrip=await Plan(originalStart.AddMinutes(50));
        await using(var check=new LogisticsDbContext(options))
        {
            var result=(await new TripPlanningService(check,new Routes(),TimeProvider.System).CandidatesAsync(bufferTrip.Id,default)).Single();
            Assert.Contains(result.Issues,i=>i.Code=="Overlap");
        }
        // Candidate cannot fit a shift when the execution itself crosses 14:00.
        var late=await Plan(originalStart.AddMinutes(30));
        await using(var check=new LogisticsDbContext(options))
            Assert.Contains((await new TripPlanningService(check,new Routes(),TimeProvider.System).CandidatesAsync(late.Id,default)).Single().Issues,i=>i.Code=="Shift");
        // Separate trips compete for one Driver; serialization on Driver forces a fresh check.
        var a=await Plan(originalStart.AddHours(-6));
        var b=await Plan(originalStart.AddHours(-6));
        async Task<Exception?> Assign(Logistics.Domain.Entities.Trip trip)
        {
            await using var context=new LogisticsDbContext(options);
            var service=new DirectAssignmentService(context,TimeProvider.System,new(context,new Routes(),TimeProvider.System));
            return await Record.ExceptionAsync(()=>service.AssignAsync(trip.Id,driver,adminId,trip.RowVersion,trip.PlanningBasis!,default));
        }
        var race=await Task.WhenAll(Assign(a),Assign(b));
        Assert.Single(race,e=>e is null); Assert.Single(race,e=>e is not null);
        var rollbackTrip=await Plan(originalStart.AddHours(-3));
        await new NpgsqlCommand("CREATE FUNCTION public.log30_fail_outbox() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'synthetic outbox failure'; END $$; CREATE TRIGGER log30_fail_outbox BEFORE INSERT ON public.direct_assignment_outbox FOR EACH ROW EXECUTE FUNCTION public.log30_fail_outbox()",connection).ExecuteNonQueryAsync();
        Assert.NotNull(await Assign(rollbackTrip));
        await new NpgsqlCommand("DROP TRIGGER log30_fail_outbox ON public.direct_assignment_outbox; DROP FUNCTION public.log30_fail_outbox()",connection).ExecuteNonQueryAsync();
        await using(var check=new LogisticsDbContext(options))
        {
            Assert.False(await check.TripAssignments.AnyAsync(x=>x.TripId==rollbackTrip.Id));
            Assert.False(await check.AuditLogs.AnyAsync(x=>x.EntityId==rollbackTrip.Id && x.Action=="TRIP_ASSIGNED"));
            Assert.Equal(Logistics.Domain.Enums.TripStatus.WaitingAssignment,(await check.Trips.AsNoTracking().SingleAsync(t=>t.Id==rollbackTrip.Id)).Status);
        }
        // Sufficient transfer gap from the 07:00 trip to 10:00; no duplicate buffer.
        await using(var check=new LogisticsDbContext(options))
        {
            var evaluation=(await new TripPlanningService(check,new Routes(),TimeProvider.System).CandidatesAsync(rollbackTrip.Id,default)).Single();
            Assert.Equal("Eligible",evaluation.Outcome); Assert.Equal(2,evaluation.Connections.Count);
            Assert.All(evaluation.Connections,c=>Assert.Equal(600,c.TravelSeconds));
        }
        var insufficientPrevious=await Plan(originalStart.AddHours(-4).AddMinutes(-1)); // 08:59, previous occupied until 08:50.
        var insufficientNext=await Plan(originalStart.AddHours(-2).AddMinutes(10)); // 11:10, occupied until 13:00.
        foreach(var candidate in new[]{insufficientPrevious,insufficientNext})
        {
            await using var check=new LogisticsDbContext(options);
            var evaluation=(await new TripPlanningService(check,new Routes(),TimeProvider.System).CandidatesAsync(candidate.Id,default)).Single();
            Assert.Contains(evaluation.Issues,i=>i.Code=="ConnectionTime");
        }
        async Task<Exception?> DeleteShift()
        {
            await using var other=new NpgsqlConnection("Host=127.0.0.1;Port=55430;Database=test_log30_planning;Username=log30_test;Password=log30-test-only");
            await other.OpenAsync();
            return await Record.ExceptionAsync(async()=>await new NpgsqlCommand("DELETE FROM work_schedule_entries WHERE driver_id="+driver,other).ExecuteNonQueryAsync());
        }
        var scheduleRace=await Task.WhenAll(Assign(rollbackTrip),DeleteShift());
        Assert.Null(scheduleRace[0]); Assert.IsType<PostgresException>(scheduleRace[1]);
        await VerifyCompletedConnections(options,connection,driver,adminId,seed);
        await VerifyTripCodeSequence(options,connection,adminId,seed);
    }
    private sealed class Routes : IRoutingService
    {
        public Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> coordinates,CancellationToken token)
            => Task.FromResult(new RouteCalculationResult(1000*(coordinates.Count-1),600*(coordinates.Count-1),coordinates)
            { Legs=Enumerable.Range(1,coordinates.Count-1).Select(_=>new RouteLegResult(1000,600)).ToArray() });
    }
}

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

public sealed partial class SharedPlanningPostgreSqlTests
{
    private static async Task VerifyTripCodeSequence(DbContextOptions<LogisticsDbContext> options,NpgsqlConnection connection,long admin,
        Func<Task<(string Code,long Admin,long DriverAccount,long Request)>> seed)
    {
        await using var before=new LogisticsDbContext(options);
        var existing=await before.Trips.AsNoTracking().ToDictionaryAsync(t=>t.Id,t=>t.TripCode);
        // No production data or sequence is touched; this fixture owns its disposable database.
        await new NpgsqlCommand("SELECT setval('public.trip_code_seq',999998,true)",connection).ExecuteNonQueryAsync();
        var requests=new List<long>();
        for(int i=0;i<3;i++)requests.Add((await seed()).Request);
        var start=DateTimeOffset.Parse("2030-01-08T07:00:00+07:00");
        var created=await Task.WhenAll(requests.Select(async id=>
        {
            await using var context=new LogisticsDbContext(options);
            return await new TripManagementService(context,TimeProvider.System).CreateAsync(
                new CreateTripRequest(id,start,start.AddHours(2),true,"Synthetic test contact"),admin,default);
        }));
        Assert.Equal(new[]{"TRIP-1000000","TRIP-1000001","TRIP-999999"},created.Select(t=>t.Trip.TripCode).Order().ToArray());
        Assert.Equal(3,created.Select(t=>t.Trip.TripCode).Distinct().Count());
        foreach(var pair in existing)
            Assert.Equal(pair.Value,await before.Trips.AsNoTracking().Where(t=>t.Id==pair.Key).Select(t=>t.TripCode).SingleAsync());
        string skipped;
        await using(var tx=await connection.BeginTransactionAsync())
        {
            skipped=(string)(await new NpgsqlCommand("SELECT next_trip_code()",connection,tx).ExecuteScalarAsync())!;
            await tx.RollbackAsync();
        }
        var next=(string)(await new NpgsqlCommand("SELECT next_trip_code()",connection).ExecuteScalarAsync())!;
        Assert.Equal("TRIP-1000002",skipped);Assert.Equal("TRIP-1000003",next);
        var summary=await new TripManagementService(before,TimeProvider.System).ListAsync(default);
        Assert.Contains(summary,t=>t.CurrentDriverName is not null && t.ExecutionStartAt is not null && t.OccupiedUntil is not null);
    }
}
