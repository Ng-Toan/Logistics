using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Trips;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Trips;
using Microsoft.EntityFrameworkCore;
using Npgsql;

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
