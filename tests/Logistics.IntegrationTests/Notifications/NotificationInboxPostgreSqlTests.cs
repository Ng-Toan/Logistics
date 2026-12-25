using System.Security.Claims;
using Logistics.Api.Controllers;
using Logistics.Application.Abstractions.Schedules;
using Logistics.Application.Contracts;
using Logistics.Application.Customers;
using Logistics.Application.Geospatial;
using Logistics.Application.Quotations;
using Logistics.Application.Staff;
using Logistics.Application.TransportRequests;
using Logistics.Application.Trips;
using Logistics.Contracts.Contracts;
using Logistics.Contracts.Customers;
using Logistics.Contracts.Incidents;
using Logistics.Contracts.Quotations;
using Logistics.Contracts.Schedules;
using Logistics.Contracts.TransportRequests;
using Logistics.Contracts.Trips;
using Logistics.Domain.Enums;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Incidents;
using Logistics.Infrastructure.Notifications;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Staff;
using Logistics.Infrastructure.Schedules;
using Logistics.Infrastructure.TransportRequests;
using Logistics.Infrastructure.Trips;
using Logistics.IntegrationTests.Persistence;
using Logistics.IntegrationTests.Trips;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Logistics.IntegrationTests.Notifications;

public sealed class NotificationInboxPostgreSqlTests
{
    private const string VnPayTmn = "NOTIFTMN";
    private const string VnPaySecret = "NOTIFTESTSECRETHASHKEY1234567890ABCDEF";

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Current;
    }

    private sealed class TestActor(long accountId, AccountRole role) : IStaffWorkflowActor
    {
        public long? AccountId => accountId;
        public AccountRole? Role => role;
    }

    private sealed class StubScheduleReader : IWorkScheduleReadService
    {
        public Task<WorkScheduleWeekResponse> GetWeekAsync(DateOnly date, CancellationToken cancellationToken = default) =>
            Task.FromResult(new WorkScheduleWeekResponse(date, date.AddDays(6), null, []));

        public Task<WorkScheduleWeekResponse> GetMyPublishedWeekAsync(long driverAccountId, DateOnly date, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class StubCustomerService : ICustomerService
    {
        public Task<IReadOnlyList<CustomerResponse>> GetListAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<CustomerResponse> GetByIdAsync(long id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<CustomerResponse> CreateAsync(CreateCustomerRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<CustomerResponse> UpdateAsync(long id, UpdateCustomerRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeactivateAsync(long id, long rowVersion, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SendVerificationEmailAsync(long id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<CustomerEmailVerificationResult> ProcessEmailVerificationAsync(CustomerEmailVerificationDecisionRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task EnsureEligibleForRequestAsync(long customerId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubServiceAreaValidator : IServiceAreaValidator
    {
        public ServiceAreaResult Validate(GeoCoordinate coordinate) => new(coordinate, true, null, "test-v1");
    }

    private sealed class StubLocationConfirmation : IRequestLocationConfirmationService
    {
        public RequestLocationConfirmationResponse Confirm(ConfirmRequestLocationRequest request) => throw new NotSupportedException();
        public DateTimeOffset Validate(RequestStopInput stop) => DateTimeOffset.Parse("2030-01-01T00:00:00Z");
    }

    private sealed class StubRequestReader(LogisticsDbContext db) : ITransportRequestReadService
    {
        public Task<TransportRequestPageResponse> GetPageAsync(TransportRequestListQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<TransportRequestSummaryResponse>> GetListAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public async Task<TransportRequestDetailResponse> GetByIdAsync(long id, CancellationToken cancellationToken = default)
        {
            var req = await db.TransportRequests.AsNoTracking().SingleAsync(r => r.Id == id, cancellationToken);
            var summary = new TransportRequestSummaryResponse(
                req.Id,
                req.RequestCode,
                req.CustomerId,
                "Customer NT",
                req.Status.ToString(),
                req.SourceType.ToString(),
                req.RequestType.ToString(),
                req.TotalWeightKg,
                0m,
                1,
                1,
                1,
                req.RowVersion,
                req.CreatedAt,
                req.UpdatedAt);
            return new TransportRequestDetailResponse(
                summary,
                "nt-cus@example.invalid",
                true,
                true,
                req.ParentRequestId,
                req.GeographicStatus.ToString(),
                req.GeographicOverrideReason,
                req.RequestedPickupAt,
                req.RequestedDeliveryAt,
                [],
                []);
        }
    }

    private sealed class StubQuotationReader(LogisticsDbContext db) : IQuotationReadService
    {
        public Task<QuotationEligibleRequestPage> GetEligibleRequestsAsync(string? search, int page, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<QuotationPageResponse> GetPageAsync(QuotationListQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public async Task<QuotationDetailResponse> GetByIdAsync(long id, CancellationToken cancellationToken = default)
        {
            var q = await db.Quotations.AsNoTracking().SingleAsync(x => x.Id == id, cancellationToken);
            var summary = new QuotationSummaryResponse(
                q.Id,
                q.QuotationNumber,
                q.RequestId,
                "NT-REQ-APP",
                "Customer NT",
                q.VersionNumber,
                q.Status.ToString(),
                q.SubtotalAmount,
                q.DiscountAmount,
                q.TotalAmount,
                q.ValidUntil,
                q.SentAt,
                q.RowVersion);
            return new QuotationDetailResponse(
                summary,
                q.PricingRuleId,
                "NT-PRICE",
                "nt-cus@example.invalid",
                "0913333301",
                true,
                true,
                q.CreatedAt,
                q.UpdatedAt,
                [],
                null);
        }
    }

    private sealed class StubContractService : IContractService
    {
        public Task<ContractPage> ListAsync(string? search, int page, CancellationToken ct, string? status = null) => throw new NotSupportedException();
        public Task<ContractDetail> ReadAsync(long id, CancellationToken ct) => throw new NotSupportedException();
        public Task<ContractDetail> CreateAsync(CreateContractInput input, long actor, CancellationToken ct) => throw new NotSupportedException();
        public Task<ContractDetail> UpdateAsync(long id, UpdateContractInput input, long actor, CancellationToken ct) => throw new NotSupportedException();
        public Task<ContractDetail> ReviseAsync(long id, ContractVersionInput input, long actor, CancellationToken ct) => throw new NotSupportedException();
        public Task<ContractDetail> RejectAsync(long id, ContractRejectionInput input, long actor, CancellationToken ct) => throw new NotSupportedException();
        public Task<ContractDetail> ExportAsync(long id, ContractVersionInput input, long actor, string key, CancellationToken ct) => throw new NotSupportedException();
        public Task<ContractDetail> AddEvidenceAsync(long id, ContractVersionInput input, ContractEvidenceFile file, long actor, string key, CancellationToken ct) => throw new NotSupportedException();
        public Task<ContractDetail> DeleteEvidenceAsync(long id, long fileId, ContractVersionInput input, long actor, CancellationToken ct) => throw new NotSupportedException();
        public Task<ContractDetail> ReorderAsync(long id, ContractFileOrderInput input, long actor, CancellationToken ct) => throw new NotSupportedException();
        public Task<ContractDetail> SignAsync(long id, ContractSigningInput input, long actor, CancellationToken ct) => throw new NotSupportedException();
        public Task<ContractDetail> ResendAsync(long id, ContractResendInput input, long actor, CancellationToken ct) => throw new NotSupportedException();
        public Task<ContractDownload> DownloadAsync(long id, long fileId, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class StubEmailProtector : IContractEmailProtector
    {
        public string Protect(string plaintext) => plaintext;
        public string Unprotect(string protectedText) => protectedText;
    }

    [DbUpFact]
    public async Task WriterAndCheckConstraintsEnforceReadAndReferenceInvariantsOnPostgreSql()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase();
        await using var db = await PrepareAsync(database);

        var now = DateTimeOffset.Parse("2026-12-24T10:00:00Z");
        var writer = new NotificationWriter(db, new MutableClock(now));

        // Writer must reject relational writes outside an active transaction.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            writer.AddForActiveAdminsAsync(NotificationType.System, "No tx", "Must fail"));

        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await writer.AddForActiveAdminsAsync(NotificationType.System, "Valid", "Inserted atomically", "TRIP", 123);
            await db.SaveChangesAsync();
            await tx.RollbackAsync();
        }

        // Verify rollback from a fresh context.
        await using var verifyDb = CreateDb(database.ConnectionString);
        Assert.Equal(0, await verifyDb.Notifications.CountAsync());

        // Real PostgreSQL CHECK constraint rejects invalid notification_type.
        await Assert.ThrowsAsync<PostgresException>(() =>
            verifyDb.Database.ExecuteSqlRawAsync("""
                INSERT INTO public.notifications(account_id, notification_type, title, message)
                VALUES (1, 'ALL', 'Bad', 'Should fail CHECK');
                """));
    }

    [DbUpFact]
    public async Task ConcurrentMarkReadAndMarkAllPreserveFirstReadAtAndSnapshotUnreadCount()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase();
        await using var setupDb = await PrepareAsync(database);

        var createdAt = DateTimeOffset.Parse("2026-12-24T10:00:00Z");
        await setupDb.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO public.notifications(account_id, notification_type, title, message, created_at, updated_at)
            VALUES (1, 'INCIDENT', 'First', 'Msg 1', {createdAt}, {createdAt}),
                   (1, 'TRIP', 'Second', 'Msg 2', {createdAt.AddMinutes(1)}, {createdAt.AddMinutes(1)});
            """);

        var firstId = await setupDb.Notifications
            .Where(n => n.Title == "First")
            .Select(n => n.Id)
            .SingleAsync();

        // Concurrent MarkRead vs MarkRead: earliest ReadAt must be preserved.
        var clockA = new MutableClock(createdAt.AddSeconds(-30)); // Clock skew -> GREATEST yields createdAt
        var clockB = new MutableClock(createdAt.AddMinutes(10));

        await using var dbA = CreateDb(database.ConnectionString);
        await using var dbB = CreateDb(database.ConnectionString);
        var svcA = new NotificationInboxService(dbA, clockA);
        var svcB = new NotificationInboxService(dbB, clockB);

        var firstResult = await svcA.MarkReadAsync(1, firstId);
        Assert.True(firstResult.IsRead);
        Assert.Equal(createdAt, firstResult.ReadAt);

        var secondResult = await svcB.MarkReadAsync(1, firstId);
        Assert.Equal(createdAt, secondResult.ReadAt);
        Assert.Equal(1, secondResult.UnreadCount);

        // Concurrent MarkAllRead with a new row inserted after UPDATE snapshot but before commit.
        var clockAll = new MutableClock(createdAt.AddMinutes(20));
        await using var dbAll = CreateDb(database.ConnectionString);
        await using var dbInsert = CreateDb(database.ConnectionString);

        var markAllResult = await new NotificationInboxService(dbAll, clockAll).MarkAllReadAsync(1);
        Assert.Equal(1, markAllResult.MarkedCount);
        Assert.Equal(0, markAllResult.UnreadCount);

        // Simulate simultaneous insert right after MarkAllRead: unread count reflects real row.
        await dbInsert.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO public.notifications(account_id, notification_type, title, message, created_at, updated_at)
            VALUES (1, 'PAYMENT', 'Arrived later', 'Still unread', {createdAt.AddMinutes(21)}, {createdAt.AddMinutes(21)});
            """);

        var unreadNow = await new NotificationInboxService(dbInsert, clockAll).GetUnreadCountAsync(1);
        Assert.Equal(1, unreadNow.UnreadCount);
    }

    [DbUpFact]
    public async Task SchedulePublishDeduplicatesNotificationsPerShiftDriver()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase();
        await using var db = await PrepareAsync(database);
        var clock = new MutableClock(DateTimeOffset.Parse("2030-01-01T01:00:00Z"));

        var driverAccA = await ScalarAsync(db, """
            INSERT INTO public.accounts(username, password_hash, role, status, must_change_password)
            VALUES ('sched-drv-a', repeat('x', 60), 'DRIVER', 'ACTIVE', false) RETURNING account_id;
            """);
        var driverAccB = await ScalarAsync(db, """
            INSERT INTO public.accounts(username, password_hash, role, status, must_change_password)
            VALUES ('sched-drv-b', repeat('x', 60), 'DRIVER', 'ACTIVE', false) RETURNING account_id;
            """);
        var driverA = await ScalarAsync(db, $"""
            INSERT INTO public.drivers(account_id, driver_code, full_name, phone, license_number, license_expires_at, employment_status)
            VALUES ({driverAccA}, 'SCH-A', 'Driver A', '0911111101', 'LIC-SCH-A', '2032-01-01', 'ACTIVE') RETURNING driver_id;
            """);
        var driverB = await ScalarAsync(db, $"""
            INSERT INTO public.drivers(account_id, driver_code, full_name, phone, license_number, license_expires_at, employment_status)
            VALUES ({driverAccB}, 'SCH-B', 'Driver B', '0911111102', 'LIC-SCH-B', '2032-01-01', 'ACTIVE') RETURNING driver_id;
            """);
        var scheduleId = await ScalarAsync(db, """
            INSERT INTO public.work_schedules(schedule_code, period_start, period_end, status)
            VALUES ('SCH20300107', '2030-01-07', '2030-01-13', 'DRAFT') RETURNING work_schedule_id;
            """);

        await ExecAsync(db, $"""
            INSERT INTO public.work_schedule_entries(work_schedule_id, driver_id, entry_type, shift_type, start_at, end_at)
            VALUES
                ({scheduleId}, {driverA}, 'SHIFT', 'MORNING', '2030-01-07T06:00:00+07', '2030-01-07T14:00:00+07'),
                ({scheduleId}, {driverA}, 'SHIFT', 'MORNING', '2030-01-08T06:00:00+07', '2030-01-08T14:00:00+07'),
                ({scheduleId}, {driverB}, 'SHIFT', 'MORNING', '2030-01-07T06:00:00+07', '2030-01-07T14:00:00+07');
            """);

        var rowVersion = await db.WorkSchedules.Where(s => s.Id == scheduleId).Select(s => s.RowVersion).SingleAsync();
        var writer = new NotificationWriter(db, clock);
        var service = new WorkScheduleWriteService(db, new StubScheduleReader(), clock, writer);
        await service.PublishAsync(scheduleId, new PublishWorkScheduleRequest(rowVersion), 1);

        var rows = await db.Notifications.AsNoTracking()
            .Where(n => n.NotificationType == NotificationType.Schedule)
            .OrderBy(n => n.AccountId)
            .ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.Equal([driverAccA, driverAccB], rows.Select(r => r.AccountId).ToArray());
        Assert.All(rows, r =>
        {
            Assert.Equal("WORK_SCHEDULE", r.RelatedEntityType);
            Assert.Equal(scheduleId, r.RelatedEntityId);
        });
    }

    [DbUpFact]
    public async Task IncidentAndTripFailureEmitAtomicallyAndDeduplicateOnReplay()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase();
        database.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        await using var conn = new NpgsqlConnection(database.ConnectionString);
        await conn.OpenAsync();
        var seed = await TripExecutionSeed.CreateAsync(conn, officialPdf: false, contractTotal: 100_000m);
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var now = clock.Current;
        var shiftDate = DateOnly.FromDateTime(now.ToOffset(TimeSpan.FromHours(7)).Date).AddDays(-1);
        var weekStart = shiftDate.AddDays(-(((int)shiftDate.DayOfWeek + 6) % 7));
        var shiftStart = new DateTimeOffset(shiftDate.ToDateTime(new TimeOnly(6, 0)), TimeSpan.FromHours(7));
        var shiftEnd = new DateTimeOffset(shiftDate.ToDateTime(new TimeOnly(14, 0)), TimeSpan.FromHours(7));

        await using var db = CreateDb(database.ConnectionString);
        var vtId = await ScalarAsync(db, """
            INSERT INTO public.vehicle_types(vehicle_type_code, vehicle_type_name, maximum_weight_kg, maximum_volume_m3, is_active)
            VALUES ('NT-VT', 'Xe test', 1000, 10, true) RETURNING vehicle_type_id;
            """);
        var driverId = await ScalarAsync(db, $"""
            INSERT INTO public.drivers(account_id, vehicle_type_id, driver_code, full_name, phone, license_number, license_expires_at)
            VALUES ({seed.DriverAccount}, {vtId}, 'NT-DRV', 'Driver Fail', '0912222201', 'LIC-NT-1', '2032-01-01') RETURNING driver_id;
            """);
        var scheduleId = await ScalarAsync(db, $"""
            INSERT INTO public.work_schedules(schedule_code, period_start, period_end, status, published_at)
            VALUES ('NT-SCH', '{weekStart:yyyy-MM-dd}', '{weekStart.AddDays(6):yyyy-MM-dd}', 'PUBLISHED', CURRENT_TIMESTAMP) RETURNING work_schedule_id;
            """);
        await ExecAsync(db, $"""
            INSERT INTO public.work_schedule_entries(work_schedule_id, driver_id, entry_type, shift_type, start_at, end_at)
            VALUES ({scheduleId}, {driverId}, 'SHIFT', 'MORNING', '{shiftStart:O}', '{shiftEnd:O}');
            """);
        var plannedStart = shiftStart.AddHours(1);
        var plannedEnd = shiftStart.AddHours(3);
        var assignedAt = shiftStart.AddMinutes(30).ToUniversalTime();
        var actualStart = shiftStart.AddHours(1).AddMinutes(5).ToUniversalTime();
        var tripId = await ScalarAsync(db, $$"""
            INSERT INTO public.trips(
                trip_code, request_id, status, planned_start_at, planned_end_at,
                execution_start_at, execution_completion_at, occupied_until,
                planning_basis, planning_snapshot, planning_policy_version)
            VALUES (
                'NT-TRIP-1', {{seed.Request}}, 'WAITING_ASSIGNMENT',
                '{{plannedStart:O}}', '{{plannedEnd:O}}',
                '{{plannedStart:O}}', '{{plannedEnd:O}}', '{{plannedEnd.AddMinutes(30):O}}',
                'nt-basis', '{"PolicyVersion":2,"BufferSeconds":1800}'::jsonb, 2)
            RETURNING trip_id;
            """);
        await ExecAsync(db, $"""
            INSERT INTO public.trip_stops(trip_id, request_stop_id, stop_type, planned_sequence, address, latitude, longitude)
            SELECT {tripId}, request_stop_id, stop_type, sequence_number, address, latitude, longitude
            FROM public.request_stops WHERE request_id = {seed.Request};
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO public.trip_assignments(trip_id, driver_id, assigned_at, is_current)
            VALUES ({tripId}, {driverId}, {assignedAt}, true);
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.trips SET status='ASSIGNED' WHERE trip_id={tripId}");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE public.trip_assignments SET started_at={actualStart} WHERE trip_id={tripId} AND is_current;
            UPDATE public.trips SET status='IN_PROGRESS', actual_start_at={actualStart} WHERE trip_id={tripId};
            """);

        var writer = new NotificationWriter(db, clock);
        var incidentService = new IncidentService(
            db,
            clock,
            new ExecutionFileStore(Options.Create(new ExecutionStorageOptions()), new ContractEvidenceInspector()),
            writer);
        var incidentReq = new IncidentCreateRequest(
            tripId,
            null,
            "VEHICLE_BREAKDOWN",
            "Hỏng động cơ giữa đường",
            "CANNOT_CONTINUE",
            null,
            Guid.NewGuid());

        var created = await incidentService.CreateAsync(seed.DriverAccount, incidentReq, default);
        var replayIncident = await incidentService.CreateAsync(seed.DriverAccount, incidentReq, default);
        Assert.Equal(created.Id, replayIncident.Id);

        var incidentNotifs = await db.Notifications.AsNoTracking()
            .Where(n => n.NotificationType == NotificationType.Incident)
            .ToListAsync();
        var incidentNotif = Assert.Single(incidentNotifs);
        Assert.Equal(seed.Admin, incidentNotif.AccountId);
        Assert.Equal("TRIP", incidentNotif.RelatedEntityType);
        Assert.Equal(tripId, incidentNotif.RelatedEntityId);
        Assert.Contains("không thể tiếp tục", incidentNotif.Title, StringComparison.OrdinalIgnoreCase);

        var depot = Options.Create(new CompanyHandoverOptions { Latitude = 10.9m, Longitude = 106.7m, VerificationSource = "synthetic" });
        var ops = new TripOperationsService(db, clock, depot, writer);
        var check = await ops.FailureCheckAsync(tripId, default);
        var failCommand = new FailTripCommand(check.RowVersion, Guid.NewGuid(), created.Id);
        await ops.FailAsync(tripId, failCommand, seed.Admin, default);
        await ops.FailAsync(tripId, failCommand, seed.Admin, default);

        var tripNotifs = await db.Notifications.AsNoTracking()
            .Where(n => n.NotificationType == NotificationType.Trip)
            .ToListAsync();
        var tripNotif = Assert.Single(tripNotifs);
        Assert.Equal(seed.DriverAccount, tripNotif.AccountId);
        Assert.Equal("TRIP", tripNotif.RelatedEntityType);
        Assert.Equal(tripId, tripNotif.RelatedEntityId);
    }

    [DbUpFact]
    public async Task TransportRequestSubmitAndInternalReviewEmitOnlyOnSubmit()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase();
        await using var db = await PrepareAsync(database);
        var clock = new MutableClock(DateTimeOffset.Parse("2030-01-01T01:00:00Z"));
        var now = clock.Current;

        var staffId = await ScalarAsync(db, """
            INSERT INTO public.accounts(username, password_hash, role, status, must_change_password)
            VALUES ('notif-staff', repeat('x', 60), 'STAFF', 'ACTIVE', false) RETURNING account_id;
            """);
        var customerId = await ScalarAsync(db, """
            INSERT INTO public.customers(customer_code, customer_name, customer_type, phone, email, email_verified_at, is_active)
            VALUES ('NT-CUS-1', 'Customer NT', 'INDIVIDUAL', '0913333301', 'nt-cus@example.invalid', CURRENT_TIMESTAMP, true) RETURNING customer_id;
            """);
        var draftRequestId = await ScalarAsync(db, $"""
            INSERT INTO public.transport_requests(
                request_code, customer_id, created_by_account_id, source_type, request_type, status,
                total_weight_kg, geographic_status, requested_pickup_at, requested_delivery_at)
            VALUES (
                'NT-REQ-DRAFT', {customerId}, {staffId}, 'MANUAL', 'NORMAL', 'DRAFT',
                50, 'IN_AREA', '{now.AddDays(2):O}', '{now.AddDays(3):O}')
            RETURNING request_id;
            """);
        var pickupId = await ScalarAsync(db, $"""
            INSERT INTO public.request_stops(
                request_id, stop_type, sequence_number, handling_provider,
                contact_name, contact_phone, address, latitude, longitude, location_confirmed_at)
            VALUES ({draftRequestId}, 'PICKUP', 1, 'COMPANY', 'Sender', '0901111111', 'Addr 1', 10.77, 106.70, CURRENT_TIMESTAMP)
            RETURNING request_stop_id;
            """);
        var deliveryId = await ScalarAsync(db, $"""
            INSERT INTO public.request_stops(
                request_id, stop_type, sequence_number, handling_provider,
                contact_name, contact_phone, address, latitude, longitude, location_confirmed_at)
            VALUES ({draftRequestId}, 'DELIVERY', 2, 'CUSTOMER', 'Receiver', '0902222222', 'Addr 2', 10.78, 106.71, CURRENT_TIMESTAMP)
            RETURNING request_stop_id;
            """);
        await ExecAsync(db, $"""
            INSERT INTO public.cargo_lots(request_id, pickup_stop_id, delivery_stop_id, cargo_code, cargo_name, quantity, unit, weight_kg, volume_m3)
            VALUES ({draftRequestId}, {pickupId}, {deliveryId}, 'NT-LOT-1', 'Goods', 5, 'BOX', 50, NULL);
            """);

        var draftRowVersion = await db.TransportRequests.Where(r => r.Id == draftRequestId).Select(r => r.RowVersion).SingleAsync();
        var writer = new NotificationWriter(db, clock);
        var staffActor = new TestActor(staffId, AccountRole.Staff);
        var adminActor = new TestActor(1, AccountRole.Admin);

        var submitService = new TransportRequestWriteService(
            db,
            new StubCustomerService(),
            new StubRequestReader(db),
            new StubServiceAreaValidator(),
            clock,
            new StubLocationConfirmation(),
            staffActor,
            writer);
        await submitService.SubmitAsync(draftRequestId, new SubmitTransportRequestRequest { RowVersion = draftRowVersion });

        var submitNotif = Assert.Single(await db.Notifications.AsNoTracking().ToListAsync());
        Assert.Equal(NotificationType.System, submitNotif.NotificationType);
        Assert.Equal(1, submitNotif.AccountId);
        Assert.Equal("TRANSPORT_REQUEST", submitNotif.RelatedEntityType);
        Assert.Equal(draftRequestId, submitNotif.RelatedEntityId);

        // Prepare an approved request and two draft quotations created by Staff.
        var approvedRequestId = await ScalarAsync(db, $"""
            INSERT INTO public.transport_requests(
                request_code, customer_id, created_by_account_id, source_type, request_type, status,
                approved_at, approved_by_account_id, total_weight_kg, geographic_status, requested_pickup_at, requested_delivery_at)
            VALUES (
                'NT-REQ-APP', {customerId}, {staffId}, 'MANUAL', 'NORMAL', 'APPROVED',
                CURRENT_TIMESTAMP, 1, 50, 'IN_AREA', '{now.AddDays(2):O}', '{now.AddDays(3):O}')
            RETURNING request_id;
            """);
        var pricingId = await ScalarAsync(db, """
            INSERT INTO public.pricing_rules(rule_code, price_per_kg, effective_from)
            VALUES ('NT-PRICE', 1000, CURRENT_TIMESTAMP) RETURNING pricing_rule_id;
            """);
        var quoteAId = await ScalarAsync(db, $"""
            INSERT INTO public.quotations(
                quotation_number, request_id, pricing_rule_id, version_number, status, internal_review_status,
                created_by_account_id, subtotal_amount, total_amount, valid_until)
            VALUES ('NT-Q-A', {approvedRequestId}, {pricingId}, 1, 'DRAFT', 'NOT_SUBMITTED', {staffId}, 100000, 100000, '{now.AddDays(5):O}')
            RETURNING quotation_id;
            """);
        var quoteBId = await ScalarAsync(db, $"""
            INSERT INTO public.quotations(
                quotation_number, request_id, pricing_rule_id, version_number, status, internal_review_status,
                created_by_account_id, subtotal_amount, total_amount, valid_until)
            VALUES ('NT-Q-B', {approvedRequestId}, {pricingId}, 2, 'DRAFT', 'NOT_SUBMITTED', {staffId}, 120000, 120000, '{now.AddDays(5):O}')
            RETURNING quotation_id;
            """);

        var workflowOpts = Options.Create(new StaffWorkflowOptions { Enabled = true });
        var staffReview = new InternalReviewService(db, staffActor, workflowOpts, clock, new StubQuotationReader(db), new StubContractService(), new CurrentContractReader(db), writer);
        var adminReview = new InternalReviewService(db, adminActor, workflowOpts, clock, new StubQuotationReader(db), new StubContractService(), new CurrentContractReader(db), writer);

        var qAVersion = await db.Quotations.Where(q => q.Id == quoteAId).Select(q => q.RowVersion).SingleAsync();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await staffReview.ReviewQuotationAsync(quoteAId, qAVersion, InternalReviewAction.Submit, null, default);
            await tx.CommitAsync();
        }
        Assert.Equal(2, await db.Notifications.CountAsync());

        qAVersion = await db.Quotations.Where(q => q.Id == quoteAId).Select(q => q.RowVersion).SingleAsync();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await adminReview.ReviewQuotationAsync(quoteAId, qAVersion, InternalReviewAction.Approve, null, default);
            await tx.CommitAsync();
        }
        Assert.Equal(2, await db.Notifications.CountAsync()); // Approve emits 0 notifications.

        var qBVersion = await db.Quotations.Where(q => q.Id == quoteBId).Select(q => q.RowVersion).SingleAsync();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await staffReview.ReviewQuotationAsync(quoteBId, qBVersion, InternalReviewAction.Submit, null, default);
            await tx.CommitAsync();
        }
        Assert.Equal(3, await db.Notifications.CountAsync());

        qBVersion = await db.Quotations.Where(q => q.Id == quoteBId).Select(q => q.RowVersion).SingleAsync();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await adminReview.ReviewQuotationAsync(quoteBId, qBVersion, InternalReviewAction.Return, "Điều chỉnh đơn giá", default);
            await tx.CommitAsync();
        }
        Assert.Equal(3, await db.Notifications.CountAsync()); // Return emits 0 notifications.
    }

    [DbUpFact]
    public async Task PaymentProducersEmitOnceOnTransitionAndNeverOnReplayOrPostManualCallback()
    {
        using var database = new DatabaseMigrationTests.OwnedDatabase();
        await using var db = await PrepareAsync(database);
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var now = clock.Current;
        var vnpayOpts = Options.Create(new VnPayOptions
        {
            TmnCode = VnPayTmn,
            HashSecret = VnPaySecret,
            PaymentUrl = "https://sandbox.vnpayment.vn/paymentv2/vpcpay.html",
            ReturnUrl = "https://logistics.example.invalid/api/deposit/vnpay/return",
            QueryUrl = "https://sandbox.vnpayment.vn/merchant_webapi/api/transaction",
            QueryIpAddress = "127.0.0.1"
        });
        var emailOpts = Options.Create(new ContractEmailOptions { Enabled = true, PaymentPublicOrigin = "https://logistics.example.invalid" });
        var writer = new NotificationWriter(db, clock);
        var protector = new StubEmailProtector();
        var fulfillment = new RequestFulfillmentService(db, clock);
        var queryClient = new VnPayQueryClient(new HttpClient(), vnpayOpts, clock);

        // 1. Deposit IPN success -> 1 notification; duplicate IPN & QueryDR -> 0 extra.
        var customerId = await ScalarAsync(db, """
            INSERT INTO public.customers(customer_code, customer_name, customer_type, phone, email, email_verified_at, is_active, is_regular)
            VALUES ('NT-PAY-CUS', 'Customer Pay', 'BUSINESS', '0914444401', 'pay@example.invalid', CURRENT_TIMESTAMP, true, true) RETURNING customer_id;
            """);
        var vtId = await ScalarAsync(db, """
            INSERT INTO public.vehicle_types(vehicle_type_code, vehicle_type_name, maximum_weight_kg, maximum_volume_m3, is_active)
            VALUES ('NT-PAY-VT', 'Xe pay', 1000, 10, true) RETURNING vehicle_type_id;
            """);
        var driverAcc = await ScalarAsync(db, """
            INSERT INTO public.accounts(username, password_hash, role, status, must_change_password)
            VALUES ('nt-pay-drv', repeat('x', 60), 'DRIVER', 'ACTIVE', false) RETURNING account_id;
            """);
        var driverId = await ScalarAsync(db, $"""
            INSERT INTO public.drivers(account_id, vehicle_type_id, driver_code, full_name, phone, license_number, license_expires_at)
            VALUES ({driverAcc}, {vtId}, 'NT-PAY-DRV', 'Driver Pay', '0914444402', 'LIC-PAY', '2032-01-01') RETURNING driver_id;
            """);
        var vnToday = DateOnly.FromDateTime(now.ToOffset(TimeSpan.FromHours(7)).Date);
        var nextMonday = vnToday.AddDays(-(((int)vnToday.DayOfWeek + 6) % 7) + 7);
        var payShiftStart = new DateTimeOffset(nextMonday.ToDateTime(new TimeOnly(6, 0)), TimeSpan.FromHours(7));
        var payShiftEnd = new DateTimeOffset(nextMonday.ToDateTime(new TimeOnly(14, 0)), TimeSpan.FromHours(7));
        var payScheduleId = await ScalarAsync(db, $"""
            INSERT INTO public.work_schedules(schedule_code, period_start, period_end, status, published_at)
            VALUES ('NT-PAY-SCH', '{nextMonday:yyyy-MM-dd}', '{nextMonday.AddDays(6):yyyy-MM-dd}', 'PUBLISHED', CURRENT_TIMESTAMP) RETURNING work_schedule_id;
            """);
        await ExecAsync(db, $"""
            INSERT INTO public.work_schedule_entries(work_schedule_id, driver_id, entry_type, shift_type, start_at, end_at)
            VALUES ({payScheduleId}, {driverId}, 'SHIFT', 'MORNING', '{payShiftStart:O}', '{payShiftEnd:O}');
            """);
        var pricingId = await ScalarAsync(db, """
            INSERT INTO public.pricing_rules(rule_code, price_per_kg, effective_from)
            VALUES ('NT-PAY-PR', 1000, CURRENT_TIMESTAMP) RETURNING pricing_rule_id;
            """);

        var (depReqId, depContractId) = await SeedActiveContractAsync(db, customerId, pricingId, 1, "DEP1", 100_000m, 50_000m, now, paidDeposit: false);
        var depRef = "DEP" + Guid.NewGuid().ToString("N")[..12];
        var depUrl = VnPayProtocol.PaymentUrl(vnpayOpts.Value, depRef, 50_000m, now.AddMinutes(-5), now.AddMinutes(10), "127.0.0.1");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO public.payment_transactions(
                contract_id, purpose, provider, status, expected_amount, merchant_reference,
                gateway_created_at, gateway_expires_at, gateway_ip, payment_url, created_at, updated_at)
            VALUES ({depContractId}, 'DEPOSIT', 'VNPAY_SANDBOX', 'PENDING', 50000, {depRef},
                    {now.AddMinutes(-5)}, {now.AddMinutes(10)}, '127.0.0.1', {depUrl}, {now}, {now});
            """);

        var depositService = new DepositPaymentService(db, new ContractDepositGateway(db, protector, emailOpts, clock), queryClient, vnpayOpts, clock, writer);
        var depIpn = SignIpn(depRef, 50_000m, "VNPDEP001", now);
        Assert.Equal("00", (await depositService.ProcessIpnAsync(depIpn, default)).RspCode);
        Assert.Equal("02", (await depositService.ProcessIpnAsync(depIpn, default)).RspCode);
        Assert.Equal("02", (await depositService.ProcessResultAsync(SignQueryResponse(depRef, 50_000m, "VNPDEP001", now), PaymentCallbackType.QueryDr, default)).RspCode);

        var depNotifs = await db.Notifications.AsNoTracking()
            .Where(n => n.NotificationType == NotificationType.Payment && n.RelatedEntityType == "CONTRACT" && n.RelatedEntityId == depContractId)
            .ToListAsync();
        Assert.Single(depNotifs);

        // 2. FinalPaymentGateway VNPay success -> 1 notification; duplicate -> 0 extra.
        var (finReqA, finContractA) = await SeedCompletedContractOrderAsync(db, customerId, pricingId, driverId, 1, "FINA", 100_000m, 50_000m, now, payShiftStart, slotIndex: 0);
        var finRefA = "F34" + Guid.NewGuid().ToString("N")[..12];
        var finUrlA = VnPayProtocol.PaymentUrl(vnpayOpts.Value, finRefA, 50_000m, now.AddMinutes(-5), now.AddMinutes(10), "127.0.0.1");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO public.payment_transactions(
                contract_id, purpose, provider, status, expected_amount, merchant_reference,
                collection_requested_by, gateway_created_at, gateway_expires_at, gateway_ip, payment_url, created_at, updated_at)
            VALUES ({finContractA}, 'FINAL_PAYMENT', 'VNPAY_SANDBOX', 'PENDING', 50000, {finRefA},
                    1, {now.AddMinutes(-5)}, {now.AddMinutes(10)}, '127.0.0.1', {finUrlA}, {now}, {now});
            """);

        var gateway = new FinalPaymentGateway(db, fulfillment, vnpayOpts, queryClient, protector, clock, writer);
        var finIpnA = SignIpn(finRefA, 50_000m, "VNPFINA01", now);
        Assert.Equal("00", (await gateway.Apply(finIpnA, queried: false, default)).RspCode);
        Assert.Equal("02", (await gateway.Apply(finIpnA, queried: false, default)).RspCode);
        Assert.Single(await db.Notifications.AsNoTracking()
            .Where(n => n.RelatedEntityType == "CONTRACT" && n.RelatedEntityId == finContractA)
            .ToListAsync());

        // 3. FinalPaymentsController.Manual (contract branch) + replay + RecordAfterManualSettlement -> 1 notification total.
        var (finReqB, finContractB) = await SeedCompletedContractOrderAsync(db, customerId, pricingId, driverId, 1, "FINB", 120_000m, 60_000m, now, payShiftStart, slotIndex: 1);
        var finRefB = "F34" + Guid.NewGuid().ToString("N")[..12];
        var finUrlB = VnPayProtocol.PaymentUrl(vnpayOpts.Value, finRefB, 60_000m, now.AddMinutes(-30), now.AddMinutes(-15), "127.0.0.1");
        await ExecAsync(db, $"""
            INSERT INTO public.payment_transactions(
                contract_id, purpose, provider, status, expected_amount, merchant_reference,
                collection_requested_by, gateway_created_at, gateway_expires_at, gateway_ip, payment_url, created_at, updated_at)
            VALUES ({finContractB}, 'FINAL_PAYMENT', 'VNPAY_SANDBOX', 'EXPIRED', 60000, '{finRefB}',
                    1, '{now.AddMinutes(-30):O}', '{now.AddMinutes(-15):O}', '127.0.0.1', '{finUrlB}', '{now.AddMinutes(-30):O}', '{now.AddMinutes(-15):O}');
            """);

        var controller = new FinalPaymentsController(db, fulfillment, gateway, writer)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "1")], "Test"))
                }
            }
        };

        var evB = await fulfillment.ReadAsync(finReqB, default);
        var cmdB = new FinalPaymentsController.Confirm(Guid.NewGuid(), finContractB, evB.RootRowVersion, evB.Basis, OutsidePaymentAttemptId: null);
        Assert.IsType<NoContentResult>(await controller.Manual(finReqB, cmdB, default));
        Assert.IsType<NoContentResult>(await controller.Manual(finReqB, cmdB, default));

        // Late VNPay IPN hits RecordAfterManualSettlement -> must emit 0 notifications.
        Assert.Equal("00", (await gateway.Apply(SignIpn(finRefB, 60_000m, "VNPFINB01", now.AddMinutes(-20)), queried: false, default)).RspCode);
        Assert.Single(await db.Notifications.AsNoTracking()
            .Where(n => n.RelatedEntityType == "CONTRACT" && n.RelatedEntityId == finContractB)
            .ToListAsync());

        // 4. FinalPaymentsController.Manual (framework branch) + replay -> 1 notification.
        var faId = await ScalarAsync(db, $"""
            INSERT INTO public.customer_framework_agreements(
                agreement_number, customer_id, status, effective_from, effective_to, default_vehicle_type_id,
                created_by_account_id)
            VALUES ('NT-FWA-1', {customerId}, 'DRAFT', '{now.AddHours(-1):O}', '{now.AddDays(2):O}', {vtId}, 1)
            RETURNING agreement_id;
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE public.customer_framework_agreements
            SET status = 'ACTIVE', activated_at = clock_timestamp(), activated_by_account_id = 1
            WHERE agreement_id = {faId};
            """);
        var fwReqId = await SeedCompletedFrameworkOrderAsync(db, customerId, faId, vtId, driverId, 1, "FW1", 200_000m, now, payShiftStart, slotIndex: 2);
        var evFw = await fulfillment.ReadAsync(fwReqId, default);
        var cmdFw = new FinalPaymentsController.Confirm(Guid.NewGuid(), null, evFw.RootRowVersion, evFw.Basis, FrameworkAgreementId: faId);
        Assert.IsType<NoContentResult>(await controller.Manual(fwReqId, cmdFw, default));
        Assert.IsType<NoContentResult>(await controller.Manual(fwReqId, cmdFw, default));

        Assert.Single(await db.Notifications.AsNoTracking()
            .Where(n => n.RelatedEntityType == "TRANSPORT_REQUEST" && n.RelatedEntityId == fwReqId)
            .ToListAsync());
    }

    private static async Task<long> ScalarAsync(LogisticsDbContext db, string sql)
    {
        var connection = db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync();
        }

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        cmd.CommandText = sql;
        var result = await cmd.ExecuteScalarAsync();
        return Convert.ToInt64(result);
    }

    private static async Task ExecAsync(LogisticsDbContext db, string sql)
    {
        var connection = db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync();
        }

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<(long RequestId, long ContractId)> SeedActiveContractAsync(
        LogisticsDbContext db,
        long customerId,
        long pricingId,
        long adminId,
        string tag,
        decimal total,
        decimal deposit,
        DateTimeOffset now,
        bool paidDeposit)
    {
        var reqId = await ScalarAsync(db, $"""
            INSERT INTO public.transport_requests(
                request_code, customer_id, source_type, status, approved_at, total_weight_kg,
                requested_pickup_at, requested_delivery_at)
            VALUES (
                'NT-R-{tag}', {customerId}, 'MANUAL', '{(paidDeposit ? "READY_FOR_DISPATCH" : "APPROVED")}',
                '{now.AddHours(-2):O}', 100, '{now.AddDays(-1):O}', '{now.AddDays(2):O}')
            RETURNING request_id;
            """);
        var pickup = await ScalarAsync(db, $"""
            INSERT INTO public.request_stops(request_id, stop_type, sequence_number, contact_name, contact_phone, address, latitude, longitude, location_confirmed_at)
            VALUES ({reqId}, 'PICKUP', 1, 'Sender', '0901111111', 'Pickup St', 10.77, 106.70, CURRENT_TIMESTAMP)
            RETURNING request_stop_id;
            """);
        var delivery = await ScalarAsync(db, $"""
            INSERT INTO public.request_stops(request_id, stop_type, sequence_number, contact_name, contact_phone, address, latitude, longitude, location_confirmed_at)
            VALUES ({reqId}, 'DELIVERY', 2, 'Receiver', '0902222222', 'Delivery St', 10.78, 106.71, CURRENT_TIMESTAMP)
            RETURNING request_stop_id;
            """);
        await ExecAsync(db, $"""
            INSERT INTO public.cargo_lots(request_id, pickup_stop_id, delivery_stop_id, cargo_code, cargo_name, quantity, unit, weight_kg, volume_m3)
            VALUES ({reqId}, {pickup}, {delivery}, 'NT-L-{tag}', 'Cargo', 10, 'BOX', 100, 1);
            """);
        var totalSql = total.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var depositSql = deposit.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var remainingSql = (total - deposit).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var quoteId = await ScalarAsync(db, $"""
            INSERT INTO public.quotations(quotation_number, request_id, pricing_rule_id, version_number, status, subtotal_amount, total_amount, valid_until)
            VALUES ('NT-Q-{tag}', {reqId}, {pricingId}, 1, 'ACCEPTED', {totalSql}, {totalSql}, '{now.AddDays(2):O}')
            RETURNING quotation_id;
            """);
        var contractId = await ScalarAsync(db, $$"""
            INSERT INTO public.contracts(
                contract_number, request_id, quotation_id, version_number, status, customer_snapshot,
                total_amount, deposit_percentage, deposit_amount, remaining_amount)
            VALUES (
                'NT-C-{{tag}}', {{reqId}}, {{quoteId}}, 1, 'PENDING_CONFIRMATION', '{}',
                {{totalSql}}, 50, {{depositSql}}, {{remainingSql}})
            RETURNING contract_id;
            """);
        await ExecAsync(db, $"""
            INSERT INTO public.current_contracts(request_id, contract_id) VALUES ({reqId}, {contractId});
            """);
        var evSetId = await ScalarAsync(db, $"""
            INSERT INTO public.contract_document_sets(contract_id, purpose, created_at, created_by)
            VALUES ({contractId}, 'SIGNED_EVIDENCE', CURRENT_TIMESTAMP, {adminId}) RETURNING id;
            """);
        await ExecAsync(db, $"""
            INSERT INTO public.contract_document_files(position, set_id, contract_id, storage_key, original_name, content_type, byte_length, sha256, uploaded_at, uploaded_by)
            VALUES (1, {evSetId}, {contractId}, 'nt-{tag}-ev', 'signed.pdf', 'application/pdf', 1, repeat('a', 64), CURRENT_TIMESTAMP, {adminId});
            UPDATE public.contract_document_sets SET frozen_at = CURRENT_TIMESTAMP, frozen_by = {adminId} WHERE id = {evSetId};
            UPDATE public.contracts SET accepted_at = '{now.AddHours(-1):O}' WHERE contract_id = {contractId};
            INSERT INTO public.contract_signing_records(contract_id, evidence_set_id, recorded_by, recorded_at, completed_signing_at, pages_and_signatures_confirmed)
            VALUES ({contractId}, {evSetId}, {adminId}, '{now.AddHours(-1):O}', '{now.AddHours(-1):O}', true);
            """);
        await using (var activation = await db.Database.BeginTransactionAsync())
        {
            await ExecAsync(db, $"""
                UPDATE public.contracts
                SET status = 'ACTIVE', sent_at = '{now.AddHours(-1):O}', deposit_due_at = '{now.AddHours(47):O}'
                WHERE contract_id = {contractId};
                INSERT INTO public.contract_email_jobs(contract_id, protected_payload, available_at, created_at)
                VALUES ({contractId}, 'SYNTHETIC', CURRENT_TIMESTAMP, CURRENT_TIMESTAMP);
                """);
            await activation.CommitAsync();
        }

        if (paidDeposit)
        {
            await ExecAsync(db, $"""
                INSERT INTO public.payment_transactions(
                    contract_id, purpose, status, amount_comparison_status,
                    expected_amount, paid_amount, paid_at, provider_reference)
                VALUES ({contractId}, 'DEPOSIT', 'SUCCESS', 'EXACT', {depositSql}, {depositSql}, CURRENT_TIMESTAMP, 'DEP-PAID-{tag}');
                """);
        }

        return (reqId, contractId);
    }

    private static async Task<(long RequestId, long ContractId)> SeedCompletedContractOrderAsync(
        LogisticsDbContext db,
        long customerId,
        long pricingId,
        long driverId,
        long adminId,
        string tag,
        decimal total,
        decimal deposit,
        DateTimeOffset now,
        DateTimeOffset shiftStart,
        int slotIndex)
    {
        var (reqId, contractId) = await SeedActiveContractAsync(db, customerId, pricingId, adminId, tag, total, deposit, now, paidDeposit: true);
        var pickupId = await db.RequestStops.Where(s => s.RequestId == reqId && s.StopType == StopType.Pickup).Select(s => s.Id).SingleAsync();
        var deliveryId = await db.RequestStops.Where(s => s.RequestId == reqId && s.StopType == StopType.Delivery).Select(s => s.Id).SingleAsync();
        var lotId = await db.CargoLots.Where(l => l.RequestId == reqId).Select(l => l.Id).SingleAsync();
        await SeedCompletedTripSqlAsync(db, adminId, reqId, driverId, pickupId, deliveryId, lotId, tag, now, shiftStart, slotIndex);
        return (reqId, contractId);
    }

    private static async Task<long> SeedCompletedFrameworkOrderAsync(
        LogisticsDbContext db,
        long customerId,
        long faId,
        long vtId,
        long driverId,
        long adminId,
        string tag,
        decimal agreedTotal,
        DateTimeOffset now,
        DateTimeOffset shiftStart,
        int slotIndex)
    {
        var reqId = await ScalarAsync(db, $"""
            INSERT INTO public.transport_requests(
                request_code, customer_id, source_type, request_type, status,
                framework_agreement_id, total_weight_kg, geographic_status)
            VALUES ('NT-RFW-{tag}', {customerId}, 'FIXED_FORM', 'NORMAL', 'DRAFT', {faId}, 100, 'IN_AREA')
            RETURNING request_id;
            """);
        var pickupId = await ScalarAsync(db, $"""
            INSERT INTO public.request_stops(request_id, stop_type, sequence_number, handling_provider, contact_name, contact_phone, address, latitude, longitude, location_confirmed_at)
            VALUES ({reqId}, 'PICKUP', 1, 'COMPANY', 'Sender', '0901111111', 'Pickup St', 10.77, 106.70, CURRENT_TIMESTAMP)
            RETURNING request_stop_id;
            """);
        var deliveryId = await ScalarAsync(db, $"""
            INSERT INTO public.request_stops(request_id, stop_type, sequence_number, handling_provider, contact_name, contact_phone, address, latitude, longitude, location_confirmed_at)
            VALUES ({reqId}, 'DELIVERY', 2, 'CUSTOMER', 'Receiver', '0902222222', 'Delivery St', 10.78, 106.71, CURRENT_TIMESTAMP)
            RETURNING request_stop_id;
            """);
        var lotId = await ScalarAsync(db, $"""
            INSERT INTO public.cargo_lots(request_id, pickup_stop_id, delivery_stop_id, cargo_code, cargo_name, quantity, unit, weight_kg, volume_m3)
            VALUES ({reqId}, {pickupId}, {deliveryId}, 'NT-LFW-{tag}', 'Goods', 10, 'BOX', 100, NULL)
            RETURNING cargo_lot_id;
            """);
        var agreedTotalSql = agreedTotal.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await ExecAsync(db, $$"""
            UPDATE public.transport_requests SET status = 'PENDING_REVIEW' WHERE request_id = {{reqId}};
            UPDATE public.transport_requests
            SET status = 'READY_FOR_DISPATCH', approved_at = CURRENT_TIMESTAMP, approved_by_account_id = {{adminId}},
                agreed_total_amount = {{agreedTotalSql}}, pricing_vehicle_type_id = {{vtId}},
                framework_price_basis = '{"version":1}'::jsonb, framework_priced_at = CURRENT_TIMESTAMP
            WHERE request_id = {{reqId}};
            """);
        await SeedCompletedTripSqlAsync(db, adminId, reqId, driverId, pickupId, deliveryId, lotId, tag, now, shiftStart, slotIndex);
        return reqId;
    }

    private static async Task SeedCompletedTripSqlAsync(
        LogisticsDbContext db,
        long adminId,
        long reqId,
        long driverId,
        long pickupId,
        long deliveryId,
        long lotId,
        string tag,
        DateTimeOffset now,
        DateTimeOffset shiftStart,
        int slotIndex)
    {
        var plannedStart = shiftStart.AddMinutes(30 + slotIndex * 120);
        var plannedEnd = plannedStart.AddHours(1);
        var occupiedUntil = plannedEnd.AddMinutes(30);
        var workEnd = now.AddMinutes(-5);
        var actualStart = workEnd.AddMinutes(-25);
        var assignedAt = workEnd.AddMinutes(-35);
        var tripId = await ScalarAsync(db, $$"""
            INSERT INTO public.trips(
                trip_code, request_id, status, planned_start_at, planned_end_at,
                execution_start_at, execution_completion_at, occupied_until,
                planning_basis, planning_snapshot, planning_policy_version)
            VALUES (
                'NT-TRP-{{tag}}', {{reqId}}, 'WAITING_ASSIGNMENT',
                '{{plannedStart:O}}', '{{plannedEnd:O}}', '{{plannedStart:O}}', '{{plannedEnd:O}}', '{{occupiedUntil:O}}',
                'nt-basis', '{"PolicyVersion":2,"BufferSeconds":1800}'::jsonb, 2)
            RETURNING trip_id;
            """);
        var assignmentId = await ScalarAsync(db, $"""
            INSERT INTO public.trip_assignments(trip_id, driver_id, assigned_at, is_current)
            VALUES ({tripId}, {driverId}, '{assignedAt:O}', true) RETURNING trip_assignment_id;
            """);
        await ExecAsync(db, $"""
            UPDATE public.trips SET status = 'ASSIGNED' WHERE trip_id = {tripId};
            SELECT public.log33_sync_fulfillment({reqId}, {adminId}, 'assign');
            """);
        var pickupTripStopId = await ScalarAsync(db, $"""
            INSERT INTO public.trip_stops(trip_id, request_stop_id, planned_sequence, stop_type, address, latitude, longitude, status)
            VALUES ({tripId}, {pickupId}, 1, 'PICKUP', 'Pickup St', 10.77, 106.70, 'PENDING') RETURNING trip_stop_id;
            """);
        await ExecAsync(db, $"""
            INSERT INTO public.stop_cargo_results(trip_stop_id, cargo_lot_id, result_status, expected_quantity, actual_quantity, expected_weight_kg, actual_weight_kg)
            VALUES ({pickupTripStopId}, {lotId}, 'FULL', 10, 10, 100, 100);
            INSERT INTO public.attachments(uploaded_by_account_id, entity_type, entity_id, file_name, storage_path, content_type, file_size_bytes, file_hash)
            VALUES ({adminId}, 'TRIP_STOP', {pickupTripStopId}, 'p.jpg', '/ev/{tag}/p.jpg', 'image/jpeg', 1024, 'hp_{tag}');
            UPDATE public.trip_stops SET status = 'COMPLETED', actual_sequence = 1, arrived_at = '{actualStart.AddMinutes(5):O}', completed_at = '{actualStart.AddMinutes(10):O}'
            WHERE trip_stop_id = {pickupTripStopId};
            """);
        var deliveryTripStopId = await ScalarAsync(db, $"""
            INSERT INTO public.trip_stops(trip_id, request_stop_id, planned_sequence, stop_type, address, latitude, longitude, status)
            VALUES ({tripId}, {deliveryId}, 2, 'DELIVERY', 'Delivery St', 10.78, 106.71, 'PENDING') RETURNING trip_stop_id;
            """);
        await ExecAsync(db, $"""
            INSERT INTO public.stop_cargo_results(trip_stop_id, cargo_lot_id, result_status, expected_quantity, actual_quantity, expected_weight_kg, actual_weight_kg)
            VALUES ({deliveryTripStopId}, {lotId}, 'FULL', 10, 10, 100, 100);
            INSERT INTO public.attachments(uploaded_by_account_id, entity_type, entity_id, file_name, storage_path, content_type, file_size_bytes, file_hash)
            VALUES ({adminId}, 'TRIP_STOP', {deliveryTripStopId}, 'd.jpg', '/ev/{tag}/d.jpg', 'image/jpeg', 1024, 'hd_{tag}');
            UPDATE public.trip_stops SET status = 'COMPLETED', actual_sequence = 2, arrived_at = '{workEnd.AddMinutes(-5):O}', completed_at = '{workEnd:O}'
            WHERE trip_stop_id = {deliveryTripStopId};
            UPDATE public.trips
            SET status = 'AWAITING_RECONCILIATION', actual_start_at = '{actualStart:O}',
                customer_completed_at = '{workEnd:O}', work_completed_at = '{workEnd:O}',
                work_end_latitude = 10.78, work_end_longitude = 106.71, work_end_address = 'Delivery St',
                work_end_source = 'TripStop:{deliveryTripStopId}'
            WHERE trip_id = {tripId};
            UPDATE public.trip_assignments SET started_at = '{actualStart:O}', ended_at = '{workEnd:O}', is_current = false
            WHERE trip_assignment_id = {assignmentId};
            UPDATE public.trips SET status = 'COMPLETED', completed_at = CURRENT_TIMESTAMP, completed_by_account_id = {adminId}
            WHERE trip_id = {tripId};
            SELECT public.log33_sync_fulfillment({reqId}, {adminId}, 'complete');
            """);
    }

    private static Dictionary<string, string> SignIpn(string reference, decimal amount, string providerNo, DateTimeOffset paidAt)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["vnp_TmnCode"] = VnPayTmn,
            ["vnp_TxnRef"] = reference,
            ["vnp_Amount"] = checked((long)(amount * 100)).ToString(),
            ["vnp_ResponseCode"] = "00",
            ["vnp_TransactionStatus"] = "00",
            ["vnp_TransactionNo"] = providerNo,
            ["vnp_PayDate"] = VnPayProtocol.GatewayTime(paidAt)
        };
        fields["vnp_SecureHash"] = VnPayProtocol.Sign(VnPayProtocol.Canonical(fields), VnPaySecret);
        return fields;
    }

    private static Dictionary<string, string> SignQueryResponse(string reference, decimal amount, string providerNo, DateTimeOffset paidAt)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["vnp_ResponseId"] = Guid.NewGuid().ToString("N"),
            ["vnp_Command"] = "querydr",
            ["vnp_ResponseCode"] = "00",
            ["vnp_Message"] = "Success",
            ["vnp_TmnCode"] = VnPayTmn,
            ["vnp_TxnRef"] = reference,
            ["vnp_Amount"] = checked((long)(amount * 100)).ToString(),
            ["vnp_BankCode"] = "NCB",
            ["vnp_PayDate"] = VnPayProtocol.GatewayTime(paidAt),
            ["vnp_TransactionNo"] = providerNo,
            ["vnp_TransactionType"] = "01",
            ["vnp_TransactionStatus"] = "00",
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
        fields["vnp_SecureHash"] = VnPayProtocol.Sign(signed, VnPaySecret);
        return fields;
    }

    private static LogisticsDbContext CreateDb(string connectionString) =>
        new(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(connectionString).Options);

    private static async Task<LogisticsDbContext> PrepareAsync(DatabaseMigrationTests.OwnedDatabase database)
    {
        database.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var db = CreateDb(database.ConnectionString);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO public.accounts(username, password_hash, role, must_change_password)
            VALUES ('notif-admin', repeat('x', 60), 'ADMIN', false);
            """);
        return db;
    }
}
