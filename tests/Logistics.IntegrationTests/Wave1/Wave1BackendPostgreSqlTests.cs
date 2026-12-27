using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Logistics.Api.Quotations;
using Logistics.Application.AiAssistant;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Contracts;
using Logistics.Application.Customers;
using Logistics.Application.Geospatial;
using Logistics.Application.Staff;
using Logistics.Application.Trips;
using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.AiAssistant;
using Logistics.Infrastructure.AiAssistant.Mcp;
using Logistics.Infrastructure.Authentication;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Customers;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.TransportRequests;
using Logistics.Infrastructure.Trips;
using Logistics.IntegrationTests.AiAssistant;
using Logistics.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Logistics.IntegrationTests.Wave1;

public sealed class Wave1BackendPostgreSqlTests
{
    private const string TmnCode = "WAVE1TMN";
    private const string HashSecret = "WAVE1SUPERSECRETHASHKEY1234567890ABCDEF";
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = now.ToUniversalTime();
        public override DateTimeOffset GetUtcNow() => Current.ToUniversalTime();
    }

    private sealed class FakeRouting : IRoutingService
    {
        public Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> coordinates, CancellationToken ct) =>
            Task.FromResult(new RouteCalculationResult(
                Math.Max(1000, (coordinates.Count - 1) * 1000),
                Math.Max(60, (coordinates.Count - 1) * 60),
                coordinates)
            {
                Legs = Enumerable.Range(1, Math.Max(1, coordinates.Count - 1))
                    .Select(_ => new RouteLegResult(1000, 60))
                    .ToArray()
            });
    }

    private sealed class FakeArea : IServiceAreaValidator
    {
        public ServiceAreaResult Validate(GeoCoordinate coordinate) => new(coordinate, true, null, "wave1");
    }

    private sealed class FakeMatrix : IRouteCostMatrixService
    {
        public Task<RouteCostMatrix> GetAsync(IReadOnlyList<GeoCoordinate> points, CancellationToken ct)
        {
            double?[][] grid = Enumerable.Range(0, points.Count)
                .Select(i => Enumerable.Range(0, points.Count).Select(j => (double?)(i == j ? 0 : 1000)).ToArray())
                .ToArray();
            return Task.FromResult(new RouteCostMatrix(grid, grid));
        }
    }

    private sealed class FakeGeocoder : IGeocodingService
    {
        public Task<IReadOnlyList<GeocodingResult>> GeocodeAsync(string address, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<GeocodingResult>>([]);
    }

    private sealed class NoEmail : Logistics.Application.Abstractions.Email.IEmailSender
    {
        public Task SendAsync(string recipientEmail, string subject, string htmlBody, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Email forbidden in Wave 1 tests.");
    }

    private sealed class FakeProtector : IContractEmailProtector
    {
        public string Protect(string value) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(value));
        public string Unprotect(string value) => System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(value));
    }

    private sealed class QueryHandler(Func<Dictionary<string, string>, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(body)!;
            return handler(parsed);
        }
    }

    private sealed class FaultOnceCommandInterceptor(Func<string, bool> match, string message) : DbCommandInterceptor
    {
        private int _fired;

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (match(command.CommandText) && Interlocked.CompareExchange(ref _fired, 1, 0) == 0)
            {
                throw new InvalidOperationException(message);
            }

            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (match(command.CommandText) && Interlocked.CompareExchange(ref _fired, 1, 0) == 0)
            {
                throw new InvalidOperationException(message);
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed record Actor(long? AccountId, AccountRole? Role = AccountRole.Admin) : IStaffWorkflowActor;

    private static LogisticsDbContext CreateDb(string connectionString, params DbCommandInterceptor[] interceptors)
    {
        var builder = new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(connectionString);
        if (interceptors.Length > 0)
        {
            builder.AddInterceptors(interceptors);
        }

        return new LogisticsDbContext(builder.Options);
    }

    private static async Task<long> ExecScalarLongAsync(string connStr, string sql, params (string Name, object Value)[] args)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private static async Task ExecAsync(string connStr, string sql, params (string Name, object Value)[] args)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        await cmd.ExecuteNonQueryAsync();
    }

    private static IOptions<VnPayOptions> VnPayOpts(bool ready = true) => Options.Create(ready
        ? new VnPayOptions
        {
            TmnCode = TmnCode,
            HashSecret = HashSecret,
            PaymentUrl = "https://example.invalid/pay",
            QueryUrl = "https://example.invalid/query",
            ReturnUrl = "https://example.invalid/return",
            QueryIpAddress = "127.0.0.1"
        }
        : new VnPayOptions());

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

    [Fact]
    public async Task DepositExpiryWorker_ExitsCleanlyOnCancellation()
    {
        var services = new ServiceCollection();
        services.AddScoped<IDepositPaymentService>(_ => new FailingDepositService());
        using var provider = services.BuildServiceProvider();
        var worker = new DepositExpiryWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new DepositExpiryOptions { Enabled = true, PollSeconds = 60 }),
            NullLogger<DepositExpiryWorker>.Instance);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await worker.StartAsync(cts.Token);
        await Task.Delay(120);
        await worker.StopAsync(CancellationToken.None);
    }

    private sealed class FailingDepositService : IDepositPaymentService
    {
        public Task<Logistics.Application.Contracts.PublicDepositPage?> ReadPublicAsync(string token, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<Logistics.Application.Contracts.DepositPaymentRedirect> BeginAsync(string token, string ipAddress, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<Logistics.Application.Contracts.DepositCallbackResult> ProcessIpnAsync(IReadOnlyDictionary<string, string> fields, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<Logistics.Application.Contracts.PublicDepositPage?> ReadReturnAsync(IReadOnlyDictionary<string, string> fields, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<Logistics.Application.Contracts.ContractDepositState> CheckResultAsync(long contractId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<int> ExpireDueAsync(CancellationToken ct) => Task.FromException<int>(new OperationCanceledException(ct));
    }

    [DbUpFact]
    public async Task W1_1_TripPlanning_EnforcesHeavyVehicleNightOnlyAcrossAllEntryPoints()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase();
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var connStr = owned.ConnectionString;

        var now = new DateTimeOffset(2099, 2, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new MutableClock(now);
        var monday = new DateOnly(2099, 2, 2);

        var adminId = await ExecScalarLongAsync(connStr,
            "INSERT INTO accounts(username,password_hash,role,status,must_change_password) VALUES ('w1admin',repeat('x',60),'ADMIN','ACTIVE',false) RETURNING account_id;");
        var vtHeavy = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3,is_active) VALUES ('HEAVY_2500','Xe 2.5T',2500.000,10,true) RETURNING vehicle_type_id;");
        var vtEdgeLight = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3,is_active) VALUES ('LIGHT_2499','Xe 2499kg',2499.999,10,true) RETURNING vehicle_type_id;");
        var vtFallback = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3,is_active) VALUES ('  truck_2_5t  ','Xe Fallback',1000.000,10,true) RETURNING vehicle_type_id;");

        async Task<long> SeedDriverAsync(string code, long vtId)
        {
            var acc = await ExecScalarLongAsync(connStr,
                "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES (@u,repeat('x',60),'DRIVER','ACTIVE',false) RETURNING account_id;",
                ("u", code));
            return await ExecScalarLongAsync(connStr,
                "INSERT INTO public.drivers(account_id,driver_code,full_name,phone,email,license_number,license_expires_at,vehicle_type_id,employment_status,hired_at) VALUES (@a,@c,@n,@p,@e,@l,DATE '2100-01-01',@v,'ACTIVE',DATE '2099-01-01') RETURNING driver_id;",
                ("a", acc), ("c", code), ("n", "Tài xế " + code), ("p", "0901" + code[^6..]), ("e", code.ToLowerInvariant() + "@example.invalid"), ("l", "012345" + code[^6..]), ("v", vtId));
        }

        var dHeavy = await SeedDriverAsync("DRV000101", vtHeavy);
        var dLight = await SeedDriverAsync("DRV000102", vtEdgeLight);
        var dFallback = await SeedDriverAsync("DRV000103", vtFallback);
        var dNoShift = await SeedDriverAsync("DRV000104", vtHeavy);

        var schedId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.work_schedules(schedule_code,period_start,period_end,status,published_at) VALUES ('WS-W11',@w,@wend,'PUBLISHED',@t) RETURNING work_schedule_id;",
            ("w", monday), ("wend", monday.AddDays(6)), ("t", now));

        DateTimeOffset Vn(DateOnly d, int hour) => new(d.ToDateTime(new TimeOnly(hour, 0)), VietnamOffset);

        async Task AddShiftAsync(long driverId, string shiftType, DateTimeOffset start, DateTimeOffset end)
        {
            await ExecAsync(connStr,
                "INSERT INTO work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at) VALUES (@s,@d,'SHIFT',@st,@b,@e);",
                ("s", schedId), ("d", driverId), ("st", shiftType), ("b", start.ToUniversalTime()), ("e", end.ToUniversalTime()));
        }

        // Seed illegal daytime shifts directly in DB to simulate legacy data before rule enforcement.
        await AddShiftAsync(dHeavy, "MORNING", Vn(monday, 6), Vn(monday, 14));
        await AddShiftAsync(dHeavy, "AFTERNOON", Vn(monday.AddDays(1), 14), Vn(monday.AddDays(1), 22));
        await AddShiftAsync(dHeavy, "NIGHT", Vn(monday.AddDays(2), 22), Vn(monday.AddDays(3), 6));
        await AddShiftAsync(dLight, "MORNING", Vn(monday, 6), Vn(monday, 14));
        await AddShiftAsync(dFallback, "MORNING", Vn(monday, 6), Vn(monday, 14));

        var customerId = await ExecScalarLongAsync(connStr,
            "INSERT INTO customers(customer_code,customer_name,customer_type,phone,email,email_verified_at) VALUES ('CW11','Khách W1-1','INDIVIDUAL','0901999888','w11@example.invalid',@t) RETURNING customer_id;",
            ("t", now));
        var reqId = await ExecScalarLongAsync(connStr,
            "INSERT INTO transport_requests(request_code,customer_id,request_type,source_type,status,total_weight_kg,total_volume_m3,created_by_account_id,approved_at,approved_by_account_id) VALUES ('REQ-W11',@c,'NORMAL','MANUAL','APPROVED',500,0,@a,@t,@a) RETURNING request_id;",
            ("c", customerId), ("a", adminId), ("t", now));
        var pickupId = await ExecScalarLongAsync(connStr,
            "INSERT INTO request_stops(request_id,stop_type,sequence_number,handling_provider,contact_name,contact_phone,address,latitude,longitude,location_confirmed_at) VALUES (@r,'PICKUP',1,'CUSTOMER','Nguyen Van A','0901234567','123 Pickup Street, HCMC',10.77,106.69,@t) RETURNING request_stop_id;",
            ("r", reqId), ("t", now));
        var deliveryId = await ExecScalarLongAsync(connStr,
            "INSERT INTO request_stops(request_id,stop_type,sequence_number,handling_provider,contact_name,contact_phone,address,latitude,longitude,location_confirmed_at) VALUES (@r,'DELIVERY',2,'CUSTOMER','Nguyen Van B','0901234568','456 Delivery Street, HCMC',10.78,106.70,@t) RETURNING request_stop_id;",
            ("r", reqId), ("t", now));
        await ExecAsync(connStr,
            "INSERT INTO cargo_lots(request_id,pickup_stop_id,delivery_stop_id,cargo_code,cargo_name,quantity,unit,weight_kg,volume_m3) VALUES (@r,@p,@d,'LOT1','Hàng',10,'thùng',500,NULL);",
            ("r", reqId), ("p", pickupId), ("d", deliveryId));

        // Seed active contract + paid deposit so dispatch authorization passes.
        var pricingId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.pricing_rules(rule_code,price_per_kg,effective_from) VALUES ('PR-W11',2000,@t) RETURNING pricing_rule_id;",
            ("t", now));
        var quoteId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.quotations(quotation_number,request_id,pricing_rule_id,version_number,subtotal_amount,total_amount,valid_until,status,created_by_account_id) VALUES ('QT-W11',@r,@pr,1,1000000,1000000,@v,'DRAFT',@a) RETURNING quotation_id;",
            ("r", reqId), ("pr", pricingId), ("v", now.AddDays(7)), ("a", adminId));
        await ExecAsync(connStr,
            "INSERT INTO public.quotation_charge_items(quotation_id,charge_type,description,quantity,unit_price,amount,sequence_number) VALUES (@q,'ADJUSTMENT','W11 fixture',1,1000000,1000000,1);",
            ("q", quoteId));
        await ExecAsync(connStr, "UPDATE public.quotations SET status='ACCEPTED' WHERE quotation_id=@q;", ("q", quoteId));
        var contractId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.contracts(contract_number,request_id,quotation_id,version_number,customer_snapshot,total_amount,deposit_percentage,deposit_amount,remaining_amount,status,created_by_account_id) VALUES ('CT-W11',@r,@q,1,'{\"fixture\":true}'::jsonb,1000000,30,300000,700000,'DRAFT',@a) RETURNING contract_id;",
            ("r", reqId), ("q", quoteId), ("a", adminId));
        await ActivateContractWithEvidenceAsync(connStr, reqId, contractId, adminId, now, now.AddDays(2));
        await ExecAsync(connStr,
            "INSERT INTO public.payment_transactions(contract_id,purpose,provider,merchant_reference,provider_reference,gateway_created_at,gateway_expires_at,gateway_ip,payment_url,status,expected_amount,paid_amount,amount_comparison_status,paid_at,created_at,updated_at) VALUES (@c,'DEPOSIT','VNPAY_SANDBOX','W11DEPREF','VNPW11DEP',@gc,@ge,'127.0.0.1','https://example.invalid/pay','SUCCESS',300000,300000,'EXACT',@t,@t,@t);",
            ("c", contractId), ("gc", now.AddMinutes(-5)), ("ge", now.AddMinutes(10)), ("t", now));
        await ExecAsync(connStr,
            "UPDATE public.transport_requests SET status='READY_FOR_DISPATCH' WHERE request_id=@r;",
            ("r", reqId));

        var tripId = await ExecScalarLongAsync(connStr,
            "INSERT INTO trips(trip_code,request_id,status,planned_start_at,planned_end_at) VALUES ('TRIP-W11',@r,'WAITING_ASSIGNMENT',@s,@e) RETURNING trip_id;",
            ("r", reqId), ("s", Vn(monday, 7).ToUniversalTime()), ("e", Vn(monday, 10).ToUniversalTime()));
        await ExecAsync(connStr,
            "INSERT INTO trip_stops(trip_id,request_stop_id,planned_sequence,stop_type,address,latitude,longitude,status) VALUES (@tr,@p,1,'PICKUP','123 Pickup Street, HCMC',10.77,106.69,'PENDING'),(@tr,@d,2,'DELIVERY','456 Delivery Street, HCMC',10.78,106.70,'PENDING');",
            ("tr", tripId), ("p", pickupId), ("d", deliveryId));

        await using var db = CreateDb(connStr);
        var depot = Options.Create(new CompanyHandoverOptions
        {
            Latitude = 10.85m,
            Longitude = 106.75m,
            VerificationSource = "wave1-fixture"
        });
        var planner = new TripPlanningService(db, new FakeRouting(), clock, depot);
        var direct = new DirectAssignmentService(db, clock, planner);

        // Morning window: 2500kg and trimmed/case-insensitive truck_2_5t MUST be rejected; 2499.999kg passes; missing shift fails.
        var morningStart = Vn(monday, 7);
        var morningReq = await planner.RequestCandidatesAsync(reqId, morningStart, default);
        Assert.Contains(morningReq, r => r.DriverId == dLight && r.Outcome == "Eligible");
        Assert.Contains(morningReq, r => r.DriverId == dHeavy && r.Outcome == "Ineligible" && r.Issues.Any(i => i.Code == "HeavyVehicleShift"));
        Assert.Contains(morningReq, r => r.DriverId == dFallback && r.Outcome == "Ineligible" && r.Issues.Any(i => i.Code == "HeavyVehicleShift"));

        var morningPreview = await planner.CalculateAsync(await planner.LoadAsync(reqId, tripId, default), morningStart.ToUniversalTime(), default);
        var morningPlan = await planner.ApplyAsync(tripId, new Logistics.Contracts.Trips.ApplyTripPlanInput(await ExecScalarLongAsync(connStr, "SELECT row_version FROM trips WHERE trip_id=@t", ("t", tripId)), morningPreview.Basis, morningStart), adminId, default);
        var candidatesMorning = await planner.CandidatesAsync(tripId, default);
        Assert.Contains(candidatesMorning, r => r.DriverId == dHeavy && r.Outcome == "Ineligible" && r.Issues.Any(i => i.Code == "HeavyVehicleShift"));
        Assert.Contains(candidatesMorning, r => r.DriverId == dFallback && r.Outcome == "Ineligible" && r.Issues.Any(i => i.Code == "HeavyVehicleShift"));
        Assert.Contains(candidatesMorning, r => r.DriverId == dLight && r.Outcome == "Eligible");
        Assert.Contains(candidatesMorning, r => r.DriverId == dNoShift && r.Outcome == "Ineligible" && r.Issues.Any(i => i.Code == "Shift"));

        var tripVersion = await ExecScalarLongAsync(connStr, "SELECT row_version FROM trips WHERE trip_id=@t", ("t", tripId));
        var heavyEval = candidatesMorning.Single(r => r.DriverId == dHeavy);
        await Assert.ThrowsAsync<BadRequestException>(() => direct.AssignAsync(tripId, dHeavy, adminId, tripVersion, morningPlan.Basis, heavyEval.ChainBasis!, default));

        // Afternoon window: 2500kg rejected.
        var afternoonStart = Vn(monday.AddDays(1), 15);
        var afternoonPreview = await planner.CalculateAsync(await planner.LoadAsync(reqId, tripId, default), afternoonStart.ToUniversalTime(), default);
        var afternoonPlan = await planner.ApplyAsync(tripId, new Logistics.Contracts.Trips.ApplyTripPlanInput(tripVersion, afternoonPreview.Basis, afternoonStart), adminId, default);
        var candidatesAfternoon = await planner.CandidatesAsync(tripId, default);
        Assert.Contains(candidatesAfternoon, r => r.DriverId == dHeavy && r.Outcome == "Ineligible" && r.Issues.Any(i => i.Code == "HeavyVehicleShift"));

        // Overnight Night shift boundary (23:00 -> crosses midnight inside 22:00-06:00): 2500kg MUST be Eligible and DirectAssignment succeeds.
        tripVersion = await ExecScalarLongAsync(connStr, "SELECT row_version FROM trips WHERE trip_id=@t", ("t", tripId));
        var nightStart = Vn(monday.AddDays(2), 23);
        var nightPreview = await planner.CalculateAsync(await planner.LoadAsync(reqId, tripId, default), nightStart.ToUniversalTime(), default);
        var nightPlan = await planner.ApplyAsync(tripId, new Logistics.Contracts.Trips.ApplyTripPlanInput(tripVersion, nightPreview.Basis, nightStart), adminId, default);
        var candidatesNight = await planner.CandidatesAsync(tripId, default);
        var heavyNight = candidatesNight.Single(r => r.DriverId == dHeavy);
        Assert.Equal("Eligible", heavyNight.Outcome);
        await direct.AssignAsync(tripId, dHeavy, adminId, await ExecScalarLongAsync(connStr, "SELECT row_version FROM trips WHERE trip_id=@t", ("t", tripId)), nightPlan.Basis, heavyNight.ChainBasis!, default);

        // EvaluateDepartureAsync rechecks rule cleanly for assigned night trip (allowed at night).
        var assignedTrip = await db.Trips.SingleAsync(t => t.Id == tripId);
        var heavyEntity = await db.Drivers.SingleAsync(d => d.Id == dHeavy);
        var depNight = await planner.EvaluateDepartureAsync(assignedTrip, heavyEntity, default);
        Assert.DoesNotContain(depNight.Issues, i => i.Code == "HeavyVehicleShift");

        // If clock slips past night shift end into next-day morning, EvaluateDepartureAsync fails shift/heavy check.
        clock.Current = Vn(monday.AddDays(3), 6).AddMinutes(10).ToUniversalTime();
        var depLate = await planner.EvaluateDepartureAsync(assignedTrip, heavyEntity, default);
        Assert.NotEqual("Eligible", depLate.Outcome);
    }

    [DbUpFact]
    public async Task W1_2_DepositExpiry_PreventsStarvationAndAdvancesRecoveryCursor()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase();
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var connStr = owned.ConnectionString;
        var now = TrimToSeconds(DateTimeOffset.UtcNow);
        var clock = new MutableClock(now);

        var adminId = await ExecScalarLongAsync(connStr,
            "INSERT INTO accounts(username,password_hash,role,status,must_change_password) VALUES ('w12admin',repeat('x',60),'ADMIN','ACTIVE',false) RETURNING account_id;");
        var customerId = await ExecScalarLongAsync(connStr,
            "INSERT INTO customers(customer_code,customer_name,customer_type,phone,email,email_verified_at) VALUES ('CW12','Khách W1-2','INDIVIDUAL','0901777666','w12@example.invalid',@t) RETURNING customer_id;",
            ("t", now));

        var pricingId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.pricing_rules(rule_code,price_per_kg,effective_from) VALUES ('PR-W12',2000,@t) RETURNING pricing_rule_id;",
            ("t", now.AddHours(-3)));

        async Task<long> SeedContractAsync(string tag, DateTimeOffset dueAt)
        {
            var reqId = await ExecScalarLongAsync(connStr,
                "INSERT INTO public.transport_requests(request_code,customer_id,request_type,source_type,status,total_weight_kg,total_volume_m3,created_by_account_id,approved_at,approved_by_account_id) VALUES (@rc,@c,'NORMAL','MANUAL','APPROVED',100,0,@a,@t,@a) RETURNING request_id;",
                ("rc", "REQ-" + tag), ("c", customerId), ("a", adminId), ("t", now.AddHours(-2)));
            var qId = await ExecScalarLongAsync(connStr,
                "INSERT INTO public.quotations(quotation_number,request_id,pricing_rule_id,version_number,subtotal_amount,total_amount,valid_until,status,created_by_account_id) VALUES (@qc,@r,@pr,1,1000000,1000000,@v,'DRAFT',@a) RETURNING quotation_id;",
                ("qc", "QT-" + tag), ("r", reqId), ("pr", pricingId), ("v", now.AddDays(7)), ("a", adminId));
            await ExecAsync(connStr,
                "INSERT INTO public.quotation_charge_items(quotation_id,charge_type,description,quantity,unit_price,amount,sequence_number) VALUES (@q,'ADJUSTMENT','W12 fixture',1,1000000,1000000,1);",
                ("q", qId));
            await ExecAsync(connStr, "UPDATE public.quotations SET status='ACCEPTED' WHERE quotation_id=@q;", ("q", qId));
            var cid = await ExecScalarLongAsync(connStr,
                "INSERT INTO public.contracts(contract_number,request_id,quotation_id,version_number,customer_snapshot,total_amount,deposit_percentage,deposit_amount,remaining_amount,status,created_by_account_id) VALUES (@cn,@r,@q,1,'{\"fixture\":true}'::jsonb,1000000,30,300000,700000,'DRAFT',@a) RETURNING contract_id;",
                ("cn", "CT-" + tag), ("r", reqId), ("q", qId), ("a", adminId));
            await ActivateContractWithEvidenceAsync(connStr, reqId, cid, adminId, now.AddHours(-2), dueAt.ToUniversalTime());
            return cid;
        }

        // 52 overdue contracts already PAID (must be excluded so they cannot starve unpaid contract).
        for (var i = 0; i < 52; i++)
        {
            var cid = await SeedContractAsync($"PAID{i:D2}", now.AddMinutes(-120 + i));
            await ExecAsync(connStr,
                "INSERT INTO public.payment_transactions(contract_id,purpose,provider,merchant_reference,provider_reference,gateway_created_at,gateway_expires_at,gateway_ip,payment_url,status,expected_amount,paid_amount,amount_comparison_status,paid_at,created_at,updated_at) VALUES (@c,'DEPOSIT','VNPAY_SANDBOX',@mr,@pr,@gc,@ge,'127.0.0.1','https://example.invalid/pay','SUCCESS',300000,300000,'EXACT',@t,@t,@t);",
                ("c", cid), ("mr", $"W12PAIDREF{i:D2}"), ("pr", $"VNPW12PAID{i:D2}"), ("gc", now.AddMinutes(-95)), ("ge", now.AddMinutes(-80)), ("t", now.AddMinutes(-90)));
        }

        // 1 overdue contract with NO payment -> MUST expire on first cycle.
        var unpaidId = await SeedContractAsync("UNPAID", now.AddMinutes(-10));

        // 1 overdue contract with an unexpired PENDING payment -> MUST NOT expire.
        var pendingActiveId = await SeedContractAsync("PENDINGACT", now.AddMinutes(-5));
        await ExecAsync(connStr,
            "INSERT INTO payment_transactions(contract_id,purpose,provider,status,expected_amount,merchant_reference,gateway_created_at,gateway_expires_at,gateway_ip,payment_url,created_at,updated_at) VALUES (@c,'DEPOSIT','VNPAY_SANDBOX','PENDING',300000,@ref,@gc,@ge,'127.0.0.1','https://example.invalid/pay',@t,@t);",
            ("c", pendingActiveId), ("ref", Guid.NewGuid().ToString("N")), ("gc", now.AddMinutes(-1)), ("ge", now.AddMinutes(10)), ("t", now.AddMinutes(-1)));

        // 21 overdue contracts with EXPIRED PENDING payments: first 20 fail QueryDR, 21st succeeds!
        var refs = new List<string>();
        var pendingIds = new List<long>();
        for (var i = 0; i < 21; i++)
        {
            var cid = await SeedContractAsync($"REC{i:D2}", now.AddMinutes(-60 + i));
            var txnRef = $"w12rec{i:D2}" + Guid.NewGuid().ToString("N")[..16];
            refs.Add(txnRef);
            pendingIds.Add(cid);
            await ExecAsync(connStr,
                "INSERT INTO payment_transactions(contract_id,purpose,provider,status,expected_amount,merchant_reference,gateway_created_at,gateway_expires_at,gateway_ip,payment_url,created_at,updated_at) VALUES (@c,'DEPOSIT','VNPAY_SANDBOX','PENDING',300000,@ref,@gc,@ge,'127.0.0.1','https://example.invalid/pay',@t,@t);",
                ("c", cid), ("ref", txnRef), ("gc", now.AddMinutes(-90 + i)), ("ge", now.AddMinutes(-50 + i)), ("t", now.AddMinutes(-90 + i)));
        }

        var resolvableRef = refs[20];
        var resolvableContractId = pendingIds[20];
        var cursor = new DepositRecoveryCursor();
        var queried = new List<string>();
        var http = new HttpClient(new QueryHandler(parsed =>
        {
            var txnRef = parsed["vnp_TxnRef"];
            queried.Add(txnRef);
            if (txnRef == resolvableRef)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(SignQueryResponse(txnRef, 300_000m, "VNPW12REC21", now.AddMinutes(-45)))
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new Dictionary<string, string> { ["vnp_ResponseCode"] = "99" })
            };
        }));

        await using var db = CreateDb(connStr);
        var protector = new FakeProtector();
        var links = new ContractDepositGateway(db, protector, Options.Create(new ContractEmailOptions()), clock);
        var queryClient = new VnPayQueryClient(http, VnPayOpts(), clock);
        var service = new DepositPaymentService(db, links, queryClient, VnPayOpts(), clock, recoveryCursor: cursor);

        // Cycle 1: checks first 20 (all fail QueryDR), advances cursor, still expires unpaidId, leaves pendingActiveId ACTIVE.
        var expiredCount = await service.ExpireDueAsync(default);
        Assert.Equal(1, expiredCount);
        Assert.Equal("EXPIRED_UNPAID_DEPOSIT", await ExecScalarStringAsync(connStr, "SELECT status FROM contracts WHERE contract_id=@c", ("c", unpaidId)));
        Assert.Equal("ACTIVE", await ExecScalarStringAsync(connStr, "SELECT status FROM contracts WHERE contract_id=@c", ("c", pendingActiveId)));

        // Cycle 2: cursor starts AFTER first 20 -> resolves 21st contract cleanly!
        await service.ExpireDueAsync(default);
        Assert.Contains(resolvableRef, queried);
        Assert.Equal("SUCCESS", await ExecScalarStringAsync(connStr, "SELECT status FROM payment_transactions WHERE contract_id=@c", ("c", resolvableContractId)));
        Assert.Equal("ACTIVE", await ExecScalarStringAsync(connStr, "SELECT status FROM contracts WHERE contract_id=@c", ("c", resolvableContractId)));
    }

    private static DateTimeOffset TrimToSeconds(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, utc.Second, TimeSpan.Zero);
    }

    private static async Task ActivateContractWithEvidenceAsync(
        string connStr,
        long requestId,
        long contractId,
        long adminId,
        DateTimeOffset signedAt,
        DateTimeOffset depositDueAt)
    {
        _ = signedAt;
        var due = TrimToSeconds(depositDueAt);
        var sentAt = due.AddHours(-48);
        var effectiveSignedAt = sentAt;
        await ExecAsync(connStr,
            "INSERT INTO public.current_contracts(request_id,contract_id) VALUES (@r,@c);",
            ("r", requestId), ("c", contractId));
        var setId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.contract_document_sets(contract_id,purpose,created_at,created_by) VALUES (@c,'SIGNED_EVIDENCE',@t,@a) RETURNING id;",
            ("c", contractId), ("t", effectiveSignedAt), ("a", adminId));
        await ExecAsync(connStr,
            "INSERT INTO public.contract_document_files(set_id,contract_id,position,storage_key,original_name,content_type,byte_length,sha256,uploaded_at,uploaded_by) VALUES (@s,@c,1,@k,'evidence.pdf','application/pdf',100,repeat('a',64),@t,@a);",
            ("s", setId), ("c", contractId), ("k", "wave1/" + Guid.NewGuid().ToString("N")), ("t", effectiveSignedAt), ("a", adminId));
        await ExecAsync(connStr,
            "UPDATE public.contract_document_sets SET frozen_at=@t,frozen_by=@a WHERE id=@s;",
            ("t", effectiveSignedAt), ("a", adminId), ("s", setId));
        await ExecAsync(connStr,
            "UPDATE public.contracts SET status='PENDING_CONFIRMATION',accepted_at=@t WHERE contract_id=@c;",
            ("t", effectiveSignedAt), ("c", contractId));
        await ExecAsync(connStr,
            "INSERT INTO public.contract_signing_records(contract_id,evidence_set_id,recorded_by,recorded_at,completed_signing_at,pages_and_signatures_confirmed) VALUES (@c,@s,@a,@t,@t,true);",
            ("c", contractId), ("s", setId), ("a", adminId), ("t", effectiveSignedAt));
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var activateCmd = new NpgsqlCommand(
            "UPDATE public.contracts SET status='ACTIVE',sent_at=@sent,deposit_due_at=@due WHERE contract_id=@c;",
            conn,
            tx))
        {
            activateCmd.Parameters.AddWithValue("sent", sentAt);
            activateCmd.Parameters.AddWithValue("due", due);
            activateCmd.Parameters.AddWithValue("c", contractId);
            await activateCmd.ExecuteNonQueryAsync();
        }

        await using (var jobCmd = new NpgsqlCommand(
            "INSERT INTO public.contract_email_jobs(contract_id,protected_payload,state,available_at,first_sent_at,created_at) VALUES (@c,'fixture-payload','SENT',@sent,@sent,@sent);",
            conn,
            tx))
        {
            jobCmd.Parameters.AddWithValue("c", contractId);
            jobCmd.Parameters.AddWithValue("sent", sentAt);
            await jobCmd.ExecuteNonQueryAsync();
        }

        await tx.CommitAsync();
    }

    private static async Task<string?> ExecScalarStringAsync(string connStr, string sql, params (string Name, object Value)[] args)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        return (await cmd.ExecuteScalarAsync())?.ToString();
    }

    [DbUpFact]
    public async Task W1_4_AiAssistant_ClearsChangeTrackerOnFailureAndHandlesCancelAndSupersededLease()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase();
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var connStr = owned.ConnectionString;
        var now = TrimToSeconds(DateTimeOffset.UtcNow);
        var clock = new MutableClock(now);

        var adminId = await ExecScalarLongAsync(connStr,
            "INSERT INTO accounts(username,password_hash,role,status,must_change_password) VALUES ('w14admin',repeat('x',60),'ADMIN','ACTIVE',false) RETURNING account_id;");
        await ExecAsync(connStr,
            "INSERT INTO customers(customer_code,customer_name,customer_type,phone,email,email_verified_at) VALUES ('CUSW14','Khách W14','INDIVIDUAL','0901222333','w14@example.invalid',@t);",
            ("t", now));

        AiAssistantService BuildService(LogisticsDbContext db, IAiModel model)
        {
            var actor = new Actor(adminId);
            var customer = new CustomerService(db, new(), Options.Create(new CustomerEmailVerificationOptions()), clock, new NoEmail(), actor);
            var reader = new TransportRequestReadService(db, clock, actor);
            var locations = new RequestLocationConfirmationService(Options.Create(new JwtOptions { SigningKey = new string('w', 64) }), new FakeArea(), clock);
            var writer = new TransportRequestWriteService(db, customer, reader, new FakeArea(), clock, locations, actor);
            var opts = Options.Create(new AiAssistantOptions { Enabled = true, ApiKey = "fixture-placeholder-only" });
            var routing = new FakeRouting();
            var suggestion = new RouteSuggestionService(new FakeMatrix(), routing, new FakeArea(), new PrecedenceRouteSolver(), new RouteSuggestionOptions());
            return new AiAssistantService(
                db,
                actor,
                opts,
                clock,
                new LogisticsMcpSessionFactory(),
                new AiChatOrchestrator(model),
                new AiTurnCapacity(opts),
                reader,
                customer,
                writer,
                locations,
                new TripPlanningService(db, routing, clock),
                new FakeGeocoder(),
                new FakeArea(),
                suggestion);
        }

        // Case 1: Fault during progress/tool save clears ChangeTracker and subsequent chat succeeds.
        var interceptor = new FaultOnceCommandInterceptor(
            sql => sql.Contains("UPDATE ai_turns", StringComparison.OrdinalIgnoreCase)
                || sql.Contains("UPDATE public.ai_turns", StringComparison.OrdinalIgnoreCase),
            "Simulated transient DB failure on progress write");
        var model = new McpProtocolTests.ScriptModel((round, _) =>
        {
            if (round == 1)
            {
                return JsonNode.Parse("""{"role":"model","parts":[{"functionCall":{"id":"c1","name":"search_customers","args":{"query":"CUSW14"}}}]}""")!.AsObject();
            }

            return new JsonObject
            {
                ["role"] = "model",
                ["parts"] = new JsonArray(new JsonObject { ["text"] = "Đã tìm thấy khách hàng CUSW14." })
            };
        });

        await using (var db = CreateDb(connStr, interceptor))
        {
            var service = BuildService(db, model);
            var conv = await service.StartAsync(new(), default);
            var failed = await service.ChatAsync(conv.Id, new(Guid.NewGuid(), conv.Version, "Tìm CUSW14"), default);
            Assert.Equal("Failed", failed.Turns[^1].Status);
            Assert.All(db.ChangeTracker.Entries(), e => Assert.Equal(EntityState.Unchanged, e.State));

            var recovered = await service.ChatAsync(conv.Id, new(Guid.NewGuid(), failed.Version, "Tìm lại CUSW14"), default);
            Assert.Equal("Completed", recovered.Turns[^1].Status);
        }

        // Case 2: Cancelled turn finalizes cleanly as Failed/Cancelled.
        using var cancelCts = new CancellationTokenSource();
        var cancelModel = new McpProtocolTests.ScriptModel((_, _) =>
        {
            cancelCts.Cancel();
            return new JsonObject { ["role"] = "model", ["parts"] = new JsonArray(new JsonObject { ["text"] = "Should cancel" }) };
        });
        await using (var db = CreateDb(connStr))
        {
            var service = BuildService(db, cancelModel);
            var conv = await service.StartAsync(new(), default);
            var cancelled = await service.ChatAsync(conv.Id, new(Guid.NewGuid(), conv.Version, "Hủy giữa chừng"), cancelCts.Token);
            Assert.Equal("Failed", cancelled.Turns[^1].Status);
            Assert.Equal("Cancelled", cancelled.Turns[^1].ErrorCode);
        }

        // Case 3: Superseded lease raises ConflictException without corrupting DB state.
        Guid supersededConvId = Guid.Empty;
        var supersedeModel = new McpProtocolTests.ScriptModel((_, _) =>
        {
            ExecAsync(connStr, "UPDATE public.ai_conversations SET lease_id = gen_random_uuid() WHERE id = @id;", ("id", supersededConvId))
                .GetAwaiter().GetResult();
            return new JsonObject { ["role"] = "model", ["parts"] = new JsonArray(new JsonObject { ["text"] = "Late answer" }) };
        });
        await using (var db = CreateDb(connStr))
        {
            var service = BuildService(db, supersedeModel);
            var conv = await service.StartAsync(new(), default);
            supersededConvId = conv.Id;
            await Assert.ThrowsAsync<ConflictException>(() =>
                service.ChatAsync(conv.Id, new(Guid.NewGuid(), conv.Version, "Lượt bị thay thế"), default));
            Assert.Empty(db.ChangeTracker.Entries());
        }
    }
}
