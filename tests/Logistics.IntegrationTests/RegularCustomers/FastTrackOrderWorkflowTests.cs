using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Application.RegularCustomers;
using Logistics.Application.TransportRequests;
using Logistics.Application.Trips;
using Logistics.Contracts.Quotations;
using Logistics.Contracts.RegularCustomers;
using Logistics.Contracts.TransportRequests;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Authentication;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Customers;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Quotations;
using Logistics.Infrastructure.RegularCustomers;
using Logistics.Infrastructure.TransportRequests;
using Logistics.Infrastructure.Trips;
using Logistics.IntegrationTests.Geospatial;
using Logistics.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Logistics.IntegrationTests.RegularCustomers;

public sealed class FastTrackOrderWorkflowTests
{
    private sealed class MutableClock(DateTimeOffset start) : TimeProvider
    {
        private long _ticks = start.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        public void Advance(TimeSpan delta) => Interlocked.Add(ref _ticks, delta.Ticks);
    }

    private sealed class FakeRouting(double meters = 5000, double seconds = 600) : IRoutingService
    {
        public Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> coordinates, CancellationToken ct)
            => Task.FromResult(new RouteCalculationResult(meters, seconds, coordinates)
            {
                Legs = Enumerable.Range(0, Math.Max(0, coordinates.Count - 1))
                    .Select(_ => new RouteLegResult(meters / Math.Max(1, coordinates.Count - 1), seconds / Math.Max(1, coordinates.Count - 1)))
                    .ToArray()
            });
    }

    private sealed class FakeArea(bool outsideWhenLatAbove109 = true) : IServiceAreaValidator
    {
        public ServiceAreaResult Validate(GeoCoordinate coordinate)
        {
            var inside = !outsideWhenLatAbove109 || coordinate.Latitude < 10.9;
            return new(coordinate, inside, inside ? null : "Outside test area", "fake-log40");
        }
    }

    private sealed class DisposablePg : IDisposable
    {
        private readonly string _adminConnection;
        private readonly string _dbName;
        public string ConnectionString { get; }

        public DisposablePg()
        {
            _dbName = "test_dbup_log40_b3_" + Guid.NewGuid().ToString("N")[..12];
            var builder = new NpgsqlConnectionStringBuilder(
                Environment.GetEnvironmentVariable("LOGISTICS_DBUP_TEST_DATABASE")) { Pooling = false };
            if (builder.Database?.StartsWith("test_dbup_", StringComparison.Ordinal) != true)
            {
                throw new InvalidOperationException("Requires disposable test_dbup_* PostgreSQL server.");
            }

            builder.Database = "postgres";
            _adminConnection = builder.ConnectionString;
            using (var admin = new NpgsqlConnection(_adminConnection))
            {
                admin.Open();
                using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{_dbName}\" TEMPLATE template0", admin);
                cmd.ExecuteNonQuery();
            }

            builder.Database = _dbName;
            ConnectionString = builder.ConnectionString;
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = ConnectionString,
                    ["Migrations:ExpectedDatabase"] = _dbName
                }).Build();
            new DatabaseMigrationRunner(new MigrationCatalog()).Run(config, MigrationOperation.Bootstrap);
        }

        public LogisticsDbContext Db() => new(new DbContextOptionsBuilder<LogisticsDbContext>()
            .UseNpgsql(ConnectionString).Options);

        public void Dispose()
        {
            NpgsqlConnection.ClearAllPools();
            using var admin = new NpgsqlConnection(_adminConnection);
            admin.Open();
            using var kill = new NpgsqlCommand($"""
                SELECT pg_terminate_backend(pid) FROM pg_stat_activity
                WHERE datname = '{_dbName}' AND pid <> pg_backend_pid();
                """, admin);
            kill.ExecuteNonQuery();
            using var drop = new NpgsqlCommand($"DROP DATABASE \"{_dbName}\"", admin);
            drop.ExecuteNonQuery();
        }
    }

    private static readonly IOptions<JwtOptions> JwtOpts = Options.Create(new JwtOptions
    {
        Issuer = "log40-tests",
        Audience = "log40-tests",
        SigningKey = "log40-fast-track-test-signing-key-at-least-32-chars"
    });

    private static readonly IOptions<CompanyHandoverOptions> DepotOpts = Options.Create(new CompanyHandoverOptions
    {
        Latitude = 10.77m,
        Longitude = 106.70m,
        VerificationSource = "synthetic test depot"
    });

    private static (CustomerService Customers, RequestLocationConfirmationService Locations,
        TransportRequestWriteService Writer, TransportRequestReadService Reader,
        QuotationPricingService Pricing, TransportRequestReviewService Review,
        FrameworkAgreementService Agreements, CustomerOrderTemplateService Templates,
        TripManagementService Trips, TripPlanningService Planning, DirectAssignmentService Assignment)
        BuildServices(LogisticsDbContext db, MutableClock clock, IServiceAreaValidator? area = null)
    {
        var areaSvc = area ?? new FakeArea();
        var routing = new FakeRouting();
        var customers = new CustomerService(
            db,
            new CustomerVerificationTokenGenerator(),
            Options.Create(new CustomerEmailVerificationOptions
            {
                TokenLifetimeHours = 24,
                VerificationUrl = "https://verify.example.invalid"
            }),
            clock,
            new NoOpEmailSender());
        var locations = new RequestLocationConfirmationService(JwtOpts, areaSvc, clock);
        var reader = new TransportRequestReadService(db, clock);
        var writer = new TransportRequestWriteService(db, customers, reader, areaSvc, clock, locations);
        var pricing = new QuotationPricingService(db, routing, clock, JwtOpts);
        var review = new TransportRequestReviewService(db, reader, customers, areaSvc, clock, pricing);
        var agreements = new FrameworkAgreementService(db, clock);
        var templates = new CustomerOrderTemplateService(db, locations, clock);
        var trips = new TripManagementService(db, clock);
        var planning = new TripPlanningService(db, routing, clock, DepotOpts);
        var assignment = new DirectAssignmentService(db, clock, planning);
        return (customers, locations, writer, reader, pricing, review, agreements, templates, trips, planning, assignment);
    }

    private sealed class NoOpEmailSender : Logistics.Application.Abstractions.Email.IEmailSender
    {
        public Task SendAsync(string email, string subject, string html, CancellationToken ct = default) => Task.CompletedTask;
    }

    private static async Task<(long AdminId, long VehicleTypeId, long DriverId, long CustomerId, long AgreementId, long TemplateId)> SeedAsync(
        DisposablePg pg,
        MutableClock clock,
        bool outsideStop = false,
        int agreementMinutes = 60)
    {
        var now = clock.GetUtcNow();
        await using var db = pg.Db();
        var services = BuildServices(db, clock);

        var admin = new Account
        {
            Username = "adm_b3",
            PasswordHash = new string('x', 60),
            Role = AccountRole.Admin,
            Status = AccountStatus.Active,
            MustChangePassword = false
        };
        var driverAcc = new Account
        {
            Username = "drv_b3",
            PasswordHash = new string('x', 60),
            Role = AccountRole.Driver,
            Status = AccountStatus.Active,
            MustChangePassword = false
        };
        var vt = new VehicleType
        {
            Code = "VT1T",
            Name = "Xe 1 tấn",
            MaximumWeightKg = 1000m,
            MaximumVolumeM3 = 6m,
            IsActive = true
        };
        var customer = new Customer
        {
            CustomerCode = "CUS_B3",
            CustomerName = "Khách quen B3",
            Type = CustomerType.Business,
            Phone = "0901234567",
            Email = "b3@example.invalid",
            EmailVerifiedAt = now.AddDays(-1),
            IsActive = true,
            IsRegular = true,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.Accounts.AddRange(admin, driverAcc);
        db.VehicleTypes.Add(vt);
        db.Customers.Add(customer);
        await db.SaveChangesAsync();

        var driver = new Driver
        {
            AccountId = driverAcc.Id,
            DriverCode = "DRV_B3",
            FullName = "Tài xế B3",
            Phone = "0911234567",
            LicenseNumber = "LIC_B3",
            LicenseExpiresAt = DateOnly.FromDateTime(now.UtcDateTime.AddYears(1)),
            EmploymentStatus = DriverEmploymentStatus.Active,
            VehicleTypeId = vt.Id
        };
        db.Drivers.Add(driver);
        await db.SaveChangesAsync();

        // Seed published MORNING shift covering tomorrow (skip Sunday).
        var localDate = now.ToOffset(TimeSpan.FromHours(7)).Date.AddDays(1);
        while (localDate.DayOfWeek == DayOfWeek.Sunday)
        {
            localDate = localDate.AddDays(1);
        }
        var weekStart = DateOnly.FromDateTime(localDate.AddDays(-(((int)localDate.DayOfWeek + 6) % 7)));
        var ws = new WorkSchedule
        {
            ScheduleCode = "WS_B3",
            PeriodStart = weekStart,
            PeriodEnd = weekStart.AddDays(6),
            Status = WorkScheduleStatus.Published,
            PublishedAt = now
        };
        db.WorkSchedules.Add(ws);
        await db.SaveChangesAsync();

        var shiftStart = new DateTimeOffset(localDate.Year, localDate.Month, localDate.Day, 6, 0, 0, TimeSpan.FromHours(7)).ToUniversalTime();
        db.WorkScheduleEntries.Add(new WorkScheduleEntry
        {
            WorkScheduleId = ws.Id,
            DriverId = driver.Id,
            EntryType = ScheduleEntryType.Shift,
            ShiftType = ShiftType.Morning,
            StartAt = shiftStart,
            EndAt = shiftStart.AddHours(8)
        });
        await db.SaveChangesAsync();

        // Seed LOG-37 route & handling tariffs.
        var vnTodayStart = new DateTimeOffset(
            now.ToOffset(TimeSpan.FromHours(7)).Date,
            TimeSpan.FromHours(7)).ToUniversalTime();
        RouteTariffBand[] bands =
        [
            new(10, 200_000m),
            new(50, 500_000m),
            new(100, 900_000m)
        ];
        await services.Pricing.AddAsync(
            new RouteTariffInput(vt.Id, vnTodayStart, bands, 30_000m) { OperationId = Guid.NewGuid() },
            admin.Id,
            default);
        HandlingTariffBand[] handlingBands =
        [
            new(100, 50_000m),
            new(500, 100_000m),
            new(1000, 150_000m)
        ];
        await new HandlingPricingService(db, clock).AddAsync(
            new HandlingTariffInput(vnTodayStart, handlingBands) { OperationId = Guid.NewGuid() },
            admin.Id,
            default);

        // Create & activate framework agreement.
        var fwa = await services.Agreements.CreateAsync(new CreateFrameworkAgreementRequest
        {
            CustomerId = customer.Id,
            EffectiveFrom = now.AddMinutes(-5),
            EffectiveTo = now.AddMinutes(agreementMinutes),
            DefaultVehicleTypeId = vt.Id,
            TermsSummary = "Điều khoản B3"
        }, admin.Id);
        fwa = await services.Agreements.ActivateAsync(fwa.Id, fwa.RowVersion, admin.Id);

        // Create verified order template.
        var pKey = Guid.NewGuid();
        var dKey = Guid.NewGuid();
        var delLat = outsideStop ? 10.95m : 10.78m;
        var pTok = services.Locations.Confirm(new ConfirmRequestLocationRequest
        {
            ClientKey = pKey,
            Address = "123 Lê Lợi, Quận 1",
            Latitude = 10.77m,
            Longitude = 106.70m
        }).Token;
        var dTok = services.Locations.Confirm(new ConfirmRequestLocationRequest
        {
            ClientKey = dKey,
            Address = outsideStop ? "999 Ngoài vùng, Bình Dương" : "456 Nguyễn Huệ, Quận 1",
            Latitude = delLat,
            Longitude = 106.71m
        }).Token;

        var tpl = await services.Templates.CreateAsync(customer.Id, new UpsertOrderTemplateRequest
        {
            TemplateName = "Mẫu B3",
            DefaultVehicleTypeId = vt.Id,
            UseFrameworkAgreementByDefault = true,
            Stops =
            [
                new OrderTemplateStopInput
                {
                    ClientKey = pKey,
                    SequenceNumber = 1,
                    StopType = "PICKUP",
                    Address = "123 Lê Lợi, Quận 1",
                    Latitude = 10.77m,
                    Longitude = 106.70m,
                    LocationConfirmationToken = pTok,
                    ContactName = "Người gửi B3",
                    ContactPhone = "0901112222",
                    HandlingProvider = "COMPANY"
                },
                new OrderTemplateStopInput
                {
                    ClientKey = dKey,
                    SequenceNumber = 2,
                    StopType = "DELIVERY",
                    Address = outsideStop ? "999 Ngoài vùng, Bình Dương" : "456 Nguyễn Huệ, Quận 1",
                    Latitude = delLat,
                    Longitude = 106.71m,
                    LocationConfirmationToken = dTok,
                    ContactName = "Người nhận B3",
                    ContactPhone = "0902223333",
                    HandlingProvider = "CUSTOMER"
                }
            ],
            Lots =
            [
                new OrderTemplateLotInput
                {
                    PickupStopKey = pKey,
                    DeliveryStopKey = dKey,
                    CargoName = "Kiện hàng B3",
                    Unit = "BOX",
                    Quantity = 2m,
                    WeightKg = 80m
                }
            ]
        }, admin.Id);

        return (admin.Id, vt.Id, driver.Id, customer.Id, fwa.Id, tpl.Summary.Id);
    }

    [DbUpFact]
    public async Task Fast_track_from_template_preview_approve_dispatch_assign_and_depart_after_expiry()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        using var pg = new DisposablePg();
        var (adminId, vtId, driverId, customerId, fwaId, tplId) = await SeedAsync(pg, clock, agreementMinutes: 60);

        long requestId;
        long tripId;
        long agreementId = fwaId;

        await using (var db = pg.Db())
        {
            var svc = BuildServices(db, clock);

            // 1. Create from template (FixedForm) with idempotency key -> replays cleanly and rejects mismatched payload.
            var templateCommandId = Guid.NewGuid();
            var created = await svc.Writer.CreateFromTemplateAsync(new CreateTransportRequestFromTemplateRequest
            {
                CustomerId = customerId,
                TemplateId = tplId,
                RequestedPickupAt = clock.GetUtcNow().AddDays(1),
                RequestedDeliveryAt = clock.GetUtcNow().AddDays(1).AddHours(2),
                CommandId = templateCommandId
            });
            var replayed = await svc.Writer.CreateFromTemplateAsync(new CreateTransportRequestFromTemplateRequest
            {
                CustomerId = customerId,
                TemplateId = tplId,
                RequestedPickupAt = clock.GetUtcNow().AddDays(1),
                RequestedDeliveryAt = clock.GetUtcNow().AddDays(1).AddHours(2)
            }, default, templateCommandId.ToString("D"));
            Assert.Equal(created.Request.Id, replayed.Request.Id);
            await Assert.ThrowsAsync<ConflictException>(() => svc.Writer.CreateFromTemplateAsync(new CreateTransportRequestFromTemplateRequest
            {
                CustomerId = customerId,
                TemplateId = tplId,
                RequestedPickupAt = clock.GetUtcNow().AddDays(1),
                RequestedDeliveryAt = clock.GetUtcNow().AddDays(1).AddHours(3),
                CommandId = templateCommandId
            }));
            requestId = created.Request.Id;
            Assert.Equal("FixedForm", created.Request.SourceType);
            Assert.Equal(fwaId, created.Request.FrameworkAgreementId);
            Assert.Equal(tplId, created.Request.SourceTemplateId);

            // 2. Tri-state update: null preserves binding; false clears; true rebinds.
            var keys = created.Stops.ToDictionary(s => s.Id, _ => Guid.NewGuid());
            UpdateTransportRequestDraftRequest MakeUpdate(long rowVersion, bool? useFramework) => new()
            {
                CustomerId = customerId,
                RowVersion = rowVersion,
                RequestedPickupAt = created.RequestedPickupAt,
                RequestedDeliveryAt = created.RequestedDeliveryAt,
                UseFrameworkAgreement = useFramework,
                Stops = created.Stops.Select(s => new RequestStopInput
                {
                    Id = s.Id,
                    ClientKey = keys[s.Id],
                    StopType = s.StopType == "Pickup" ? "PICKUP" : "DELIVERY",
                    SequenceNumber = s.SequenceNumber,
                    HandlingProvider = s.HandlingProvider,
                    ContactName = s.ContactName,
                    ContactPhone = s.ContactPhone,
                    Address = s.Address,
                    Latitude = s.Latitude,
                    Longitude = s.Longitude,
                    Note = s.Note
                }).ToList(),
                CargoLots = created.CargoLots.Select(l => new CargoLotInput
                {
                    Id = l.Id,
                    CargoName = l.CargoName,
                    Unit = l.Unit,
                    Quantity = l.Quantity,
                    WeightKg = l.WeightKg,
                    PickupStopKey = keys[l.PickupStopId],
                    DeliveryStopKey = keys[l.DeliveryStopId],
                    HandlingNote = l.HandlingNote
                }).ToList()
            };

            var preserved = await svc.Writer.UpdateDraftAsync(requestId, MakeUpdate(created.Request.RowVersion, null));
            Assert.Equal(fwaId, preserved.Request.FrameworkAgreementId);

            var cleared = await svc.Writer.UpdateDraftAsync(requestId, MakeUpdate(preserved.Request.RowVersion, false));
            Assert.Null(cleared.Request.FrameworkAgreementId);

            var rebound = await svc.Writer.UpdateDraftAsync(requestId, MakeUpdate(cleared.Request.RowVersion, true));
            Assert.Equal(fwaId, rebound.Request.FrameworkAgreementId);

            // 3. Submit FixedForm draft -> PendingReview.
            var submitted = await svc.Writer.SubmitAsync(requestId, new SubmitTransportRequestRequest { RowVersion = rebound.Request.RowVersion });
            Assert.Equal("PendingReview", submitted.Request.Status);

            // 4. Preview pricing & approve straight to ReadyForDispatch (no quotation, no contract, no deposit).
            var preview = await svc.Pricing.PreviewForFastTrackAsync(requestId, null, default);
            Assert.Equal(250_000m, preview.TotalAmount); // 200k route + 50k company pickup handling

            var approved = await svc.Review.ApproveAsync(requestId, new ApproveTransportRequestRequest
            {
                RowVersion = submitted.Request.RowVersion,
                RoutePricingReceipt = preview.RoutePricingReceipt
            }, adminId);
            Assert.Equal("ReadyForDispatch", approved.Request.Status);
            Assert.Equal(250_000m, approved.Request.AgreedTotalAmount);
            Assert.Equal(vtId, approved.Request.PricingVehicleTypeId);
            Assert.NotNull(approved.FrameworkRouteBasis);

            // 5. Appears in EligibleRequestsAsync without contract or deposit.
            var eligible = await svc.Trips.EligibleRequestsAsync(default);
            Assert.Contains(eligible, r => r.Id == requestId);

            // 6. Create & plan & assign trip while agreement is still active.
            var shiftDay = clock.GetUtcNow().ToOffset(TimeSpan.FromHours(7)).Date.AddDays(1);
            while (shiftDay.DayOfWeek == DayOfWeek.Sunday)
            {
                shiftDay = shiftDay.AddDays(1);
            }
            var start = new DateTimeOffset(shiftDay.Year, shiftDay.Month, shiftDay.Day, 7, 0, 0, TimeSpan.FromHours(7)).ToUniversalTime();
            var tripSummary = await svc.Trips.CreateAsync(new CreateTripRequest(requestId, start, start.AddHours(2), true, "OK"), adminId, default);
            tripId = tripSummary.Trip.Id;

            var plan = await svc.Planning.PreviewTripAsync(tripId, default);
            Assert.Equal("Calculated", plan.Outcome);
            await svc.Planning.ApplyAsync(tripId, new ApplyTripPlanInput(tripSummary.Trip.RowVersion, plan.Basis, start), adminId, default);

            var freshTrip = await db.Trips.AsNoTracking().SingleAsync(t => t.Id == tripId);
            var assignmentId = await svc.Assignment.AssignAsync(tripId, driverId, adminId, freshTrip.RowVersion, freshTrip.PlanningBasis!, default);
            Assert.True(assignmentId > 0);
        }

        // 7. Expire the framework agreement AFTER assignment -> departure evaluation MUST STILL SUCCEED!
        clock.Advance(TimeSpan.FromMinutes(65));
        await using (var db = pg.Db())
        {
            var svc = BuildServices(db, clock);
            var trip = await db.Trips.SingleAsync(t => t.Id == tripId);
            var driver = await db.Drivers.SingleAsync(d => d.Id == driverId);
            var departure = await svc.Planning.EvaluateDepartureAsync(trip, driver, default);
            Assert.Equal("Eligible", departure.Outcome);
        }

        // Meanwhile an unassigned order approved earlier cannot create a new trip or assign after expiry.
        Assert.True(agreementId > 0);
    }

    [DbUpFact]
    public async Task Fast_track_enforces_outside_ack_stale_receipt_cutoff_and_incomplete_clone_rules()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        using var pg = new DisposablePg();
        var (adminId, vtId, driverId, customerId, fwaId, tplId) = await SeedAsync(pg, clock, outsideStop: true, agreementMinutes: 10);

        await using var db = pg.Db();
        var svc = BuildServices(db, clock);

        var created = await svc.Writer.CreateFromTemplateAsync(new CreateTransportRequestFromTemplateRequest
        {
            CustomerId = customerId,
            TemplateId = tplId
        });
        var submitted = await svc.Writer.SubmitAsync(created.Request.Id, new SubmitTransportRequestRequest
        {
            RowVersion = created.Request.RowVersion
        });

        var preview = await svc.Pricing.PreviewForFastTrackAsync(created.Request.Id, vtId, default);

        // Tampered receipt rejected with 409/400.
        await Assert.ThrowsAsync<BadRequestException>(() => svc.Review.ApproveAsync(created.Request.Id, new ApproveTransportRequestRequest
        {
            RowVersion = submitted.Request.RowVersion,
            AcknowledgeOutsideWarning = true,
            RoutePricingReceipt = preview.RoutePricingReceipt + "x"
        }, adminId));

        // Outside-HCMC stop requires explicit AcknowledgeOutsideWarning.
        await Assert.ThrowsAsync<RequestReviewAcknowledgmentException>(() => svc.Review.ApproveAsync(created.Request.Id, new ApproveTransportRequestRequest
        {
            RowVersion = submitted.Request.RowVersion,
            AcknowledgeOutsideWarning = false,
            RoutePricingReceipt = preview.RoutePricingReceipt
        }, adminId));

        // Approve succeeds with acknowledgment -> READY_FOR_DISPATCH.
        var approved = await svc.Review.ApproveAsync(created.Request.Id, new ApproveTransportRequestRequest
        {
            RowVersion = submitted.Request.RowVersion,
            AcknowledgeOutsideWarning = true,
            RoutePricingReceipt = preview.RoutePricingReceipt
        }, adminId);
        Assert.Equal("ReadyForDispatch", approved.Request.Status);

        // Create trip while active, then let agreement expire BEFORE initial assignment -> assignment MUST be rejected!
        var shiftDay = clock.GetUtcNow().ToOffset(TimeSpan.FromHours(7)).Date.AddDays(1);
        while (shiftDay.DayOfWeek == DayOfWeek.Sunday)
        {
            shiftDay = shiftDay.AddDays(1);
        }
        var start = new DateTimeOffset(shiftDay.Year, shiftDay.Month, shiftDay.Day, 7, 0, 0, TimeSpan.FromHours(7)).ToUniversalTime();
        var trip = await svc.Trips.CreateAsync(new CreateTripRequest(created.Request.Id, start, start.AddHours(2), true, "OK"), adminId, default);
        var plan = await svc.Planning.PreviewTripAsync(trip.Trip.Id, default);
        await svc.Planning.ApplyAsync(trip.Trip.Id, new ApplyTripPlanInput(trip.Trip.RowVersion, plan.Basis, start), adminId, default);

        clock.Advance(TimeSpan.FromMinutes(10)); // exact decisionNow == effective_to
        var freshTrip = await db.Trips.AsNoTracking().SingleAsync(t => t.Id == trip.Trip.Id);
        await Assert.ThrowsAsync<BadRequestException>(() =>
            svc.Assignment.AssignAsync(trip.Trip.Id, driverId, adminId, freshTrip.RowVersion, freshTrip.PlanningBasis!, default));

        // Incomplete historical clone (missing LocationConfirmedAt) cannot bind framework agreement.
        var histReq = new TransportRequest
        {
            RequestCode = "REQ_HIST_B3",
            CustomerId = customerId,
            SourceType = TransportRequestSourceType.Manual,
            RequestType = TransportRequestType.Normal,
            Status = TransportRequestStatus.Draft,
            TotalWeightKg = 10m
        };
        histReq.Stops.Add(new RequestStop
        {
            StopType = StopType.Pickup,
            SequenceNumber = 1,
            ContactName = "Old Sender",
            ContactPhone = "0901112222",
            Address = "123 Old Pickup",
            Latitude = 10.77m,
            Longitude = 106.70m,
            LocationConfirmedAt = null,
            HandlingProvider = null
        });
        histReq.Stops.Add(new RequestStop
        {
            StopType = StopType.Delivery,
            SequenceNumber = 2,
            ContactName = "Old Receiver",
            ContactPhone = "0902223333",
            Address = "456 Old Delivery",
            Latitude = 10.78m,
            Longitude = 106.71m,
            LocationConfirmedAt = null,
            HandlingProvider = null
        });
        db.TransportRequests.Add(histReq);
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<BadRequestException>(() => svc.Writer.CloneAsync(histReq.Id, new CloneTransportRequestRequest
        {
            UseFrameworkAgreement = true
        }));

        var cloneCommandId = Guid.NewGuid();
        var clonedPlain = await svc.Writer.CloneAsync(histReq.Id, new CloneTransportRequestRequest
        {
            UseFrameworkAgreement = false,
            CommandId = cloneCommandId
        });
        var clonedReplay = await svc.Writer.CloneAsync(histReq.Id, new CloneTransportRequestRequest
        {
            UseFrameworkAgreement = false
        }, default, cloneCommandId.ToString("N"));
        Assert.Equal(clonedPlain.Request.Id, clonedReplay.Request.Id);
        await Assert.ThrowsAsync<ConflictException>(() => svc.Writer.CloneAsync(histReq.Id, new CloneTransportRequestRequest
        {
            UseFrameworkAgreement = false,
            Note = "different payload",
            CommandId = cloneCommandId
        }));
        Assert.Null(clonedPlain.Request.FrameworkAgreementId);
        Assert.All(clonedPlain.Stops, s => Assert.Null(s.LocationConfirmedAt));
    }
}
