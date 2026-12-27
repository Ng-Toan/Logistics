using System.Data.Common;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Application.Trips;
using Logistics.Contracts.Trips;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Trips;
using Logistics.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Logistics.IntegrationTests.Wave2;

public sealed class Wave2Batch4aPlanningPostgreSqlTests
{
    private static readonly TimeSpan VnOffset = TimeSpan.FromHours(7);

    private sealed class MutableClock(DateTimeOffset current) : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = current.ToUniversalTime();
        public override DateTimeOffset GetUtcNow() => Current.ToUniversalTime();
    }

    private sealed class FakeRoutingService : IRoutingService
    {
        public Task<RouteCalculationResult> CalculateAsync(IReadOnlyList<GeoCoordinate> points, CancellationToken cancellationToken)
        {
            var legs = new List<RouteLegResult>();
            for (var i = 0; i < points.Count - 1; i++)
            {
                legs.Add(new RouteLegResult(5_000, 600));
            }

            return Task.FromResult(new RouteCalculationResult(
                legs.Sum(l => l.DistanceMeters),
                legs.Sum(l => l.DurationSeconds),
                points.ToArray())
            {
                Legs = legs
            });
        }
    }

    private sealed class QueryCounterInterceptor : DbCommandInterceptor
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);
        public void Reset() => Interlocked.Exchange(ref _count, 0);

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            Interlocked.Increment(ref _count);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override InterceptionResult<object> ScalarExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<object> result)
        {
            Interlocked.Increment(ref _count);
            return base.ScalarExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private static DateTimeOffset TrimToSeconds(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, utc.Second, TimeSpan.Zero);
    }

    private static DateOnly NextMonday(DateTimeOffset now)
    {
        var d = DateOnly.FromDateTime(now.ToOffset(VnOffset).Date).AddDays(1);
        while (d.DayOfWeek != DayOfWeek.Monday)
        {
            d = d.AddDays(1);
        }

        return d;
    }

    private static DateOnly RecentWorkday(DateTimeOffset now)
    {
        var d = DateOnly.FromDateTime(now.ToOffset(VnOffset).Date).AddDays(-1);
        while (d.DayOfWeek == DayOfWeek.Sunday)
        {
            d = d.AddDays(-1);
        }

        return d;
    }

    private static IOptions<CompanyHandoverOptions> DepotOptions() => Options.Create(new CompanyHandoverOptions
    {
        Latitude = 10.85m,
        Longitude = 106.75m,
        VerificationSource = "wave2-b4a-depot"
    });

    private static LogisticsDbContext CreateDb(string connStr, DbCommandInterceptor? interceptor = null)
    {
        var builder = new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(connStr);
        if (interceptor is not null)
        {
            builder.AddInterceptors(interceptor);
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

    private static async Task<long> SeedActiveStandardPaidRequestAsync(
        string connStr,
        long adminId,
        long customerId,
        DateTimeOffset now,
        string tag)
    {
        var reqId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.transport_requests(request_code,customer_id,request_type,source_type,status,total_weight_kg,total_volume_m3,created_by_account_id,approved_at,approved_by_account_id) VALUES (@rc,@c,'NORMAL','MANUAL','APPROVED',100,0,@a,@t,@a) RETURNING request_id;",
            ("rc", "REQ-" + tag), ("c", customerId), ("a", adminId), ("t", now));
        var pickup = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.request_stops(request_id,stop_type,sequence_number,handling_provider,contact_name,contact_phone,address,latitude,longitude,location_confirmed_at) VALUES (@r,'PICKUP',1,'CUSTOMER','Sender','0901900010','123 Pickup St, HCMC',10.77,106.69,@t) RETURNING request_stop_id;",
            ("r", reqId), ("t", now));
        var delivery = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.request_stops(request_id,stop_type,sequence_number,handling_provider,contact_name,contact_phone,address,latitude,longitude,location_confirmed_at) VALUES (@r,'DELIVERY',2,'CUSTOMER','Receiver','0901900011','456 Delivery St, HCMC',10.78,106.70,@t) RETURNING request_stop_id;",
            ("r", reqId), ("t", now));
        await ExecAsync(
            connStr,
            "INSERT INTO public.cargo_lots(request_id,pickup_stop_id,delivery_stop_id,cargo_code,cargo_name,quantity,unit,weight_kg,volume_m3) VALUES (@r,@p,@d,@lc,'Goods',10,'BOX',100,NULL);",
            ("r", reqId), ("p", pickup), ("d", delivery), ("lc", "LOT-" + tag));

        var prId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.pricing_rules(rule_code,price_per_kg,effective_from) VALUES (@p,2000,@t) RETURNING pricing_rule_id;",
            ("p", "PR-" + tag), ("t", now));
        var qId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.quotations(quotation_number,request_id,pricing_rule_id,version_number,subtotal_amount,total_amount,valid_until,status,created_by_account_id) VALUES (@q,@r,@pr,1,1000000,1000000,@v,'DRAFT',@a) RETURNING quotation_id;",
            ("q", "QT-" + tag), ("r", reqId), ("pr", prId), ("v", now.AddDays(7)), ("a", adminId));
        await ExecAsync(
            connStr,
            "INSERT INTO public.quotation_charge_items(quotation_id,charge_type,description,quantity,unit_price,amount,sequence_number) VALUES (@q,'ADJUSTMENT','W2B4A fixture',1,1000000,1000000,1);",
            ("q", qId));
        await ExecAsync(connStr, "UPDATE public.quotations SET status='ACCEPTED' WHERE quotation_id=@q;", ("q", qId));

        var contractId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.contracts(contract_number,request_id,quotation_id,version_number,customer_snapshot,total_amount,deposit_percentage,deposit_amount,remaining_amount,status,created_by_account_id) VALUES (@cn,@r,@q,1,'{\"fixture\":true}'::jsonb,1000000,30,300000,700000,'DRAFT',@a) RETURNING contract_id;",
            ("cn", "CT-" + tag), ("r", reqId), ("q", qId), ("a", adminId));
        var due = TrimToSeconds(now.AddDays(2));
        var sentAt = due.AddHours(-48);
        await ExecAsync(connStr, "INSERT INTO public.current_contracts(request_id,contract_id) VALUES (@r,@c);", ("r", reqId), ("c", contractId));
        var setId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.contract_document_sets(contract_id,purpose,created_at,created_by) VALUES (@c,'SIGNED_EVIDENCE',@t,@a) RETURNING id;",
            ("c", contractId), ("t", sentAt), ("a", adminId));
        await ExecAsync(
            connStr,
            "INSERT INTO public.contract_document_files(set_id,contract_id,position,storage_key,original_name,content_type,byte_length,sha256,uploaded_at,uploaded_by) VALUES (@s,@c,1,@k,'ev.pdf','application/pdf',100,repeat('a',64),@t,@a);",
            ("s", setId), ("c", contractId), ("k", "w2b4a/" + Guid.NewGuid().ToString("N")), ("t", sentAt), ("a", adminId));
        await ExecAsync(connStr, "UPDATE public.contract_document_sets SET frozen_at=@t,frozen_by=@a WHERE id=@s;", ("t", sentAt), ("a", adminId), ("s", setId));
        await ExecAsync(connStr, "UPDATE public.contracts SET status='PENDING_CONFIRMATION',accepted_at=@t WHERE contract_id=@c;", ("t", sentAt), ("c", contractId));
        await ExecAsync(
            connStr,
            "INSERT INTO public.contract_signing_records(contract_id,evidence_set_id,recorded_by,recorded_at,completed_signing_at,pages_and_signatures_confirmed) VALUES (@c,@s,@a,@t,@t,true);",
            ("c", contractId), ("s", setId), ("a", adminId), ("t", sentAt));

        await using (var conn = new NpgsqlConnection(connStr))
        {
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await using (var cmd1 = new NpgsqlCommand("UPDATE public.contracts SET status='ACTIVE',sent_at=@sent,deposit_due_at=@due WHERE contract_id=@c;", conn, tx))
            {
                cmd1.Parameters.AddWithValue("sent", sentAt);
                cmd1.Parameters.AddWithValue("due", due);
                cmd1.Parameters.AddWithValue("c", contractId);
                await cmd1.ExecuteNonQueryAsync();
            }

            await using (var cmd2 = new NpgsqlCommand("INSERT INTO public.contract_email_jobs(contract_id,protected_payload,state,available_at,first_sent_at,created_at) VALUES (@c,'fixture','SENT',@sent,@sent,@sent);", conn, tx))
            {
                cmd2.Parameters.AddWithValue("c", contractId);
                cmd2.Parameters.AddWithValue("sent", sentAt);
                await cmd2.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
        }

        await ExecAsync(
            connStr,
            "INSERT INTO public.payment_transactions(contract_id,purpose,provider,merchant_reference,provider_reference,gateway_created_at,gateway_expires_at,gateway_ip,payment_url,status,expected_amount,paid_amount,amount_comparison_status,paid_at,created_at,updated_at) VALUES (@c,'DEPOSIT','VNPAY_SANDBOX',@mr,@pr,@gc,@ge,'127.0.0.1','https://example.invalid/pay','SUCCESS',300000,300000,'EXACT',@t,@t,@t);",
            ("c", contractId), ("mr", "W2B4A" + tag), ("pr", "VNP" + tag), ("gc", now.AddMinutes(-5)), ("ge", now.AddMinutes(10)), ("t", now));
        await ExecAsync(connStr, "UPDATE public.transport_requests SET status='READY_FOR_DISPATCH' WHERE request_id=@r;", ("r", reqId));
        return reqId;
    }

    private static async Task<(long AgreementId, long RequestId)> SeedFrameworkRequestAsync(
        string connStr,
        long adminId,
        long customerId,
        long vtId,
        DateTimeOffset now,
        string tag,
        bool suspendAgreement = false,
        long? existingAgreementId = null)
    {
        long faId;
        if (existingAgreementId.HasValue)
        {
            faId = existingAgreementId.Value;
        }
        else
        {
            var freshCustomerId = await ExecScalarLongAsync(
                connStr,
                "INSERT INTO public.customers(customer_code,customer_name,customer_type,phone,email,email_verified_at,is_active,is_regular) VALUES (@cc,@cn,'BUSINESS',@p,@e,@t,true,true) RETURNING customer_id;",
                ("cc", "FCUS_" + tag),
                ("cn", "Khách quen " + tag),
                ("p", "091" + Random.Shared.Next(1000000, 9999999)),
                ("e", $"fw_{tag}@example.invalid"),
                ("t", now));
            customerId = freshCustomerId;
            faId = await ExecScalarLongAsync(
                connStr,
                """
                INSERT INTO public.customer_framework_agreements(
                    agreement_number, customer_id, status, effective_from, effective_to,
                    default_vehicle_type_id, created_by_account_id)
                VALUES (@num, @cus, 'DRAFT', @from, @to, @vt, @adm)
                RETURNING agreement_id;
                """,
                ("num", "FWA-" + tag),
                ("cus", customerId),
                ("from", now.AddHours(-1)),
                ("to", now.AddDays(14)),
                ("vt", vtId),
                ("adm", adminId));
            await ExecAsync(
                connStr,
                "UPDATE public.customer_framework_agreements SET status='ACTIVE', activated_at=@t, activated_by_account_id=@adm WHERE agreement_id=@fa;",
                ("t", now), ("adm", adminId), ("fa", faId));
        }

        var reqId = await ExecScalarLongAsync(
            connStr,
            """
            INSERT INTO public.transport_requests(
                request_code, customer_id, source_type, request_type, status,
                framework_agreement_id, total_weight_kg, geographic_status, created_by_account_id)
            VALUES (@code, @cus, 'FIXED_FORM', 'NORMAL', 'DRAFT', @fa, 100, 'IN_AREA', @adm)
            RETURNING request_id;
            """,
            ("code", "FRQ-" + tag), ("cus", customerId), ("fa", faId), ("adm", adminId));
        var pickupId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.request_stops(request_id,stop_type,sequence_number,handling_provider,contact_name,contact_phone,address,latitude,longitude,location_confirmed_at) VALUES (@r,'PICKUP',1,'CUSTOMER','Sender','0901112222','123 Pickup St',10.77,106.70,@t) RETURNING request_stop_id;",
            ("r", reqId), ("t", now));
        var deliveryId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.request_stops(request_id,stop_type,sequence_number,handling_provider,contact_name,contact_phone,address,latitude,longitude,location_confirmed_at) VALUES (@r,'DELIVERY',2,'CUSTOMER','Receiver','0902223333','456 Delivery St',10.78,106.71,@t) RETURNING request_stop_id;",
            ("r", reqId), ("t", now));
        await ExecAsync(
            connStr,
            "INSERT INTO public.cargo_lots(request_id,pickup_stop_id,delivery_stop_id,cargo_code,cargo_name,quantity,unit,weight_kg,volume_m3) VALUES (@r,@p,@d,@c,'Goods',10,'BOX',100,NULL);",
            ("r", reqId), ("p", pickupId), ("d", deliveryId), ("c", "FLOT-" + tag));
        await ExecAsync(connStr, "UPDATE public.transport_requests SET status='PENDING_REVIEW' WHERE request_id=@r;", ("r", reqId));
        await ExecAsync(
            connStr,
            """
            UPDATE public.transport_requests
            SET status='READY_FOR_DISPATCH',
                approved_at=@t,
                approved_by_account_id=@adm,
                agreed_total_amount=350000,
                pricing_vehicle_type_id=@vt,
                framework_price_basis='{"version":1}'::jsonb,
                framework_priced_at=@t
            WHERE request_id=@r;
            """,
            ("r", reqId), ("t", now), ("adm", adminId), ("vt", vtId));

        if (suspendAgreement)
        {
            await ExecAsync(
                connStr,
                "UPDATE public.customer_framework_agreements SET status='SUSPENDED', status_reason='Suspended fixture' WHERE agreement_id=@fa;",
                ("fa", faId));
        }

        return (faId, reqId);
    }

    private static async Task<long> SeedDriverAsync(
        string connStr,
        string tag,
        long? vehicleTypeId,
        string employmentStatus = "ACTIVE",
        DateOnly? licenseExpiresAt = null,
        long? scheduleId = null,
        DateOnly? shiftDay = null)
    {
        var accId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES (@u,repeat('x',60),'DRIVER','ACTIVE',false) RETURNING account_id;",
            ("u", "drv_" + tag));
        var drvId = await ExecScalarLongAsync(
            connStr,
            """
            INSERT INTO public.drivers(account_id,driver_code,full_name,phone,license_number,license_expires_at,employment_status,vehicle_type_id)
            VALUES (@a,@c,@n,@p,@l,@exp,@st::varchar,@vt)
            RETURNING driver_id;
            """,
            ("a", accId),
            ("c", "DR_" + tag),
            ("n", "Driver " + tag),
            ("p", "090" + Random.Shared.Next(1000000, 9999999)),
            ("l", "LIC_" + tag),
            ("exp", (licenseExpiresAt ?? new DateOnly(2031, 12, 31)).ToDateTime(TimeOnly.MinValue)),
            ("st", employmentStatus),
            ("vt", vehicleTypeId.HasValue ? vehicleTypeId.Value : DBNull.Value));

        if (scheduleId.HasValue && shiftDay.HasValue)
        {
            await ExecAsync(
                connStr,
                "INSERT INTO public.work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at) VALUES (@ws,@d,'SHIFT','MORNING',@s,@e);",
                ("ws", scheduleId.Value),
                ("d", drvId),
                ("s", new DateTimeOffset(shiftDay.Value.ToDateTime(new TimeOnly(6, 0)), VnOffset).ToUniversalTime()),
                ("e", new DateTimeOffset(shiftDay.Value.ToDateTime(new TimeOnly(14, 0)), VnOffset).ToUniversalTime()));
        }

        return drvId;
    }

    private static async Task<long> CreatePlannedTripAsync(
        string connStr,
        long adminId,
        long reqId,
        DateTimeOffset startUtc,
        TimeProvider clock)
    {
        await using var db = CreateDb(connStr);
        var trips = new TripManagementService(db, clock);
        var planning = new TripPlanningService(db, new FakeRoutingService(), clock, DepotOptions());
        var created = await trips.CreateAsync(new CreateTripRequest(reqId, startUtc, startUtc.AddHours(2), true, "OK"), adminId, default);
        var preview = await planning.PreviewTripAsync(created.Trip.Id, default);
        Assert.Equal("Calculated", preview.Outcome);
        await planning.ApplyAsync(created.Trip.Id, new ApplyTripPlanInput(created.Trip.RowVersion, preview.Basis, startUtc), adminId, default);
        return created.Trip.Id;
    }

    [DbUpFact]
    public async Task CandidatesAsync_BoundedQueryCount_AndExactDtoAndChainBasisParityWithSingleDriverEvaluation()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase("test_dbup_");
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var connStr = owned.ConnectionString;
        var now = TrimToSeconds(DateTimeOffset.UtcNow);
        var clock = new MutableClock(now);
        var monday = NextMonday(now);
        var pastDay = RecentWorkday(now);
        var startUtc = new DateTimeOffset(monday.ToDateTime(new TimeOnly(9, 0)), VnOffset).ToUniversalTime();

        var adminId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('adm_b4a1',repeat('x',60),'ADMIN','ACTIVE',false) RETURNING account_id;");
        var customerId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.customers(customer_code,customer_name,customer_type,phone,email,email_verified_at,is_active) VALUES ('CUS_B4A1','Khách B4A1','INDIVIDUAL','0901000001','b4a1@example.invalid',@t,true) RETURNING customer_id;",
            ("t", now));
        var vtLight = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3,is_active) VALUES ('LT_1500','Xe nhẹ 1.5t',1500,8,true) RETURNING vehicle_type_id;");
        var vtHeavy = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3,is_active) VALUES ('HV_2500','Xe 2.5t',2500,12,true) RETURNING vehicle_type_id;");
        var vtInactive = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3,is_active) VALUES ('INACT_1500','Xe ngừng',1500,8,true) RETURNING vehicle_type_id;");
        var wsNext = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.work_schedules(schedule_code,period_start,period_end,status,published_at) VALUES ('WS_B4A1_NEXT',@ps,@pe,'PUBLISHED',@t) RETURNING work_schedule_id;",
            ("ps", monday.ToDateTime(TimeOnly.MinValue)),
            ("pe", monday.AddDays(6).ToDateTime(TimeOnly.MinValue)),
            ("t", now));

        // 8 distinct driver profiles covering hard checks, heavy vehicle, completed history, and failed history.
        await SeedDriverAsync(connStr, "d1_ok", vtLight, scheduleId: wsNext, shiftDay: monday);
        await SeedDriverAsync(connStr, "d2_hvy", vtHeavy, scheduleId: wsNext, shiftDay: monday);
        await SeedDriverAsync(connStr, "d3_nos", vtLight);
        await SeedDriverAsync(connStr, "d4_ina", vtInactive, scheduleId: wsNext, shiftDay: monday);
        await ExecAsync(connStr, "UPDATE public.vehicle_types SET is_active=false WHERE vehicle_type_id=@vt;", ("vt", vtInactive));
        await SeedDriverAsync(connStr, "d5_lve", vtLight, employmentStatus: "ON_LEAVE", scheduleId: wsNext, shiftDay: monday);
        await SeedDriverAsync(connStr, "d6_exp", vtLight, licenseExpiresAt: monday.AddDays(-1), scheduleId: wsNext, shiftDay: monday);
        var drvWithCompleted = await SeedDriverAsync(connStr, "d7_cmp", vtLight, scheduleId: wsNext, shiftDay: monday);
        var drvWithFailed = await SeedDriverAsync(connStr, "d8_fld", vtLight, scheduleId: wsNext, shiftDay: monday);

        // Give driver 7 a completed prior trip following the full LOG-33 reconciliation sequence.
        var cmpReqId = await SeedActiveStandardPaidRequestAsync(connStr, adminId, customerId, now, "CMP1");
        var cmpPickupId = await ExecScalarLongAsync(connStr, "SELECT request_stop_id FROM public.request_stops WHERE request_id=@r AND stop_type='PICKUP';", ("r", cmpReqId));
        var cmpDeliveryId = await ExecScalarLongAsync(connStr, "SELECT request_stop_id FROM public.request_stops WHERE request_id=@r AND stop_type='DELIVERY';", ("r", cmpReqId));
        var cmpLotId = await ExecScalarLongAsync(connStr, "SELECT cargo_lot_id FROM public.cargo_lots WHERE request_id=@r;", ("r", cmpReqId));
        var cmpTripStart = new DateTimeOffset(monday.ToDateTime(new TimeOnly(6, 0)), VnOffset).ToUniversalTime();
        var cmpActualStart = now.AddMinutes(-25);
        var cmpWorkEnd = now.AddMinutes(-5);
        var cmpTripId = await ExecScalarLongAsync(
            connStr,
            """
            INSERT INTO public.trips(
                trip_code, request_id, status, planned_start_at, planned_end_at,
                execution_start_at, execution_completion_at, occupied_until,
                planning_basis, planning_snapshot, planning_policy_version)
            VALUES ('TRP-CMP1', @r, 'WAITING_ASSIGNMENT', @s, @e, @s, @e, @occ, 'b-cmp', '{"PolicyVersion":2,"BufferSeconds":1800}'::jsonb, 2)
            RETURNING trip_id;
            """,
            ("r", cmpReqId), ("s", cmpTripStart), ("e", cmpTripStart.AddMinutes(30)), ("occ", cmpTripStart.AddMinutes(60)));
        var cmpAssignId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.trip_assignments(trip_id,driver_id,assigned_at,is_current) VALUES (@tr,@d,@a,true) RETURNING trip_assignment_id;",
            ("tr", cmpTripId), ("d", drvWithCompleted), ("a", now.AddMinutes(-35)));
        await ExecAsync(connStr, "UPDATE public.trips SET status='ASSIGNED' WHERE trip_id=@tr;", ("tr", cmpTripId));
        await ExecAsync(connStr, "SELECT public.log33_sync_fulfillment(@r, @a, 'assign');", ("r", cmpReqId), ("a", adminId));

        var cmpPickupTripStopId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.trip_stops(trip_id,request_stop_id,planned_sequence,stop_type,address,latitude,longitude,status) VALUES (@tr,@rs,1,'PICKUP','123 Pickup St, HCMC',10.77,106.69,'PENDING') RETURNING trip_stop_id;",
            ("tr", cmpTripId), ("rs", cmpPickupId));
        await ExecAsync(
            connStr,
            "INSERT INTO public.stop_cargo_results(trip_stop_id,cargo_lot_id,result_status,expected_quantity,actual_quantity,expected_weight_kg,actual_weight_kg) VALUES (@ps,@lot,'FULL',10,10,100,100);",
            ("ps", cmpPickupTripStopId), ("lot", cmpLotId));
        await ExecAsync(
            connStr,
            "INSERT INTO public.attachments(uploaded_by_account_id,entity_type,entity_id,file_name,storage_path,content_type,file_size_bytes,file_hash) VALUES (@a,'TRIP_STOP',@ps,'pickup.jpg','w2b4a/cmp-p.jpg','image/jpeg',1024,'w2b4a-cmp-p-hash');",
            ("a", adminId), ("ps", cmpPickupTripStopId));
        await ExecAsync(
            connStr,
            "UPDATE public.trip_stops SET status='COMPLETED', actual_sequence=1, arrived_at=@arr, completed_at=@done WHERE trip_stop_id=@ps;",
            ("ps", cmpPickupTripStopId), ("arr", cmpActualStart.AddMinutes(5)), ("done", cmpActualStart.AddMinutes(10)));

        var cmpDeliveryTripStopId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.trip_stops(trip_id,request_stop_id,planned_sequence,stop_type,address,latitude,longitude,status) VALUES (@tr,@rs,2,'DELIVERY','456 Delivery St, HCMC',10.78,106.70,'PENDING') RETURNING trip_stop_id;",
            ("tr", cmpTripId), ("rs", cmpDeliveryId));
        await ExecAsync(
            connStr,
            "INSERT INTO public.stop_cargo_results(trip_stop_id,cargo_lot_id,result_status,expected_quantity,actual_quantity,expected_weight_kg,actual_weight_kg) VALUES (@ds,@lot,'FULL',10,10,100,100);",
            ("ds", cmpDeliveryTripStopId), ("lot", cmpLotId));
        await ExecAsync(
            connStr,
            "INSERT INTO public.attachments(uploaded_by_account_id,entity_type,entity_id,file_name,storage_path,content_type,file_size_bytes,file_hash) VALUES (@a,'TRIP_STOP',@ds,'delivery.jpg','w2b4a/cmp-d.jpg','image/jpeg',1024,'w2b4a-cmp-d-hash');",
            ("a", adminId), ("ds", cmpDeliveryTripStopId));
        await ExecAsync(
            connStr,
            "UPDATE public.trip_stops SET status='COMPLETED', actual_sequence=2, arrived_at=@arr, completed_at=@done WHERE trip_stop_id=@ds;",
            ("ds", cmpDeliveryTripStopId), ("arr", cmpWorkEnd.AddMinutes(-5)), ("done", cmpWorkEnd));

        await ExecAsync(
            connStr,
            """
            UPDATE public.trips
            SET status='AWAITING_RECONCILIATION',
                actual_start_at=@s,
                customer_completed_at=@e,
                work_completed_at=@e,
                work_end_latitude=10.78,
                work_end_longitude=106.70,
                work_end_address='456 Delivery St, HCMC',
                work_end_source=@src
            WHERE trip_id=@tr;
            """,
            ("s", cmpActualStart), ("e", cmpWorkEnd), ("src", $"TripStop:{cmpDeliveryTripStopId}"), ("tr", cmpTripId));
        await ExecAsync(
            connStr,
            "UPDATE public.trip_assignments SET started_at=@s, ended_at=@e, is_current=false WHERE trip_assignment_id=@aid;",
            ("s", cmpActualStart), ("e", cmpWorkEnd), ("aid", cmpAssignId));
        await ExecAsync(
            connStr,
            "UPDATE public.trips SET status='COMPLETED', completed_at=CURRENT_TIMESTAMP, completed_by_account_id=@a WHERE trip_id=@tr;",
            ("a", adminId), ("tr", cmpTripId));
        await ExecAsync(connStr, "SELECT public.log33_sync_fulfillment(@r, @a, 'complete');", ("r", cmpReqId), ("a", adminId));

        // Give driver 8 a failed prior trip with explicit depot arrival evidence.
        var failReqId = await SeedActiveStandardPaidRequestAsync(connStr, adminId, customerId, now, "FLD1");
        var failTripId = await ExecScalarLongAsync(
            connStr,
            """
            INSERT INTO public.trips(
                trip_code, request_id, status, planned_start_at, planned_end_at,
                execution_start_at, execution_completion_at, occupied_until,
                planning_basis, planning_snapshot, planning_policy_version)
            VALUES ('TRP-FLD1', @r, 'WAITING_ASSIGNMENT', @s, @e, @s, @e, @occ, 'b-fld', '{"PolicyVersion":2,"BufferSeconds":1800}'::jsonb, 2)
            RETURNING trip_id;
            """,
            ("r", failReqId), ("s", cmpTripStart), ("e", cmpTripStart.AddMinutes(30)), ("occ", cmpTripStart.AddMinutes(60)));
        var failAssignId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.trip_assignments(trip_id,driver_id,assigned_at,is_current) VALUES (@tr,@d,@a,true) RETURNING trip_assignment_id;",
            ("tr", failTripId), ("d", drvWithFailed), ("a", now.AddMinutes(-30)));
        var failIncidentId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.incidents(trip_id,reported_by_account_id,incident_type,severity,status,description,continuation_status,related_driver_id) VALUES (@tr,@a,'OTHER','HIGH','OPEN','Fail B4A','CANNOT_CONTINUE',@d) RETURNING incident_id;",
            ("tr", failTripId), ("a", adminId), ("d", drvWithFailed));
        await using (var conn = new NpgsqlConnection(connStr))
        {
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await using (var c = new NpgsqlCommand("""
                UPDATE public.trips SET status='IN_PROGRESS', current_driver_id=@d, actual_start_at=@s WHERE trip_id=@tr;
                UPDATE public.trip_assignments SET started_at=@s WHERE trip_assignment_id=@aid;
                INSERT INTO public.gps_locations(trip_id,driver_id,latitude,longitude,source,recorded_at,received_at) VALUES (@tr,@d,10.77,106.69,'REAL',@g,@g);
                """, conn, tx))
            {
                c.Parameters.AddWithValue("d", drvWithFailed);
                c.Parameters.AddWithValue("s", now.AddMinutes(-20));
                c.Parameters.AddWithValue("tr", failTripId);
                c.Parameters.AddWithValue("aid", failAssignId);
                c.Parameters.AddWithValue("g", now.AddMinutes(-10));
                await c.ExecuteNonQueryAsync();
            }

            await using (var f = new NpgsqlCommand("""
                UPDATE public.trips SET status='FAILED', failed_at=@f, failed_by_account_id=@a, failure_incident_id=@i WHERE trip_id=@tr;
                UPDATE public.trip_assignments SET is_current=false, ended_at=@f WHERE trip_assignment_id=@aid;
                """, conn, tx))
            {
                f.Parameters.AddWithValue("f", now.AddMinutes(-5));
                f.Parameters.AddWithValue("aid", failAssignId);
                f.Parameters.AddWithValue("a", adminId);
                f.Parameters.AddWithValue("i", failIncidentId);
                f.Parameters.AddWithValue("tr", failTripId);
                await f.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
        }

        await ExecAsync(
            connStr,
            "INSERT INTO public.failed_trip_depot_arrivals(trip_id,driver_id,confirmed_at,latitude,longitude,address,location_source) VALUES (@tr,@d,@t,10.85,106.75,'502 Tô Ngọc Vân, HCMC','wave2-b4a');",
            ("tr", failTripId), ("d", drvWithFailed), ("t", now.AddMinutes(-1)));

        // Target waiting trip to evaluate all 8 candidates against.
        var targetReqId = await SeedActiveStandardPaidRequestAsync(connStr, adminId, customerId, now, "TGT1");
        var targetTripId = await CreatePlannedTripAsync(connStr, adminId, targetReqId, startUtc, clock);

        var counter = new QueryCounterInterceptor();
        IReadOnlyList<DriverPlanningResult> batched;
        await using (var db = CreateDb(connStr, counter))
        {
            var planning = new TripPlanningService(db, new FakeRoutingService(), clock, DepotOptions());
            counter.Reset();
            batched = await planning.CandidatesAsync(targetTripId, default);
        }

        Assert.Equal(8, batched.Count);
        Assert.True(counter.Count <= 25, $"Expected bounded query count <= 25 for 8 drivers, got {counter.Count}");

        // Verify byte-for-byte ChainBasis and full DTO parity against unbatched single-driver EvaluateAsync.
        await using (var singleDb = CreateDb(connStr))
        {
            var planning = new TripPlanningService(singleDb, new FakeRoutingService(), clock, DepotOptions());
            var trip = await singleDb.Trips.AsNoTracking().SingleAsync(t => t.Id == targetTripId);
            var manifest = await planning.LoadAsync(trip.RequestId, trip.Id, default);
            var drivers = await singleDb.Drivers.AsNoTracking().OrderBy(d => d.Id).ToArrayAsync();

            for (var i = 0; i < drivers.Length; i++)
            {
                var single = await planning.EvaluateAsync(trip, drivers[i], manifest, default);
                var batch = batched[i];
                Assert.Equal(single.DriverId, batch.DriverId);
                Assert.Equal(single.Outcome, batch.Outcome);
                Assert.Equal(single.ChainBasis, batch.ChainBasis);
                Assert.Equal(single.CoveringShiftId, batch.CoveringShiftId);
                Assert.Equal(single.CoveringShiftType, batch.CoveringShiftType);
                Assert.Equal(single.Issues.Select(x => x.Code), batch.Issues.Select(x => x.Code));
                Assert.Equal(
                    single.Conditions!.Select(c => (c.Code, c.Outcome)),
                    batch.Conditions!.Select(c => (c.Code, c.Outcome)));
                Assert.Equal(
                    single.Connections.Select(c => (c.TripId, c.Direction, c.Mode, c.Outcome)),
                    batch.Connections.Select(c => (c.TripId, c.Direction, c.Mode, c.Outcome)));
            }
        }

        Assert.True(pastDay < monday);
    }

    [DbUpFact]
    public async Task DirectAssignment_LockedWritePath_RejectsStaleCandidateEligibilityAfterConcurrentMutation()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase("test_dbup_");
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var connStr = owned.ConnectionString;
        var now = TrimToSeconds(DateTimeOffset.UtcNow);
        var clock = new MutableClock(now);
        var monday = NextMonday(now);
        var startUtc = new DateTimeOffset(monday.ToDateTime(new TimeOnly(9, 0)), VnOffset).ToUniversalTime();

        var adminId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('adm_b4a2',repeat('x',60),'ADMIN','ACTIVE',false) RETURNING account_id;");
        var customerId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.customers(customer_code,customer_name,customer_type,phone,email,email_verified_at,is_active,is_regular) VALUES ('CUS_B4A2','Khách B4A2','BUSINESS','0901000002','b4a2@example.invalid',@t,true,true) RETURNING customer_id;",
            ("t", now));
        var vtLight = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3,is_active) VALUES ('LT_B4A2','Xe nhẹ 1.5t',1500,8,true) RETURNING vehicle_type_id;");
        var wsNext = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.work_schedules(schedule_code,period_start,period_end,status,published_at) VALUES ('WS_B4A2',@ps,@pe,'PUBLISHED',@t) RETURNING work_schedule_id;",
            ("ps", monday.ToDateTime(TimeOnly.MinValue)),
            ("pe", monday.AddDays(6).ToDateTime(TimeOnly.MinValue)),
            ("t", now));
        var driverId = await SeedDriverAsync(connStr, "race1", vtLight, scheduleId: wsNext, shiftDay: monday);

        // Case A: Shift unpublished between CandidatesAsync and DirectAssignmentService.AssignAsync.
        var (faA, reqA) = await SeedFrameworkRequestAsync(connStr, adminId, customerId, vtLight, now, "RACEA");
        var tripA = await CreatePlannedTripAsync(connStr, adminId, reqA, startUtc, clock);
        await using (var db = CreateDb(connStr))
        {
            var planning = new TripPlanningService(db, new FakeRoutingService(), clock, DepotOptions());
            var candidate = Assert.Single(await planning.CandidatesAsync(tripA, default));
            Assert.Equal("Eligible", candidate.Outcome);

            var tripSnap = await db.Trips.AsNoTracking().SingleAsync(t => t.Id == tripA);
            await ExecAsync(connStr, "UPDATE public.work_schedules SET status='DRAFT', published_at=NULL WHERE work_schedule_id=@ws;", ("ws", wsNext));

            var assignService = new DirectAssignmentService(db, clock, planning);
            await Assert.ThrowsAnyAsync<Exception>(() =>
                assignService.AssignAsync(tripA, driverId, adminId, tripSnap.RowVersion, tripSnap.PlanningBasis!, candidate.ChainBasis!, default));
        }

        // Restore shift for Case B.
        await ExecAsync(connStr, "UPDATE public.work_schedules SET status='PUBLISHED', published_at=@t WHERE work_schedule_id=@ws;", ("t", now), ("ws", wsNext));

        // Case B: Framework agreement suspended between CandidatesAsync and DirectAssignmentService.AssignAsync.
        await using (var db = CreateDb(connStr))
        {
            var planning = new TripPlanningService(db, new FakeRoutingService(), clock, DepotOptions());
            var candidate = Assert.Single(await planning.CandidatesAsync(tripA, default));
            Assert.Equal("Eligible", candidate.Outcome);

            var tripSnap = await db.Trips.AsNoTracking().SingleAsync(t => t.Id == tripA);
            await ExecAsync(
                connStr,
                "UPDATE public.customer_framework_agreements SET status='SUSPENDED', status_reason='Race test' WHERE agreement_id=@fa;",
                ("fa", faA));

            var assignService = new DirectAssignmentService(db, clock, planning);
            await Assert.ThrowsAnyAsync<Exception>(() =>
                assignService.AssignAsync(tripA, driverId, adminId, tripSnap.RowVersion, tripSnap.PlanningBasis!, candidate.ChainBasis!, default));
        }

        // Case C: Competing assignment takes the same driver slot before AssignAsync runs.
        var (_, reqC1) = await SeedFrameworkRequestAsync(connStr, adminId, customerId, vtLight, now, "RACEC1");
        var (_, reqC2) = await SeedFrameworkRequestAsync(connStr, adminId, customerId, vtLight, now, "RACEC2");
        var tripC1 = await CreatePlannedTripAsync(connStr, adminId, reqC1, startUtc, clock);
        var tripC2 = await CreatePlannedTripAsync(connStr, adminId, reqC2, startUtc, clock);
        await using (var db = CreateDb(connStr))
        {
            var planning = new TripPlanningService(db, new FakeRoutingService(), clock, DepotOptions());
            var candidate = Assert.Single(await planning.CandidatesAsync(tripC1, default));
            Assert.Equal("Eligible", candidate.Outcome);
            var tripSnap1 = await db.Trips.AsNoTracking().SingleAsync(t => t.Id == tripC1);

            await using (var compDb = CreateDb(connStr))
            {
                var compPlanning = new TripPlanningService(compDb, new FakeRoutingService(), clock, DepotOptions());
                var compSnap = await compDb.Trips.AsNoTracking().SingleAsync(t => t.Id == tripC2);
                var compAssign = new DirectAssignmentService(compDb, clock, compPlanning);
                var compCand = Assert.Single(await compPlanning.CandidatesAsync(tripC2, default));
                await compAssign.AssignAsync(tripC2, driverId, adminId, compSnap.RowVersion, compSnap.PlanningBasis!, compCand.ChainBasis!, default);
            }

            var assignService = new DirectAssignmentService(db, clock, planning);
            await Assert.ThrowsAnyAsync<Exception>(() =>
                assignService.AssignAsync(tripC1, driverId, adminId, tripSnap1.RowVersion, tripSnap1.PlanningBasis!, candidate.ChainBasis!, default));
        }
    }

    [DbUpFact]
    public async Task TripManagement_EligibleRequestsAndPreview_BoundedQueries_FrozenFrameworkRedelivery_AndEdgeCases()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase("test_dbup_");
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var connStr = owned.ConnectionString;
        var now = TrimToSeconds(DateTimeOffset.UtcNow);
        var clock = new MutableClock(now);
        var monday = NextMonday(now);
        var startUtc = new DateTimeOffset(monday.ToDateTime(new TimeOnly(9, 0)), VnOffset).ToUniversalTime();

        var adminId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('adm_b4a3',repeat('x',60),'ADMIN','ACTIVE',false) RETURNING account_id;");
        var customerId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.customers(customer_code,customer_name,customer_type,phone,email,email_verified_at,is_active,is_regular) VALUES ('CUS_B4A3','Khách B4A3','BUSINESS','0901000003','b4a3@example.invalid',@t,true,true) RETURNING customer_id;",
            ("t", now));
        var vtLight = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3,is_active) VALUES ('LT_B4A3','Xe nhẹ 1.5t',1500,8,true) RETURNING vehicle_type_id;");
        var wsNext = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.work_schedules(schedule_code,period_start,period_end,status,published_at) VALUES ('WS_B4A3',@ps,@pe,'PUBLISHED',@t) RETURNING work_schedule_id;",
            ("ps", monday.ToDateTime(TimeOnly.MinValue)),
            ("pe", monday.AddDays(6).ToDateTime(TimeOnly.MinValue)),
            ("t", now));
        var driverId = await SeedDriverAsync(connStr, "rdl", vtLight, scheduleId: wsNext, shiftDay: monday);

        // 15 unrelated DRAFT requests to prove EligibleRequestsAsync / PreviewAsync stay tightly scoped.
        for (var i = 0; i < 15; i++)
        {
            await ExecAsync(
                connStr,
                "INSERT INTO public.transport_requests(request_code,customer_id,request_type,source_type,status,total_weight_kg,total_volume_m3,created_by_account_id) VALUES (@c,@cus,'NORMAL','MANUAL','DRAFT',100,0,@a);",
                ("c", $"DRF-{i:D2}"), ("cus", customerId), ("a", adminId));
        }

        var stdPaidReqId = await SeedActiveStandardPaidRequestAsync(connStr, adminId, customerId, now, "ELGSTD");
        var (_, fwActiveReqId) = await SeedFrameworkRequestAsync(connStr, adminId, customerId, vtLight, now, "ELGFWA", suspendAgreement: false);
        var (_, fwSuspendedReqId) = await SeedFrameworkRequestAsync(connStr, adminId, customerId, vtLight, now, "SUSPFWA", suspendAgreement: true);
        var alreadyHasTripReqId = await SeedActiveStandardPaidRequestAsync(connStr, adminId, customerId, now, "HASTRP");
        await CreatePlannedTripAsync(connStr, adminId, alreadyHasTripReqId, startUtc, clock);

        // Frozen (SUSPENDED) framework root whose trip FAILED with 0 collected cargo + UNCOLLECTED redelivery child.
        var (frozenFaId, frozenRootReqId) = await SeedFrameworkRequestAsync(connStr, adminId, customerId, vtLight, now, "FRZROOT", suspendAgreement: false);
        var frozenTripId = await CreatePlannedTripAsync(connStr, adminId, frozenRootReqId, startUtc, clock);
        var frozenAssignId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.trip_assignments(trip_id,driver_id,assigned_at,is_current) VALUES (@tr,@d,@a,true) RETURNING trip_assignment_id;",
            ("tr", frozenTripId), ("d", driverId), ("a", now.AddMinutes(-30)));
        var incId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.incidents(trip_id,reported_by_account_id,incident_type,severity,status,description,continuation_status,related_driver_id) VALUES (@tr,@a,'OTHER','HIGH','OPEN','Fail frozen root','CANNOT_CONTINUE',@d) RETURNING incident_id;",
            ("tr", frozenTripId), ("a", adminId), ("d", driverId));
        await using (var conn = new NpgsqlConnection(connStr))
        {
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await using (var c = new NpgsqlCommand("""
                UPDATE public.trips SET status='IN_PROGRESS', current_driver_id=@d, actual_start_at=@s WHERE trip_id=@tr;
                UPDATE public.trip_assignments SET started_at=@s WHERE trip_assignment_id=@aid;
                INSERT INTO public.gps_locations(trip_id,driver_id,latitude,longitude,source,recorded_at,received_at) VALUES (@tr,@d,10.77,106.70,'REAL',@g,@g);
                """, conn, tx))
            {
                c.Parameters.AddWithValue("d", driverId);
                c.Parameters.AddWithValue("s", now.AddMinutes(-20));
                c.Parameters.AddWithValue("tr", frozenTripId);
                c.Parameters.AddWithValue("aid", frozenAssignId);
                c.Parameters.AddWithValue("g", now.AddMinutes(-10));
                await c.ExecuteNonQueryAsync();
            }

            await using (var f = new NpgsqlCommand("""
                UPDATE public.trips SET status='FAILED', failed_at=@f, failed_by_account_id=@a, failure_incident_id=@i WHERE trip_id=@tr;
                UPDATE public.trip_assignments SET is_current=false, ended_at=@f WHERE trip_assignment_id=@aid;
                """, conn, tx))
            {
                f.Parameters.AddWithValue("f", now.AddMinutes(-5));
                f.Parameters.AddWithValue("aid", frozenAssignId);
                f.Parameters.AddWithValue("a", adminId);
                f.Parameters.AddWithValue("i", incId);
                f.Parameters.AddWithValue("tr", frozenTripId);
                await f.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
        }

        await ExecAsync(
            connStr,
            "UPDATE public.customer_framework_agreements SET status='SUSPENDED', status_reason='Freeze after failure' WHERE agreement_id=@fa;",
            ("fa", frozenFaId));

        var frozenCustomerId = await ExecScalarLongAsync(connStr, "SELECT customer_id FROM public.transport_requests WHERE request_id=@r;", ("r", frozenRootReqId));
        var originLotId = await ExecScalarLongAsync(connStr, "SELECT cargo_lot_id FROM public.cargo_lots WHERE request_id=@r;", ("r", frozenRootReqId));
        var childReqId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.transport_requests(request_code,customer_id,parent_request_id,request_type,source_type,status,total_weight_kg,total_volume_m3,created_by_account_id) VALUES ('RDL-FRZ1',@c,@parent,'REDELIVERY','MANUAL','DRAFT',100,0,@a) RETURNING request_id;",
            ("c", frozenCustomerId), ("parent", frozenRootReqId), ("a", adminId));
        var childPickup = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.request_stops(request_id,stop_type,sequence_number,handling_provider,contact_name,contact_phone,address,latitude,longitude,location_confirmed_at) VALUES (@r,'PICKUP',1,'CUSTOMER','Sender','0901112222','123 Pickup St',10.77,106.70,@t) RETURNING request_stop_id;",
            ("r", childReqId), ("t", now));
        var childDelivery = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.request_stops(request_id,stop_type,sequence_number,handling_provider,contact_name,contact_phone,address,latitude,longitude,location_confirmed_at) VALUES (@r,'DELIVERY',2,'CUSTOMER','Receiver','0902223333','456 Delivery St',10.78,106.71,@t) RETURNING request_stop_id;",
            ("r", childReqId), ("t", now));
        await ExecAsync(
            connStr,
            """
            INSERT INTO public.cargo_lots(
                request_id, pickup_stop_id, delivery_stop_id, origin_cargo_lot_id,
                supplement_source, cargo_code, cargo_name, quantity, unit, weight_kg, volume_m3,
                supplier_stock_confirmed_at)
            VALUES (@r, @p, @d, @orig, 'UNCOLLECTED', 'RLOT-FRZ1', 'Goods', 10, 'BOX', 100, NULL, @t);
            """,
            ("r", childReqId), ("p", childPickup), ("d", childDelivery), ("orig", originLotId), ("t", now));
        await ExecAsync(connStr, "UPDATE public.transport_requests SET status='PENDING_REVIEW' WHERE request_id=@r;", ("r", childReqId));
        await ExecAsync(connStr, "UPDATE public.transport_requests SET status='READY_FOR_DISPATCH', approved_at=@t, approved_by_account_id=@a WHERE request_id=@r;", ("r", childReqId), ("t", now), ("a", adminId));

        var counter = new QueryCounterInterceptor();
        await using (var db = CreateDb(connStr, counter))
        {
            var service = new TripManagementService(db, clock);

            counter.Reset();
            var eligible = await service.EligibleRequestsAsync(default);
            Assert.True(counter.Count <= 12, $"Expected EligibleRequestsAsync <= 12 queries, got {counter.Count}");

            var eligibleIds = eligible.Select(x => x.Id).ToHashSet();
            Assert.Contains(stdPaidReqId, eligibleIds);
            Assert.Contains(fwActiveReqId, eligibleIds);
            Assert.Contains(childReqId, eligibleIds);
            Assert.DoesNotContain(fwSuspendedReqId, eligibleIds);
            Assert.DoesNotContain(alreadyHasTripReqId, eligibleIds);
            Assert.Equal(3, eligible.Count);

            // Direct PreviewAsync query counts & exact exception precedence.
            counter.Reset();
            var stdPreview = await service.PreviewAsync(stdPaidReqId, default);
            Assert.True(counter.Count <= 10, $"Expected PreviewAsync <= 10 queries, got {counter.Count}");
            Assert.Equal(stdPaidReqId, stdPreview.RequestId);

            var childPreview = await service.PreviewAsync(childReqId, default);
            Assert.Equal(childReqId, childPreview.RequestId);

            await Assert.ThrowsAsync<NotFoundException>(() => service.PreviewAsync(fwSuspendedReqId, default));
            await Assert.ThrowsAsync<ConflictException>(() => service.PreviewAsync(alreadyHasTripReqId, default));
        }
    }
}
