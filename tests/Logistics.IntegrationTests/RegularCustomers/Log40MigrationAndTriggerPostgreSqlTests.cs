using System.Text.RegularExpressions;
using Logistics.Application.Common.Exceptions;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Trips;
using Microsoft.EntityFrameworkCore;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.IntegrationTests.Persistence;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Logistics.IntegrationTests.RegularCustomers;

public sealed class Log40MigrationAndTriggerPostgreSqlTests
{
    private const string Log40MigrationName = "20261219_150000_LOG_40_regular_customer_workflow.sql";
    private static int s_phoneSeq = 1000000;

    private sealed class DisposableDb : IDisposable
    {
        private readonly string _adminConnectionString;
        private readonly string _databaseName;

        public string ConnectionString { get; }

        public DisposableDb(MigrationCatalog? initialCatalog = null)
        {
            _databaseName = "test_dbup_log40_" + Guid.NewGuid().ToString("N")[..16];
            var source = new NpgsqlConnectionStringBuilder(
                Environment.GetEnvironmentVariable("LOGISTICS_DBUP_TEST_DATABASE"))
            {
                Pooling = false
            };

            if (source.Database?.StartsWith("test_dbup_", StringComparison.Ordinal) != true)
            {
                throw new InvalidOperationException("LOG-40 tests require a disposable test_dbup_* PostgreSQL server.");
            }

            source.Database = "postgres";
            _adminConnectionString = source.ConnectionString;

            using (var admin = new NpgsqlConnection(_adminConnectionString))
            {
                admin.Open();
                using var create = new NpgsqlCommand($"CREATE DATABASE \"{_databaseName}\" TEMPLATE template0", admin);
                create.ExecuteNonQuery();
            }

            source.Database = _databaseName;
            ConnectionString = source.ConnectionString;

            Migrate(initialCatalog ?? new MigrationCatalog(), MigrationOperation.Bootstrap);
        }

        public void Migrate(MigrationCatalog catalog, MigrationOperation operation = MigrationOperation.Migrate)
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = ConnectionString,
                    ["Migrations:ExpectedDatabase"] = _databaseName
                })
                .Build();

            new DatabaseMigrationRunner(catalog).Run(config, operation);
        }

        public async Task<NpgsqlConnection> OpenAsync()
        {
            var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            return connection;
        }

        public async Task<long> ScalarLongAsync(string sql, params (string Name, object Value)[] parameters)
        {
            await using var conn = await OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, conn);
            foreach (var (name, value) in parameters)
            {
                cmd.Parameters.AddWithValue(name, value);
            }

            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }

        public async Task<string?> ScalarStringAsync(string sql, params (string Name, object Value)[] parameters)
        {
            await using var conn = await OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, conn);
            foreach (var (name, value) in parameters)
            {
                cmd.Parameters.AddWithValue(name, value);
            }

            var valueObj = await cmd.ExecuteScalarAsync();
            return valueObj is DBNull or null ? null : Convert.ToString(valueObj);
        }

        public async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
        {
            await using var conn = await OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, conn);
            foreach (var (name, value) in parameters)
            {
                cmd.Parameters.AddWithValue(name, value);
            }

            await cmd.ExecuteNonQueryAsync();
        }

        public void Dispose()
        {
            NpgsqlConnection.ClearAllPools();
            using var admin = new NpgsqlConnection(_adminConnectionString);
            admin.Open();
            using var terminate = new NpgsqlCommand($"""
                SELECT pg_terminate_backend(pid)
                FROM pg_stat_activity
                WHERE datname = '{_databaseName}' AND pid <> pg_backend_pid();
                """, admin);
            terminate.ExecuteNonQuery();
            using var drop = new NpgsqlCommand($"DROP DATABASE \"{_databaseName}\"", admin);
            drop.ExecuteNonQuery();
        }
    }

    private sealed record SeedData(
        long AdminId,
        long VehicleTypeId,
        long DriverId,
        long CustomerId,
        long AgreementId);

    private sealed record RequestData(
        long RequestId,
        long PickupStopId,
        long DeliveryStopId,
        long LotId);

    private static MigrationCatalog PreLog40Catalog()
    {
        var full = new MigrationCatalog();
        var withoutLog40 = full.Scripts.TakeWhile(s => s.Name != Log40MigrationName).ToArray();
        Assert.True(withoutLog40.Length < full.Scripts.Count);
        return new MigrationCatalog(withoutLog40, full.ExpectedLegacySchemaHash);
    }

    private static async Task<SeedData> SeedBaseAsync(DisposableDb db, bool isRegular = true, string agreementStatus = "ACTIVE", int effectiveToHours = 48)
    {
        var tag = Guid.NewGuid().ToString("N")[..10];
        var existingAdmin = await db.ScalarStringAsync("SELECT account_id::text FROM public.accounts WHERE role = 'ADMIN' LIMIT 1;");
        var adminId = existingAdmin is not null
            ? long.Parse(existingAdmin)
            : await db.ScalarLongAsync("""
                INSERT INTO public.accounts(username, password_hash, role, status, must_change_password)
                VALUES (@u, repeat('x', 60), 'ADMIN', 'ACTIVE', false)
                RETURNING account_id;
                """, ("u", "adm_" + tag));

        var driverAccountId = await db.ScalarLongAsync("""
            INSERT INTO public.accounts(username, password_hash, role, status, must_change_password)
            VALUES (@u, repeat('x', 60), 'DRIVER', 'ACTIVE', false)
            RETURNING account_id;
            """, ("u", "drv_" + tag));

        var vehicleTypeId = await db.ScalarLongAsync("""
            INSERT INTO public.vehicle_types(vehicle_type_code, vehicle_type_name, maximum_weight_kg, maximum_volume_m3, is_active)
            VALUES (@c, @name, 1500, 10, true)
            RETURNING vehicle_type_id;
            """, ("c", "VT_" + tag), ("name", "Truck 1.5T " + tag));

        var phoneNum = Interlocked.Increment(ref s_phoneSeq);
        var driverPhone = $"091{phoneNum:D7}";
        var customerPhone = $"092{phoneNum:D7}";
        var driverId = await db.ScalarLongAsync("""
            INSERT INTO public.drivers(account_id, driver_code, full_name, phone, license_number, license_expires_at, employment_status, vehicle_type_id)
            VALUES (@acc, @c, 'Test Driver', @phone, @lic, CURRENT_DATE + 365, 'ACTIVE', @vt)
            RETURNING driver_id;
            """, ("acc", driverAccountId), ("c", "D_" + tag), ("phone", driverPhone), ("lic", "LIC_" + tag), ("vt", vehicleTypeId));

        var existingSchedule = await db.ScalarStringAsync("""
            SELECT work_schedule_id::text
            FROM public.work_schedules
            WHERE period_start = date_trunc('week', CURRENT_DATE)::date + 7
            LIMIT 1;
            """);
        var scheduleId = existingSchedule is not null
            ? long.Parse(existingSchedule)
            : await db.ScalarLongAsync("""
                INSERT INTO public.work_schedules(schedule_code, period_start, period_end, status, published_at)
                VALUES (@code, date_trunc('week', CURRENT_DATE)::date + 7, date_trunc('week', CURRENT_DATE)::date + 13, 'PUBLISHED', CURRENT_TIMESTAMP)
                RETURNING work_schedule_id;
                """, ("code", "WS_" + tag));

        await db.ExecuteAsync("""
            INSERT INTO public.work_schedule_entries(work_schedule_id, driver_id, entry_type, shift_type, start_at, end_at)
            VALUES (
                @ws, @drv, 'SHIFT', 'MORNING',
                ((date_trunc('week', CURRENT_DATE)::date + 7) + time '06:00') AT TIME ZONE 'Asia/Ho_Chi_Minh',
                ((date_trunc('week', CURRENT_DATE)::date + 7) + time '14:00') AT TIME ZONE 'Asia/Ho_Chi_Minh');
            """, ("ws", scheduleId), ("drv", driverId));

        var customerId = await db.ScalarLongAsync("""
            INSERT INTO public.customers(customer_code, customer_name, customer_type, phone, email, email_verified_at, is_active, is_regular)
            VALUES (@c, 'Regular Customer', 'BUSINESS', @phone, @email, CURRENT_TIMESTAMP, true, @reg)
            RETURNING customer_id;
            """, ("c", "CUS_" + tag), ("phone", customerPhone), ("email", tag + "@example.invalid"), ("reg", isRegular));

        long agreementId = 0;
        if (isRegular)
        {
            var number = "FWA_" + tag;
            agreementId = await db.ScalarLongAsync("""
                INSERT INTO public.customer_framework_agreements(
                    agreement_number, customer_id, status, effective_from, effective_to,
                    default_vehicle_type_id, activated_at, activated_by_account_id, created_by_account_id)
                VALUES (
                    @num, @cust, 'DRAFT', CURRENT_TIMESTAMP - interval '1 hour',
                    CURRENT_TIMESTAMP + make_interval(hours => @hrs),
                    @vt, NULL, NULL, @adm)
                RETURNING agreement_id;
                """, ("num", number), ("cust", customerId), ("hrs", effectiveToHours), ("vt", vehicleTypeId), ("adm", adminId));

            if (agreementStatus == "ACTIVE")
            {
                await db.ExecuteAsync("""
                    UPDATE public.customer_framework_agreements
                    SET status = 'ACTIVE', activated_at = clock_timestamp(), activated_by_account_id = @adm
                    WHERE agreement_id = @id;
                    """, ("adm", adminId), ("id", agreementId));
            }
        }

        return new SeedData(adminId, vehicleTypeId, driverId, customerId, agreementId);
    }

    private static async Task<RequestData> CreateFrameworkRequestAsync(DisposableDb db, SeedData seed, string targetStatus = "DRAFT", decimal totalAmount = 500000m)
    {
        var tag = Guid.NewGuid().ToString("N")[..10];
        var requestId = await db.ScalarLongAsync("""
            INSERT INTO public.transport_requests(
                request_code, customer_id, source_type, status, total_weight_kg, total_volume_m3,
                framework_agreement_id, created_by_account_id)
            VALUES (@code, @cust, 'FIXED_FORM', 'DRAFT', 100, 0, @fa, @adm)
            RETURNING request_id;
            """, ("code", "REQ_" + tag), ("cust", seed.CustomerId), ("fa", seed.AgreementId), ("adm", seed.AdminId));

        var pickupId = await db.ScalarLongAsync("""
            INSERT INTO public.request_stops(
                request_id, stop_type, sequence_number, contact_name, contact_phone,
                address, latitude, longitude, location_confirmed_at, handling_provider)
            VALUES (@req, 'PICKUP', 1, 'Sender', '0901112222', '123 Pickup St', 10.77, 106.70, CURRENT_TIMESTAMP, 'COMPANY')
            RETURNING request_stop_id;
            """, ("req", requestId));

        var deliveryId = await db.ScalarLongAsync("""
            INSERT INTO public.request_stops(
                request_id, stop_type, sequence_number, contact_name, contact_phone,
                address, latitude, longitude, location_confirmed_at, handling_provider)
            VALUES (@req, 'DELIVERY', 2, 'Receiver', '0903334444', '456 Delivery St', 10.78, 106.71, CURRENT_TIMESTAMP, 'CUSTOMER')
            RETURNING request_stop_id;
            """, ("req", requestId));

        var lotId = await db.ScalarLongAsync("""
            INSERT INTO public.cargo_lots(
                request_id, pickup_stop_id, delivery_stop_id, cargo_code, cargo_name,
                quantity, unit, weight_kg, volume_m3)
            VALUES (@req, @p, @d, @code, 'Pallet Goods', 10, 'BOX', 100, NULL)
            RETURNING cargo_lot_id;
            """, ("req", requestId), ("p", pickupId), ("d", deliveryId), ("code", "LOT_" + tag));

        if (targetStatus is "PENDING_REVIEW" or "READY_FOR_DISPATCH")
        {
            await db.ExecuteAsync(
                "UPDATE public.transport_requests SET status = 'PENDING_REVIEW' WHERE request_id = @req;",
                ("req", requestId));
        }

        if (targetStatus == "READY_FOR_DISPATCH")
        {
            await db.ExecuteAsync("""
                UPDATE public.transport_requests
                SET status = 'READY_FOR_DISPATCH',
                    approved_at = clock_timestamp(),
                    approved_by_account_id = @adm,
                    agreed_total_amount = @amt,
                    pricing_vehicle_type_id = @vt,
                    framework_price_basis = '{"version":2,"totalVnd":500000}'::jsonb,
                    framework_priced_at = clock_timestamp()
                WHERE request_id = @req;
                """, ("adm", seed.AdminId), ("amt", totalAmount), ("vt", seed.VehicleTypeId), ("req", requestId));
        }

        return new RequestData(requestId, pickupId, deliveryId, lotId);
    }

    private static async Task<long> CreateAndCompleteTripAsync(DisposableDb db, SeedData seed, RequestData req, bool assignOnly = false)
    {
        var tag = Guid.NewGuid().ToString("N")[..10];
        var tripId = await db.ScalarLongAsync("""
            INSERT INTO public.trips(
                trip_code, request_id, status, planned_start_at, planned_end_at,
                execution_start_at, execution_completion_at, occupied_until,
                planning_basis, planning_snapshot, planning_policy_version)
            VALUES (
                @code, @req, 'WAITING_ASSIGNMENT',
                ((date_trunc('week', CURRENT_DATE)::date + 7) + time '07:00') AT TIME ZONE 'Asia/Ho_Chi_Minh',
                ((date_trunc('week', CURRENT_DATE)::date + 7) + time '09:00') AT TIME ZONE 'Asia/Ho_Chi_Minh',
                ((date_trunc('week', CURRENT_DATE)::date + 7) + time '07:00') AT TIME ZONE 'Asia/Ho_Chi_Minh',
                ((date_trunc('week', CURRENT_DATE)::date + 7) + time '09:00') AT TIME ZONE 'Asia/Ho_Chi_Minh',
                ((date_trunc('week', CURRENT_DATE)::date + 7) + time '09:30') AT TIME ZONE 'Asia/Ho_Chi_Minh',
                'log40-test-basis', '{"PolicyVersion":2,"BufferSeconds":1800}'::jsonb, 2)
            RETURNING trip_id;
            """, ("code", "TRP_" + tag), ("req", req.RequestId));

        var workEnd = DateTimeOffset.UtcNow.AddMinutes(-5);
        var actualStart = workEnd.AddMinutes(-25);
        var assignedAt = workEnd.AddMinutes(-35);
        var assignmentId = await db.ScalarLongAsync("""
            INSERT INTO public.trip_assignments(trip_id, driver_id, assigned_at, is_current)
            VALUES (@trip, @drv, @assigned, true)
            RETURNING trip_assignment_id;
            """, ("trip", tripId), ("drv", seed.DriverId), ("assigned", assignedAt));

        await db.ExecuteAsync("""
            UPDATE public.trips
            SET status = 'ASSIGNED'
            WHERE trip_id = @trip;
            """, ("trip", tripId));

        await db.ExecuteAsync(
            "SELECT public.log33_sync_fulfillment(@req, @adm, 'assign');",
            ("req", req.RequestId), ("adm", seed.AdminId));

        if (assignOnly)
        {
            return tripId;
        }

        var pickupTripStopId = await db.ScalarLongAsync("""
            INSERT INTO public.trip_stops(trip_id, request_stop_id, planned_sequence, stop_type, address, latitude, longitude, status)
            VALUES (@trip, @rs, 1, 'PICKUP', '123 Pickup St', 10.77, 106.70, 'PENDING')
            RETURNING trip_stop_id;
            """, ("trip", tripId), ("rs", req.PickupStopId));

        await db.ExecuteAsync("""
            INSERT INTO public.stop_cargo_results(
                trip_stop_id, cargo_lot_id, result_status, expected_quantity, actual_quantity,
                expected_weight_kg, actual_weight_kg)
            VALUES (@ps, @lot, 'FULL', 10, 10, 100, 100);
            """, ("ps", pickupTripStopId), ("lot", req.LotId));

        await db.ExecuteAsync("""
            INSERT INTO public.attachments(
                uploaded_by_account_id, entity_type, entity_id, file_name, storage_path,
                content_type, file_size_bytes, file_hash)
            VALUES (@adm, 'TRIP_STOP', @ps, 'pickup.jpg', @path, 'image/jpeg', 1024, @hash);
            """, ("adm", seed.AdminId), ("ps", pickupTripStopId), ("path", $"/evidence/{tag}/pickup.jpg"), ("hash", "hash_p_" + tag));

        await db.ExecuteAsync("""
            UPDATE public.trip_stops
            SET status = 'COMPLETED', actual_sequence = 1, arrived_at = @arr, completed_at = @done
            WHERE trip_stop_id = @ps;
            """, ("ps", pickupTripStopId), ("arr", actualStart.AddMinutes(5)), ("done", actualStart.AddMinutes(10)));

        var deliveryTripStopId = await db.ScalarLongAsync("""
            INSERT INTO public.trip_stops(trip_id, request_stop_id, planned_sequence, stop_type, address, latitude, longitude, status)
            VALUES (@trip, @rs, 2, 'DELIVERY', '456 Delivery St', 10.78, 106.71, 'PENDING')
            RETURNING trip_stop_id;
            """, ("trip", tripId), ("rs", req.DeliveryStopId));

        await db.ExecuteAsync("""
            INSERT INTO public.stop_cargo_results(
                trip_stop_id, cargo_lot_id, result_status, expected_quantity, actual_quantity,
                expected_weight_kg, actual_weight_kg)
            VALUES (@ds, @lot, 'FULL', 10, 10, 100, 100);
            """, ("ds", deliveryTripStopId), ("lot", req.LotId));

        await db.ExecuteAsync("""
            INSERT INTO public.attachments(
                uploaded_by_account_id, entity_type, entity_id, file_name, storage_path,
                content_type, file_size_bytes, file_hash)
            VALUES (@adm, 'TRIP_STOP', @ds, 'delivery.jpg', @path, 'image/jpeg', 1024, @hash);
            """, ("adm", seed.AdminId), ("ds", deliveryTripStopId), ("path", $"/evidence/{tag}/delivery.jpg"), ("hash", "hash_d_" + tag));

        await db.ExecuteAsync("""
            UPDATE public.trip_stops
            SET status = 'COMPLETED', actual_sequence = 2, arrived_at = @arr, completed_at = @done
            WHERE trip_stop_id = @ds;
            """, ("ds", deliveryTripStopId), ("arr", workEnd.AddMinutes(-5)), ("done", workEnd));

        await db.ExecuteAsync("""
            UPDATE public.trips
            SET status = 'AWAITING_RECONCILIATION',
                actual_start_at = @start,
                customer_completed_at = @end,
                work_completed_at = @end,
                work_end_latitude = 10.78,
                work_end_longitude = 106.71,
                work_end_address = '456 Delivery St',
                work_end_source = @src
            WHERE trip_id = @trip;
            """, ("start", actualStart), ("end", workEnd), ("src", $"TripStop:{deliveryTripStopId}"), ("trip", tripId));

        await db.ExecuteAsync("""
            UPDATE public.trip_assignments
            SET started_at = @start,
                ended_at = @end,
                is_current = false
            WHERE trip_assignment_id = @aid;
            """, ("start", actualStart), ("end", workEnd), ("aid", assignmentId));

        await db.ExecuteAsync("""
            UPDATE public.trips
            SET status = 'COMPLETED',
                completed_at = CURRENT_TIMESTAMP,
                completed_by_account_id = @adm
            WHERE trip_id = @trip;
            """, ("adm", seed.AdminId), ("trip", tripId));

        await db.ExecuteAsync(
            "SELECT public.log33_sync_fulfillment(@req, @adm, 'complete');",
            ("req", req.RequestId), ("adm", seed.AdminId));

        return tripId;
    }

    [DbUpFact]
    public async Task Cancel_waiting_framework_trip_requires_inactive_agreement_and_cancels_both()
    {
        using var db = new DisposableDb();
        var seed = await SeedBaseAsync(db);
        var request = await CreateFrameworkRequestAsync(db, seed, "READY_FOR_DISPATCH");
        var id = await db.ScalarLongAsync("""
            INSERT INTO public.trips(trip_code, request_id, status, planned_start_at, planned_end_at)
            VALUES ('TRIP-990040', @r, 'WAITING_ASSIGNMENT', now()+interval '1 hour', now()+interval '2 hours')
            RETURNING trip_id;
            """, ("r", request.RequestId));
        await using var ctx = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>()
            .UseNpgsql(db.ConnectionString).Options);
        var service = new TripManagementService(ctx, TimeProvider.System);
        var before = await service.GetAsync(id, default);
        Assert.Null(before.CancellationOption);
        await db.ExecuteAsync("UPDATE public.customer_framework_agreements SET status='SUSPENDED', status_reason='pause' WHERE agreement_id=@a;", ("a", seed.AgreementId));
        var current = await service.GetAsync(id, default);
        var input = new Logistics.Contracts.Trips.CancelFrameworkTripRequest(current.Trip.RowVersion,
            current.CancellationOption!.RequestVersion, "Hợp đồng tạm ngưng");
        await Assert.ThrowsAsync<BadRequestException>(() => service.CancelFrameworkAsync(id, input with { Reason = " " }, seed.AdminId, default));
        await Assert.ThrowsAsync<ForbiddenException>(() => service.CancelFrameworkAsync(id, input, -1, default));
        await Assert.ThrowsAsync<ConflictException>(() => service.CancelFrameworkAsync(id, input with { RowVersion = -1 }, seed.AdminId, default));
        var result = await service.CancelFrameworkAsync(id, input, seed.AdminId, default);
        Assert.Equal("Cancelled", result.Trip.Status);
        Assert.Equal("CANCELLED", await db.ScalarStringAsync("SELECT status FROM public.transport_requests WHERE request_id=@r AND agreed_total_amount>0 AND cancellation_reason=@reason;", ("r", request.RequestId), ("reason", input.Reason)));
        Assert.Null(result.CancellationOption);
    }

    [DbUpFact]
    public async Task Fresh_and_upgrade_migrations_preserve_legacy_basis_and_support_log40_schema()
    {
        using (var fresh = new DisposableDb())
        {
            var tableCount = await fresh.ScalarLongAsync("""
                SELECT count(*) FROM information_schema.tables
                WHERE table_schema = 'public'
                  AND table_name IN (
                      'customer_framework_agreements',
                      'customer_saved_addresses',
                      'customer_order_templates',
                      'customer_order_template_stops',
                      'customer_order_template_lots');
                """);
            Assert.Equal(5, tableCount);
            var guard = await fresh.ScalarStringAsync(
                "SELECT pg_get_functiondef('public.log33_assignment_guard()'::regprocedure);");
            Assert.Matches(@"(?is)origin_cargo_lot_id.*ORDER BY cargo_lot_id FOR UPDATE;\s*IF NOT public\.log33_warehouse_manifest_ready", guard!);
        }

        using var upgrade = new DisposableDb(PreLog40Catalog());
        var tag = Guid.NewGuid().ToString("N")[..8];
        var custId = await upgrade.ScalarLongAsync("""
            INSERT INTO public.customers(customer_code, customer_name, customer_type, phone, email, email_verified_at)
            VALUES (@c, 'Legacy Customer', 'INDIVIDUAL', '0901234567', @email, CURRENT_TIMESTAMP)
            RETURNING customer_id;
            """, ("c", "LEG_" + tag), ("email", tag + "@example.invalid"));
        var reqId = await upgrade.ScalarLongAsync("""
            INSERT INTO public.transport_requests(request_code, customer_id, source_type, status, approved_at)
            VALUES (@c, @cust, 'MANUAL', 'APPROVED', CURRENT_TIMESTAMP)
            RETURNING request_id;
            """, ("c", "LREQ_" + tag), ("cust", custId));

        var beforeBasis = await upgrade.ScalarStringAsync(
            "SELECT payload->>'basis' FROM public.log33_fulfillment(ARRAY[@id]::bigint[]);",
            ("id", reqId));

        upgrade.Migrate(new MigrationCatalog());

        var afterBasis = await upgrade.ScalarStringAsync(
            "SELECT payload->>'basis' FROM public.log33_fulfillment(ARRAY[@id]::bigint[]);",
            ("id", reqId));
        var isRegular = await upgrade.ScalarStringAsync(
            "SELECT is_regular::text FROM public.customers WHERE customer_id = @id;",
            ("id", custId));

        Assert.Equal(beforeBasis, afterBasis);
        Assert.Equal("false", isRegular);
    }

    [DbUpFact]
    public async Task Template_composite_foreign_keys_block_cross_template_and_stop_type_corruption()
    {
        using var db = new DisposableDb();
        var seed = await SeedBaseAsync(db);

        var t1 = await db.ScalarLongAsync("""
            INSERT INTO public.customer_order_templates(customer_id, template_code, template_name, created_by_account_id)
            VALUES (@c, 'TPL000001', 'Template One', @adm) RETURNING template_id;
            """, ("c", seed.CustomerId), ("adm", seed.AdminId));
        var t2 = await db.ScalarLongAsync("""
            INSERT INTO public.customer_order_templates(customer_id, template_code, template_name, created_by_account_id)
            VALUES (@c, 'TPL000002', 'Template Two', @adm) RETURNING template_id;
            """, ("c", seed.CustomerId), ("adm", seed.AdminId));

        var p1 = await db.ScalarLongAsync("""
            INSERT INTO public.customer_order_template_stops(
                template_id, sequence_number, stop_type, address, latitude, longitude,
                location_confirmed_at, contact_name, contact_phone, handling_provider)
            VALUES (@t, 1, 'PICKUP', '123 Pickup St', 10.7, 106.7, CURRENT_TIMESTAMP, 'A Name', '0901234567', 'COMPANY')
            RETURNING template_stop_id;
            """, ("t", t1));
        var d1 = await db.ScalarLongAsync("""
            INSERT INTO public.customer_order_template_stops(
                template_id, sequence_number, stop_type, address, latitude, longitude,
                location_confirmed_at, contact_name, contact_phone, handling_provider)
            VALUES (@t, 2, 'DELIVERY', '456 Delivery St', 10.8, 106.8, CURRENT_TIMESTAMP, 'B Name', '0902345678', 'CUSTOMER')
            RETURNING template_stop_id;
            """, ("t", t1));
        var d2 = await db.ScalarLongAsync("""
            INSERT INTO public.customer_order_template_stops(
                template_id, sequence_number, stop_type, address, latitude, longitude,
                location_confirmed_at, contact_name, contact_phone, handling_provider)
            VALUES (@t, 1, 'DELIVERY', '789 Other St', 10.9, 106.9, CURRENT_TIMESTAMP, 'C Name', '0903456789', 'CUSTOMER')
            RETURNING template_stop_id;
            """, ("t", t2));

        // Cross-template lot reference must fail with FK violation 23503.
        var crossEx = await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteAsync("""
            INSERT INTO public.customer_order_template_lots(
                template_id, pickup_template_stop_id, delivery_template_stop_id,
                cargo_name, unit, quantity, weight_kg)
            VALUES (@t, @p, @d, 'Goods', 'BOX', 1, 10);
            """, ("t", t1), ("p", p1), ("d", d2)));
        Assert.Equal("23503", crossEx.SqlState);

        // Wrong stop type (DELIVERY used as pickup) must fail with FK violation 23503.
        var wrongTypeEx = await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteAsync("""
            INSERT INTO public.customer_order_template_lots(
                template_id, pickup_template_stop_id, delivery_template_stop_id,
                cargo_name, unit, quantity, weight_kg)
            VALUES (@t, @d1, @p1, 'Goods', 'BOX', 1, 10);
            """, ("t", t1), ("d1", d1), ("p1", p1)));
        Assert.Equal("23503", wrongTypeEx.SqlState);

        // Valid lot succeeds.
        await db.ExecuteAsync("""
            INSERT INTO public.customer_order_template_lots(
                template_id, pickup_template_stop_id, delivery_template_stop_id,
                cargo_name, unit, quantity, weight_kg)
            VALUES (@t, @p, @d, 'Goods', 'BOX', 1, 10);
            """, ("t", t1), ("p", p1), ("d", d1));

        // Mutating referenced stop type must fail with FK restrict violation 23001 (ON UPDATE RESTRICT).
        var updateStopEx = await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteAsync(
            "UPDATE public.customer_order_template_stops SET stop_type = 'DELIVERY' WHERE template_stop_id = @p;",
            ("p", p1)));
        Assert.Equal("23001", updateStopEx.SqlState);
    }

    [DbUpFact]
    public async Task Framework_request_and_payment_triggers_enforce_all_invariants()
    {
        using var db = new DisposableDb();
        var seed = await SeedBaseAsync(db);

        // Disabling is_regular while agreement is ACTIVE fails with P1401.
        var regEx = await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteAsync(
            "UPDATE public.customers SET is_regular = false WHERE customer_id = @c;",
            ("c", seed.CustomerId)));
        Assert.Equal("P1401", regEx.SqlState);

        // Pre-approved INSERT even with full valid pricing bundle must fail with P1405.
        var preApprovedEx = await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteAsync("""
            INSERT INTO public.transport_requests(
                request_code, customer_id, source_type, status, approved_at, approved_by_account_id,
                framework_agreement_id, agreed_total_amount, pricing_vehicle_type_id,
                framework_price_basis, framework_priced_at)
            VALUES (
                'REQ_PREAPP', @cust, 'FIXED_FORM', 'READY_FOR_DISPATCH', clock_timestamp(), @adm,
                @fa, 500000, @vt, '{"version":2}'::jsonb, clock_timestamp());
            """, ("cust", seed.CustomerId), ("adm", seed.AdminId), ("fa", seed.AgreementId), ("vt", seed.VehicleTypeId)));
        Assert.Equal("P1405", preApprovedEx.SqlState);

        // Mutual exclusion: quotation on framework order fails with P1273.
        var draftReq = await CreateFrameworkRequestAsync(db, seed, "DRAFT");
        var quoteEx = await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteAsync("""
            INSERT INTO public.quotations(
                quotation_number, request_id, version_number, status, subtotal_amount, discount_amount, total_amount, valid_until)
            VALUES ('QUO_MUTEX', @req, 1, 'DRAFT', 100000, 0, 100000, CURRENT_TIMESTAMP + interval '7 days');
            """, ("req", draftReq.RequestId)));
        Assert.Equal("P1273", quoteEx.SqlState);

        // DRAFT -> READY_FOR_DISPATCH rejected (P1405).
        var skipReviewEx = await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteAsync("""
            UPDATE public.transport_requests
            SET status = 'READY_FOR_DISPATCH',
                approved_at = clock_timestamp(),
                approved_by_account_id = @adm,
                agreed_total_amount = 500000,
                pricing_vehicle_type_id = @vt,
                framework_price_basis = '{"version":2}'::jsonb,
                framework_priced_at = clock_timestamp()
            WHERE request_id = @req;
            """, ("adm", seed.AdminId), ("vt", seed.VehicleTypeId), ("req", draftReq.RequestId)));
        Assert.Equal("P1405", skipReviewEx.SqlState);

        // PENDING_REVIEW -> APPROVED rejected for framework order (P1405).
        await db.ExecuteAsync("UPDATE public.transport_requests SET status = 'PENDING_REVIEW' WHERE request_id = @req;", ("req", draftReq.RequestId));
        var wrongTargetEx = await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteAsync("""
            UPDATE public.transport_requests
            SET status = 'APPROVED',
                approved_at = clock_timestamp(),
                approved_by_account_id = @adm,
                agreed_total_amount = 500000,
                pricing_vehicle_type_id = @vt,
                framework_price_basis = '{"version":2}'::jsonb,
                framework_priced_at = clock_timestamp()
            WHERE request_id = @req;
            """, ("adm", seed.AdminId), ("vt", seed.VehicleTypeId), ("req", draftReq.RequestId)));
        Assert.Equal("P1405", wrongTargetEx.SqlState);

        // Approval without approved_by_account_id must fail with P1405.
        var noApproverEx = await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteAsync("""
            UPDATE public.transport_requests
            SET status = 'READY_FOR_DISPATCH',
                approved_at = clock_timestamp(),
                approved_by_account_id = NULL,
                agreed_total_amount = 500000,
                pricing_vehicle_type_id = @vt,
                framework_price_basis = '{"version":2}'::jsonb,
                framework_priced_at = clock_timestamp()
            WHERE request_id = @req;
            """, ("vt", seed.VehicleTypeId), ("req", draftReq.RequestId)));
        Assert.Equal("P1405", noApproverEx.SqlState);

        // Approval with NaN price must fail (P1405 or 23514).
        var nanEx = await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteAsync("""
            UPDATE public.transport_requests
            SET status = 'READY_FOR_DISPATCH',
                approved_at = clock_timestamp(),
                approved_by_account_id = @adm,
                agreed_total_amount = 'NaN'::numeric,
                pricing_vehicle_type_id = @vt,
                framework_price_basis = '{"version":2}'::jsonb,
                framework_priced_at = clock_timestamp()
            WHERE request_id = @req;
            """, ("adm", seed.AdminId), ("vt", seed.VehicleTypeId), ("req", draftReq.RequestId)));
        Assert.Contains(nanEx.SqlState, new[] { "P1405", "23514" });

        // Approve properly -> READY_FOR_DISPATCH.
        await db.ExecuteAsync("""
            UPDATE public.transport_requests
            SET status = 'READY_FOR_DISPATCH',
                approved_at = clock_timestamp(),
                approved_by_account_id = @adm,
                agreed_total_amount = 500000,
                pricing_vehicle_type_id = @vt,
                framework_price_basis = '{"version":2}'::jsonb,
                framework_priced_at = clock_timestamp()
            WHERE request_id = @req;
            """, ("adm", seed.AdminId), ("vt", seed.VehicleTypeId), ("req", draftReq.RequestId));

        // Clearing approved_at or mutating frozen price fails with P1406.
        var clearApprovedEx = await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteAsync(
            "UPDATE public.transport_requests SET approved_at = NULL WHERE request_id = @req;",
            ("req", draftReq.RequestId)));
        Assert.Equal("P1406", clearApprovedEx.SqlState);

        var mutatePriceEx = await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteAsync(
            "UPDATE public.transport_requests SET agreed_total_amount = 600000 WHERE request_id = @req;",
            ("req", draftReq.RequestId)));
        Assert.Equal("P1406", mutatePriceEx.SqlState);

        // Early request-targeted payment before COMPLETED fails with P1044.
        var earlyPayEx = await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteAsync("""
            INSERT INTO public.payment_transactions(
                request_id, purpose, provider, status, expected_amount, paid_amount, paid_at, confirmed_by_account_id, command_id)
            VALUES (@req, 'FINAL_PAYMENT', 'MANUAL', 'SUCCESS', 500000, 500000, clock_timestamp(), @adm, @cmd);
            """, ("req", draftReq.RequestId), ("adm", seed.AdminId), ("cmd", Guid.NewGuid())));
        Assert.Equal("P1044", earlyPayEx.SqlState);

        // Complete the trip while active, THEN terminate the agreement; progression and settlement must STILL succeed!
        await CreateAndCompleteTripAsync(db, seed, draftReq);
        await db.ExecuteAsync("""
            UPDATE public.customer_framework_agreements
            SET status = 'TERMINATED', status_reason = 'Ended after completion'
            WHERE agreement_id = @fa;
            """, ("fa", seed.AgreementId));

        // Underpayment and overpayment rejected with P1041.
        var underPayEx = await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteAsync("""
            INSERT INTO public.payment_transactions(
                request_id, purpose, provider, status, expected_amount, paid_amount, paid_at, confirmed_by_account_id, command_id)
            VALUES (@req, 'FINAL_PAYMENT', 'MANUAL', 'SUCCESS', 499999, 499999, clock_timestamp(), @adm, @cmd);
            """, ("req", draftReq.RequestId), ("adm", seed.AdminId), ("cmd", Guid.NewGuid())));
        Assert.Equal("P1041", underPayEx.SqlState);

        var overPayEx = await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteAsync("""
            INSERT INTO public.payment_transactions(
                request_id, purpose, provider, status, expected_amount, paid_amount, paid_at, confirmed_by_account_id, command_id)
            VALUES (@req, 'FINAL_PAYMENT', 'MANUAL', 'SUCCESS', 500001, 500001, clock_timestamp(), @adm, @cmd);
            """, ("req", draftReq.RequestId), ("adm", seed.AdminId), ("cmd", Guid.NewGuid())));
        Assert.Equal("P1041", overPayEx.SqlState);

        // Closing before payment fails with P1240.
        var unpaidCloseEx = await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteAsync(
            "UPDATE public.transport_requests SET status = 'CLOSED' WHERE request_id = @req;",
            ("req", draftReq.RequestId)));
        Assert.Equal("P1240", unpaidCloseEx.SqlState);

        // Pending VNPay attempt blocks manual settlement until reconciled/expired (P1044).
        var pendingPayId = await db.ScalarLongAsync("""
            INSERT INTO public.payment_transactions(
                request_id, purpose, provider, status, expected_amount, merchant_reference,
                gateway_created_at, gateway_expires_at, gateway_ip, payment_url, collection_requested_by)
            VALUES (
                @req, 'FINAL_PAYMENT', 'VNPAY_SANDBOX', 'PENDING', 500000, 'F34PENDINGBLOCK',
                CURRENT_TIMESTAMP, CURRENT_TIMESTAMP + interval '15 minutes', '127.0.0.1', 'https://sandbox.invalid/pending', @adm)
            RETURNING payment_transaction_id;
            """, ("req", draftReq.RequestId), ("adm", seed.AdminId));

        var manualWhilePendingEx = await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteAsync("""
            INSERT INTO public.payment_transactions(
                request_id, purpose, provider, status, expected_amount, paid_amount, paid_at, confirmed_by_account_id, command_id)
            VALUES (@req, 'FINAL_PAYMENT', 'MANUAL', 'SUCCESS', 500000, 500000, clock_timestamp(), @adm, @cmd);
            """, ("req", draftReq.RequestId), ("adm", seed.AdminId), ("cmd", Guid.NewGuid())));
        Assert.Equal("P1044", manualWhilePendingEx.SqlState);

        await db.ExecuteAsync("""
            UPDATE public.payment_transactions
            SET status = 'EXPIRED'
            WHERE payment_transaction_id = @pid;
            """, ("pid", pendingPayId));

        // Exact manual payment succeeds after pending attempt is expired and agreement terminated, and closes request cleanly.
        var payId = await db.ScalarLongAsync("""
            INSERT INTO public.payment_transactions(
                request_id, purpose, provider, status, expected_amount, paid_amount, paid_at, confirmed_by_account_id, command_id)
            VALUES (@req, 'FINAL_PAYMENT', 'MANUAL', 'SUCCESS', 500000, 500000, clock_timestamp(), @adm, @cmd)
            RETURNING payment_transaction_id;
            """, ("req", draftReq.RequestId), ("adm", seed.AdminId), ("cmd", Guid.NewGuid()));

        await db.ExecuteAsync(
            "UPDATE public.transport_requests SET status = 'CLOSED' WHERE request_id = @req;",
            ("req", draftReq.RequestId));

        // Post-close downgrade (SUCCESS -> FAILED) and DELETE must both fail with P1043.
        var downgradeEx = await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteAsync("""
            UPDATE public.payment_transactions
            SET status = 'FAILED', failure_message = 'Attempt downgrade'
            WHERE payment_transaction_id = @pid;
            """, ("pid", payId)));
        Assert.Equal("P1043", downgradeEx.SqlState);

        var deleteEx = await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteAsync(
            "DELETE FROM public.payment_transactions WHERE payment_transaction_id = @pid;",
            ("pid", payId)));
        Assert.Equal("P1043", deleteEx.SqlState);
    }

    [DbUpFact]
    public async Task Initial_assignment_trigger_and_post_lock_wait_cutoff_reject_expired_agreement()
    {
        using var db = new DisposableDb();
        var seed = await SeedBaseAsync(db);
        var req = await CreateFrameworkRequestAsync(db, seed, "READY_FOR_DISPATCH");

        // Create trip while agreement is active.
        var tripId = await db.ScalarLongAsync("""
            INSERT INTO public.trips(
                trip_code, request_id, status, planned_start_at, planned_end_at,
                execution_start_at, execution_completion_at, occupied_until,
                planning_basis, planning_snapshot, planning_policy_version)
            VALUES (
                'TRP_EXPIRE', @req, 'WAITING_ASSIGNMENT',
                ((date_trunc('week', CURRENT_DATE)::date + 7) + time '07:00') AT TIME ZONE 'Asia/Ho_Chi_Minh',
                ((date_trunc('week', CURRENT_DATE)::date + 7) + time '09:00') AT TIME ZONE 'Asia/Ho_Chi_Minh',
                ((date_trunc('week', CURRENT_DATE)::date + 7) + time '07:00') AT TIME ZONE 'Asia/Ho_Chi_Minh',
                ((date_trunc('week', CURRENT_DATE)::date + 7) + time '09:00') AT TIME ZONE 'Asia/Ho_Chi_Minh',
                ((date_trunc('week', CURRENT_DATE)::date + 7) + time '09:30') AT TIME ZONE 'Asia/Ho_Chi_Minh',
                'log40-test-basis', '{"PolicyVersion":2,"BufferSeconds":1800}'::jsonb, 2)
            RETURNING trip_id;
            """, ("req", req.RequestId));

        // Suspend agreement -> direct-SQL initial assignment must fail with P1051.
        await db.ExecuteAsync("""
            UPDATE public.customer_framework_agreements
            SET status = 'SUSPENDED', status_reason = 'Audit hold'
            WHERE agreement_id = @fa;
            """, ("fa", seed.AgreementId));

        var assignEx = await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteAsync("""
            INSERT INTO public.trip_assignments(trip_id, driver_id, assigned_at, is_current)
            VALUES (@trip, @drv, CURRENT_TIMESTAMP, true);
            """, ("trip", tripId), ("drv", seed.DriverId)));
        Assert.Equal("P1051", assignEx.SqlState);

        // Resume and set effective_to ~1.2s in the future, then test post-lock-wait expiry using clock_timestamp().
        await db.ExecuteAsync("""
            UPDATE public.customer_framework_agreements
            SET status = 'ACTIVE', effective_to = clock_timestamp() + interval '1200 milliseconds'
            WHERE agreement_id = @fa;
            """, ("fa", seed.AgreementId));

        await using var holder = await db.OpenAsync();
        await using var waiter = await db.OpenAsync();
        await using var txHolder = await holder.BeginTransactionAsync();
        await using var txWaiter = await waiter.BeginTransactionAsync();

        await using (var lockCmd = new NpgsqlCommand("SELECT 1 FROM public.customer_framework_agreements WHERE agreement_id = @fa FOR UPDATE;", holder, txHolder))
        {
            lockCmd.Parameters.AddWithValue("fa", seed.AgreementId);
            await lockCmd.ExecuteScalarAsync();
        }

        // Start waiter BEFORE effective_to passes.
        var assignTask = Task.Run(async () =>
        {
            await using var cmd = new NpgsqlCommand("""
                INSERT INTO public.trip_assignments(trip_id, driver_id, assigned_at, is_current)
                VALUES (@trip, @drv, CURRENT_TIMESTAMP, true);
                """, waiter, txWaiter);
            cmd.Parameters.AddWithValue("trip", tripId);
            cmd.Parameters.AddWithValue("drv", seed.DriverId);
            await cmd.ExecuteNonQueryAsync();
        });

        // Hold lock past effective_to so waiter wakes up AFTER expiry.
        await Task.Delay(TimeSpan.FromMilliseconds(1600));
        await txHolder.CommitAsync();

        var cutoffEx = await Assert.ThrowsAsync<PostgresException>(() => assignTask);
        Assert.Equal("P1051", cutoffEx.SqlState);
        await txWaiter.RollbackAsync();
    }

    [DbUpFact]
    public async Task Concurrency_races_A_through_E_have_zero_deadlocks_and_preserve_invariants()
    {
        using var db = new DisposableDb();

        // Race A: agreement activation vs customer is_regular = false.
        var seedA = await SeedBaseAsync(db, isRegular: true, agreementStatus: "DRAFT");
        await using (var c1 = await db.OpenAsync())
        await using (var c2 = await db.OpenAsync())
        {
            await using var t1 = await c1.BeginTransactionAsync();
            await using var t2 = await c2.BeginTransactionAsync();
            await using (var cmd = new NpgsqlCommand("SELECT 1 FROM public.customers WHERE customer_id = @c FOR UPDATE;", c1, t1))
            {
                cmd.Parameters.AddWithValue("c", seedA.CustomerId);
                await cmd.ExecuteScalarAsync();
            }

            var activateTask = Task.Run(async () =>
            {
                await using var cmd = new NpgsqlCommand("""
                    UPDATE public.customer_framework_agreements
                    SET status = 'ACTIVE', activated_at = clock_timestamp(), activated_by_account_id = @adm
                    WHERE agreement_id = @fa;
                    """, c2, t2);
                cmd.Parameters.AddWithValue("adm", seedA.AdminId);
                cmd.Parameters.AddWithValue("fa", seedA.AgreementId);
                return await cmd.ExecuteNonQueryAsync();
            });

            await Task.Delay(150);
            await using (var cmd = new NpgsqlCommand("UPDATE public.customers SET is_regular = false WHERE customer_id = @c;", c1, t1))
            {
                cmd.Parameters.AddWithValue("c", seedA.CustomerId);
                await cmd.ExecuteNonQueryAsync();
            }
            await t1.CommitAsync();

            var exA = await Assert.ThrowsAsync<PostgresException>(() => activateTask);
            Assert.Equal("P1403", exA.SqlState);
            await t2.RollbackAsync();
        }

        // Race B: binding framework agreement vs inserting quotation on same request.
        var seedB = await SeedBaseAsync(db);
        var stdReqB = await db.ScalarLongAsync("""
            INSERT INTO public.transport_requests(request_code, customer_id, source_type, status, created_by_account_id)
            VALUES ('REQ_RACE_B', @c, 'MANUAL', 'DRAFT', @adm) RETURNING request_id;
            """, ("c", seedB.CustomerId), ("adm", seedB.AdminId));
        await using (var c1 = await db.OpenAsync())
        await using (var c2 = await db.OpenAsync())
        {
            await using var t1 = await c1.BeginTransactionAsync();
            await using var t2 = await c2.BeginTransactionAsync();
            await using (var cmd = new NpgsqlCommand("UPDATE public.transport_requests SET framework_agreement_id = @fa WHERE request_id = @r;", c1, t1))
            {
                cmd.Parameters.AddWithValue("fa", seedB.AgreementId);
                cmd.Parameters.AddWithValue("r", stdReqB);
                await cmd.ExecuteNonQueryAsync();
            }

            var insertQuoteTask = Task.Run(async () =>
            {
                await using var cmd = new NpgsqlCommand("""
                    INSERT INTO public.quotations(
                        quotation_number, request_id, version_number, status, subtotal_amount, discount_amount, total_amount, valid_until)
                    VALUES ('QUO_RACE_B', @r, 1, 'DRAFT', 100000, 0, 100000, CURRENT_TIMESTAMP + interval '7 days');
                    """, c2, t2);
                cmd.Parameters.AddWithValue("r", stdReqB);
                await cmd.ExecuteNonQueryAsync();
            });

            await Task.Delay(150);
            await t1.CommitAsync();
            var exB = await Assert.ThrowsAsync<PostgresException>(() => insertQuoteTask);
            Assert.Equal("P1273", exB.SqlState);
            await t2.RollbackAsync();
        }

        // Race C1: suspending agreement vs inserting initial trip (both commit orders, zero deadlocks).
        foreach (var suspendFirst in new[] { false, true })
        {
            var seedC1 = await SeedBaseAsync(db);
            var reqC1 = await CreateFrameworkRequestAsync(db, seedC1, "READY_FOR_DISPATCH");
            await using var c1 = await db.OpenAsync();
            await using var c2 = await db.OpenAsync();
            await using var t1 = await c1.BeginTransactionAsync();
            await using var t2 = await c2.BeginTransactionAsync();

            if (!suspendFirst)
            {
                await using (var cmd = new NpgsqlCommand("""
                    INSERT INTO public.trips(trip_code, request_id, status, planned_start_at, planned_end_at)
                    VALUES (@code, @r, 'WAITING_ASSIGNMENT', CURRENT_TIMESTAMP + interval '1 hour', CURRENT_TIMESTAMP + interval '2 hours');
                    """, c1, t1))
                {
                    cmd.Parameters.AddWithValue("code", "TRP_C1A_" + Guid.NewGuid().ToString("N")[..6]);
                    cmd.Parameters.AddWithValue("r", reqC1.RequestId);
                    await cmd.ExecuteNonQueryAsync();
                }

                var suspendTask = Task.Run(async () =>
                {
                    await using var cmd = new NpgsqlCommand("""
                        UPDATE public.customer_framework_agreements
                        SET status = 'SUSPENDED', status_reason = 'suspend race c1'
                        WHERE agreement_id = @fa;
                        """, c2, t2);
                    cmd.Parameters.AddWithValue("fa", seedC1.AgreementId);
                    await cmd.ExecuteNonQueryAsync();
                });

                await Task.Delay(150);
                await t1.CommitAsync();
                await suspendTask;
                await t2.CommitAsync();

                Assert.Equal(1L, await db.ScalarLongAsync("SELECT count(*) FROM public.trips WHERE request_id = @r;", ("r", reqC1.RequestId)));
                Assert.Equal("SUSPENDED", await db.ScalarStringAsync("SELECT status FROM public.customer_framework_agreements WHERE agreement_id = @fa;", ("fa", seedC1.AgreementId)));
            }
            else
            {
                await using (var cmd = new NpgsqlCommand("""
                    UPDATE public.customer_framework_agreements
                    SET status = 'SUSPENDED', status_reason = 'suspend race c1b'
                    WHERE agreement_id = @fa;
                    """, c1, t1))
                {
                    cmd.Parameters.AddWithValue("fa", seedC1.AgreementId);
                    await cmd.ExecuteNonQueryAsync();
                }

                var insertTripTask = Task.Run(async () =>
                {
                    await using var cmd = new NpgsqlCommand("""
                        INSERT INTO public.trips(trip_code, request_id, status, planned_start_at, planned_end_at)
                        VALUES (@code, @r, 'WAITING_ASSIGNMENT', CURRENT_TIMESTAMP + interval '1 hour', CURRENT_TIMESTAMP + interval '2 hours');
                        """, c2, t2);
                    cmd.Parameters.AddWithValue("code", "TRP_C1B_" + Guid.NewGuid().ToString("N")[..6]);
                    cmd.Parameters.AddWithValue("r", reqC1.RequestId);
                    await cmd.ExecuteNonQueryAsync();
                });

                await Task.Delay(150);
                await t1.CommitAsync();
                var exC1 = await Assert.ThrowsAsync<PostgresException>(() => insertTripTask);
                Assert.Equal("P1051", exC1.SqlState);
                await t2.RollbackAsync();

                Assert.Equal(0L, await db.ScalarLongAsync("SELECT count(*) FROM public.trips WHERE request_id = @r;", ("r", reqC1.RequestId)));
            }
        }

        // Race C2a: suspending agreement vs INSERT trip_assignments (both commit orders) & UPDATE is_current false -> true.
        foreach (var mode in new[] { "insert_assign_first", "insert_suspend_first", "update_suspend_first" })
        {
            var seedC2 = await SeedBaseAsync(db);
            var reqC2 = await CreateFrameworkRequestAsync(db, seedC2, "READY_FOR_DISPATCH");
            var tripC2 = await db.ScalarLongAsync("""
                INSERT INTO public.trips(
                    trip_code, request_id, status, planned_start_at, planned_end_at,
                    execution_start_at, execution_completion_at, occupied_until,
                    planning_basis, planning_snapshot, planning_policy_version)
                VALUES (
                    @code, @r, 'WAITING_ASSIGNMENT',
                    ((date_trunc('week', CURRENT_DATE)::date + 7) + time '07:00') AT TIME ZONE 'Asia/Ho_Chi_Minh',
                    ((date_trunc('week', CURRENT_DATE)::date + 7) + time '09:00') AT TIME ZONE 'Asia/Ho_Chi_Minh',
                    ((date_trunc('week', CURRENT_DATE)::date + 7) + time '07:00') AT TIME ZONE 'Asia/Ho_Chi_Minh',
                    ((date_trunc('week', CURRENT_DATE)::date + 7) + time '09:00') AT TIME ZONE 'Asia/Ho_Chi_Minh',
                    ((date_trunc('week', CURRENT_DATE)::date + 7) + time '09:30') AT TIME ZONE 'Asia/Ho_Chi_Minh',
                    'log40-test-basis', '{"PolicyVersion":2,"BufferSeconds":1800}'::jsonb, 2)
                RETURNING trip_id;
                """, ("code", "TRP_C2_" + Guid.NewGuid().ToString("N")[..6]), ("r", reqC2.RequestId));

            long inactiveAssignmentId = 0;
            if (mode == "update_suspend_first")
            {
                inactiveAssignmentId = await db.ScalarLongAsync("""
                    INSERT INTO public.trip_assignments(trip_id, driver_id, assigned_at, ended_at, is_current)
                    VALUES (@trip, @drv, CURRENT_TIMESTAMP - interval '5 minutes', CURRENT_TIMESTAMP - interval '4 minutes', false)
                    RETURNING trip_assignment_id;
                    """, ("trip", tripC2), ("drv", seedC2.DriverId));
            }

            await using var c1 = await db.OpenAsync();
            await using var c2 = await db.OpenAsync();
            await using var t1 = await c1.BeginTransactionAsync();
            await using var t2 = await c2.BeginTransactionAsync();

            if (mode == "insert_assign_first")
            {
                await using (var cmd = new NpgsqlCommand("""
                    INSERT INTO public.trip_assignments(trip_id, driver_id, assigned_at, is_current)
                    VALUES (@trip, @drv, CURRENT_TIMESTAMP, true);
                    """, c1, t1))
                {
                    cmd.Parameters.AddWithValue("trip", tripC2);
                    cmd.Parameters.AddWithValue("drv", seedC2.DriverId);
                    await cmd.ExecuteNonQueryAsync();
                }

                var suspendTask = Task.Run(async () =>
                {
                    await using var cmd = new NpgsqlCommand("""
                        UPDATE public.customer_framework_agreements
                        SET status = 'SUSPENDED', status_reason = 'suspend race c2a'
                        WHERE agreement_id = @fa;
                        """, c2, t2);
                    cmd.Parameters.AddWithValue("fa", seedC2.AgreementId);
                    await cmd.ExecuteNonQueryAsync();
                });

                await Task.Delay(150);
                await t1.CommitAsync();
                await suspendTask;
                await t2.CommitAsync();

                Assert.Equal(1L, await db.ScalarLongAsync("SELECT count(*) FROM public.trip_assignments WHERE trip_id = @t AND is_current = true;", ("t", tripC2)));
            }
            else
            {
                await using (var cmd = new NpgsqlCommand("""
                    UPDATE public.customer_framework_agreements
                    SET status = 'SUSPENDED', status_reason = 'suspend race c2b'
                    WHERE agreement_id = @fa;
                    """, c1, t1))
                {
                    cmd.Parameters.AddWithValue("fa", seedC2.AgreementId);
                    await cmd.ExecuteNonQueryAsync();
                }

                var assignTask = Task.Run(async () =>
                {
                    if (mode == "insert_suspend_first")
                    {
                        await using var cmd = new NpgsqlCommand("""
                            INSERT INTO public.trip_assignments(trip_id, driver_id, assigned_at, is_current)
                            VALUES (@trip, @drv, CURRENT_TIMESTAMP, true);
                            """, c2, t2);
                        cmd.Parameters.AddWithValue("trip", tripC2);
                        cmd.Parameters.AddWithValue("drv", seedC2.DriverId);
                        await cmd.ExecuteNonQueryAsync();
                    }
                    else
                    {
                        await using var cmd = new NpgsqlCommand("""
                            UPDATE public.trip_assignments
                            SET is_current = true, ended_at = NULL
                            WHERE trip_assignment_id = @aid;
                            """, c2, t2);
                        cmd.Parameters.AddWithValue("aid", inactiveAssignmentId);
                        await cmd.ExecuteNonQueryAsync();
                    }
                });

                await Task.Delay(150);
                await t1.CommitAsync();
                var exC2 = await Assert.ThrowsAsync<PostgresException>(() => assignTask);
                Assert.Equal("P1051", exC2.SqlState);
                await t2.RollbackAsync();

                Assert.Equal(0L, await db.ScalarLongAsync("SELECT count(*) FROM public.trip_assignments WHERE trip_id = @t AND is_current = true;", ("t", tripC2)));
            }
        }

        // Race C2b: direct-SQL assignment vs root-first lock on the same trip.
        var seedC = await SeedBaseAsync(db);
        var reqC = await CreateFrameworkRequestAsync(db, seedC, "READY_FOR_DISPATCH");
        var tripC = await db.ScalarLongAsync("""
            INSERT INTO public.trips(
                trip_code, request_id, status, planned_start_at, planned_end_at,
                execution_start_at, execution_completion_at, occupied_until,
                planning_basis, planning_snapshot, planning_policy_version)
            VALUES (
                'TRP_RACE_C', @r, 'WAITING_ASSIGNMENT',
                ((date_trunc('week', CURRENT_DATE)::date + 7) + time '07:00') AT TIME ZONE 'Asia/Ho_Chi_Minh',
                ((date_trunc('week', CURRENT_DATE)::date + 7) + time '09:00') AT TIME ZONE 'Asia/Ho_Chi_Minh',
                ((date_trunc('week', CURRENT_DATE)::date + 7) + time '07:00') AT TIME ZONE 'Asia/Ho_Chi_Minh',
                ((date_trunc('week', CURRENT_DATE)::date + 7) + time '09:00') AT TIME ZONE 'Asia/Ho_Chi_Minh',
                ((date_trunc('week', CURRENT_DATE)::date + 7) + time '09:30') AT TIME ZONE 'Asia/Ho_Chi_Minh',
                'log40-test-basis', '{"PolicyVersion":2,"BufferSeconds":1800}'::jsonb, 2)
            RETURNING trip_id;
            """, ("r", reqC.RequestId));

        await using (var c1 = await db.OpenAsync())
        await using (var c2 = await db.OpenAsync())
        {
            await using var t1 = await c1.BeginTransactionAsync();
            await using var t2 = await c2.BeginTransactionAsync();
            await using (var cmd = new NpgsqlCommand("SELECT public.log33_lock_fulfillment(@r);", c1, t1))
            {
                cmd.Parameters.AddWithValue("r", reqC.RequestId);
                await cmd.ExecuteScalarAsync();
            }

            var directAssignTask = Task.Run(async () =>
            {
                await using var cmd = new NpgsqlCommand("""
                    INSERT INTO public.trip_assignments(trip_id, driver_id, assigned_at, is_current)
                    VALUES (@trip, @drv, CURRENT_TIMESTAMP, true);
                    """, c2, t2);
                cmd.Parameters.AddWithValue("trip", tripC);
                cmd.Parameters.AddWithValue("drv", seedC.DriverId);
                await cmd.ExecuteNonQueryAsync();
            });

            await Task.Delay(150);
            await using (var cmd = new NpgsqlCommand("SELECT 1 FROM public.trips WHERE trip_id = @trip FOR UPDATE;", c1, t1))
            {
                cmd.Parameters.AddWithValue("trip", tripC);
                await cmd.ExecuteScalarAsync();
            }
            await using (var cmd = new NpgsqlCommand("""
                INSERT INTO public.trip_assignments(trip_id, driver_id, assigned_at, is_current)
                VALUES (@trip, @drv, CURRENT_TIMESTAMP, true);
                """, c1, t1))
            {
                cmd.Parameters.AddWithValue("trip", tripC);
                cmd.Parameters.AddWithValue("drv", seedC.DriverId);
                await cmd.ExecuteNonQueryAsync();
            }
            await t1.CommitAsync();

            var exC = await Assert.ThrowsAsync<PostgresException>(() => directAssignTask);
            Assert.NotEqual("40P01", exC.SqlState);
            await t2.RollbackAsync();
        }

        // Race D1: sanctioned root-first settlement vs root-locked gateway (FOR UPDATE NOWAIT on payment).
        var seedD1 = await SeedBaseAsync(db);
        var reqD1 = await CreateFrameworkRequestAsync(db, seedD1, "READY_FOR_DISPATCH", totalAmount: 250000m);
        await CreateAndCompleteTripAsync(db, seedD1, reqD1);
        var payD1 = await db.ScalarLongAsync("""
            INSERT INTO public.payment_transactions(
                request_id, purpose, provider, status, expected_amount, merchant_reference,
                gateway_created_at, gateway_expires_at, gateway_ip, payment_url, collection_requested_by)
            VALUES (
                @r, 'FINAL_PAYMENT', 'VNPAY_SANDBOX', 'PENDING', 250000, 'F34RACED1',
                CURRENT_TIMESTAMP, CURRENT_TIMESTAMP + interval '15 minutes', '127.0.0.1', 'https://sandbox.invalid/pay', @adm)
            RETURNING payment_transaction_id;
            """, ("r", reqD1.RequestId), ("adm", seedD1.AdminId));

        await using (var tx1Conn = await db.OpenAsync())
        await using (var tx2Conn = await db.OpenAsync())
        {
            await using var tx1 = await tx1Conn.BeginTransactionAsync();
            await using var tx2 = await tx2Conn.BeginTransactionAsync();

            await using (var cmd = new NpgsqlCommand("SELECT public.log33_lock_fulfillment(@r);", tx1Conn, tx1))
            {
                cmd.Parameters.AddWithValue("r", reqD1.RequestId);
                await cmd.ExecuteScalarAsync();
            }

            var gatewayTask = Task.Run(async () =>
            {
                await using (var cmd = new NpgsqlCommand("SELECT public.log33_lock_fulfillment(@r);", tx2Conn, tx2))
                {
                    cmd.Parameters.AddWithValue("r", reqD1.RequestId);
                    await cmd.ExecuteScalarAsync();
                }

                await using (var cmd = new NpgsqlCommand("SELECT * FROM public.payment_transactions WHERE payment_transaction_id = @p FOR UPDATE NOWAIT;", tx2Conn, tx2))
                {
                    cmd.Parameters.AddWithValue("p", payD1);
                    await cmd.ExecuteScalarAsync();
                }

                await using var statusCmd = new NpgsqlCommand("SELECT status FROM public.transport_requests WHERE request_id = @r;", tx2Conn, tx2);
                statusCmd.Parameters.AddWithValue("r", reqD1.RequestId);
                return Convert.ToString(await statusCmd.ExecuteScalarAsync());
            });

            await Task.Delay(150);
            await using (var cmd = new NpgsqlCommand("""
                UPDATE public.payment_transactions
                SET status = 'SUCCESS', paid_amount = 250000, paid_at = clock_timestamp(), provider_reference = 'VNPAY_D1'
                WHERE payment_transaction_id = @p;
                """, tx1Conn, tx1))
            {
                cmd.Parameters.AddWithValue("p", payD1);
                await cmd.ExecuteNonQueryAsync();
            }
            await using (var cmd = new NpgsqlCommand("UPDATE public.transport_requests SET status = 'CLOSED' WHERE request_id = @r;", tx1Conn, tx1))
            {
                cmd.Parameters.AddWithValue("r", reqD1.RequestId);
                await cmd.ExecuteNonQueryAsync();
            }
            await tx1.CommitAsync();

            Assert.Equal("CLOSED", await gatewayTask);
            await tx2.RollbackAsync();
        }

        // Race D2: unsequenced UPDATE payment -> UPDATE request CLOSED racing root-locked gateway (zero deadlocks).
        var seedD2 = await SeedBaseAsync(db);
        var reqD2 = await CreateFrameworkRequestAsync(db, seedD2, "READY_FOR_DISPATCH", totalAmount: 250000m);
        await CreateAndCompleteTripAsync(db, seedD2, reqD2);
        var payD2 = await db.ScalarLongAsync("""
            INSERT INTO public.payment_transactions(
                request_id, purpose, provider, status, expected_amount, merchant_reference,
                gateway_created_at, gateway_expires_at, gateway_ip, payment_url, collection_requested_by)
            VALUES (
                @r, 'FINAL_PAYMENT', 'VNPAY_SANDBOX', 'PENDING', 250000, 'F34RACED2',
                CURRENT_TIMESTAMP, CURRENT_TIMESTAMP + interval '15 minutes', '127.0.0.1', 'https://sandbox.invalid/pay', @adm)
            RETURNING payment_transaction_id;
            """, ("r", reqD2.RequestId), ("adm", seedD2.AdminId));

        await using (var d2Direct = await db.OpenAsync())
        await using (var d2Gateway = await db.OpenAsync())
        {
            await using var txDirect = await d2Direct.BeginTransactionAsync();
            await using var txGateway = await d2Gateway.BeginTransactionAsync();

            await using (var cmd = new NpgsqlCommand("SELECT public.log33_lock_fulfillment(@r);", d2Gateway, txGateway))
            {
                cmd.Parameters.AddWithValue("r", reqD2.RequestId);
                await cmd.ExecuteScalarAsync();
            }

            var unseqEx = await Assert.ThrowsAsync<PostgresException>(async () =>
            {
                await using var cmd = new NpgsqlCommand("""
                    UPDATE public.payment_transactions
                    SET status = 'SUCCESS', paid_amount = 250000, paid_at = clock_timestamp(), provider_reference = 'VNPAY_D2'
                    WHERE payment_transaction_id = @p;
                    """, d2Direct, txDirect);
                cmd.Parameters.AddWithValue("p", payD2);
                await cmd.ExecuteNonQueryAsync();
            });
            Assert.Equal("55P03", unseqEx.SqlState);
            await txDirect.RollbackAsync();

            await using (var cmd = new NpgsqlCommand("SELECT * FROM public.payment_transactions WHERE payment_transaction_id = @p FOR UPDATE NOWAIT;", d2Gateway, txGateway))
            {
                cmd.Parameters.AddWithValue("p", payD2);
                await cmd.ExecuteScalarAsync();
            }
            await using (var cmd = new NpgsqlCommand("""
                UPDATE public.payment_transactions
                SET status = 'SUCCESS', paid_amount = 250000, paid_at = clock_timestamp(), provider_reference = 'VNPAY_D2_GW'
                WHERE payment_transaction_id = @p;
                """, d2Gateway, txGateway))
            {
                cmd.Parameters.AddWithValue("p", payD2);
                await cmd.ExecuteNonQueryAsync();
            }
            await using (var cmd = new NpgsqlCommand("UPDATE public.transport_requests SET status = 'CLOSED' WHERE request_id = @r;", d2Gateway, txGateway))
            {
                cmd.Parameters.AddWithValue("r", reqD2.RequestId);
                await cmd.ExecuteNonQueryAsync();
            }
            await txGateway.CommitAsync();
        }
        Assert.Equal("CLOSED", await db.ScalarStringAsync("SELECT status FROM public.transport_requests WHERE request_id = @r;", ("r", reqD2.RequestId)));
        Assert.Equal(1L, await db.ScalarLongAsync("SELECT count(*) FROM public.payment_transactions WHERE request_id = @r AND status = 'SUCCESS';", ("r", reqD2.RequestId)));

        // Race D3: pre-locked SELECT payment FOR UPDATE followed by UPDATE payment racing gateway holding root.
        var seedD3 = await SeedBaseAsync(db);
        var reqD3 = await CreateFrameworkRequestAsync(db, seedD3, "READY_FOR_DISPATCH", totalAmount: 250000m);
        await CreateAndCompleteTripAsync(db, seedD3, reqD3);
        var payD3 = await db.ScalarLongAsync("""
            INSERT INTO public.payment_transactions(
                request_id, purpose, provider, status, expected_amount, merchant_reference,
                gateway_created_at, gateway_expires_at, gateway_ip, payment_url, collection_requested_by)
            VALUES (
                @r, 'FINAL_PAYMENT', 'VNPAY_SANDBOX', 'PENDING', 250000, 'F34RACED3',
                CURRENT_TIMESTAMP, CURRENT_TIMESTAMP + interval '15 minutes', '127.0.0.1', 'https://sandbox.invalid/pay', @adm)
            RETURNING payment_transaction_id;
            """, ("r", reqD3.RequestId), ("adm", seedD3.AdminId));

        await using (var d3Direct = await db.OpenAsync())
        await using (var d3Gateway = await db.OpenAsync())
        {
            await using var txDirect = await d3Direct.BeginTransactionAsync();
            await using var txGateway = await d3Gateway.BeginTransactionAsync();

            await using (var cmd = new NpgsqlCommand("SELECT 1 FROM public.payment_transactions WHERE payment_transaction_id = @p FOR UPDATE;", d3Direct, txDirect))
            {
                cmd.Parameters.AddWithValue("p", payD3);
                await cmd.ExecuteScalarAsync();
            }
            await using (var cmd = new NpgsqlCommand("SELECT public.log33_lock_fulfillment(@r);", d3Gateway, txGateway))
            {
                cmd.Parameters.AddWithValue("r", reqD3.RequestId);
                await cmd.ExecuteScalarAsync();
            }

            var directUpdateEx = await Assert.ThrowsAsync<PostgresException>(async () =>
            {
                await using var cmd = new NpgsqlCommand("""
                    UPDATE public.payment_transactions
                    SET status = 'SUCCESS', paid_amount = 250000, paid_at = clock_timestamp(), provider_reference = 'VNPAY_D3'
                    WHERE payment_transaction_id = @p;
                    """, d3Direct, txDirect);
                cmd.Parameters.AddWithValue("p", payD3);
                await cmd.ExecuteNonQueryAsync();
            });
            Assert.Equal("55P03", directUpdateEx.SqlState);
            await txDirect.RollbackAsync();

            await using (var cmd = new NpgsqlCommand("SELECT * FROM public.payment_transactions WHERE payment_transaction_id = @p FOR UPDATE NOWAIT;", d3Gateway, txGateway))
            {
                cmd.Parameters.AddWithValue("p", payD3);
                await cmd.ExecuteScalarAsync();
            }
            await txGateway.RollbackAsync();
        }

        // Race D4: direct SQL holds payment row FOR UPDATE while root-locked gateway uses payment FOR UPDATE NOWAIT.
        var seedD = await SeedBaseAsync(db);
        var reqD = await CreateFrameworkRequestAsync(db, seedD, "READY_FOR_DISPATCH", totalAmount: 250000m);
        await CreateAndCompleteTripAsync(db, seedD, reqD);
        var payD = await db.ScalarLongAsync("""
            INSERT INTO public.payment_transactions(
                request_id, purpose, provider, status, expected_amount, merchant_reference,
                gateway_created_at, gateway_expires_at, gateway_ip, payment_url, collection_requested_by)
            VALUES (
                @r, 'FINAL_PAYMENT', 'VNPAY_SANDBOX', 'PENDING', 250000, 'F34RACED4',
                CURRENT_TIMESTAMP, CURRENT_TIMESTAMP + interval '15 minutes', '127.0.0.1', 'https://sandbox.invalid/pay', @adm)
            RETURNING payment_transaction_id;
            """, ("r", reqD.RequestId), ("adm", seedD.AdminId));

        await using (var directSql = await db.OpenAsync())
        await using (var gateway = await db.OpenAsync())
        {
            await using var txDirect = await directSql.BeginTransactionAsync();
            await using var txGateway = await gateway.BeginTransactionAsync();

            await using (var cmd = new NpgsqlCommand("SELECT 1 FROM public.payment_transactions WHERE payment_transaction_id = @p FOR UPDATE;", directSql, txDirect))
            {
                cmd.Parameters.AddWithValue("p", payD);
                await cmd.ExecuteScalarAsync();
            }

            await using (var cmd = new NpgsqlCommand("SELECT public.log33_lock_fulfillment(@r);", gateway, txGateway))
            {
                cmd.Parameters.AddWithValue("r", reqD.RequestId);
                await cmd.ExecuteScalarAsync();
            }

            // Gateway must fail fast with 55P03 instead of deadlocking!
            var nowaitEx = await Assert.ThrowsAsync<PostgresException>(async () =>
            {
                await using var cmd = new NpgsqlCommand("SELECT * FROM public.payment_transactions WHERE payment_transaction_id = @p FOR UPDATE NOWAIT;", gateway, txGateway);
                cmd.Parameters.AddWithValue("p", payD);
                await cmd.ExecuteScalarAsync();
            });
            Assert.Equal("55P03", nowaitEx.SqlState);
            await txGateway.RollbackAsync();

            // Direct SQL can now complete cleanly (single settlement + single close).
            await using (var cmd = new NpgsqlCommand("""
                UPDATE public.payment_transactions
                SET status = 'SUCCESS', paid_amount = 250000, paid_at = clock_timestamp(), provider_reference = 'VNPAY_D4'
                WHERE payment_transaction_id = @p;
                """, directSql, txDirect))
            {
                cmd.Parameters.AddWithValue("p", payD);
                await cmd.ExecuteNonQueryAsync();
            }
            await using (var cmd = new NpgsqlCommand("UPDATE public.transport_requests SET status = 'CLOSED' WHERE request_id = @r;", directSql, txDirect))
            {
                cmd.Parameters.AddWithValue("r", reqD.RequestId);
                await cmd.ExecuteNonQueryAsync();
            }
            await txDirect.CommitAsync();
        }

        Assert.Equal("CLOSED", await db.ScalarStringAsync("SELECT status FROM public.transport_requests WHERE request_id = @r;", ("r", reqD.RequestId)));
        Assert.Equal(1L, await db.ScalarLongAsync("SELECT count(*) FROM public.payment_transactions WHERE request_id = @r AND status = 'SUCCESS';", ("r", reqD.RequestId)));

        // Race E under READ COMMITTED (both commit orders).
        foreach (var lotInsertFirst in new[] { true, false })
        {
            var seedERc = await SeedBaseAsync(db);
            var tplERc = await db.ScalarLongAsync("""
                INSERT INTO public.customer_order_templates(customer_id, template_code, template_name, created_by_account_id)
                VALUES (@c, @code, 'Race E RC Template', @adm) RETURNING template_id;
                """, ("c", seedERc.CustomerId), ("code", "TPLRC_" + Guid.NewGuid().ToString("N")[..6]), ("adm", seedERc.AdminId));
            var pERc = await db.ScalarLongAsync("""
                INSERT INTO public.customer_order_template_stops(
                    template_id, sequence_number, stop_type, address, latitude, longitude,
                    location_confirmed_at, contact_name, contact_phone, handling_provider)
                VALUES (@t, 1, 'PICKUP', '123 Pickup St', 10.7, 106.7, CURRENT_TIMESTAMP, 'A Name', '0901234567', 'COMPANY')
                RETURNING template_stop_id;
                """, ("t", tplERc));
            var dERc = await db.ScalarLongAsync("""
                INSERT INTO public.customer_order_template_stops(
                    template_id, sequence_number, stop_type, address, latitude, longitude,
                    location_confirmed_at, contact_name, contact_phone, handling_provider)
                VALUES (@t, 2, 'DELIVERY', '456 Delivery St', 10.8, 106.8, CURRENT_TIMESTAMP, 'B Name', '0902345678', 'CUSTOMER')
                RETURNING template_stop_id;
                """, ("t", tplERc));

            await using var c1 = await db.OpenAsync();
            await using var c2 = await db.OpenAsync();
            await using var t1 = await c1.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
            await using var t2 = await c2.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);

            if (lotInsertFirst)
            {
                await using (var ins = new NpgsqlCommand("""
                    INSERT INTO public.customer_order_template_lots(
                        template_id, pickup_template_stop_id, delivery_template_stop_id,
                        cargo_name, unit, quantity, weight_kg)
                    VALUES (@t, @p, @d, 'Race Cargo RC', 'BOX', 1, 10);
                    """, c1, t1))
                {
                    ins.Parameters.AddWithValue("t", tplERc);
                    ins.Parameters.AddWithValue("p", pERc);
                    ins.Parameters.AddWithValue("d", dERc);
                    await ins.ExecuteNonQueryAsync();
                }

                var updateStopTask = Task.Run(async () =>
                {
                    await using var upd = new NpgsqlCommand(
                        "UPDATE public.customer_order_template_stops SET stop_type = 'DELIVERY' WHERE template_stop_id = @p;",
                        c2, t2);
                    upd.Parameters.AddWithValue("p", pERc);
                    await upd.ExecuteNonQueryAsync();
                });

                await Task.Delay(150);
                await t1.CommitAsync();
                var exRc = await Assert.ThrowsAsync<PostgresException>(() => updateStopTask);
                Assert.Contains(exRc.SqlState, new[] { "23503", "23001" });
                await t2.RollbackAsync();

                Assert.Equal("PICKUP", await db.ScalarStringAsync(
                    "SELECT stop_type FROM public.customer_order_template_stops WHERE template_stop_id = @p;",
                    ("p", pERc)));
            }
            else
            {
                await using (var upd = new NpgsqlCommand(
                    "UPDATE public.customer_order_template_stops SET stop_type = 'DELIVERY' WHERE template_stop_id = @p;",
                    c1, t1))
                {
                    upd.Parameters.AddWithValue("p", pERc);
                    await upd.ExecuteNonQueryAsync();
                }

                var insertLotTask = Task.Run(async () =>
                {
                    await using var ins = new NpgsqlCommand("""
                        INSERT INTO public.customer_order_template_lots(
                            template_id, pickup_template_stop_id, delivery_template_stop_id,
                            cargo_name, unit, quantity, weight_kg)
                        VALUES (@t, @p, @d, 'Race Cargo RC', 'BOX', 1, 10);
                        """, c2, t2);
                    ins.Parameters.AddWithValue("t", tplERc);
                    ins.Parameters.AddWithValue("p", pERc);
                    ins.Parameters.AddWithValue("d", dERc);
                    await ins.ExecuteNonQueryAsync();
                });

                await Task.Delay(150);
                await t1.CommitAsync();
                var exRc = await Assert.ThrowsAsync<PostgresException>(() => insertLotTask);
                Assert.Equal("23503", exRc.SqlState);
                await t2.RollbackAsync();

                Assert.Equal(0L, await db.ScalarLongAsync(
                    "SELECT count(*) FROM public.customer_order_template_lots WHERE template_id = @t;",
                    ("t", tplERc)));
            }
        }

        // Race E: template lot insert vs stop_type update under REPEATABLE READ.
        var seedE = await SeedBaseAsync(db);
        var tplE = await db.ScalarLongAsync("""
            INSERT INTO public.customer_order_templates(customer_id, template_code, template_name, created_by_account_id)
            VALUES (@c, 'TPLRACEE', 'Race E Template', @adm) RETURNING template_id;
            """, ("c", seedE.CustomerId), ("adm", seedE.AdminId));
        var pE = await db.ScalarLongAsync("""
            INSERT INTO public.customer_order_template_stops(
                template_id, sequence_number, stop_type, address, latitude, longitude,
                location_confirmed_at, contact_name, contact_phone, handling_provider)
            VALUES (@t, 1, 'PICKUP', '123 Pickup St', 10.7, 106.7, CURRENT_TIMESTAMP, 'A Name', '0901234567', 'COMPANY')
            RETURNING template_stop_id;
            """, ("t", tplE));
        var dE = await db.ScalarLongAsync("""
            INSERT INTO public.customer_order_template_stops(
                template_id, sequence_number, stop_type, address, latitude, longitude,
                location_confirmed_at, contact_name, contact_phone, handling_provider)
            VALUES (@t, 2, 'DELIVERY', '456 Delivery St', 10.8, 106.8, CURRENT_TIMESTAMP, 'B Name', '0902345678', 'CUSTOMER')
            RETURNING template_stop_id;
            """, ("t", tplE));

        await using (var c1 = await db.OpenAsync())
        await using (var c2 = await db.OpenAsync())
        {
            await using var t1 = await c1.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
            await using var t2 = await c2.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);

            // Force t2 snapshot before lot insert commits.
            await using (var snap = new NpgsqlCommand("SELECT count(*) FROM public.customer_order_template_lots WHERE template_id = @t;", c2, t2))
            {
                snap.Parameters.AddWithValue("t", tplE);
                Assert.Equal(0L, Convert.ToInt64(await snap.ExecuteScalarAsync()));
            }

            await using (var ins = new NpgsqlCommand("""
                INSERT INTO public.customer_order_template_lots(
                    template_id, pickup_template_stop_id, delivery_template_stop_id,
                    cargo_name, unit, quantity, weight_kg)
                VALUES (@t, @p, @d, 'Race Cargo', 'BOX', 1, 10);
                """, c1, t1))
            {
                ins.Parameters.AddWithValue("t", tplE);
                ins.Parameters.AddWithValue("p", pE);
                ins.Parameters.AddWithValue("d", dE);
                await ins.ExecuteNonQueryAsync();
            }

            var updateStopTask = Task.Run(async () =>
            {
                await using var upd = new NpgsqlCommand(
                    "UPDATE public.customer_order_template_stops SET stop_type = 'DELIVERY' WHERE template_stop_id = @p;",
                    c2, t2);
                upd.Parameters.AddWithValue("p", pE);
                await upd.ExecuteNonQueryAsync();
            });

            await Task.Delay(150);
            await t1.CommitAsync();

            var exE = await Assert.ThrowsAsync<PostgresException>(() => updateStopTask);
            Assert.Contains(exE.SqlState, new[] { "23503", "23001", "40001" });
            await t2.RollbackAsync();
        }

        // Committed invariant: pickup stop referenced by lot MUST still be PICKUP.
        Assert.Equal("PICKUP", await db.ScalarStringAsync(
            "SELECT stop_type FROM public.customer_order_template_stops WHERE template_stop_id = @p;",
            ("p", pE)));
    }
}
