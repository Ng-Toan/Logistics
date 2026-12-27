using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Logistics.Api.Controllers;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Contracts;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.TransportRequests;
using Logistics.IntegrationTests.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Logistics.IntegrationTests.RegularCustomers;

public sealed class Log40RegularCustomerPostgreSqlTests
{
    private const string TmnCode = "LOG40TMN";
    private const string HashSecret = "LOG40SUPERSECRETHASHKEY1234567890ABCDEF";
    private static int s_phoneSeq = 5000000;

    private sealed class DisposableDb : IDisposable
    {
        private readonly string _adminConnectionString;
        private readonly string _databaseName;

        public string ConnectionString { get; }

        public DisposableDb()
        {
            _databaseName = "test_dbup_log40e2e_" + Guid.NewGuid().ToString("N")[..14];
            var source = new NpgsqlConnectionStringBuilder(
                Environment.GetEnvironmentVariable("LOGISTICS_DBUP_TEST_DATABASE"))
            {
                Pooling = false
            };

            if (source.Database?.StartsWith("test_dbup_", StringComparison.Ordinal) != true)
            {
                throw new InvalidOperationException("LOG-40 E2E tests require a disposable test_dbup_* PostgreSQL server.");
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

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = ConnectionString,
                    ["Migrations:ExpectedDatabase"] = _databaseName
                })
                .Build();
            new DatabaseMigrationRunner(new MigrationCatalog()).Run(config, MigrationOperation.Bootstrap);
        }

        public LogisticsDbContext Db() => new(new DbContextOptionsBuilder<LogisticsDbContext>()
            .UseNpgsql(ConnectionString).Options);

        public async Task<NpgsqlConnection> OpenAsync()
        {
            var conn = new NpgsqlConnection(ConnectionString);
            await conn.OpenAsync();
            return conn;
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
            foreach (var (name, paramValue) in parameters)
            {
                cmd.Parameters.AddWithValue(name, paramValue);
            }
            var result = await cmd.ExecuteScalarAsync();
            return result is DBNull or null ? null : Convert.ToString(result);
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
            using var kill = new NpgsqlCommand($"""
                SELECT pg_terminate_backend(pid)
                FROM pg_stat_activity
                WHERE datname = '{_databaseName}' AND pid <> pg_backend_pid();
                """, admin);
            kill.ExecuteNonQuery();
            using var drop = new NpgsqlCommand($"DROP DATABASE \"{_databaseName}\"", admin);
            drop.ExecuteNonQuery();
        }
    }

    private sealed class MutableClock(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial.ToUniversalTime();
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class TestEmailProtector : IContractEmailProtector
    {
        public string Protect(string plaintext) => Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext));
        public string Unprotect(string protectedText) => Encoding.UTF8.GetString(Convert.FromBase64String(protectedText));
    }

    private sealed class FakeQueryHandler(Func<HttpRequestMessage, Dictionary<string, string>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var payload = respond(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(payload)
            });
        }
    }

    private sealed class FakeEmailTransport : IContractEmailTransport
    {
        public string? LastPaymentUrl { get; private set; }
        public ContractEmailPayload? LastPayload { get; private set; }

        public Task<ContractTransportResult> SendAsync(ContractEmailPayload payload, string paymentUrl, CancellationToken ct)
        {
            LastPayload = payload;
            LastPaymentUrl = paymentUrl;
            return Task.FromResult(new ContractTransportResult("SENT", null));
        }
    }

    private static IOptions<VnPayOptions> VnPayOpts() => Options.Create(new VnPayOptions
    {
        TmnCode = TmnCode,
        HashSecret = HashSecret,
        PaymentUrl = "https://sandbox.vnpayment.vn/paymentv2/vpcpay.html",
        ReturnUrl = "https://logistics.example.invalid/api/deposit/vnpay/return",
        QueryUrl = "https://sandbox.vnpayment.vn/merchant_webapi/api/transaction",
        QueryIpAddress = "127.0.0.1"
    });

    private static IOptions<ContractEmailOptions> EmailOpts() => Options.Create(new ContractEmailOptions
    {
        Enabled = true,
        PaymentPublicOrigin = "https://logistics.example.invalid",
        SmtpTimeoutSeconds = 10,
        LeaseSeconds = 60
    });

    private static FinalPaymentsController CreateController(
        LogisticsDbContext db,
        RequestFulfillmentService fulfillment,
        FinalPaymentGateway gateway,
        long adminId)
    {
        var controller = new FinalPaymentsController(db, fulfillment, gateway);
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, adminId.ToString())], "Test");
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) }
        };
        return controller;
    }

    private static Dictionary<string, string> SignIpn(
        string reference,
        decimal amount,
        string providerNo,
        DateTimeOffset paidAt,
        string responseCode = "00",
        string transactionStatus = "00")
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["vnp_TmnCode"] = TmnCode,
            ["vnp_TxnRef"] = reference,
            ["vnp_Amount"] = checked((long)(amount * 100)).ToString(),
            ["vnp_ResponseCode"] = responseCode,
            ["vnp_TransactionStatus"] = transactionStatus,
            ["vnp_TransactionNo"] = providerNo,
            ["vnp_PayDate"] = VnPayProtocol.GatewayTime(paidAt)
        };
        fields["vnp_SecureHash"] = VnPayProtocol.Sign(VnPayProtocol.Canonical(fields), HashSecret);
        return fields;
    }

    private static Dictionary<string, string> SignQueryResponse(
        string reference,
        decimal amount,
        string providerNo,
        DateTimeOffset paidAt,
        string responseCode = "00",
        string transactionStatus = "00")
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["vnp_ResponseId"] = Guid.NewGuid().ToString("N"),
            ["vnp_Command"] = "querydr",
            ["vnp_ResponseCode"] = responseCode,
            ["vnp_Message"] = "Success",
            ["vnp_TmnCode"] = TmnCode,
            ["vnp_TxnRef"] = reference,
            ["vnp_Amount"] = checked((long)(amount * 100)).ToString(),
            ["vnp_BankCode"] = "NCB",
            ["vnp_PayDate"] = VnPayProtocol.GatewayTime(paidAt),
            ["vnp_TransactionNo"] = providerNo,
            ["vnp_TransactionType"] = "01",
            ["vnp_TransactionStatus"] = transactionStatus,
            ["vnp_OrderInfo"] = "Query " + reference,
            ["vnp_PromotionCode"] = "",
            ["vnp_PromotionAmount"] = ""
        };
        var signed = string.Join("|", new[]
        {
            "vnp_ResponseId", "vnp_Command", "vnp_ResponseCode", "vnp_Message",
            "vnp_TmnCode", "vnp_TxnRef", "vnp_Amount", "vnp_BankCode",
            "vnp_PayDate", "vnp_TransactionNo", "vnp_TransactionType", "vnp_TransactionStatus",
            "vnp_OrderInfo", "vnp_PromotionCode", "vnp_PromotionAmount"
        }.Select(k => fields[k]));
        fields["vnp_SecureHash"] = VnPayProtocol.Sign(signed, HashSecret);
        return fields;
    }

    private sealed record SeedResult(
        long AdminId,
        long VehicleTypeId,
        long DriverId,
        long CustomerId,
        long AgreementId);

    private sealed record CompletedOrder(
        long RequestId,
        long PickupStopId,
        long DeliveryStopId,
        long LotId,
        long TripId,
        decimal AgreedTotal);

    private static async Task<SeedResult> SeedBaseAsync(DisposableDb db, int effectiveToHours = 48)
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

        var vtId = await db.ScalarLongAsync("""
            INSERT INTO public.vehicle_types(vehicle_type_code, vehicle_type_name, maximum_weight_kg, maximum_volume_m3, is_active)
            VALUES (@code, @name, 1000, 5, true)
            RETURNING vehicle_type_id;
            """, ("code", "VT_" + tag), ("name", "Xe test " + tag));

        var phone = $"09{Interlocked.Increment(ref s_phoneSeq):D8}";
        var driverId = await db.ScalarLongAsync("""
            INSERT INTO public.drivers(account_id, driver_code, full_name, phone, license_number, license_expires_at, employment_status, vehicle_type_id)
            VALUES (@acc, @code, 'Tài xế E2E', @phone, @lic, CURRENT_DATE + 365, 'ACTIVE', @vt)
            RETURNING driver_id;
            """, ("acc", driverAccountId), ("code", "DR_" + tag), ("phone", phone), ("lic", "LC_" + tag), ("vt", vtId));

        var existingShift = await db.ScalarStringAsync("""
            SELECT work_schedule_id::text
            FROM public.work_schedules
            WHERE period_start = date_trunc('week', CURRENT_DATE)::date + 7
            LIMIT 1;
            """);
        var shiftId = existingShift is not null
            ? long.Parse(existingShift)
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
            """, ("ws", shiftId), ("drv", driverId));

        var customerPhone = $"08{Interlocked.Increment(ref s_phoneSeq):D8}";
        var customerId = await db.ScalarLongAsync("""
            INSERT INTO public.customers(customer_code, customer_name, customer_type, phone, email, email_verified_at, is_active, is_regular)
            VALUES (@code, 'Khách quen E2E', 'BUSINESS', @phone, @email, CURRENT_TIMESTAMP, true, true)
            RETURNING customer_id;
            """, ("code", "CUS_" + tag), ("phone", customerPhone), ("email", $"e2e_{tag}@example.invalid"));

        var agreementId = await db.ScalarLongAsync("""
            INSERT INTO public.customer_framework_agreements(
                agreement_number, customer_id, status, effective_from, effective_to, default_vehicle_type_id, activated_at, activated_by_account_id, created_by_account_id)
            VALUES (
                @num, @cus, 'DRAFT',
                CURRENT_TIMESTAMP - interval '1 hour',
                CURRENT_TIMESTAMP + make_interval(hours => @hrs),
                @vt, NULL, NULL, @adm)
            RETURNING agreement_id;
            """, ("num", "FWA_" + tag), ("cus", customerId), ("hrs", effectiveToHours), ("vt", vtId), ("adm", adminId));

        await db.ExecuteAsync("""
            UPDATE public.customer_framework_agreements
            SET status = 'ACTIVE', activated_at = clock_timestamp(), activated_by_account_id = @adm
            WHERE agreement_id = @fa;
            """, ("adm", adminId), ("fa", agreementId));

        return new SeedResult(adminId, vtId, driverId, customerId, agreementId);
    }

    private static async Task<CompletedOrder> CreateAndCompleteFrameworkOrderAsync(
        DisposableDb db,
        SeedResult seed,
        decimal agreedTotal = 350_000m,
        bool stopAtAssigned = false)
    {
        var tag = Guid.NewGuid().ToString("N")[..10];
        var reqId = await db.ScalarLongAsync("""
            INSERT INTO public.transport_requests(
                request_code, customer_id, source_type, request_type, status,
                framework_agreement_id, total_weight_kg, geographic_status)
            VALUES (@code, @cus, 'FIXED_FORM', 'NORMAL', 'DRAFT', @fa, 100, 'IN_AREA')
            RETURNING request_id;
            """, ("code", "REQ_" + tag), ("cus", seed.CustomerId), ("fa", seed.AgreementId));

        var pickupId = await db.ScalarLongAsync("""
            INSERT INTO public.request_stops(
                request_id, stop_type, sequence_number, handling_provider,
                contact_name, contact_phone, address, latitude, longitude, location_confirmed_at)
            VALUES (@req, 'PICKUP', 1, 'COMPANY', 'Sender', '0901112222', '123 Pickup St', 10.77, 106.70, CURRENT_TIMESTAMP)
            RETURNING request_stop_id;
            """, ("req", reqId));

        var deliveryId = await db.ScalarLongAsync("""
            INSERT INTO public.request_stops(
                request_id, stop_type, sequence_number, handling_provider,
                contact_name, contact_phone, address, latitude, longitude, location_confirmed_at)
            VALUES (@req, 'DELIVERY', 2, 'CUSTOMER', 'Receiver', '0902223333', '456 Delivery St', 10.78, 106.71, CURRENT_TIMESTAMP)
            RETURNING request_stop_id;
            """, ("req", reqId));

        var lotId = await db.ScalarLongAsync("""
            INSERT INTO public.cargo_lots(
                request_id, pickup_stop_id, delivery_stop_id, cargo_code, cargo_name,
                quantity, unit, weight_kg, volume_m3)
            VALUES (@req, @ps, @ds, @code, 'Hàng mẫu', 10, 'BOX', 100, NULL)
            RETURNING cargo_lot_id;
            """, ("req", reqId), ("ps", pickupId), ("ds", deliveryId), ("code", "LOT_" + tag));

        await db.ExecuteAsync("UPDATE public.transport_requests SET status = 'PENDING_REVIEW' WHERE request_id = @req;", ("req", reqId));
        await db.ExecuteAsync("""
            UPDATE public.transport_requests
            SET status = 'READY_FOR_DISPATCH',
                approved_at = CURRENT_TIMESTAMP,
                approved_by_account_id = @adm,
                agreed_total_amount = @total,
                pricing_vehicle_type_id = @vt,
                framework_price_basis = '{"version":1}'::jsonb,
                framework_priced_at = CURRENT_TIMESTAMP
            WHERE request_id = @req;
            """, ("req", reqId), ("adm", seed.AdminId), ("total", agreedTotal), ("vt", seed.VehicleTypeId));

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
                'log40-e2e-basis', '{"PolicyVersion":2,"BufferSeconds":1800}'::jsonb, 2)
            RETURNING trip_id;
            """, ("code", "TRP_" + tag), ("req", reqId));

        var workEnd = DateTimeOffset.UtcNow.AddMinutes(-5);
        var actualStart = workEnd.AddMinutes(-25);
        var assignedAt = workEnd.AddMinutes(-35);
        var assignmentId = await db.ScalarLongAsync("""
            INSERT INTO public.trip_assignments(trip_id, driver_id, assigned_at, is_current)
            VALUES (@trip, @drv, @assigned, true)
            RETURNING trip_assignment_id;
            """, ("trip", tripId), ("drv", seed.DriverId), ("assigned", assignedAt));

        await db.ExecuteAsync("UPDATE public.trips SET status = 'ASSIGNED' WHERE trip_id = @trip;", ("trip", tripId));
        await db.ExecuteAsync("SELECT public.log33_sync_fulfillment(@req, @adm, 'assign');", ("req", reqId), ("adm", seed.AdminId));

        if (stopAtAssigned)
        {
            return new CompletedOrder(reqId, pickupId, deliveryId, lotId, tripId, agreedTotal);
        }

        await CompleteTripSqlAsync(db, seed.AdminId, reqId, tripId, assignmentId, pickupId, deliveryId, lotId, actualStart, workEnd);
        return new CompletedOrder(reqId, pickupId, deliveryId, lotId, tripId, agreedTotal);
    }

    private static async Task CompleteTripSqlAsync(
        DisposableDb db,
        long adminId,
        long reqId,
        long tripId,
        long assignmentId,
        long pickupId,
        long deliveryId,
        long lotId,
        DateTimeOffset actualStart,
        DateTimeOffset workEnd)
    {
        var tag = Guid.NewGuid().ToString("N")[..10];
        var pickupTripStopId = await db.ScalarLongAsync("""
            INSERT INTO public.trip_stops(trip_id, request_stop_id, planned_sequence, stop_type, address, latitude, longitude, status)
            VALUES (@trip, @rs, 1, 'PICKUP', '123 Pickup St', 10.77, 106.70, 'PENDING')
            RETURNING trip_stop_id;
            """, ("trip", tripId), ("rs", pickupId));

        await db.ExecuteAsync("""
            INSERT INTO public.stop_cargo_results(trip_stop_id, cargo_lot_id, result_status, expected_quantity, actual_quantity, expected_weight_kg, actual_weight_kg)
            VALUES (@ps, @lot, 'FULL', 10, 10, 100, 100);
            """, ("ps", pickupTripStopId), ("lot", lotId));

        await db.ExecuteAsync("""
            INSERT INTO public.attachments(uploaded_by_account_id, entity_type, entity_id, file_name, storage_path, content_type, file_size_bytes, file_hash)
            VALUES (@adm, 'TRIP_STOP', @ps, 'pickup.jpg', @path, 'image/jpeg', 1024, @hash);
            """, ("adm", adminId), ("ps", pickupTripStopId), ("path", $"/evidence/{tag}/p.jpg"), ("hash", "hp_" + tag));

        await db.ExecuteAsync("""
            UPDATE public.trip_stops SET status = 'COMPLETED', actual_sequence = 1, arrived_at = @arr, completed_at = @done
            WHERE trip_stop_id = @ps;
            """, ("ps", pickupTripStopId), ("arr", actualStart.AddMinutes(5)), ("done", actualStart.AddMinutes(10)));

        var deliveryTripStopId = await db.ScalarLongAsync("""
            INSERT INTO public.trip_stops(trip_id, request_stop_id, planned_sequence, stop_type, address, latitude, longitude, status)
            VALUES (@trip, @rs, 2, 'DELIVERY', '456 Delivery St', 10.78, 106.71, 'PENDING')
            RETURNING trip_stop_id;
            """, ("trip", tripId), ("rs", deliveryId));

        await db.ExecuteAsync("""
            INSERT INTO public.stop_cargo_results(trip_stop_id, cargo_lot_id, result_status, expected_quantity, actual_quantity, expected_weight_kg, actual_weight_kg)
            VALUES (@ds, @lot, 'FULL', 10, 10, 100, 100);
            """, ("ds", deliveryTripStopId), ("lot", lotId));

        await db.ExecuteAsync("""
            INSERT INTO public.attachments(uploaded_by_account_id, entity_type, entity_id, file_name, storage_path, content_type, file_size_bytes, file_hash)
            VALUES (@adm, 'TRIP_STOP', @ds, 'delivery.jpg', @path, 'image/jpeg', 1024, @hash);
            """, ("adm", adminId), ("ds", deliveryTripStopId), ("path", $"/evidence/{tag}/d.jpg"), ("hash", "hd_" + tag));

        await db.ExecuteAsync("""
            UPDATE public.trip_stops SET status = 'COMPLETED', actual_sequence = 2, arrived_at = @arr, completed_at = @done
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
            UPDATE public.trip_assignments SET started_at = @start, ended_at = @end, is_current = false
            WHERE trip_assignment_id = @aid;
            """, ("start", actualStart), ("end", workEnd), ("aid", assignmentId));

        await db.ExecuteAsync("""
            UPDATE public.trips SET status = 'COMPLETED', completed_at = CURRENT_TIMESTAMP, completed_by_account_id = @adm
            WHERE trip_id = @trip;
            """, ("adm", adminId), ("trip", tripId));

        await db.ExecuteAsync("SELECT public.log33_sync_fulfillment(@req, @adm, 'complete');", ("req", reqId), ("adm", adminId));
    }

    [DbUpFact]
    public async Task Manual_settlement_replay_token_isolation_and_command_id_uniqueness()
    {
        using var db = new DisposableDb();
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var seed = await SeedBaseAsync(db);
        var order1 = await CreateAndCompleteFrameworkOrderAsync(db, seed, 350_000m);
        var order2 = await CreateAndCompleteFrameworkOrderAsync(db, seed, 420_000m);

        var commandId = Guid.NewGuid();
        var protector = new TestEmailProtector();

        await using var ctx = db.Db();
        var fulfillment = new RequestFulfillmentService(ctx, clock);
        var queryClient = new VnPayQueryClient(new HttpClient(), VnPayOpts(), clock);
        var gateway = new FinalPaymentGateway(ctx, fulfillment, VnPayOpts(), queryClient, protector, clock);
        var controller = CreateController(ctx, fulfillment, gateway, seed.AdminId);

        // List includes both framework orders with IsFramework = true.
        var listResult = Assert.IsType<OkObjectResult>(await controller.List(null, "waiting", default));
        var listJson = JsonSerializer.SerializeToElement(listResult.Value);
        Assert.Equal(2, listJson.GetArrayLength());
        Assert.All(listJson.EnumerateArray(), item => Assert.True(item.GetProperty("IsFramework").GetBoolean()));

        // Detail works without a per-order contract and requires no PDF for email.
        var detailResult = Assert.IsType<OkObjectResult>(await controller.Detail(order1.RequestId, EmailOpts(), default));
        var detailJson = JsonSerializer.SerializeToElement(detailResult.Value);
        Assert.True(detailJson.GetProperty("canRecordManual").GetBoolean());
        Assert.True(detailJson.GetProperty("canSendEmail").GetBoolean());
        Assert.Equal(0m, detailJson.GetProperty("depositPaid").GetDecimal());
        Assert.Equal(350_000m, detailJson.GetProperty("remaining").GetDecimal());

        var evidence1 = await fulfillment.ReadAsync(order1.RequestId, default);
        Assert.True(evidence1.CanAssessFinalCollection);
        Assert.True(evidence1.FrameworkSettlementReady);

        // Confirm manual payment -> closes order1 automatically.
        var confirm1 = new FinalPaymentsController.Confirm(commandId, null, evidence1.RootRowVersion, evidence1.Basis, null, seed.AgreementId);
        Assert.IsType<NoContentResult>(await controller.Manual(order1.RequestId, confirm1, default));

        var after1 = await fulfillment.ReadAsync(order1.RequestId, default);
        Assert.Equal("CLOSED", after1.RootStatus);

        // Idempotent replay with identical CommandId returns 204 without duplicate payment.
        Assert.IsType<NoContentResult>(await controller.Manual(order1.RequestId, confirm1, default));
        Assert.Equal(1, await db.ScalarLongAsync(
            "SELECT count(*) FROM public.payment_transactions WHERE request_id = @r AND status = 'SUCCESS';",
            ("r", order1.RequestId)));

        // Reusing order1's CommandId against order2 is rejected with ConflictException (uq_final_command).
        var evidence2 = await fulfillment.ReadAsync(order2.RequestId, default);
        var reusedCmd = new FinalPaymentsController.Confirm(commandId, null, evidence2.RootRowVersion, evidence2.Basis, null, seed.AgreementId);
        await Assert.ThrowsAsync<ConflictException>(() => controller.Manual(order2.RequestId, reusedCmd, default));

        // Reusing order1's LOG34 token against order2 (mismatched root) is rejected by Begin.
        var token1 = gateway.LinkToken(new FinalPaymentGateway.Grant(order1.RequestId, null, seed.AdminId, seed.AgreementId));
        var parsed1 = gateway.Parse(token1);
        Assert.NotNull(parsed1);
        await Assert.ThrowsAsync<ConflictException>(() => gateway.Begin(parsed1!, "127.0.0.1", default));
    }

    [DbUpFact]
    public async Task Vnpay_f34_settlement_return_status_querydr_and_post_termination_settlement()
    {
        using var db = new DisposableDb();
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var seed = await SeedBaseAsync(db);
        var order = await CreateAndCompleteFrameworkOrderAsync(db, seed, 500_000m);

        // Terminate the framework agreement AFTER order completion -> settlement MUST still succeed!
        await db.ExecuteAsync("""
            UPDATE public.customer_framework_agreements
            SET status = 'TERMINATED', status_reason = 'Hết nhu cầu hợp tác'
            WHERE agreement_id = @fa;
            """, ("fa", seed.AgreementId));

        var protector = new TestEmailProtector();
        var fakeEmail = new FakeEmailTransport();
        var createdRef = "";

        await using (var ctx = db.Db())
        {
            var fulfillment = new RequestFulfillmentService(ctx, clock);
            var queryClient = new VnPayQueryClient(new HttpClient(), VnPayOpts(), clock);
            var gateway = new FinalPaymentGateway(ctx, fulfillment, VnPayOpts(), queryClient, protector, clock);
            var controller = CreateController(ctx, fulfillment, gateway, seed.AdminId);

            var evidence = await fulfillment.ReadAsync(order.RequestId, default);
            Assert.True(evidence.CanAssessFinalCollection);

            var emailCmd = new FinalPaymentsController.Confirm(Guid.NewGuid(), null, evidence.RootRowVersion, evidence.Basis, null, seed.AgreementId);
            Assert.IsType<NoContentResult>(await controller.Email(order.RequestId, emailCmd, EmailOpts(), fakeEmail, default));
            Assert.NotNull(fakeEmail.LastPaymentUrl);
            Assert.Empty(fakeEmail.LastPayload!.Files);

            var token = Uri.UnescapeDataString(new Uri(fakeEmail.LastPaymentUrl!).Query.Split("token=")[1]);
            var grant = gateway.Parse(token);
            Assert.NotNull(grant);
            var payUrl = await gateway.Begin(grant!, "127.0.0.1", default);
            Assert.Contains("vnp_TxnRef=F34", payUrl);

            createdRef = await db.ScalarStringAsync(
                "SELECT merchant_reference FROM public.payment_transactions WHERE request_id = @r AND contract_id IS NULL;",
                ("r", order.RequestId)) ?? "";
            Assert.StartsWith("F34", createdRef, StringComparison.Ordinal);

            // IPN confirms payment and closes the order automatically.
            var ipn = SignIpn(createdRef, 500_000m, "VNP999001", clock.GetUtcNow());
            var ipnReply = await gateway.Apply(ipn, queried: false, default);
            Assert.Equal("00", ipnReply.RspCode);

            // Duplicate IPN returns idempotent "02".
            var dupReply = await gateway.Apply(ipn, queried: false, default);
            Assert.Equal("02", dupReply.RspCode);

            // Return status reports Success.
            var returnStatus = await gateway.ReadReturnStatus(ipn, default);
            Assert.Equal(PaymentStatus.Success, returnStatus);

            var closed = await fulfillment.ReadAsync(order.RequestId, default);
            Assert.Equal("CLOSED", closed.RootStatus);
        }

        // Second order uses its own agreement that expires after operational completion -> settled via QueryDR.
        var expSeed = await SeedBaseAsync(db, effectiveToHours: 1);
        var order2 = await CreateAndCompleteFrameworkOrderAsync(db, expSeed, 275_000m);
        // Also verify a SUSPENDED agreement order settles cleanly.
        var suspSeed = await SeedBaseAsync(db, effectiveToHours: 48);
        var order3 = await CreateAndCompleteFrameworkOrderAsync(db, suspSeed, 310_000m);
        await db.ExecuteAsync("""
            UPDATE public.customer_framework_agreements
            SET status = 'SUSPENDED', status_reason = 'Tạm ngưng kiểm tra'
            WHERE agreement_id = @fa;
            """, ("fa", suspSeed.AgreementId));
        // Shorten expSeed.effective_to? Wait: trigger blocks shortening active agreement, so test expiry cutoff directly
        // by verifying querydr succeeds against the completed order after effective_to passes (seed with 2-second window).
        var tagExp = Guid.NewGuid().ToString("N")[..8];
        var expCustomerId = await db.ScalarLongAsync("""
            INSERT INTO public.customers(customer_code, customer_name, customer_type, phone, email, email_verified_at, is_active, is_regular)
            VALUES (@code, 'Khách hết hạn E2E', 'BUSINESS', @phone, @email, CURRENT_TIMESTAMP, true, true)
            RETURNING customer_id;
            """, ("code", "CUSEXP_" + tagExp), ("phone", $"07{Interlocked.Increment(ref s_phoneSeq):D8}"), ("email", $"exp_{tagExp}@example.invalid"));
        var expFaId = await db.ScalarLongAsync("""
            INSERT INTO public.customer_framework_agreements(
                agreement_number, customer_id, status, effective_from, effective_to, default_vehicle_type_id, activated_at, activated_by_account_id, created_by_account_id)
            VALUES (
                @num, @cus, 'DRAFT',
                CURRENT_TIMESTAMP - interval '1 hour',
                CURRENT_TIMESTAMP + interval '3 seconds',
                @vt, NULL, NULL, @adm)
            RETURNING agreement_id;
            """, ("num", "FWAEXP_" + tagExp), ("cus", expCustomerId), ("vt", expSeed.VehicleTypeId), ("adm", expSeed.AdminId));
        await db.ExecuteAsync("""
            UPDATE public.customer_framework_agreements
            SET status = 'ACTIVE', activated_at = clock_timestamp(), activated_by_account_id = @adm
            WHERE agreement_id = @fa;
            """, ("adm", expSeed.AdminId), ("fa", expFaId));
        var expOrderSeed = new SeedResult(expSeed.AdminId, expSeed.VehicleTypeId, expSeed.DriverId, expCustomerId, expFaId);
        var orderExp = await CreateAndCompleteFrameworkOrderAsync(db, expOrderSeed, 275_000m);
        await Task.Delay(3200);
        await db.ExecuteAsync("UPDATE public.customer_framework_agreements SET status = 'EXPIRED' WHERE agreement_id = @fa;", ("fa", expFaId));

        var queryRef = "";
        await using (var ctx = db.Db())
        {
            var fulfillment = new RequestFulfillmentService(ctx, clock);
            var queryHandler = new FakeQueryHandler(_ => SignQueryResponse(queryRef, 275_000m, "VNP999002", clock.GetUtcNow()));
            var queryClient = new VnPayQueryClient(new HttpClient(queryHandler), VnPayOpts(), clock);
            var gateway = new FinalPaymentGateway(ctx, fulfillment, VnPayOpts(), queryClient, protector, clock);

            var grant = new FinalPaymentGateway.Grant(orderExp.RequestId, null, expOrderSeed.AdminId, expFaId);
            await gateway.Begin(grant, "127.0.0.1", default);
            queryRef = await db.ScalarStringAsync(
                "SELECT merchant_reference FROM public.payment_transactions WHERE request_id = @r AND contract_id IS NULL;",
                ("r", orderExp.RequestId)) ?? "";

            await gateway.ReconcileForRequest(orderExp.RequestId, default);

            var closed2 = await fulfillment.ReadAsync(orderExp.RequestId, default);
            Assert.Equal("CLOSED", closed2.RootStatus);

            // Settle SUSPENDED agreement order manually.
            var controller = CreateController(ctx, fulfillment, gateway, suspSeed.AdminId);
            var suspEv = await fulfillment.ReadAsync(order3.RequestId, default);
            Assert.True(suspEv.CanAssessFinalCollection);
            Assert.IsType<NoContentResult>(await controller.Manual(
                order3.RequestId,
                new FinalPaymentsController.Confirm(Guid.NewGuid(), null, suspEv.RootRowVersion, suspEv.Basis, null, suspSeed.AgreementId),
                default));
            Assert.Equal("CLOSED", (await fulfillment.ReadAsync(order3.RequestId, default)).RootStatus);
        }
        Assert.True(order2.RequestId > 0);
    }

    [DbUpFact]
    public async Task Manual_vs_late_vnpay_ipn_records_provider_event_and_race_d4_returns_99_then_reconciles_once()
    {
        using var db = new DisposableDb();
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var seed = await SeedBaseAsync(db);
        var order1 = await CreateAndCompleteFrameworkOrderAsync(db, seed, 300_000m);
        var order2 = await CreateAndCompleteFrameworkOrderAsync(db, seed, 450_000m);
        var protector = new TestEmailProtector();

        // Part A: Manual settlement wins, late VNPay IPN records MANUAL_FINAL_PAYMENT provider event cleanly.
        string ref1;
        await using (var ctx = db.Db())
        {
            var fulfillment = new RequestFulfillmentService(ctx, clock);
            var gateway = new FinalPaymentGateway(ctx, fulfillment, VnPayOpts(), new VnPayQueryClient(new HttpClient(), VnPayOpts(), clock), protector, clock);
            var controller = CreateController(ctx, fulfillment, gateway, seed.AdminId);

            await gateway.Begin(new FinalPaymentGateway.Grant(order1.RequestId, null, seed.AdminId, seed.AgreementId), "127.0.0.1", default);
            ref1 = await db.ScalarStringAsync("SELECT merchant_reference FROM public.payment_transactions WHERE request_id = @r;", ("r", order1.RequestId)) ?? "";

            // While VNPay transaction is PENDING, Manual confirmation MUST be blocked (P1044 -> ConflictException) and Detail reports canRecordManual = false.
            var detailPending = Assert.IsType<OkObjectResult>(await controller.Detail(order1.RequestId, EmailOpts(), default));
            Assert.False(JsonSerializer.SerializeToElement(detailPending.Value).GetProperty("canRecordManual").GetBoolean());
            var ev = await fulfillment.ReadAsync(order1.RequestId, default);
            await Assert.ThrowsAsync<ConflictException>(() => controller.Manual(
                order1.RequestId,
                new FinalPaymentsController.Confirm(Guid.NewGuid(), null, ev.RootRowVersion, ev.Basis, null, seed.AgreementId),
                default));

            // Once the VNPay attempt expires, Manual settlement succeeds and closes the order.
            clock.Advance(TimeSpan.FromMinutes(16));
            var expired = Assert.IsType<OkObjectResult>(await controller.Detail(order1.RequestId, EmailOpts(), default));
            var detail = JsonSerializer.SerializeToElement(expired.Value);
            Assert.True(detail.GetProperty("canRecordManual").GetBoolean());
            var attemptId = detail.GetProperty("outsidePaymentAttemptId").GetInt64();
            var evAfterExpire = await fulfillment.ReadAsync(order1.RequestId, default);
            var manualCmd = new FinalPaymentsController.Confirm(Guid.NewGuid(), null, evAfterExpire.RootRowVersion, evAfterExpire.Basis, null, seed.AgreementId);
            await Assert.ThrowsAsync<ConflictException>(() => controller.Manual(order1.RequestId, manualCmd, default));
            manualCmd = manualCmd with { OutsidePaymentAttemptId = attemptId };
            Assert.IsType<NoContentResult>(await controller.Manual(order1.RequestId, manualCmd, default));
            Assert.IsType<NoContentResult>(await controller.Manual(order1.RequestId, manualCmd, default));
            Assert.Equal("EXPIRED", await db.ScalarStringAsync("SELECT status FROM public.payment_transactions WHERE payment_transaction_id=@id;", ("id", attemptId)));

            var lateIpn = SignIpn(ref1, 300_000m, "VNPLATE01", clock.GetUtcNow());
            var lateReply = await gateway.Apply(lateIpn, queried: false, default);
            Assert.Equal("00", lateReply.RspCode);

            var events = await gateway.ReadManualSettlementEventsForRequest(order1.RequestId, default);
            Assert.Single(events);
            Assert.True(events[0].ProviderCollected);
            Assert.Equal("VNPLATE01", events[0].ProviderReference);
        }

        // Part B: Race D4 at gateway level — direct SQL holds payment row FOR UPDATE; FinalPaymentGateway.Apply hits NOWAIT (55P03) -> "99",
        // then after releasing SQL lock, ReconcileForRequest succeeds and closes order2 exactly once.
        string ref2;
        long payment2Id;
        await using (var ctx = db.Db())
        {
            var fulfillment = new RequestFulfillmentService(ctx, clock);
            var gateway = new FinalPaymentGateway(ctx, fulfillment, VnPayOpts(), new VnPayQueryClient(new HttpClient(), VnPayOpts(), clock), protector, clock);
            await gateway.Begin(new FinalPaymentGateway.Grant(order2.RequestId, null, seed.AdminId, seed.AgreementId), "127.0.0.1", default);
            ref2 = await db.ScalarStringAsync("SELECT merchant_reference FROM public.payment_transactions WHERE request_id = @r;", ("r", order2.RequestId)) ?? "";
            payment2Id = await db.ScalarLongAsync("SELECT payment_transaction_id FROM public.payment_transactions WHERE request_id = @r;", ("r", order2.RequestId));
        }

        await using (var sqlConn = await db.OpenAsync())
        await using (var sqlTx = await sqlConn.BeginTransactionAsync())
        {
            await using (var lockCmd = new NpgsqlCommand(
                "SELECT 1 FROM public.payment_transactions WHERE payment_transaction_id = @pid FOR UPDATE;", sqlConn, sqlTx))
            {
                lockCmd.Parameters.AddWithValue("pid", payment2Id);
                await lockCmd.ExecuteScalarAsync();
            }

            await using var gatewayCtx = db.Db();
            var fulfillment = new RequestFulfillmentService(gatewayCtx, clock);
            var gateway = new FinalPaymentGateway(gatewayCtx, fulfillment, VnPayOpts(), new VnPayQueryClient(new HttpClient(), VnPayOpts(), clock), protector, clock);
            var ipn = SignIpn(ref2, 450_000m, "VNPD40001", clock.GetUtcNow());
            var contentionReply = await gateway.Apply(ipn, queried: false, default);
            Assert.Equal("99", contentionReply.RspCode);

            await sqlTx.RollbackAsync();
        }

        await using (var retryCtx = db.Db())
        {
            var fulfillment = new RequestFulfillmentService(retryCtx, clock);
            var handler = new FakeQueryHandler(_ => SignQueryResponse(ref2, 450_000m, "VNPD40001", clock.GetUtcNow()));
            var gateway = new FinalPaymentGateway(retryCtx, fulfillment, VnPayOpts(), new VnPayQueryClient(new HttpClient(handler), VnPayOpts(), clock), protector, clock);
            await gateway.ReconcileForRequest(order2.RequestId, default);

            var closed = await fulfillment.ReadAsync(order2.RequestId, default);
            Assert.Equal("CLOSED", closed.RootStatus);
        }

        Assert.Equal(1, await db.ScalarLongAsync(
            "SELECT count(*) FROM public.payment_transactions WHERE request_id = @r AND status = 'SUCCESS';",
            ("r", order2.RequestId)));
    }

    [DbUpFact]
    public async Task Wave1_ManualAfterExpiredVnPay_AllowsQueryDrAndPagesOver20ExpiredAttempts()
    {
        using var db = new DisposableDb();
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var seed = await SeedBaseAsync(db);
        var order = await CreateAndCompleteFrameworkOrderAsync(db, seed, 320_000m);
        var protector = new TestEmailProtector();

        // Seed 21 historical EXPIRED VNPay attempts and create the 22nd via gateway.Begin on the same Framework order.
        var refs = new List<string>();
        var ids = new List<long>();
        await using (var ctx = db.Db())
        {
            var fulfillment = new RequestFulfillmentService(ctx, clock);
            var gateway = new FinalPaymentGateway(ctx, fulfillment, VnPayOpts(), new VnPayQueryClient(new HttpClient(), VnPayOpts(), clock), protector, clock);
            var controller = CreateController(ctx, fulfillment, gateway, seed.AdminId);

            await gateway.Begin(new FinalPaymentGateway.Grant(order.RequestId, null, seed.AdminId, seed.AgreementId), "127.0.0.1", default);
            var row22 = await ctx.PaymentTransactions.AsNoTracking()
                .Where(p => p.RequestId == order.RequestId && p.Status == PaymentStatus.Pending)
                .SingleAsync();

            for (var i = 0; i < 21; i++)
            {
                var txnRef = $"F34WAVE1EXP{i:D2}" + Guid.NewGuid().ToString("N")[..12];
                var createdAt = clock.GetUtcNow().AddHours(-10).AddMinutes(i * 20);
                var expiresAt = createdAt.AddMinutes(15);
                var paymentId = await db.ScalarLongAsync("""
                    INSERT INTO public.payment_transactions(
                        request_id, purpose, provider, status, expected_amount,
                        merchant_reference, gateway_created_at, gateway_expires_at,
                        gateway_ip, payment_url, collection_requested_by, created_at, updated_at)
                    VALUES (
                        @r, 'FINAL_PAYMENT', 'VNPAY_SANDBOX', 'EXPIRED', 320000,
                        @ref, @gc, @ge,
                        '127.0.0.1', 'https://example.invalid/pay', @admin, @gc, @ge)
                    RETURNING payment_transaction_id;
                    """,
                    ("r", order.RequestId),
                    ("ref", txnRef),
                    ("gc", createdAt),
                    ("ge", expiresAt),
                    ("admin", seed.AdminId));
                refs.Add(txnRef);
                ids.Add(paymentId);
            }

            refs.Add(row22.MerchantReference!);
            ids.Add(row22.Id);

            // While the 22nd attempt is unexpired PENDING, Manual must stay blocked.
            var detailPending = Assert.IsType<OkObjectResult>(await controller.Detail(order.RequestId, EmailOpts(), default));
            Assert.False(JsonSerializer.SerializeToElement(detailPending.Value).GetProperty("canRecordManual").GetBoolean());
            var evPending = await fulfillment.ReadAsync(order.RequestId, default);
            await Assert.ThrowsAsync<ConflictException>(() => controller.Manual(
                order.RequestId,
                new FinalPaymentsController.Confirm(
                    Guid.NewGuid(),
                    null,
                    evPending.RootRowVersion,
                    evPending.Basis,
                    FrameworkAgreementId: seed.AgreementId,
                    OutsidePaymentAttemptId: ids[^1]),
                default));

            // Advance past expiry of attempt 22 and record Manual settlement closing the order.
            clock.Advance(TimeSpan.FromMinutes(16));
            var detailExpired = Assert.IsType<OkObjectResult>(await controller.Detail(order.RequestId, EmailOpts(), default));
            var expiredJson = JsonSerializer.SerializeToElement(detailExpired.Value);
            Assert.True(expiredJson.GetProperty("canRecordManual").GetBoolean());
            var evAfter = await fulfillment.ReadAsync(order.RequestId, default);
            Assert.IsType<NoContentResult>(await controller.Manual(
                order.RequestId,
                new FinalPaymentsController.Confirm(
                    Guid.NewGuid(),
                    null,
                    evAfter.RootRowVersion,
                    evAfter.Basis,
                    FrameworkAgreementId: seed.AgreementId,
                    OutsidePaymentAttemptId: ids[^1]),
                default));

            // Post-manual Detail must still allow checking VNPay because expired attempts lack QueryDR events.
            var detailClosed = Assert.IsType<OkObjectResult>(await controller.Detail(order.RequestId, EmailOpts(), default));
            Assert.True(JsonSerializer.SerializeToElement(detailClosed.Value).GetProperty("canCheckVnPay").GetBoolean());
        }

        // First attempt throws (HTTP 500), attempts 2..21 report unpaid (status "02"), and 22nd reports paid ("00").
        var paidRef = refs[21];
        var failingRef = refs[0];
        var queriedRefs = new List<string>();
        await using (var ctx = db.Db())
        {
            var fulfillment = new RequestFulfillmentService(ctx, clock);
            var handler = new FakeQueryHandler(req =>
            {
                var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(body)!;
                var txnRef = parsed["vnp_TxnRef"];
                queriedRefs.Add(txnRef);
                if (txnRef == failingRef)
                {
                    return new Dictionary<string, string> { ["vnp_ResponseCode"] = "99" };
                }
                if (txnRef == paidRef)
                {
                    return SignQueryResponse(paidRef, 320_000m, "VNPWAVE1PAID22", clock.GetUtcNow());
                }
                return SignQueryResponse(txnRef, 320_000m, "VNPUNPAID", clock.GetUtcNow(), responseCode: "00", transactionStatus: "02");
            });
            var gateway = new FinalPaymentGateway(ctx, fulfillment, VnPayOpts(), new VnPayQueryClient(new HttpClient(handler), VnPayOpts(), clock), protector, clock);

            // Must throw ConflictException summarizing failure(s), yet still page through to attempt 22!
            await Assert.ThrowsAsync<ConflictException>(() => gateway.ReconcileForRequest(order.RequestId, default));
            Assert.Contains(paidRef, queriedRefs);
            Assert.Equal(22, queriedRefs.Distinct().Count());

            var events = await gateway.ReadManualSettlementEventsForRequest(order.RequestId, default);
            var paidEvent = Assert.Single(events, e => e.PaymentId == ids[21]);
            Assert.True(paidEvent.ProviderCollected);
            Assert.Equal("VNPWAVE1PAID22", paidEvent.ProviderReference);
        }

        // Only 1 SUCCESS row (the MANUAL settlement) exists in DB.
        Assert.Equal(1, await db.ScalarLongAsync(
            "SELECT count(*) FROM public.payment_transactions WHERE request_id = @r AND status = 'SUCCESS';",
            ("r", order.RequestId)));
        Assert.Equal("MANUAL", await db.ScalarStringAsync(
            "SELECT provider FROM public.payment_transactions WHERE request_id = @r AND status = 'SUCCESS';",
            ("r", order.RequestId)));

        // Re-running reconcile when remaining attempt 1 now returns unpaid completes idempotently and clears canCheckVnPay.
        await using (var ctx = db.Db())
        {
            var fulfillment = new RequestFulfillmentService(ctx, clock);
            var handler = new FakeQueryHandler(req =>
            {
                var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(body)!;
                return SignQueryResponse(parsed["vnp_TxnRef"], 320_000m, "VNPUNPAIDRETRY", clock.GetUtcNow(), responseCode: "00", transactionStatus: "02");
            });
            var gateway = new FinalPaymentGateway(ctx, fulfillment, VnPayOpts(), new VnPayQueryClient(new HttpClient(handler), VnPayOpts(), clock), protector, clock);
            var controller = CreateController(ctx, fulfillment, gateway, seed.AdminId);

            await gateway.ReconcileForRequest(order.RequestId, default);
            var detailFinal = Assert.IsType<OkObjectResult>(await controller.Detail(order.RequestId, EmailOpts(), default));
            Assert.False(JsonSerializer.SerializeToElement(detailFinal.Value).GetProperty("canCheckVnPay").GetBoolean());
        }
    }

    [DbUpFact]
    public async Task Wave2_ManualAfterExpiredVnPay_NonterminalQueryDr01_KeepsAttemptCheckableUntilTerminalResult()
    {
        using var db = new DisposableDb();
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var seed = await SeedBaseAsync(db);
        var order = await CreateAndCompleteFrameworkOrderAsync(db, seed, 280_000m);
        var protector = new TestEmailProtector();

        string txnRef;
        long paymentId;
        await using (var ctx = db.Db())
        {
            var fulfillment = new RequestFulfillmentService(ctx, clock);
            var gateway = new FinalPaymentGateway(ctx, fulfillment, VnPayOpts(), new VnPayQueryClient(new HttpClient(), VnPayOpts(), clock), protector, clock);
            var controller = CreateController(ctx, fulfillment, gateway, seed.AdminId);

            await gateway.Begin(new FinalPaymentGateway.Grant(order.RequestId, null, seed.AdminId, seed.AgreementId), "127.0.0.1", default);
            var attempt = await ctx.PaymentTransactions.AsNoTracking()
                .Where(p => p.RequestId == order.RequestId && p.Status == PaymentStatus.Pending)
                .SingleAsync();
            txnRef = attempt.MerchantReference!;
            paymentId = attempt.Id;

            clock.Advance(TimeSpan.FromMinutes(16));
            var ev = await fulfillment.ReadAsync(order.RequestId, default);
            Assert.IsType<NoContentResult>(await controller.Manual(
                order.RequestId,
                new FinalPaymentsController.Confirm(
                    Guid.NewGuid(),
                    null,
                    ev.RootRowVersion,
                    ev.Basis,
                    FrameworkAgreementId: seed.AgreementId,
                    OutsidePaymentAttemptId: paymentId),
                default));
            Assert.Equal("CLOSED", (await fulfillment.ReadAsync(order.RequestId, default)).RootStatus);
        }

        // First QueryDR returns nonterminal transaction status "01" (processing/incomplete).
        var queriedCount = 0;
        var currentStatus = "01";
        var currentProviderNo = "VNPPROCESSING01";
        await using (var ctx = db.Db())
        {
            var fulfillment = new RequestFulfillmentService(ctx, clock);
            var handler = new FakeQueryHandler(_ =>
            {
                queriedCount++;
                return SignQueryResponse(txnRef, 280_000m, currentProviderNo, clock.GetUtcNow(), responseCode: "00", transactionStatus: currentStatus);
            });
            var gateway = new FinalPaymentGateway(ctx, fulfillment, VnPayOpts(), new VnPayQueryClient(new HttpClient(handler), VnPayOpts(), clock), protector, clock);
            var controller = CreateController(ctx, fulfillment, gateway, seed.AdminId);

            await gateway.ReconcileForRequest(order.RequestId, default);
            Assert.Equal(1, queriedCount);

            var eventsAfterPending = await gateway.ReadManualSettlementEventsForRequest(order.RequestId, default);
            var pendingEvent = Assert.Single(eventsAfterPending);
            Assert.Equal(paymentId, pendingEvent.PaymentId);
            Assert.Equal("01", pendingEvent.TransactionStatus);
            Assert.False(pendingEvent.ProviderCollected);

            var detailAfterPending = Assert.IsType<OkObjectResult>(await controller.Detail(order.RequestId, EmailOpts(), default));
            Assert.True(JsonSerializer.SerializeToElement(detailAfterPending.Value).GetProperty("canCheckVnPay").GetBoolean());

            // Second QueryDR returns terminal success "00"/"00" with provider reference.
            currentStatus = "00";
            currentProviderNo = "VNPLATE01TO00";
            await gateway.ReconcileForRequest(order.RequestId, default);
            Assert.Equal(2, queriedCount);

            var eventsAfterPaid = await gateway.ReadManualSettlementEventsForRequest(order.RequestId, default);
            Assert.Equal(2, eventsAfterPaid.Count);
            var collectedEvent = Assert.Single(eventsAfterPaid, e => e.ProviderCollected);
            Assert.Equal(paymentId, collectedEvent.PaymentId);
            Assert.Equal("VNPLATE01TO00", collectedEvent.ProviderReference);

            var detailAfterPaid = Assert.IsType<OkObjectResult>(await controller.Detail(order.RequestId, EmailOpts(), default));
            Assert.False(JsonSerializer.SerializeToElement(detailAfterPaid.Value).GetProperty("canCheckVnPay").GetBoolean());

            // Third reconcile skips the already terminally reconciled attempt.
            await gateway.ReconcileForRequest(order.RequestId, default);
            Assert.Equal(2, queriedCount);
        }
    }
}
