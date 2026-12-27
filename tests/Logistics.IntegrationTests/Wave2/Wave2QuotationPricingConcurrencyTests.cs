using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Application.Quotations;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Authentication;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Quotations;
using Logistics.IntegrationTests.Persistence;
using Logistics.IntegrationTests.Quotations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Logistics.IntegrationTests.Wave2;

public sealed class Wave2QuotationPricingConcurrencyTests
{
    private sealed class TestActor(long? accountId, AccountRole? role) : Logistics.Application.Staff.IStaffWorkflowActor
    {
        public long? AccountId { get; } = accountId;
        public AccountRole? Role { get; } = role;
    }

    private sealed class MutableClock(DateTimeOffset initial) : TimeProvider
    {
        private long _ticks = initial.ToUniversalTime().Ticks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        public void Advance(TimeSpan delta) => Interlocked.Add(ref _ticks, delta.Ticks);
    }

    private sealed class BarrierRoutingService : IRoutingService
    {
        public double DistanceMeters { get; set; } = 54_000;
        public Func<CancellationToken, Task>? OnRouteAsync { get; set; }
        public int Calls { get; private set; }

        public async Task<RouteCalculationResult> CalculateAsync(
            IReadOnlyList<GeoCoordinate> coordinates,
            CancellationToken cancellationToken)
        {
            Calls++;
            if (OnRouteAsync is not null)
            {
                await OnRouteAsync(cancellationToken);
            }

            return new RouteCalculationResult(DistanceMeters, 600, coordinates.ToArray());
        }
    }

    private static RouteTariffBand[] VanBands(decimal extra = 0) =>
    [
        new(5, 180_000 + extra),
        new(10, 230_000 + extra),
        new(20, 320_000 + extra),
        new(30, 410_000 + extra),
        new(40, 495_000 + extra),
        new(50, 580_000 + extra),
        new(60, 660_000 + extra),
        new(80, 780_000 + extra),
        new(100, 900_000 + extra)
    ];

    private static HandlingTariffBand[] HandlingBands(decimal extra = 0) =>
    [
        new(500, 150_000 + extra),
        new(1000, 250_000 + extra),
        new(1500, 350_000 + extra),
        new(2000, 450_000 + extra),
        new(2500, 550_000 + extra)
    ];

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

    private static LogisticsDbContext CreateDb(string connStr) =>
        new(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(connStr).Options);

    private static async Task<long> SeedApprovedStandardRequestAsync(
        LogisticsDbContext db,
        long customerId,
        long actorId,
        DateTimeOffset now,
        string tag,
        string pickupHandling = "CUSTOMER")
    {
        var request = new TransportRequest
        {
            RequestCode = "W2P-" + tag,
            CustomerId = customerId,
            SourceType = TransportRequestSourceType.Manual,
            RequestType = TransportRequestType.Normal,
            Status = TransportRequestStatus.Approved,
            TotalWeightKg = 100m,
            CreatedByAccountId = actorId,
            ApprovedAt = now,
            ApprovedByAccountId = actorId
        };
        db.TransportRequests.Add(request);
        await db.SaveChangesAsync();

        var pickup = new RequestStop
        {
            RequestId = request.Id,
            SequenceNumber = 1,
            StopType = StopType.Pickup,
            HandlingProvider = pickupHandling,
            ContactName = "Người gửi",
            ContactPhone = "0901234561",
            Address = "Điểm lấy " + tag,
            Latitude = 10.771m,
            Longitude = 106.700m,
            LocationConfirmedAt = now
        };
        var delivery = new RequestStop
        {
            RequestId = request.Id,
            SequenceNumber = 2,
            StopType = StopType.Delivery,
            HandlingProvider = "CUSTOMER",
            ContactName = "Người nhận",
            ContactPhone = "0901234562",
            Address = "Điểm giao " + tag,
            Latitude = 10.781m,
            Longitude = 106.710m,
            LocationConfirmedAt = now
        };
        db.RequestStops.AddRange(pickup, delivery);
        await db.SaveChangesAsync();

        db.CargoLots.Add(new CargoLot
        {
            RequestId = request.Id,
            PickupStopId = pickup.Id,
            DeliveryStopId = delivery.Id,
            CargoCode = "LOT-" + tag,
            CargoName = "Hàng kiểm thử",
            Quantity = 1,
            Unit = "kiện",
            WeightKg = 100m,
            CreatedAt = now
        });
        await db.SaveChangesAsync();
        return request.Id;
    }

    private static async Task<(long AdminId, long CustomerId, long Vehicle1Id, long Vehicle2Id, long AgreementId, long RequestId)>
        SeedFastTrackScenarioAsync(string connStr, DateTimeOffset now, IOptions<JwtOptions> jwt)
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var adminId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.accounts(username, password_hash, role, status, must_change_password) VALUES (@u, repeat('x', 60), 'ADMIN', 'ACTIVE', false) RETURNING account_id;",
            ("u", "adm_" + tag));
        var customerId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.customers(customer_code, customer_name, customer_type, phone, email, email_verified_at, is_active, is_regular) VALUES (@c, 'Khách quen W2', 'BUSINESS', @p, @e, @t, true, true) RETURNING customer_id;",
            ("c", "CUS_" + tag),
            ("p", "0908" + Random.Shared.Next(100000, 999999)),
            ("e", $"w2_{tag}@example.invalid"),
            ("t", now));
        var vt1 = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.vehicle_types(vehicle_type_code, vehicle_type_name, maximum_weight_kg, maximum_volume_m3, is_active) VALUES (@c, 'Xe 1 tấn W2', 1000, 5, true) RETURNING vehicle_type_id;",
            ("c", "VT1_" + tag));
        var vt2 = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.vehicle_types(vehicle_type_code, vehicle_type_name, maximum_weight_kg, maximum_volume_m3, is_active) VALUES (@c, 'Xe 1.5 tấn W2', 1500, 8, true) RETURNING vehicle_type_id;",
            ("c", "VT2_" + tag));
        var faId = await ExecScalarLongAsync(
            connStr,
            """
            INSERT INTO public.customer_framework_agreements(
                agreement_number, customer_id, status, effective_from, effective_to,
                default_vehicle_type_id, created_by_account_id)
            VALUES (@num, @cus, 'DRAFT', @from, @to, @vt, @adm)
            RETURNING agreement_id;
            """,
            ("num", "FWA_" + tag),
            ("cus", customerId),
            ("from", now.AddHours(-1)),
            ("to", now.AddHours(2)),
            ("vt", vt1),
            ("adm", adminId));
        await ExecAsync(
            connStr,
            "UPDATE public.customer_framework_agreements SET status = 'ACTIVE', activated_at = @t, activated_by_account_id = @adm WHERE agreement_id = @fa;",
            ("t", now),
            ("adm", adminId),
            ("fa", faId));

        var reqId = await ExecScalarLongAsync(
            connStr,
            """
            INSERT INTO public.transport_requests(
                request_code, customer_id, source_type, request_type, status,
                framework_agreement_id, total_weight_kg, geographic_status)
            VALUES (@code, @cus, 'FIXED_FORM', 'NORMAL', 'DRAFT', @fa, 100, 'IN_AREA')
            RETURNING request_id;
            """,
            ("code", "REQ_" + tag),
            ("cus", customerId),
            ("fa", faId));
        var pickupId = await ExecScalarLongAsync(
            connStr,
            """
            INSERT INTO public.request_stops(
                request_id, stop_type, sequence_number, handling_provider,
                contact_name, contact_phone, address, latitude, longitude, location_confirmed_at)
            VALUES (@req, 'PICKUP', 1, 'COMPANY', 'Sender', '0901112222', '123 Pickup St', 10.77, 106.70, @t)
            RETURNING request_stop_id;
            """,
            ("req", reqId),
            ("t", now));
        var deliveryId = await ExecScalarLongAsync(
            connStr,
            """
            INSERT INTO public.request_stops(
                request_id, stop_type, sequence_number, handling_provider,
                contact_name, contact_phone, address, latitude, longitude, location_confirmed_at)
            VALUES (@req, 'DELIVERY', 2, 'CUSTOMER', 'Receiver', '0902223333', '456 Delivery St', 10.78, 106.71, @t)
            RETURNING request_stop_id;
            """,
            ("req", reqId),
            ("t", now));
        await ExecAsync(
            connStr,
            """
            INSERT INTO public.cargo_lots(
                request_id, pickup_stop_id, delivery_stop_id, cargo_code, cargo_name,
                quantity, unit, weight_kg, volume_m3)
            VALUES (@req, @ps, @ds, @code, 'Hàng mẫu W2', 10, 'BOX', 100, NULL);
            """,
            ("req", reqId),
            ("ps", pickupId),
            ("ds", deliveryId),
            ("code", "LOT_" + tag));
        await ExecAsync(connStr, "UPDATE public.transport_requests SET status = 'PENDING_REVIEW' WHERE request_id = @req;", ("req", reqId));

        var clock = new MutableClock(now);
        await using (var setupDb = CreateDb(connStr))
        {
            var pricing = new QuotationPricingService(setupDb, new BarrierRoutingService(), clock, jwt);
            await pricing.AddAsync(new(vt1, now, VanBands(0), 30_000) { OperationId = Guid.NewGuid() }, adminId, default);
            await pricing.AddAsync(new(vt2, now, VanBands(50_000), 35_000) { OperationId = Guid.NewGuid() }, adminId, default);
            await new HandlingPricingService(setupDb, clock).AddAsync(new(now, HandlingBands(0)) { OperationId = Guid.NewGuid() }, adminId, default);
        }

        return (adminId, customerId, vt1, vt2, faId, reqId);
    }

    [DbUpFact]
    public async Task PreviewAsync_ClosesTransactionDuringOsrm_AndDetectsMidFlightInputMutations()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase("test_log25_");
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var fixture = await QuotationPostgreSqlFixture.Create(owned.ConnectionString);
        var jwt = Options.Create(new JwtOptions { SigningKey = Guid.NewGuid().ToString("N") });
        var clock = new MutableClock(fixture.Time.GetUtcNow());
        var router = new BarrierRoutingService();
        var connStr = owned.ConnectionString;

        long vehicleId;
        long reqMain;
        long reqCancelled;
        long reqDeleted;
        await using (var setupDb = await fixture.Db())
        {
            var customerId = await setupDb.TransportRequests.Where(r => r.Id == fixture.RequestId).Select(r => r.CustomerId).SingleAsync();
            var vehicle = new VehicleType { Code = "W2_VAN_900", Name = "Van 900 kg W2", MaximumWeightKg = 900, MaximumVolumeM3 = 5 };
            setupDb.VehicleTypes.Add(vehicle);
            await setupDb.SaveChangesAsync();
            vehicleId = vehicle.Id;

            reqMain = await SeedApprovedStandardRequestAsync(setupDb, customerId, fixture.Actor, clock.GetUtcNow(), "MAIN");
            reqCancelled = await SeedApprovedStandardRequestAsync(setupDb, customerId, fixture.Actor, clock.GetUtcNow(), "CANC");
            reqDeleted = await SeedApprovedStandardRequestAsync(setupDb, customerId, fixture.Actor, clock.GetUtcNow(), "DEL");

            var setupPricing = new QuotationPricingService(setupDb, router, clock, jwt);
            await setupPricing.AddAsync(new(vehicleId, clock.GetUtcNow(), VanBands(), 30_000) { OperationId = Guid.NewGuid() }, fixture.Actor, default);
        }

        // Happy path: no DB transaction is held open during OSRM, and draft creation accepts the receipt.
        await using (var db = await fixture.Db())
        {
            var sawNoTransaction = false;
            router.OnRouteAsync = _ =>
            {
                sawNoTransaction = db.Database.CurrentTransaction is null;
                return Task.CompletedTask;
            };
            var pricing = new QuotationPricingService(db, router, clock, jwt);
            var preview = await pricing.PreviewAsync(reqMain, vehicleId, default);
            Assert.True(sawNoTransaction);
            Assert.Null(db.Database.CurrentTransaction);
            Assert.Equal(660_000m, preview.Route.FareVnd);

            var draft = await new QuotationDraftService(db, new QuotationReadService(db), clock, pricing: pricing).CreateAsync(new()
            {
                RequestId = reqMain,
                UseRoutePricing = true,
                RoutePricingReceipt = preview.Receipt,
                Items = [new() { ClientKey = Guid.NewGuid(), SequenceNumber = 1, ChargeType = "TRIP_FARE", Description = "Cước", Quantity = 1, UnitPrice = 1 }]
            });
            Assert.Equal(660_000m, draft.Quotation.TotalAmount);
        }

        // (a) Stop coordinates changed mid-flight.
        await using (var db = await fixture.Db())
        {
            router.OnRouteAsync = async _ =>
            {
                Assert.Null(db.Database.CurrentTransaction);
                await ExecAsync(connStr, "UPDATE public.request_stops SET latitude = 10.779 WHERE request_id = @r AND sequence_number = 1;", ("r", reqMain));
            };
            var pricing = new QuotationPricingService(db, router, clock, jwt);
            await Assert.ThrowsAsync<ConflictException>(() => pricing.PreviewAsync(reqMain, vehicleId, default));
        }

        // (b) Stop handling_provider changed mid-flight.
        await using (var db = await fixture.Db())
        {
            router.OnRouteAsync = async _ =>
            {
                Assert.Null(db.Database.CurrentTransaction);
                await ExecAsync(connStr, "UPDATE public.request_stops SET handling_provider = 'COMPANY' WHERE request_id = @r AND sequence_number = 1;", ("r", reqMain));
            };
            var pricing = new QuotationPricingService(db, router, clock, jwt);
            await Assert.ThrowsAsync<ConflictException>(() => pricing.PreviewAsync(reqMain, vehicleId, default));
        }

        // (c) Cargo lot weight changed mid-flight.
        await using (var db = await fixture.Db())
        {
            router.OnRouteAsync = async _ =>
            {
                Assert.Null(db.Database.CurrentTransaction);
                await ExecAsync(connStr, "UPDATE public.cargo_lots SET weight_kg = 120 WHERE request_id = @r;", ("r", reqMain));
            };
            var pricing = new QuotationPricingService(db, router, clock, jwt);
            await Assert.ThrowsAsync<ConflictException>(() => pricing.PreviewAsync(reqMain, vehicleId, default));
        }

        // (d1) Request cancelled mid-flight.
        await using (var db = await fixture.Db())
        {
            router.OnRouteAsync = async _ =>
            {
                Assert.Null(db.Database.CurrentTransaction);
                await ExecAsync(
                    connStr,
                    "UPDATE public.transport_requests SET status = 'CANCELLED', cancelled_at = @t, cancellation_reason = 'Mid-flight test' WHERE request_id = @r;",
                    ("t", clock.GetUtcNow()),
                    ("r", reqCancelled));
            };
            var pricing = new QuotationPricingService(db, router, clock, jwt);
            await Assert.ThrowsAsync<ValidationException>(() => pricing.PreviewAsync(reqCancelled, vehicleId, default));
        }

        // (d2) Request soft-deleted mid-flight (Staff actor visibility enforces NotFoundException).
        await using (var db = await fixture.Db())
        {
            router.OnRouteAsync = async _ =>
            {
                Assert.Null(db.Database.CurrentTransaction);
                await ExecAsync(
                    connStr,
                    "UPDATE public.transport_requests SET status = 'DRAFT', approved_at = NULL, approved_by_account_id = NULL, deleted_at = @t, deleted_by_account_id = @a WHERE request_id = @r;",
                    ("t", clock.GetUtcNow()),
                    ("a", fixture.Actor),
                    ("r", reqDeleted));
            };
            var pricing = new QuotationPricingService(db, router, clock, jwt, new TestActor(fixture.Actor, AccountRole.Staff));
            await Assert.ThrowsAsync<NotFoundException>(() => pricing.PreviewAsync(reqDeleted, vehicleId, default));
        }

        // (e) Vehicle deactivated mid-flight.
        await using (var db = await fixture.Db())
        {
            router.OnRouteAsync = async _ =>
            {
                Assert.Null(db.Database.CurrentTransaction);
                await ExecAsync(connStr, "UPDATE public.vehicle_types SET is_active = false WHERE vehicle_type_id = @v;", ("v", vehicleId));
            };
            var pricing = new QuotationPricingService(db, router, clock, jwt);
            await Assert.ThrowsAsync<BadRequestException>(() => pricing.PreviewAsync(reqMain, vehicleId, default));
        }
    }

    [DbUpFact]
    public async Task PreviewAsync_PicksUpNewlyEffectiveTariffsInPhase3_AndPreservesCallerOwnedTransaction()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase("test_log25_");
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var fixture = await QuotationPostgreSqlFixture.Create(owned.ConnectionString);
        var jwt = Options.Create(new JwtOptions { SigningKey = Guid.NewGuid().ToString("N") });
        var clock = new MutableClock(fixture.Time.GetUtcNow());
        var router = new BarrierRoutingService();
        var connStr = owned.ConnectionString;

        long vehicleId;
        long requestId;
        await using (var setupDb = await fixture.Db())
        {
            var customerId = await setupDb.TransportRequests.Where(r => r.Id == fixture.RequestId).Select(r => r.CustomerId).SingleAsync();
            var vehicle = new VehicleType { Code = "W2_TARIFF", Name = "Van Tariff W2", MaximumWeightKg = 900, MaximumVolumeM3 = 5 };
            setupDb.VehicleTypes.Add(vehicle);
            await setupDb.SaveChangesAsync();
            vehicleId = vehicle.Id;

            requestId = await SeedApprovedStandardRequestAsync(setupDb, customerId, fixture.Actor, clock.GetUtcNow(), "TARIFF", pickupHandling: "COMPANY");
            var setupPricing = new QuotationPricingService(setupDb, router, clock, jwt);
            await setupPricing.AddAsync(new(vehicleId, clock.GetUtcNow(), VanBands(0), 30_000) { OperationId = Guid.NewGuid() }, fixture.Actor, default);
            await new HandlingPricingService(setupDb, clock).AddAsync(new(clock.GetUtcNow(), HandlingBands(0)) { OperationId = Guid.NewGuid() }, fixture.Actor, default);
        }

        // (h) Mid-flight route + handling tariff become effective before Phase 3 snapshot.
        long newRouteTariffId = 0;
        long newHandlingTariffId = 0;
        await using (var db = await fixture.Db())
        {
            router.OnRouteAsync = async _ =>
            {
                Assert.Null(db.Database.CurrentTransaction);
                var effectiveAt = clock.GetUtcNow().AddSeconds(10);
                await using var sideDb = CreateDb(connStr);
                var sidePricing = new QuotationPricingService(sideDb, new BarrierRoutingService(), clock, jwt);
                var routeTariff = await sidePricing.AddAsync(
                    new(vehicleId, effectiveAt, VanBands(25_000), 30_000) { OperationId = Guid.NewGuid() },
                    fixture.Actor,
                    default);
                var handlingTariff = await new HandlingPricingService(sideDb, clock).AddAsync(
                    new(effectiveAt, HandlingBands(40_000)) { OperationId = Guid.NewGuid() },
                    fixture.Actor,
                    default);
                newRouteTariffId = routeTariff.Id;
                newHandlingTariffId = handlingTariff.Id;
                clock.Advance(TimeSpan.FromSeconds(15));
            };

            var pricing = new QuotationPricingService(db, router, clock, jwt);
            var preview = await pricing.PreviewAsync(requestId, vehicleId, default);
            Assert.Equal(newRouteTariffId, preview.Route.TariffId);
            Assert.Equal(685_000m, preview.Route.FareVnd);
            Assert.NotNull(preview.Route.Handling);
            Assert.Equal(newHandlingTariffId, preview.Route.Handling!.TariffId);
            Assert.Equal(190_000m, preview.Route.Handling.TotalVnd);
            Assert.Equal(875_000m, preview.Route.TotalVnd);

            var draft = await new QuotationDraftService(db, new QuotationReadService(db), clock, pricing: pricing).CreateAsync(new()
            {
                RequestId = requestId,
                UseRoutePricing = true,
                RoutePricingReceipt = preview.Receipt,
                Items = [new() { ClientKey = Guid.NewGuid(), SequenceNumber = 1, ChargeType = "TRIP_FARE", Description = "Cước", Quantity = 1, UnitPrice = 1 }]
            });
            Assert.Equal(875_000m, draft.Quotation.TotalAmount);
        }

        // Caller-owned writable transaction exception: PreviewAsync must leave caller tx open & writable.
        await using (var db = await fixture.Db())
        {
            await using var callerTx = await db.Database.BeginTransactionAsync();
            var sawCallerTransaction = false;
            router.OnRouteAsync = _ =>
            {
                sawCallerTransaction = db.Database.CurrentTransaction is not null;
                return Task.CompletedTask;
            };
            var pricing = new QuotationPricingService(db, router, clock, jwt);
            var preview = await pricing.PreviewAsync(requestId, vehicleId, default);
            Assert.True(sawCallerTransaction);
            Assert.NotNull(db.Database.CurrentTransaction);
            Assert.Equal(875_000m, preview.Route.TotalVnd);

            await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO public.audit_logs(actor_type, action, entity_type, entity_id, description) VALUES ('SYSTEM', 'W2_CALLER_TX_STD', 'TRANSPORT_REQUEST', {requestId}, 'caller-tx-writable')");
            await callerTx.CommitAsync();
        }

        await using var verify = await fixture.Db();
        Assert.Equal(1, await verify.AuditLogs.CountAsync(a => a.Action == "W2_CALLER_TX_STD" && a.EntityId == requestId));
    }

    [DbUpFact]
    public async Task PreviewForFastTrackAsync_ClosesTransactionDuringOsrm_AndDetectsFrameworkVehicleExpiryAndTariffChanges()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase("test_dbup_");
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var connStr = owned.ConnectionString;
        var jwt = Options.Create(new JwtOptions { SigningKey = Guid.NewGuid().ToString("N") });
        var baseNow = DateTimeOffset.UtcNow;
        var clock = new MutableClock(baseNow);
        var router = new BarrierRoutingService();

        var seed = await SeedFastTrackScenarioAsync(connStr, baseNow, jwt);

        // Happy path: no tx open during OSRM and VerifyAndFreezeFastTrackAsync accepts the receipt.
        await using (var db = CreateDb(connStr))
        {
            var sawNoTransaction = false;
            router.OnRouteAsync = _ =>
            {
                sawNoTransaction = db.Database.CurrentTransaction is null;
                return Task.CompletedTask;
            };
            var pricing = new QuotationPricingService(db, router, clock, jwt);
            var preview = await pricing.PreviewForFastTrackAsync(seed.RequestId, null, default);
            Assert.True(sawNoTransaction);
            Assert.Null(db.Database.CurrentTransaction);
            Assert.Equal(seed.Vehicle1Id, preview.VehicleTypeId);
            Assert.Equal(810_000m, preview.TotalAmount);

            await using var freezeTx = await db.Database.BeginTransactionAsync();
            var request = await db.TransportRequests.SingleAsync(r => r.Id == seed.RequestId);
            var frozen = await pricing.VerifyAndFreezeFastTrackAsync(preview.RoutePricingReceipt, request, default);
            Assert.Equal(seed.Vehicle1Id, frozen.VehicleTypeId);
            Assert.Equal(810_000m, frozen.TotalAmount);
            await freezeTx.RollbackAsync();
        }

        // (e) Framework default vehicle changes mid-flight when vehicleTypeId is null.
        await using (var db = CreateDb(connStr))
        {
            router.OnRouteAsync = async _ =>
            {
                Assert.Null(db.Database.CurrentTransaction);
                await ExecAsync(
                    connStr,
                    "UPDATE public.customer_framework_agreements SET default_vehicle_type_id = @vt WHERE agreement_id = @fa;",
                    ("vt", seed.Vehicle2Id),
                    ("fa", seed.AgreementId));
            };
            var pricing = new QuotationPricingService(db, router, clock, jwt);
            await Assert.ThrowsAsync<ConflictException>(() => pricing.PreviewForFastTrackAsync(seed.RequestId, null, default));
        }

        await ExecAsync(
            connStr,
            "UPDATE public.customer_framework_agreements SET default_vehicle_type_id = @vt WHERE agreement_id = @fa;",
            ("vt", seed.Vehicle1Id),
            ("fa", seed.AgreementId));

        // (f) Framework agreement suspended mid-flight.
        await using (var db = CreateDb(connStr))
        {
            router.OnRouteAsync = async _ =>
            {
                Assert.Null(db.Database.CurrentTransaction);
                await ExecAsync(
                    connStr,
                    "UPDATE public.customer_framework_agreements SET status = 'SUSPENDED', status_reason = 'Mid-flight test suspension' WHERE agreement_id = @fa;",
                    ("fa", seed.AgreementId));
            };
            var pricing = new QuotationPricingService(db, router, clock, jwt);
            await Assert.ThrowsAsync<ConflictException>(() => pricing.PreviewForFastTrackAsync(seed.RequestId, null, default));
        }

        await ExecAsync(
            connStr,
            "UPDATE public.customer_framework_agreements SET status = 'ACTIVE', status_reason = NULL WHERE agreement_id = @fa;",
            ("fa", seed.AgreementId));

        // (g) Clock crosses framework agreement effective_to mid-flight.
        await using (var db = CreateDb(connStr))
        {
            router.OnRouteAsync = _ =>
            {
                Assert.Null(db.Database.CurrentTransaction);
                clock.Advance(TimeSpan.FromHours(3));
                return Task.CompletedTask;
            };
            var pricing = new QuotationPricingService(db, router, clock, jwt);
            await Assert.ThrowsAsync<ConflictException>(() => pricing.PreviewForFastTrackAsync(seed.RequestId, null, default));
        }

        // Reset clock to baseNow + 10s so agreement is valid again for tariff test.
        clock = new MutableClock(baseNow.AddSeconds(10));

        // (h) Newly effective route + handling tariffs picked up in Phase 3 snapshot.
        long newRouteTariffId = 0;
        long newHandlingTariffId = 0;
        await using (var db = CreateDb(connStr))
        {
            router.OnRouteAsync = async _ =>
            {
                Assert.Null(db.Database.CurrentTransaction);
                var effectiveAt = clock.GetUtcNow().AddSeconds(10);
                await using var sideDb = CreateDb(connStr);
                var sidePricing = new QuotationPricingService(sideDb, new BarrierRoutingService(), clock, jwt);
                var routeTariff = await sidePricing.AddAsync(
                    new(seed.Vehicle1Id, effectiveAt, VanBands(30_000), 30_000) { OperationId = Guid.NewGuid() },
                    seed.AdminId,
                    default);
                var handlingTariff = await new HandlingPricingService(sideDb, clock).AddAsync(
                    new(effectiveAt, HandlingBands(20_000)) { OperationId = Guid.NewGuid() },
                    seed.AdminId,
                    default);
                newRouteTariffId = routeTariff.Id;
                newHandlingTariffId = handlingTariff.Id;
                clock.Advance(TimeSpan.FromSeconds(15));
            };
            var pricing = new QuotationPricingService(db, router, clock, jwt);
            var preview = await pricing.PreviewForFastTrackAsync(seed.RequestId, null, default);
            Assert.Equal(newRouteTariffId, preview.RouteBasis.TariffId);
            Assert.Equal(690_000m, preview.RouteBasis.FareVnd);
            Assert.NotNull(preview.RouteBasis.Handling);
            Assert.Equal(newHandlingTariffId, preview.RouteBasis.Handling!.TariffId);
            Assert.Equal(170_000m, preview.RouteBasis.Handling.TotalVnd);
            Assert.Equal(860_000m, preview.TotalAmount);

            await using var freezeTx = await db.Database.BeginTransactionAsync();
            var request = await db.TransportRequests.SingleAsync(r => r.Id == seed.RequestId);
            var frozen = await pricing.VerifyAndFreezeFastTrackAsync(preview.RoutePricingReceipt, request, default);
            Assert.Equal(860_000m, frozen.TotalAmount);
            await freezeTx.RollbackAsync();
        }

        // Caller-owned writable transaction exception: PreviewForFastTrackAsync must keep caller tx open & writable.
        await using (var db = CreateDb(connStr))
        {
            await using var callerTx = await db.Database.BeginTransactionAsync();
            var sawCallerTransaction = false;
            router.OnRouteAsync = _ =>
            {
                sawCallerTransaction = db.Database.CurrentTransaction is not null;
                return Task.CompletedTask;
            };
            var pricing = new QuotationPricingService(db, router, clock, jwt);
            var preview = await pricing.PreviewForFastTrackAsync(seed.RequestId, null, default);
            Assert.True(sawCallerTransaction);
            Assert.NotNull(db.Database.CurrentTransaction);
            Assert.Equal(860_000m, preview.TotalAmount);

            await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO public.audit_logs(actor_type, action, entity_type, entity_id, description) VALUES ('SYSTEM', 'W2_CALLER_TX_FT', 'TRANSPORT_REQUEST', {seed.RequestId}, 'ft-caller-tx-writable')");
            await callerTx.CommitAsync();
        }

        await using var verify = CreateDb(connStr);
        Assert.Equal(1, await verify.AuditLogs.CountAsync(a => a.Action == "W2_CALLER_TX_FT" && a.EntityId == seed.RequestId));
    }
}
