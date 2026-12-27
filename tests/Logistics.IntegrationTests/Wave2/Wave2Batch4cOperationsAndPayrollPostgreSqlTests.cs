using System.Data.Common;
using System.Text.Json;
using Logistics.Application.Trips;
using Logistics.Contracts.Payroll;
using Logistics.Contracts.Trips;
using Logistics.Infrastructure.Payroll;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Trips;
using Logistics.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Logistics.IntegrationTests.Wave2;

public sealed class Wave2Batch4cOperationsAndPayrollPostgreSqlTests
{
    private static readonly TimeSpan VnOffset = TimeSpan.FromHours(7);
    private static readonly DateOnly October = new(2026, 10, 1);
    private static readonly DateOnly November = new(2026, 11, 1);
    private static readonly DateOnly EmptyMonth = new(2025, 1, 1);

    private sealed class MutableClock(DateTimeOffset current) : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = current.ToUniversalTime();
        public override DateTimeOffset GetUtcNow() => Current.ToUniversalTime();
    }

    private sealed class SqlRecordingInterceptor : DbCommandInterceptor
    {
        private readonly object _gate = new();
        private readonly List<string> _commands = [];

        public int Count
        {
            get
            {
                lock (_gate)
                {
                    return _commands.Count;
                }
            }
        }

        public IReadOnlyList<string> Snapshot()
        {
            lock (_gate)
            {
                return _commands.ToArray();
            }
        }

        public void Reset()
        {
            lock (_gate)
            {
                _commands.Clear();
            }
        }

        private void Record(DbCommand command)
        {
            lock (_gate)
            {
                _commands.Add(command.CommandText);
            }
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            Record(command);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override InterceptionResult<object> ScalarExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<object> result)
        {
            Record(command);
            return base.ScalarExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            Record(command);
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

    private static LogisticsDbContext CreateDb(string connStr, DbCommandInterceptor? interceptor = null)
    {
        var builder = new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(connStr);
        if (interceptor is not null)
        {
            builder.AddInterceptors(interceptor);
        }

        return new LogisticsDbContext(builder.Options);
    }

    private static IOptions<CompanyHandoverOptions> DepotOptions() => Options.Create(new CompanyHandoverOptions
    {
        Latitude = 10.85m,
        Longitude = 106.75m,
        VerificationSource = "wave2-b4c-depot"
    });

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

    private static async Task<(long RequestId, long ContractId, string ContractCode, long PickupStopId, long DeliveryStopId, long LotAId, long LotBId)>
        SeedStandardPaidTwoLotRequestAsync(
            string connStr,
            long adminId,
            long customerId,
            DateTimeOffset now,
            string tag,
            decimal qtyA,
            decimal weightA,
            decimal qtyB,
            decimal weightB)
    {
        var reqId = await ExecScalarLongAsync(
            connStr,
            """
            INSERT INTO public.transport_requests(
                request_code,customer_id,request_type,source_type,status,
                total_weight_kg,total_volume_m3,created_by_account_id,approved_at,approved_by_account_id)
            VALUES (@rc,@c,'NORMAL','MANUAL','APPROVED',@tw,0,@a,@t,@a)
            RETURNING request_id;
            """,
            ("rc", "REQ-" + tag), ("c", customerId), ("tw", weightA + weightB), ("a", adminId), ("t", now));
        var pickup = await ExecScalarLongAsync(
            connStr,
            """
            INSERT INTO public.request_stops(
                request_id,stop_type,sequence_number,handling_provider,contact_name,contact_phone,
                address,latitude,longitude,location_confirmed_at)
            VALUES (@r,'PICKUP',1,'CUSTOMER','Nguyen Van A','0901900010','123 Pickup St, HCMC',10.77,106.69,@t)
            RETURNING request_stop_id;
            """,
            ("r", reqId), ("t", now));
        var delivery = await ExecScalarLongAsync(
            connStr,
            """
            INSERT INTO public.request_stops(
                request_id,stop_type,sequence_number,handling_provider,contact_name,contact_phone,
                address,latitude,longitude,location_confirmed_at)
            VALUES (@r,'DELIVERY',2,'CUSTOMER','Tran Van B','0901900011','456 Delivery St, HCMC',10.78,106.70,@t)
            RETURNING request_stop_id;
            """,
            ("r", reqId), ("t", now));
        var lotA = await ExecScalarLongAsync(
            connStr,
            """
            INSERT INTO public.cargo_lots(request_id,pickup_stop_id,delivery_stop_id,cargo_code,cargo_name,quantity,unit,weight_kg,volume_m3)
            VALUES (@r,@p,@d,@lc,'Goods A',@q,'BOX',@w,NULL)
            RETURNING cargo_lot_id;
            """,
            ("r", reqId), ("p", pickup), ("d", delivery), ("lc", "LOTA-" + tag), ("q", qtyA), ("w", weightA));
        var lotB = await ExecScalarLongAsync(
            connStr,
            """
            INSERT INTO public.cargo_lots(request_id,pickup_stop_id,delivery_stop_id,cargo_code,cargo_name,quantity,unit,weight_kg,volume_m3)
            VALUES (@r,@p,@d,@lc,'Goods B',@q,'BOX',@w,NULL)
            RETURNING cargo_lot_id;
            """,
            ("r", reqId), ("p", pickup), ("d", delivery), ("lc", "LOTB-" + tag), ("q", qtyB), ("w", weightB));

        var prId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.pricing_rules(rule_code,price_per_kg,effective_from) VALUES (@p,2000,@t) RETURNING pricing_rule_id;",
            ("p", "PR-" + tag), ("t", now));
        var qId = await ExecScalarLongAsync(
            connStr,
            """
            INSERT INTO public.quotations(quotation_number,request_id,pricing_rule_id,version_number,subtotal_amount,total_amount,valid_until,status,created_by_account_id)
            VALUES (@q,@r,@pr,1,1000000,1000000,@v,'DRAFT',@a)
            RETURNING quotation_id;
            """,
            ("q", "QT-" + tag), ("r", reqId), ("pr", prId), ("v", now.AddDays(7)), ("a", adminId));
        await ExecAsync(
            connStr,
            "INSERT INTO public.quotation_charge_items(quotation_id,charge_type,description,quantity,unit_price,amount,sequence_number) VALUES (@q,'ADJUSTMENT','W2B4C fixture',1,1000000,1000000,1);",
            ("q", qId));
        await ExecAsync(connStr, "UPDATE public.quotations SET status='ACCEPTED' WHERE quotation_id=@q;", ("q", qId));

        var contractCode = "CT-" + tag;
        var contractId = await ExecScalarLongAsync(
            connStr,
            """
            INSERT INTO public.contracts(
                contract_number,request_id,quotation_id,version_number,customer_snapshot,
                total_amount,deposit_percentage,deposit_amount,remaining_amount,status,created_by_account_id)
            VALUES (@cn,@r,@q,1,'{"fixture":true}'::jsonb,1000000,30,300000,700000,'DRAFT',@a)
            RETURNING contract_id;
            """,
            ("cn", contractCode), ("r", reqId), ("q", qId), ("a", adminId));
        var due = TrimToSeconds(now.AddDays(2));
        var sentAt = due.AddHours(-48);
        await ExecAsync(connStr, "INSERT INTO public.current_contracts(request_id,contract_id) VALUES (@r,@c);", ("r", reqId), ("c", contractId));
        var setId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.contract_document_sets(contract_id,purpose,created_at,created_by) VALUES (@c,'SIGNED_EVIDENCE',@t,@a) RETURNING id;",
            ("c", contractId), ("t", sentAt), ("a", adminId));
        await ExecAsync(
            connStr,
            """
            INSERT INTO public.contract_document_files(set_id,contract_id,position,storage_key,original_name,content_type,byte_length,sha256,uploaded_at,uploaded_by)
            VALUES (@s,@c,1,@k,'ev.pdf','application/pdf',100,repeat('a',64),@t,@a);
            """,
            ("s", setId), ("c", contractId), ("k", "w2b4c/" + Guid.NewGuid().ToString("N")), ("t", sentAt), ("a", adminId));
        await ExecAsync(connStr, "UPDATE public.contract_document_sets SET frozen_at=@t,frozen_by=@a WHERE id=@s;", ("t", sentAt), ("a", adminId), ("s", setId));
        await ExecAsync(connStr, "UPDATE public.contracts SET status='PENDING_CONFIRMATION',accepted_at=@t WHERE contract_id=@c;", ("t", sentAt), ("c", contractId));
        await ExecAsync(
            connStr,
            """
            INSERT INTO public.contract_signing_records(contract_id,evidence_set_id,recorded_by,recorded_at,completed_signing_at,pages_and_signatures_confirmed)
            VALUES (@c,@s,@a,@t,@t,true);
            """,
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

            await using (var cmd2 = new NpgsqlCommand(
                "INSERT INTO public.contract_email_jobs(contract_id,protected_payload,state,available_at,first_sent_at,created_at) VALUES (@c,'fixture','SENT',@sent,@sent,@sent);",
                conn,
                tx))
            {
                cmd2.Parameters.AddWithValue("c", contractId);
                cmd2.Parameters.AddWithValue("sent", sentAt);
                await cmd2.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
        }

        await ExecAsync(
            connStr,
            """
            INSERT INTO public.payment_transactions(
                contract_id,purpose,provider,merchant_reference,provider_reference,
                gateway_created_at,gateway_expires_at,gateway_ip,payment_url,
                status,expected_amount,paid_amount,amount_comparison_status,paid_at,created_at,updated_at)
            VALUES (@c,'DEPOSIT','VNPAY_SANDBOX',@mr,@pr,@gc,@ge,'127.0.0.1','https://example.invalid/pay','SUCCESS',300000,300000,'EXACT',@t,@t,@t);
            """,
            ("c", contractId), ("mr", "W2B4C" + tag), ("pr", "VNP" + tag), ("gc", now.AddMinutes(-5)), ("ge", now.AddMinutes(10)), ("t", now));
        await ExecAsync(connStr, "UPDATE public.transport_requests SET status='READY_FOR_DISPATCH' WHERE request_id=@r;", ("r", reqId));
        return (reqId, contractId, contractCode, pickup, delivery, lotA, lotB);
    }

    private static async Task<(long AccountId, long DriverId)> SeedDriverAsync(
        string connStr,
        string tag,
        long vtId,
        long scheduleId,
        DateOnly shiftDay)
    {
        var accId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES (@u,repeat('x',60),'DRIVER','ACTIVE',false) RETURNING account_id;",
            ("u", "drv_" + tag));
        var drvId = await ExecScalarLongAsync(
            connStr,
            """
            INSERT INTO public.drivers(account_id,driver_code,full_name,phone,license_number,license_expires_at,employment_status,vehicle_type_id)
            VALUES (@a,@c,@n,@p,@l,'2031-12-31','ACTIVE',@vt)
            RETURNING driver_id;
            """,
            ("a", accId),
            ("c", "DR_" + tag),
            ("n", "Driver " + tag),
            ("p", "090" + Random.Shared.Next(1000000, 9999999)),
            ("l", "LIC_" + tag),
            ("vt", vtId));
        await ExecAsync(
            connStr,
            "INSERT INTO public.work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at) VALUES (@ws,@d,'SHIFT','MORNING',@s,@e);",
            ("ws", scheduleId),
            ("d", drvId),
            ("s", new DateTimeOffset(shiftDay.ToDateTime(new TimeOnly(6, 0)), VnOffset).ToUniversalTime()),
            ("e", new DateTimeOffset(shiftDay.ToDateTime(new TimeOnly(14, 0)), VnOffset).ToUniversalTime()));
        return (accId, drvId);
    }

    private static async Task<(long TripId, long AssignmentId)> SeedAssignedTripAsync(
        string connStr,
        long reqId,
        long driverId,
        DateTimeOffset plannedStart,
        DateTimeOffset now,
        string code)
    {
        var tripId = await ExecScalarLongAsync(
            connStr,
            """
            INSERT INTO public.trips(
                trip_code, request_id, status, planned_start_at, planned_end_at,
                execution_start_at, execution_completion_at, occupied_until,
                planning_basis, planning_snapshot, planning_policy_version)
            VALUES (@code, @r, 'WAITING_ASSIGNMENT', @ps, @pe, @ps, @pe, @occ, 'b4c-basis', '{"PolicyVersion":2,"BufferSeconds":1800}'::jsonb, 2)
            RETURNING trip_id;
            """,
            ("code", code),
            ("r", reqId),
            ("ps", plannedStart),
            ("pe", plannedStart.AddHours(1)),
            ("occ", plannedStart.AddMinutes(90)));
        var assignId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.trip_assignments(trip_id,driver_id,assigned_at,is_current) VALUES (@tr,@d,@a,true) RETURNING trip_assignment_id;",
            ("tr", tripId),
            ("d", driverId),
            ("a", now.AddMinutes(-35)));
        await ExecAsync(connStr, "UPDATE public.trips SET status='ASSIGNED' WHERE trip_id=@tr;", ("tr", tripId));
        return (tripId, assignId);
    }

    private static async Task<long> FailTripWithOptionalPickupAndConfirmedHandoverAsync(
        string connStr,
        long adminId,
        long driverAccountId,
        long driverId,
        long tripId,
        long assignmentId,
        long? pickupRequestStopId,
        long? pickedLotId,
        decimal pickedQty,
        decimal pickedWeightKg,
        decimal? handoverWeightKg,
        DateTimeOffset now,
        string tag)
    {
        var incId = await ExecScalarLongAsync(
            connStr,
            """
            INSERT INTO public.incidents(
                trip_id,reported_by_account_id,incident_type,severity,status,description,
                continuation_status,related_driver_id)
            VALUES (@tr,@a,'OTHER','HIGH','OPEN',@desc,'CANNOT_CONTINUE',@d)
            RETURNING incident_id;
            """,
            ("tr", tripId), ("a", adminId), ("desc", "Fail " + tag), ("d", driverId));

        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var startCmd = new NpgsqlCommand("""
            UPDATE public.trips SET status='IN_PROGRESS', current_driver_id=@d, actual_start_at=@s WHERE trip_id=@tr;
            UPDATE public.trip_assignments SET started_at=@s WHERE trip_assignment_id=@aid;
            INSERT INTO public.gps_locations(trip_id,driver_id,latitude,longitude,source,recorded_at,received_at)
            VALUES (@tr,@d,10.77,106.69,'REAL',@g,@g);
            """, conn, tx))
        {
            startCmd.Parameters.AddWithValue("d", driverId);
            startCmd.Parameters.AddWithValue("s", now.AddMinutes(-20));
            startCmd.Parameters.AddWithValue("tr", tripId);
            startCmd.Parameters.AddWithValue("aid", assignmentId);
            startCmd.Parameters.AddWithValue("g", now.AddMinutes(-10));
            await startCmd.ExecuteNonQueryAsync();
        }

        if (pickupRequestStopId is { } stopId && pickedLotId is { } lotId)
        {
            await using var stopCmd = new NpgsqlCommand("""
                WITH p AS (
                    INSERT INTO public.trip_stops(trip_id,request_stop_id,planned_sequence,stop_type,address,latitude,longitude,status,arrived_at,service_started_at)
                    VALUES (@tr,@rs,1,'PICKUP','123 Pickup St, HCMC',10.77,106.69,'IN_SERVICE',@s,@s)
                    RETURNING trip_stop_id
                )
                INSERT INTO public.stop_cargo_results(trip_stop_id,cargo_lot_id,expected_quantity,actual_quantity,expected_weight_kg,actual_weight_kg,result_status)
                SELECT p.trip_stop_id,
                       c.cargo_lot_id,
                       c.quantity,
                       CASE WHEN c.cargo_lot_id=@lot THEN @q ELSE 0 END,
                       c.weight_kg,
                       CASE WHEN c.cargo_lot_id=@lot THEN @w ELSE 0 END,
                       CASE WHEN c.cargo_lot_id=@lot THEN 'FULL' ELSE 'MISSING' END
                FROM p
                JOIN public.trips t ON t.trip_id=@tr
                JOIN public.cargo_lots c ON c.request_id=t.request_id AND c.pickup_stop_id=@rs;
                INSERT INTO public.attachments(uploaded_by_account_id,entity_type,entity_id,file_name,storage_path,content_type,file_size_bytes,file_hash)
                SELECT @da,'TRIP_STOP',ts.trip_stop_id,@fn,@sp,'image/jpeg',123,@fh
                FROM public.trip_stops ts WHERE ts.trip_id=@tr;
                UPDATE public.trip_stops SET status='COMPLETED', completed_at=@s WHERE trip_id=@tr;
                """, conn, tx);
            stopCmd.Parameters.AddWithValue("tr", tripId);
            stopCmd.Parameters.AddWithValue("rs", stopId);
            stopCmd.Parameters.AddWithValue("lot", lotId);
            stopCmd.Parameters.AddWithValue("q", pickedQty);
            stopCmd.Parameters.AddWithValue("w", pickedWeightKg);
            stopCmd.Parameters.AddWithValue("s", now.AddMinutes(-15));
            stopCmd.Parameters.AddWithValue("da", driverAccountId);
            stopCmd.Parameters.AddWithValue("fn", tag + "-p.jpg");
            stopCmd.Parameters.AddWithValue("sp", "w2b4c/" + tag + "-p.jpg");
            stopCmd.Parameters.AddWithValue("fh", "w2b4c-hash-" + tag);
            await stopCmd.ExecuteNonQueryAsync();
        }

        await using (var failCmd = new NpgsqlCommand("""
            UPDATE public.trips SET status='FAILED', failed_at=@f, failed_by_account_id=@a, failure_incident_id=@i WHERE trip_id=@tr;
            UPDATE public.trip_assignments SET is_current=false, ended_at=@f WHERE trip_assignment_id=@aid;
            """, conn, tx))
        {
            failCmd.Parameters.AddWithValue("f", now.AddMinutes(-5));
            failCmd.Parameters.AddWithValue("a", adminId);
            failCmd.Parameters.AddWithValue("i", incId);
            failCmd.Parameters.AddWithValue("tr", tripId);
            failCmd.Parameters.AddWithValue("aid", assignmentId);
            await failCmd.ExecuteNonQueryAsync();
        }

        long handoverItemId = 0;
        if (pickedLotId is { } returnLotId)
        {
            await using var handoverCmd = new NpgsqlCommand("""
                INSERT INTO public.return_handovers(
                    trip_id,driver_id,status,arrived_at,
                    company_address,company_latitude,company_longitude,location_source,
                    recorded_source)
                VALUES (@tr,@d,'PENDING',@arr,@addr,10.85,106.75,'wave2-b4c-depot','DRIVER')
                RETURNING return_handover_id;
                """, conn, tx);
            handoverCmd.Parameters.AddWithValue("tr", tripId);
            handoverCmd.Parameters.AddWithValue("d", driverId);
            handoverCmd.Parameters.AddWithValue("arr", now.AddMinutes(-4));
            handoverCmd.Parameters.AddWithValue("addr", CompanyHandoverOptions.Address);
            var handoverId = Convert.ToInt64(await handoverCmd.ExecuteScalarAsync());

            await using var itemCmd = new NpgsqlCommand("""
                INSERT INTO public.return_handover_items(return_handover_id,cargo_lot_id,quantity,weight_kg,reason)
                VALUES (@h,@lot,@q,@w,'Returned after failed trip B4C')
                RETURNING return_handover_item_id;
                """, conn, tx);
            itemCmd.Parameters.AddWithValue("h", handoverId);
            itemCmd.Parameters.AddWithValue("lot", returnLotId);
            itemCmd.Parameters.AddWithValue("q", pickedQty);
            itemCmd.Parameters.AddWithValue("w", (object?)handoverWeightKg ?? DBNull.Value);
            handoverItemId = Convert.ToInt64(await itemCmd.ExecuteScalarAsync());

            await using var confirmCmd = new NpgsqlCommand("""
                INSERT INTO public.attachments(uploaded_by_account_id,entity_type,entity_id,file_name,storage_path,content_type,file_size_bytes,file_hash)
                VALUES (@da,'RETURN_HANDOVER',@h,@fn,@sp,'image/jpeg',100,@fh);
                UPDATE public.return_handovers
                SET status='HANDED_OVER', handed_over_at=@ho
                WHERE return_handover_id=@h;
                UPDATE public.return_handovers
                SET status='CONFIRMED', confirmed_at=@cf
                WHERE return_handover_id=@h;
                """, conn, tx);
            confirmCmd.Parameters.AddWithValue("da", driverAccountId);
            confirmCmd.Parameters.AddWithValue("h", handoverId);
            confirmCmd.Parameters.AddWithValue("fn", tag + "-ho.jpg");
            confirmCmd.Parameters.AddWithValue("sp", "w2b4c/" + tag + "-ho.jpg");
            confirmCmd.Parameters.AddWithValue("fh", "w2b4c-ho-" + tag);
            confirmCmd.Parameters.AddWithValue("ho", now.AddMinutes(-3));
            confirmCmd.Parameters.AddWithValue("cf", now.AddMinutes(-2));
            await confirmCmd.ExecuteNonQueryAsync();
        }

        await tx.CommitAsync();
        return handoverItemId;
    }

    [DbUpFact]
    public async Task TripOperations_SourcesAsync_RecordsAsync_And_Saved_BoundedQueries_AndExactParity()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase("test_dbup_");
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var connStr = owned.ConnectionString;
        var now = TrimToSeconds(DateTimeOffset.UtcNow);
        var clock = new MutableClock(now);
        var monday = NextMonday(now);
        var startUtc = new DateTimeOffset(monday.ToDateTime(new TimeOnly(9, 0)), VnOffset).ToUniversalTime();

        var adminId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('adm_b4c1',repeat('x',60),'ADMIN','ACTIVE',false) RETURNING account_id;");
        var customerId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.customers(customer_code,customer_name,customer_type,phone,email,email_verified_at,is_active) VALUES ('CUS_B4C1','Khách B4C1','INDIVIDUAL','0903000001','b4c1@example.invalid',@t,true) RETURNING customer_id;",
            ("t", now));
        var vtLight = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3,is_active) VALUES ('LT_B4C1','Xe 1.5t',1500,8,true) RETURNING vehicle_type_id;");
        var wsNext = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.work_schedules(schedule_code,period_start,period_end,status,published_at) VALUES ('WS_B4C1',@ps,@pe,'PUBLISHED',@t) RETURNING work_schedule_id;",
            ("ps", monday.ToDateTime(TimeOnly.MinValue)),
            ("pe", monday.AddDays(6).ToDateTime(TimeOnly.MinValue)),
            ("t", now));

        var (drv1Acc, drv1Id) = await SeedDriverAsync(connStr, "o1", vtLight, wsNext, monday);
        var (drv2Acc, drv2Id) = await SeedDriverAsync(connStr, "o2", vtLight, wsNext, monday);
        var (drv3Acc, drv3Id) = await SeedDriverAsync(connStr, "o3", vtLight, wsNext, monday);

        // Request 1: Lot 1A picked up & returned with NULL item weight (fallback via warehouse_source_measurements), Lot 1B uncollected.
        var r1 = await SeedStandardPaidTwoLotRequestAsync(connStr, adminId, customerId, now, "OP1", 10m, 100m, 5m, 50m);
        var (t1, a1) = await SeedAssignedTripAsync(connStr, r1.RequestId, drv1Id, startUtc, now, "TRP-OP1");
        await ExecAsync(connStr, "SELECT public.log33_sync_fulfillment(@r,@a,'assign');", ("r", r1.RequestId), ("a", adminId));
        var item1A = await FailTripWithOptionalPickupAndConfirmedHandoverAsync(
            connStr, adminId, drv1Acc, drv1Id, t1, a1, r1.PickupStopId, r1.LotAId, 10m, 100m, null, now, "OP1");

        // Record fallback weight via MeasureAsync using the handover row version.
        var handover1Version = await ExecScalarLongAsync(connStr,
            "SELECT h.row_version FROM public.return_handovers h JOIN public.return_handover_items i USING(return_handover_id) WHERE i.return_handover_item_id=@i;",
            ("i", item1A));

        await using (var setupDb = CreateDb(connStr))
        {
            var setupOps = new TripOperationsService(setupDb, clock, DepotOptions());
            await setupOps.MeasureAsync(item1A, new WarehouseWeightMeasurement(handover1Version, Guid.NewGuid(), 100m, "Scale fallback B4C"), adminId, default);
        }

        // Request 2: Both lots uncollected on a FAILED trip.
        var r2 = await SeedStandardPaidTwoLotRequestAsync(connStr, adminId, customerId, now, "OP2", 10m, 100m, 8m, 80m);
        var (t2, a2) = await SeedAssignedTripAsync(connStr, r2.RequestId, drv2Id, startUtc, now, "TRP-OP2");
        await ExecAsync(connStr, "SELECT public.log33_sync_fulfillment(@r,@a,'assign');", ("r", r2.RequestId), ("a", adminId));
        await FailTripWithOptionalPickupAndConfirmedHandoverAsync(
            connStr, adminId, drv2Acc, drv2Id, t2, a2, null, null, 0m, 0m, null, now, "OP2");

        // Create 2-lot Uncollected redelivery for Request 2.
        var t2Version = await ExecScalarLongAsync(connStr, "SELECT row_version FROM public.trips WHERE trip_id=@t;", ("t", t2));
        RedeliverySaved uncollectedSaved;
        RedeliverySaved l1Saved;
        await using (var setupDb = CreateDb(connStr))
        {
            var setupOps = new TripOperationsService(setupDb, clock, DepotOptions());
            uncollectedSaved = await setupOps.CreateAsync(
                new CreateRedelivery(
                    Guid.NewGuid(),
                    r2.RequestId,
                    [
                        new RedeliveryLine(r2.LotAId, t2Version, 4m, 40m, null, "Uncollected"),
                        new RedeliveryLine(r2.LotBId, t2Version, 3m, 30m, null, "Uncollected")
                    ],
                    now.AddDays(3),
                    "Nguyen Van Kho",
                    "0901900099",
                    ConfirmOriginalStock: true),
                adminId,
                default);

            var ho1VersionAfterMeasure = await ExecScalarLongAsync(connStr,
                "SELECT h.row_version FROM public.return_handovers h JOIN public.return_handover_items i USING(return_handover_id) WHERE i.return_handover_item_id=@i;",
                ("i", item1A));
            l1Saved = await setupOps.CreateAsync(
                new CreateRedelivery(
                    Guid.NewGuid(),
                    r1.RequestId,
                    [new RedeliveryLine(item1A, ho1VersionAfterMeasure, 10m, 100m, null, "WarehouseReturn")],
                    now.AddDays(3),
                    "Tran Van Kho",
                    "0901900088"),
                adminId,
                default);
            l1Saved = await setupOps.ReadyAsync(l1Saved.RequestId, new RedeliveryAction(l1Saved.RowVersion, Guid.NewGuid(), null), adminId, default);
        }

        // Fail L1 after picking up its lot and confirming depot handover -> create L2 (multi-level chain).
        var l1PickupStopId = await ExecScalarLongAsync(connStr,
            "SELECT request_stop_id FROM public.request_stops WHERE request_id=@r AND stop_type='PICKUP';",
            ("r", l1Saved.RequestId));
        var l1LotId = await ExecScalarLongAsync(connStr,
            "SELECT cargo_lot_id FROM public.cargo_lots WHERE request_id=@r;",
            ("r", l1Saved.RequestId));
        var (tL1, aL1) = await SeedAssignedTripAsync(connStr, l1Saved.RequestId, drv3Id, startUtc, now, "TRP-OPL1");
        await ExecAsync(connStr, "SELECT public.log33_sync_fulfillment(@r,@a,'assign');", ("r", l1Saved.RequestId), ("a", adminId));
        var itemL1 = await FailTripWithOptionalPickupAndConfirmedHandoverAsync(
            connStr, adminId, drv3Acc, drv3Id, tL1, aL1, l1PickupStopId, l1LotId, 10m, 100m, 100m, now, "OPL1");

        var hoL1Version = await ExecScalarLongAsync(connStr,
            "SELECT h.row_version FROM public.return_handovers h JOIN public.return_handover_items i USING(return_handover_id) WHERE i.return_handover_item_id=@i;",
            ("i", itemL1));
        RedeliverySaved l2Saved;
        await using (var setupDb = CreateDb(connStr))
        {
            var setupOps = new TripOperationsService(setupDb, clock, DepotOptions());
            l2Saved = await setupOps.CreateAsync(
                new CreateRedelivery(
                    Guid.NewGuid(),
                    l1Saved.RequestId,
                    [new RedeliveryLine(itemL1, hoL1Version, 5m, 50m, null, "WarehouseReturn")],
                    now.AddDays(4),
                    "Le Van Kho",
                    "0901900077"),
                adminId,
                default);
        }

        var recorder = new SqlRecordingInterceptor();
        await using var db = CreateDb(connStr, recorder);
        var service = new TripOperationsService(db, clock, DepotOptions());

        // 1. SourcesAsync: bounded queries + exact weights, reservations, links, multi-level root/contract resolution.
        recorder.Reset();
        var sources = await service.SourcesAsync(default);
        Assert.True(recorder.Count <= 20, $"Expected SourcesAsync <= 20 queries, got {recorder.Count}");

        var src1A = Assert.Single(sources, s => s.SourceKind == "WarehouseReturn" && s.ItemId == item1A);
        Assert.Equal(100m, src1A.WeightKg);
        Assert.Equal(10m, src1A.ReservedQuantity);
        Assert.Equal(100m, src1A.ReservedWeightKg);
        Assert.Equal(r1.RequestId, src1A.RootRequestId);
        Assert.Equal("REQ-OP1", src1A.RootRequestCode);
        Assert.Equal(r1.ContractId, src1A.RootContractId);
        Assert.Equal(r1.ContractCode, src1A.RootContractCode);
        var linkL1 = Assert.Single(src1A.Children);
        Assert.Equal(l1Saved.RequestId, linkL1.RequestId);
        Assert.Equal(tL1, linkL1.TripId);

        var srcL1 = Assert.Single(sources, s => s.SourceKind == "WarehouseReturn" && s.ItemId == itemL1);
        Assert.Equal(100m, srcL1.WeightKg);
        Assert.Equal(5m, srcL1.ReservedQuantity);
        Assert.Equal(50m, srcL1.ReservedWeightKg);
        Assert.Equal(r1.RequestId, srcL1.RootRequestId);
        Assert.Equal("REQ-OP1", srcL1.RootRequestCode);
        Assert.Equal(r1.ContractId, srcL1.RootContractId);
        Assert.Equal(r1.ContractCode, srcL1.RootContractCode);
        Assert.Equal(l2Saved.RequestId, Assert.Single(srcL1.Children).RequestId);

        var src1B = Assert.Single(sources, s => s.SourceKind == "Uncollected" && s.ItemId == r1.LotBId);
        Assert.Equal(5m, src1B.Quantity);
        Assert.Equal(50m, src1B.WeightKg);
        Assert.Equal(0m, src1B.ReservedQuantity);
        Assert.Equal(r1.RequestId, src1B.RootRequestId);
        Assert.Equal(r1.ContractId, src1B.RootContractId);
        Assert.Equal("123 Pickup St, HCMC", src1B.PickupAddress);

        var src2A = Assert.Single(sources, s => s.SourceKind == "Uncollected" && s.ItemId == r2.LotAId);
        Assert.Equal(10m, src2A.Quantity);
        Assert.Equal(100m, src2A.WeightKg);
        Assert.Equal(4m, src2A.ReservedQuantity);
        Assert.Equal(40m, src2A.ReservedWeightKg);
        Assert.Equal(uncollectedSaved.RequestId, Assert.Single(src2A.Children).RequestId);
        Assert.Equal(r2.RequestId, src2A.RootRequestId);
        Assert.Equal(r2.ContractId, src2A.RootContractId);

        var src2B = Assert.Single(sources, s => s.SourceKind == "Uncollected" && s.ItemId == r2.LotBId);
        Assert.Equal(8m, src2B.Quantity);
        Assert.Equal(80m, src2B.WeightKg);
        Assert.Equal(3m, src2B.ReservedQuantity);
        Assert.Equal(30m, src2B.ReservedWeightKg);

        // 2. ReadAsync (Saved) on 2-lot Uncollected redelivery: originTrip fetched once async.
        recorder.Reset();
        var readSaved = await service.ReadAsync(uncollectedSaved.RequestId, default);
        Assert.True(recorder.Count <= 6, $"Expected ReadAsync (Saved) <= 6 queries, got {recorder.Count}");
        Assert.True(readSaved.OriginalStockConfirmed);
        Assert.NotNull(readSaved.Items);
        Assert.Equal(2, readSaved.Items.Count);
        Assert.All(readSaved.Items, line =>
        {
            Assert.Equal("Uncollected", line.SourceKind);
            Assert.Equal(t2Version, line.SourceVersion);
        });

        // 3. RecordsAsync: bounded queries + exact parent/root/source trip links.
        recorder.Reset();
        var records = await service.RecordsAsync(default);
        Assert.True(recorder.Count <= 10, $"Expected RecordsAsync <= 10 queries, got {recorder.Count}");
        Assert.Equal(3, records.Count);

        var recL2 = Assert.Single(records, x => x.RequestId == l2Saved.RequestId);
        Assert.Equal(l1Saved.RequestId, recL2.ParentRequestId);
        Assert.Equal(l1Saved.RequestCode, recL2.ParentRequestCode);
        Assert.Equal(r1.RequestId, recL2.RootRequestId);
        Assert.Equal("REQ-OP1", recL2.RootRequestCode);
        Assert.Equal(tL1, recL2.SourceTripId);
        Assert.Equal("TRP-OPL1", recL2.SourceTripCode);

        var recL1 = Assert.Single(records, x => x.RequestId == l1Saved.RequestId);
        Assert.Equal(r1.RequestId, recL1.ParentRequestId);
        Assert.Equal("REQ-OP1", recL1.ParentRequestCode);
        Assert.Equal(t1, recL1.SourceTripId);
        Assert.Equal("TRP-OP1", recL1.SourceTripCode);
        Assert.Equal(tL1, recL1.TripId);

        var recU = Assert.Single(records, x => x.RequestId == uncollectedSaved.RequestId);
        Assert.Equal(r2.RequestId, recU.ParentRequestId);
        Assert.Equal("REQ-OP2", recU.ParentRequestCode);
        Assert.Equal(t2, recU.SourceTripId);
        Assert.Equal("TRP-OP2", recU.SourceTripCode);
    }

    [DbUpFact]
    public async Task DriverPayroll_ListAsync_BoundedQueries_ExactParityWithDetailAsync_AndSkipsFinalizedDrivers()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase("test_dbup_");
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var connStr = owned.ConnectionString;
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));

        var adminId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('adm_b4c2',repeat('x',60),'ADMIN','ACTIVE',false) RETURNING account_id;");

        await ExecAsync(connStr, """
            INSERT INTO public.work_schedules(schedule_code,period_start,period_end,status,published_at)
            SELECT 'W2B4C-' || week::date, week::date, week::date + 6, 'PUBLISHED', week::date - 1
            FROM generate_series(DATE '2026-09-28', DATE '2026-12-07', INTERVAL '7 days') AS week;
            """);

        async Task<long> AddDriverAsync(string code, string name, DateOnly? hiredAt, DateOnly? terminatedAt)
        {
            var accId = await ExecScalarLongAsync(connStr,
                "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES (@u,repeat('x',60),'DRIVER','ACTIVE',false) RETURNING account_id;",
                ("u", "acc_" + code));
            return await ExecScalarLongAsync(connStr,
                """
                INSERT INTO public.drivers(account_id,driver_code,full_name,phone,license_number,license_expires_at,hired_at,terminated_at,employment_status)
                VALUES (@a,@c,@n,@p,@l,'2031-12-31',@h,@t,@st)
                RETURNING driver_id;
                """,
                ("a", accId),
                ("c", code),
                ("n", name),
                ("p", "090" + Random.Shared.Next(1000000, 9999999)),
                ("l", "LIC_" + code),
                ("h", (object?)hiredAt ?? DBNull.Value),
                ("t", (object?)terminatedAt ?? DBNull.Value),
                ("st", terminatedAt.HasValue ? "TERMINATED" : "ACTIVE"));
        }

        async Task AddShiftAsync(long driverId, DateOnly weekStart, string shiftType, string startIsoVn)
        {
            var start = DateTimeOffset.Parse(startIsoVn).ToUniversalTime();
            var end = start.AddHours(8);
            await ExecAsync(connStr,
                """
                INSERT INTO public.work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at)
                SELECT work_schedule_id,@d,'SHIFT',@st,@s,@e
                FROM public.work_schedules WHERE period_start=@w;
                """,
                ("d", driverId), ("st", shiftType), ("s", start), ("e", end), ("w", weekStart));
        }

        var d1 = await AddDriverAsync("DP1", "An Final Paid", new DateOnly(2026, 10, 1), null);
        var d2 = await AddDriverAsync("DP2", "Binh Final Approved", new DateOnly(2026, 10, 1), null);
        var d3 = await AddDriverAsync("DP3", "Chi Draft Rated", new DateOnly(2026, 11, 1), null);
        var d4 = await AddDriverAsync("DP4", "Dung Draft NoRate", new DateOnly(2026, 11, 1), null);
        var d5 = await AddDriverAsync("DP5", "Em New MidHire", new DateOnly(2026, 11, 10), null);
        var d6 = await AddDriverAsync("DP6", "Giang New MidTerm", new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 15));
        _ = await AddDriverAsync("DP7", "Hoa Terminated Oct", new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31));

        // October shifts for D1 & D2 (both finalized in Oct).
        await AddShiftAsync(d1, new DateOnly(2026, 10, 19), "MORNING", "2026-10-19T06:00:00+07:00");
        await AddShiftAsync(d2, new DateOnly(2026, 10, 19), "MORNING", "2026-10-20T06:00:00+07:00");

        // November shifts.
        await AddShiftAsync(d1, new DateOnly(2026, 11, 2), "MORNING", "2026-11-02T06:00:00+07:00");
        await AddShiftAsync(d2, new DateOnly(2026, 11, 2), "MORNING", "2026-11-03T06:00:00+07:00");
        await AddShiftAsync(d3, new DateOnly(2026, 11, 2), "MORNING", "2026-11-04T06:00:00+07:00");
        await AddShiftAsync(d3, new DateOnly(2026, 11, 30), "NIGHT", "2026-11-30T22:00:00+07:00");
        await AddShiftAsync(d3, new DateOnly(2026, 11, 9), "MORNING", "2026-11-09T06:00:00+07:00");
        await AddShiftAsync(d4, new DateOnly(2026, 11, 2), "MORNING", "2026-11-05T06:00:00+07:00");
        // D5: shift before hire (Nov 4) must be excluded; shift after hire (Nov 11) included.
        await AddShiftAsync(d5, new DateOnly(2026, 11, 2), "MORNING", "2026-11-04T06:00:00+07:00");
        await AddShiftAsync(d5, new DateOnly(2026, 11, 9), "MORNING", "2026-11-11T06:00:00+07:00");
        // D6: shift before termination (Nov 12) included; shift after termination (Nov 18) excluded.
        await AddShiftAsync(d6, new DateOnly(2026, 11, 9), "MORNING", "2026-11-12T06:00:00+07:00");
        await AddShiftAsync(d6, new DateOnly(2026, 11, 16), "MORNING", "2026-11-18T06:00:00+07:00");

        await using (var setupDb = CreateDb(connStr))
        {
            var setup = new DriverPayrollService(setupDb, clock);
            await setup.SetSalaryAsync(d1, October, new SaveDriverSalaryRate(October, 8_800_000m), adminId, default);
            await setup.SetSalaryAsync(d2, October, new SaveDriverSalaryRate(October, 8_800_000m), adminId, default);
            await setup.SetSalaryAsync(d3, November, new SaveDriverSalaryRate(November, 8_800_000m), adminId, default);

            // Finalize D1 (PAID) and D2 (APPROVED) for October.
            await setup.SaveDraftAsync(d1, October, new SavePayrollDraft(176m, null), adminId, default);
            var d1Oct = await setup.ConfirmWeekAsync(d1, October, new DateOnly(2026, 10, 19), adminId, default);
            var d1OctApp = await setup.ChangeStateAsync(d1, October, new PayrollVersionCommand(d1Oct.Header.StatementVersion!.Value, null, d1Oct.CalculationBasis), "APPROVED", adminId, default);
            await setup.ChangeStateAsync(d1, October, new PayrollVersionCommand(d1OctApp.Header.StatementVersion!.Value, null, d1OctApp.CalculationBasis), "PAID", adminId, default);
            await setup.SupplementAsync(d1, October, new AddPayrollSupplement(50_000m, "Bonus Oct", Guid.NewGuid()), adminId, default);

            await setup.SaveDraftAsync(d2, October, new SavePayrollDraft(176m, null), adminId, default);
            var d2Oct = await setup.ConfirmWeekAsync(d2, October, new DateOnly(2026, 10, 19), adminId, default);
            await setup.ChangeStateAsync(d2, October, new PayrollVersionCommand(d2Oct.Header.StatementVersion!.Value, null, d2Oct.CalculationBasis), "APPROVED", adminId, default);

            // Finalize D1 (PAID + supplement) and D2 (APPROVED) for November.
            await setup.SaveDraftAsync(d1, November, new SavePayrollDraft(176m, null), adminId, default);
            var d1Nov = await setup.ConfirmWeekAsync(d1, November, new DateOnly(2026, 11, 2), adminId, default);
            var d1NovApp = await setup.ChangeStateAsync(d1, November, new PayrollVersionCommand(d1Nov.Header.StatementVersion!.Value, null, d1Nov.CalculationBasis), "APPROVED", adminId, default);
            await setup.ChangeStateAsync(d1, November, new PayrollVersionCommand(d1NovApp.Header.StatementVersion!.Value, null, d1NovApp.CalculationBasis), "PAID", adminId, default);
            await setup.SupplementAsync(d1, November, new AddPayrollSupplement(75_000m, "Bonus Nov", Guid.NewGuid()), adminId, default);

            await setup.SaveDraftAsync(d2, November, new SavePayrollDraft(176m, null), adminId, default);
            var d2Nov = await setup.ConfirmWeekAsync(d2, November, new DateOnly(2026, 11, 2), adminId, default);
            await setup.ChangeStateAsync(d2, November, new PayrollVersionCommand(d2Nov.Header.StatementVersion!.Value, null, d2Nov.CalculationBasis), "APPROVED", adminId, default);

            // D3: DRAFT with rate, confirmed morning + cross-month night shift, and paid leave on Nov 9.
            await setup.SaveDraftAsync(d3, November, new SavePayrollDraft(176m, null), adminId, default);
            await setup.ConfirmWeekAsync(d3, November, new DateOnly(2026, 11, 2), adminId, default);
            var d3Mid = await setup.ConfirmWeekAsync(d3, November, new DateOnly(2026, 11, 30), adminId, default);
            var leaveRow = Assert.Single(d3Mid.Attendance, r => r.WorkDate == new DateOnly(2026, 11, 9));
            await setup.SaveAttendanceAsync(
                d3,
                November,
                new SavePayrollAttendance(
                    leaveRow.EntryId,
                    leaveRow.WorkDate,
                    leaveRow.ScheduleVersion,
                    leaveRow.Version,
                    null,
                    null,
                    leaveRow.From,
                    leaveRow.To,
                    "Paid leave B4C"),
                adminId,
                default);

            // D4: DRAFT without salary rate.
            await setup.SaveDraftAsync(d4, November, new SavePayrollDraft(176m, null), adminId, default);
        }

        // Remove D7 from October check by ensuring D7 has HiredAt = Nov 1? No, keep D7 terminated Oct 31 and verify October also excludes none of D1/D2/D7:
        // Wait: seed a separate check on October where D7 has no statement -> verify all-finalized specifically when all active drivers are finalized!
        await ExecAsync(connStr, "UPDATE public.drivers SET hired_at=DATE '2026-11-01', terminated_at=NULL, employment_status='ACTIVE' WHERE driver_code='DP7';");
        // Restore D7 terminated Oct 31 AFTER the all-finalized October assertion below.

        var recorder = new SqlRecordingInterceptor();
        await using var db = CreateDb(connStr, recorder);
        var service = new DriverPayrollService(db, clock);

        // 1. All-finalized October (only D1 PAID and D2 APPROVED active in Oct).
        recorder.Reset();
        var octRows = await service.ListAsync(October, default);
        var octSql = recorder.Snapshot();
        Assert.Equal([d1, d2], octRows.Select(r => r.DriverId).ToArray());
        Assert.True(recorder.Count <= 4, $"Expected all-finalized ListAsync <= 4 queries, got {recorder.Count}");
        Assert.DoesNotContain(octSql, s => s.Contains("driver_salary_rates", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(octSql, s => s.Contains("work_schedule_entries", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(octSql, s => s.Contains("driver_attendance", StringComparison.OrdinalIgnoreCase));

        // Restore D7 to terminated Oct 31 so D7 is excluded from November list.
        await ExecAsync(connStr, "UPDATE public.drivers SET hired_at=DATE '2026-10-01', terminated_at=DATE '2026-10-31', employment_status='TERMINATED' WHERE driver_code='DP7';");

        // 2. Mixed November list (D1..D6; D7 excluded).
        recorder.Reset();
        var novRows = await service.ListAsync(November, default);
        var novSql = recorder.Snapshot();
        Assert.Equal([d1, d2, d3, d4, d5, d6], novRows.Select(r => r.DriverId).ToArray());
        Assert.True(recorder.Count <= 8, $"Expected mixed ListAsync <= 8 queries, got {recorder.Count}");
        Assert.DoesNotContain(novSql, s =>
            s.Contains("FROM \"work_schedules\"", StringComparison.OrdinalIgnoreCase)
            || s.Contains("FROM work_schedules", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(novSql, s => s.Contains("month_start BETWEEN", StringComparison.OrdinalIgnoreCase));

        var rowD3 = Assert.Single(novRows, r => r.DriverId == d3);
        Assert.Equal("DRAFT", rowD3.Status);
        Assert.Equal(3, rowD3.Confirmed);
        Assert.Equal(3, rowD3.AttendanceCount);
        Assert.Equal(900_000m, rowD3.BaseVnd);
        Assert.Equal(30_000m, rowD3.NightVnd);
        Assert.Equal(930_000m, rowD3.GrossVnd);

        var rowD4 = Assert.Single(novRows, r => r.DriverId == d4);
        Assert.Null(rowD4.GrossVnd);

        var rowD5 = Assert.Single(novRows, r => r.DriverId == d5);
        Assert.Equal(1, rowD5.AttendanceCount);

        var rowD6 = Assert.Single(novRows, r => r.DriverId == d6);
        Assert.Equal(1, rowD6.AttendanceCount);

        foreach (var row in novRows)
        {
            var detail = await service.DetailAsync(row.DriverId, November, default);
            Assert.Equal(JsonSerializer.Serialize(detail.Header), JsonSerializer.Serialize(row));
        }

        // 3. Empty month.
        recorder.Reset();
        var emptyRows = await service.ListAsync(EmptyMonth, default);
        Assert.Empty(emptyRows);
        Assert.True(recorder.Count <= 3, $"Expected empty ListAsync <= 3 queries, got {recorder.Count}");
    }
}
