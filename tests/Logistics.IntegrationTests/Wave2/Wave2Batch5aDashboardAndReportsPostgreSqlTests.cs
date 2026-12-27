using System.Data;
using Logistics.Application.Reports;
using Logistics.Contracts.Reports;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Reports;
using Logistics.IntegrationTests.Persistence;
using Logistics.IntegrationTests.Support;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Logistics.IntegrationTests.Wave2;

public sealed class Wave2Batch5aDashboardAndReportsPostgreSqlTests
{
    private static readonly DateOnly DecFrom = new(2026, 12, 1);
    private static readonly DateOnly DecTo = new(2026, 12, 31);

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

    private static async Task<long> ExecSeedScalarLongAsync(string connStr, string sql, params (string Name, object Value)[] args)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        // Isolated disposable test database only: bypass workflow transition triggers while seeding historical snapshots.
        await using (var disable = new NpgsqlCommand("SET LOCAL session_replication_role = 'replica';", conn, tx))
        {
            await disable.ExecuteNonQueryAsync();
        }

        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        var result = Convert.ToInt64(await cmd.ExecuteScalarAsync());
        await tx.CommitAsync();
        return result;
    }

    private static async Task ExecSeedAsync(string connStr, string sql, params (string Name, object Value)[] args)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        // Isolated disposable test database only: bypass workflow transition triggers while seeding historical snapshots.
        await using (var disable = new NpgsqlCommand("SET LOCAL session_replication_role = 'replica';", conn, tx))
        {
            await disable.ExecuteNonQueryAsync();
        }

        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        await cmd.ExecuteNonQueryAsync();
        await tx.CommitAsync();
    }

    private static LogisticsDbContext CreateDb(string connStr) =>
        new(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(connStr).Options);

    [DbUpFact]
    public async Task AdoNetReportReader_ReadOperationsAsync_ExcludesSoftDeletedRootsAndDescendantsAcrossAllChannels()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase("test_dbup_");
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var connStr = owned.ConnectionString;
        var reportedAt = DateTimeOffset.Parse("2026-12-10T10:00:00+07:00").ToUniversalTime();
        var plannedStart = DateTimeOffset.Parse("2026-12-10T09:00:00+07:00").ToUniversalTime();
        var plannedEnd = plannedStart.AddHours(2);

        var adminId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('adm_b5a',repeat('x',60),'ADMIN','ACTIVE',false) RETURNING account_id;");
        var vtId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3,is_active) VALUES ('VT_B5A','Xe 1.5t',1500,8,true) RETURNING vehicle_type_id;");
        var stdCustomerId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.customers(customer_code,customer_name,customer_type,phone,email,email_verified_at,is_regular,is_active) VALUES ('CUS_STD_B5A','Khach Le B5A','INDIVIDUAL','0905000001','std-b5a@example.invalid',@t,false,true) RETURNING customer_id;",
            ("t", reportedAt));
        var regCustomerId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.customers(customer_code,customer_name,customer_type,phone,email,email_verified_at,is_regular,is_active) VALUES ('CUS_REG_B5A','Khach Quen B5A','INDIVIDUAL','0905000002','reg-b5a@example.invalid',@t,true,true) RETURNING customer_id;",
            ("t", reportedAt));
        var agreementId = await ExecScalarLongAsync(
            connStr,
            """
            INSERT INTO public.customer_framework_agreements(
                agreement_number,customer_id,status,effective_from,effective_to,
                activated_at,activated_by_account_id,created_by_account_id)
            VALUES ('FA_B5A',@c,'ACTIVE',@ef,@et,@ef,@a,@a)
            RETURNING agreement_id;
            """,
            ("c", regCustomerId), ("ef", reportedAt.AddDays(-30)), ("et", reportedAt.AddDays(300)), ("a", adminId));

        async Task<long> AddRequestAsync(string code, long customerId, string type, long? parentId, long? faId)
        {
            return await ExecSeedScalarLongAsync(
                connStr,
                """
                INSERT INTO public.transport_requests(
                    request_code,customer_id,request_type,parent_request_id,status,source_type,
                    requested_pickup_at,requested_delivery_at,
                    framework_agreement_id,agreed_total_amount,pricing_vehicle_type_id,
                    framework_price_basis,framework_priced_at,
                    created_by_account_id,approved_at,approved_by_account_id)
                VALUES (@rc,@c,@rt,@p::bigint,'READY_FOR_DISPATCH','MANUAL',
                        @ps,@pe,
                        @fa::bigint,@amt::numeric,@vt::bigint,
                        CASE WHEN @fa::bigint IS NULL THEN NULL ELSE '{"fixture":true}'::jsonb END,
                        CASE WHEN @fa::bigint IS NULL THEN NULL ELSE @now END,
                        @a,@now,@a)
                RETURNING request_id;
                """,
                ("rc", code),
                ("c", customerId),
                ("rt", type),
                ("p", (object?)parentId ?? DBNull.Value),
                ("ps", plannedStart),
                ("pe", plannedEnd),
                ("fa", (object?)faId ?? DBNull.Value),
                ("amt", faId.HasValue ? (object)500_000m : DBNull.Value),
                ("vt", faId.HasValue ? (object)vtId : DBNull.Value),
                ("now", reportedAt),
                ("a", adminId));
        }

        async Task AddTripAndIncidentAsync(string tripCode, long requestId)
        {
            var tripId = await ExecSeedScalarLongAsync(
                connStr,
                """
                INSERT INTO public.trips(trip_code,request_id,status,planned_start_at,planned_end_at)
                VALUES (@tc,@r,'WAITING_ASSIGNMENT',@ps,@pe)
                RETURNING trip_id;
                """,
                ("tc", tripCode), ("r", requestId), ("ps", plannedStart), ("pe", plannedEnd));
            await ExecSeedAsync(
                connStr,
                """
                INSERT INTO public.incidents(
                    trip_id,reported_by_account_id,incident_type,severity,status,
                    description,continuation_status,reported_at)
                VALUES (@tr,@a,'OTHER','MEDIUM','OPEN',@d,'UNKNOWN',@rt);
                """,
                ("tr", tripId), ("a", adminId), ("d", "Inc " + tripCode), ("rt", reportedAt));
        }

        async Task SoftDeleteAsync(long requestId)
        {
            await ExecSeedAsync(
                connStr,
                """
                UPDATE public.transport_requests
                SET status='DRAFT', approved_at=NULL, approved_by_account_id=NULL,
                    deleted_at=@t, deleted_by_account_id=@a
                WHERE request_id=@r;
                """,
                ("t", reportedAt), ("a", adminId), ("r", requestId));
        }

        // 3 active chains: STANDARD root, REGULAR root, REDELIVERY child under active REGULAR root.
        var activeStd = await AddRequestAsync("REQ_B5A_STD_ACT", stdCustomerId, "NORMAL", null, null);
        await AddTripAndIncidentAsync("TRP_B5A_1", activeStd);

        var activeReg = await AddRequestAsync("REQ_B5A_REG_ACT", regCustomerId, "NORMAL", null, agreementId);
        await AddTripAndIncidentAsync("TRP_B5A_2", activeReg);

        var activeRegChild = await AddRequestAsync("REQ_B5A_REG_CHD", regCustomerId, "REDELIVERY", activeReg, null);
        await AddTripAndIncidentAsync("TRP_B5A_3", activeRegChild);

        // 4 excluded chains: soft-deleted STANDARD root, soft-deleted REGULAR root,
        // soft-deleted child under active STANDARD root, non-deleted child under soft-deleted STANDARD root.
        var deletedStd = await AddRequestAsync("REQ_B5A_STD_DEL", stdCustomerId, "NORMAL", null, null);
        await AddTripAndIncidentAsync("TRP_B5A_4", deletedStd);
        var activeChildOfDeletedStd = await AddRequestAsync("REQ_B5A_STD_CHD_ORPH", stdCustomerId, "REDELIVERY", deletedStd, null);
        await AddTripAndIncidentAsync("TRP_B5A_5", activeChildOfDeletedStd);
        await SoftDeleteAsync(deletedStd);

        var deletedReg = await AddRequestAsync("REQ_B5A_REG_DEL", regCustomerId, "NORMAL", null, agreementId);
        await AddTripAndIncidentAsync("TRP_B5A_6", deletedReg);
        await SoftDeleteAsync(deletedReg);

        var deletedChildOfActiveStd = await AddRequestAsync("REQ_B5A_STD_CHD_DEL", stdCustomerId, "REDELIVERY", activeStd, null);
        await AddTripAndIncidentAsync("TRP_B5A_7", deletedChildOfActiveStd);
        await SoftDeleteAsync(deletedChildOfActiveStd);

        await using var db = CreateDb(connStr);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");

        var reader = new AdoNetReportReader(db);

        var all = await reader.ReadOperationsAsync(
            ReportFilterValidator.ValidateAndNormalize(new ReportQuery(DecFrom, DecTo, "DAY", "ALL")));
        Assert.Equal(3, all.TripCohort.TotalTrips);
        Assert.Equal(3, all.IncidentCohort.TotalIncidents);

        var std = await reader.ReadOperationsAsync(
            ReportFilterValidator.ValidateAndNormalize(new ReportQuery(DecFrom, DecTo, "DAY", "STANDARD")));
        Assert.Equal(1, std.TripCohort.TotalTrips);
        Assert.Equal(1, std.IncidentCohort.TotalIncidents);

        var reg = await reader.ReadOperationsAsync(
            ReportFilterValidator.ValidateAndNormalize(new ReportQuery(DecFrom, DecTo, "DAY", "REGULAR")));
        Assert.Equal(2, reg.TripCohort.TotalTrips);
        Assert.Equal(2, reg.IncidentCohort.TotalIncidents);
    }

    [Fact]
    public async Task AdoNetReportReader_ReadOperationsFallbackAsync_MatchesSoftDeleteExclusionParity()
    {
        await using var db = InMemoryDbFactory.Create();
        var at = DateTimeOffset.Parse("2026-12-10T09:00:00+07:00").ToUniversalTime();

        db.TransportRequests.AddRange(
            new TransportRequest { Id = 1, CustomerId = 1, RequestCode = "STD-ACT", RequestType = TransportRequestType.Normal },
            new TransportRequest { Id = 2, CustomerId = 2, RequestCode = "REG-ACT", RequestType = TransportRequestType.Normal, FrameworkAgreementId = 10 },
            new TransportRequest { Id = 3, CustomerId = 2, RequestCode = "REG-CHD", RequestType = TransportRequestType.Redelivery, ParentRequestId = 2 },
            new TransportRequest { Id = 4, CustomerId = 1, RequestCode = "STD-DEL", RequestType = TransportRequestType.Normal, DeletedAt = at },
            new TransportRequest { Id = 5, CustomerId = 1, RequestCode = "STD-CHD-ORPH", RequestType = TransportRequestType.Redelivery, ParentRequestId = 4 },
            new TransportRequest { Id = 6, CustomerId = 2, RequestCode = "REG-DEL", RequestType = TransportRequestType.Normal, FrameworkAgreementId = 10, DeletedAt = at },
            new TransportRequest { Id = 7, CustomerId = 1, RequestCode = "STD-CHD-DEL", RequestType = TransportRequestType.Redelivery, ParentRequestId = 1, DeletedAt = at });

        for (var i = 1; i <= 7; i++)
        {
            db.Trips.Add(new Trip { Id = i, RequestId = i, TripCode = $"T-{i}", Status = TripStatus.WaitingAssignment, PlannedStartAt = at });
            db.Incidents.Add(new Incident { Id = i, TripId = i, IncidentType = IncidentType.Other, Status = IncidentStatus.Open, ContinuationStatus = "UNKNOWN", Description = $"I-{i}", ReportedAt = at });
        }

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var reader = new AdoNetReportReader(db);

        var all = await reader.ReadOperationsAsync(
            ReportFilterValidator.ValidateAndNormalize(new ReportQuery(DecFrom, DecTo, "DAY", "ALL")));
        Assert.Equal(3, all.TripCohort.TotalTrips);
        Assert.Equal(3, all.IncidentCohort.TotalIncidents);

        var std = await reader.ReadOperationsAsync(
            ReportFilterValidator.ValidateAndNormalize(new ReportQuery(DecFrom, DecTo, "DAY", "STANDARD")));
        Assert.Equal(1, std.TripCohort.TotalTrips);
        Assert.Equal(1, std.IncidentCohort.TotalIncidents);

        var reg = await reader.ReadOperationsAsync(
            ReportFilterValidator.ValidateAndNormalize(new ReportQuery(DecFrom, DecTo, "DAY", "REGULAR")));
        Assert.Equal(2, reg.TripCohort.TotalTrips);
        Assert.Equal(2, reg.IncidentCohort.TotalIncidents);
    }

    [DbUpFact]
    public async Task AdoNetReportReader_ReadPayrollAsync_ScopesSupplementsToIncludedMonths()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase("test_dbup_");
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var connStr = owned.ConnectionString;
        var paidAt = DateTimeOffset.Parse("2026-12-20T09:00:00+07:00").ToUniversalTime();

        var adminId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('adm_b5a_p',repeat('x',60),'ADMIN','ACTIVE',false) RETURNING account_id;");
        var drvAccId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('drv_b5a_p',repeat('x',60),'DRIVER','ACTIVE',false) RETURNING account_id;");
        var drvId = await ExecScalarLongAsync(
            connStr,
            """
            INSERT INTO public.drivers(account_id,driver_code,full_name,phone,license_number,license_expires_at,employment_status,hired_at)
            VALUES (@a,'DRV_B5A','Driver B5A','0905000010','LIC_B5A','2031-12-31','ACTIVE',DATE '2026-10-01')
            RETURNING driver_id;
            """,
            ("a", drvAccId));

        var novStmtId = await ExecScalarLongAsync(
            connStr,
            """
            INSERT INTO public.driver_payroll_statements(driver_id,month_start,standard_hours,status,snapshot,approved_at,paid_at)
            VALUES (@d,DATE '2026-11-01',176,'PAID','{"Amounts":{"GrossVnd":500000},"Attendance":[]}'::jsonb,@t,@t)
            RETURNING statement_id;
            """,
            ("d", drvId), ("t", paidAt.AddDays(-20)));
        var decStmtId = await ExecScalarLongAsync(
            connStr,
            """
            INSERT INTO public.driver_payroll_statements(driver_id,month_start,standard_hours,status,snapshot,approved_at,paid_at)
            VALUES (@d,DATE '2026-12-01',176,'PAID','{"Amounts":{"GrossVnd":800000},"Attendance":[]}'::jsonb,@t,@t)
            RETURNING statement_id;
            """,
            ("d", drvId), ("t", paidAt));

        await ExecAsync(
            connStr,
            """
            INSERT INTO public.driver_payroll_supplements(statement_id,amount_vnd,reason,operation_id,recorded_by)
            VALUES (@nov,100000,'Nov supplement',@op1,@a),
                   (@dec,250000,'Dec supplement',@op2,@a);
            """,
            ("nov", novStmtId), ("dec", decStmtId), ("op1", Guid.NewGuid()), ("op2", Guid.NewGuid()), ("a", adminId));

        await using var db = CreateDb(connStr);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");

        var reader = new AdoNetReportReader(db);
        var summary = await reader.ReadPayrollAsync(
            ReportFilterValidator.ValidateAndNormalize(new ReportQuery(DecFrom, DecTo, "DAY", "ALL")));

        Assert.True(summary.IsCoverageComplete);
        Assert.Equal(800_000m, summary.BaseKnownVnd);
        Assert.Equal(250_000m, summary.SupplementsKnownVnd);
        Assert.Equal(1_050_000m, summary.FinalizedTotalVnd);
    }
}
