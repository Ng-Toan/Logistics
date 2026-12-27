using System.Data.Common;
using System.Text.Json;
using Logistics.Application.Trips;
using Logistics.Contracts.Incidents;
using Logistics.Contracts.Trips;
using Logistics.Infrastructure.Incidents;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Trips;
using Logistics.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Logistics.IntegrationTests.Wave2;

public sealed class Wave2Batch4bExecutionAndIncidentsPostgreSqlTests
{
    private static readonly TimeSpan VnOffset = TimeSpan.FromHours(7);

    private sealed class MutableClock(DateTimeOffset current) : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = current.ToUniversalTime();
        public override DateTimeOffset GetUtcNow() => Current.ToUniversalTime();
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
        VerificationSource = "wave2-b4b-depot"
    });

    private static ExecutionFileStore EmptyFileStore() =>
        new(Options.Create(new ExecutionStorageOptions()), null!);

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

    private static async Task<(long RequestId, long PickupStopId, long DeliveryStopId, long LotId)> SeedStandardPaidRequestAsync(
        string connStr,
        long adminId,
        long createdByAccountId,
        long customerId,
        DateTimeOffset now,
        string tag)
    {
        var reqId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.transport_requests(request_code,customer_id,request_type,source_type,status,total_weight_kg,total_volume_m3,created_by_account_id,approved_at,approved_by_account_id) VALUES (@rc,@c,'NORMAL','MANUAL','APPROVED',100,0,@cb,@t,@a) RETURNING request_id;",
            ("rc", "REQ-" + tag), ("c", customerId), ("cb", createdByAccountId), ("a", adminId), ("t", now));
        var pickup = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.request_stops(request_id,stop_type,sequence_number,handling_provider,contact_name,contact_phone,address,latitude,longitude,location_confirmed_at) VALUES (@r,'PICKUP',1,'CUSTOMER','Sender','0901900010','123 Pickup St, HCMC',10.77,106.69,@t) RETURNING request_stop_id;",
            ("r", reqId), ("t", now));
        var delivery = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.request_stops(request_id,stop_type,sequence_number,handling_provider,contact_name,contact_phone,address,latitude,longitude,location_confirmed_at) VALUES (@r,'DELIVERY',2,'CUSTOMER','Receiver','0901900011','456 Delivery St, HCMC',10.78,106.70,@t) RETURNING request_stop_id;",
            ("r", reqId), ("t", now));
        var lotId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.cargo_lots(request_id,pickup_stop_id,delivery_stop_id,cargo_code,cargo_name,quantity,unit,weight_kg,volume_m3) VALUES (@r,@p,@d,@lc,'Goods',10,'BOX',100,NULL) RETURNING cargo_lot_id;",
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
            "INSERT INTO public.quotation_charge_items(quotation_id,charge_type,description,quantity,unit_price,amount,sequence_number) VALUES (@q,'ADJUSTMENT','W2B4B fixture',1,1000000,1000000,1);",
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
            ("s", setId), ("c", contractId), ("k", "w2b4b/" + Guid.NewGuid().ToString("N")), ("t", sentAt), ("a", adminId));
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
            ("c", contractId), ("mr", "W2B4B" + tag), ("pr", "VNP" + tag), ("gc", now.AddMinutes(-5)), ("ge", now.AddMinutes(10)), ("t", now));
        await ExecAsync(connStr, "UPDATE public.transport_requests SET status='READY_FOR_DISPATCH' WHERE request_id=@r;", ("r", reqId));
        return (reqId, pickup, delivery, lotId);
    }

    private static async Task<(long AccountId, long DriverId)> SeedDriverAsync(
        string connStr,
        string tag,
        long vtId,
        long scheduleId,
        DateOnly shiftDay,
        int shiftDays = 1)
    {
        var accId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES (@u,repeat('x',60),'DRIVER','ACTIVE',false) RETURNING account_id;",
            ("u", "drv_" + tag));
        var drvId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.drivers(account_id,driver_code,full_name,phone,license_number,license_expires_at,employment_status,vehicle_type_id) VALUES (@a,@c,@n,@p,@l,'2031-12-31','ACTIVE',@vt) RETURNING driver_id;",
            ("a", accId),
            ("c", "DR_" + tag),
            ("n", "Driver " + tag),
            ("p", "090" + Random.Shared.Next(1000000, 9999999)),
            ("l", "LIC_" + tag),
            ("vt", vtId));
        for (var i = 0; i < shiftDays; i++)
        {
            var day = shiftDay.AddDays(i);
            await ExecAsync(
                connStr,
                "INSERT INTO public.work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at) VALUES (@ws,@d,'SHIFT','MORNING',@s,@e);",
                ("ws", scheduleId),
                ("d", drvId),
                ("s", new DateTimeOffset(day.ToDateTime(new TimeOnly(6, 0)), VnOffset).ToUniversalTime()),
                ("e", new DateTimeOffset(day.ToDateTime(new TimeOnly(14, 0)), VnOffset).ToUniversalTime()));
        }

        return (accId, drvId);
    }

    private static async Task<(long TripId, long AssignmentId)> SeedAssignedTripAsync(
        string connStr,
        long reqId,
        long driverId,
        DateTimeOffset plannedStart,
        DateTimeOffset executionStart,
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
            VALUES (@code, @r, 'WAITING_ASSIGNMENT', @ps, @pe, @es, @ee, @occ, 'b4b-basis', '{"PolicyVersion":2,"BufferSeconds":1800}'::jsonb, 2)
            RETURNING trip_id;
            """,
            ("code", code),
            ("r", reqId),
            ("ps", plannedStart),
            ("pe", plannedStart.AddHours(1)),
            ("es", executionStart),
            ("ee", executionStart.AddHours(1)),
            ("occ", executionStart.AddMinutes(90)));
        var assignId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.trip_assignments(trip_id,driver_id,assigned_at,is_current) VALUES (@tr,@d,@a,true) RETURNING trip_assignment_id;",
            ("tr", tripId),
            ("d", driverId),
            ("a", now.AddMinutes(-35)));
        await ExecAsync(connStr, "UPDATE public.trips SET status='ASSIGNED' WHERE trip_id=@tr;", ("tr", tripId));
        return (tripId, assignId);
    }

    [DbUpFact]
    public async Task TripExecution_ListAsync_BoundedQueries_ExactParityWithReadAsync_AndRoleVisibility()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase("test_dbup_");
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var connStr = owned.ConnectionString;
        var now = TrimToSeconds(DateTimeOffset.UtcNow);
        var clock = new MutableClock(now);
        var monday = NextMonday(now);
        var startUtc = new DateTimeOffset(monday.ToDateTime(new TimeOnly(9, 0)), VnOffset).ToUniversalTime();

        var adminId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('adm_b4b1',repeat('x',60),'ADMIN','ACTIVE',false) RETURNING account_id;");
        var staffAId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('stfa_b4b1',repeat('x',60),'STAFF','ACTIVE',false) RETURNING account_id;");
        var staffBId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('stfb_b4b1',repeat('x',60),'STAFF','ACTIVE',false) RETURNING account_id;");
        var staffCId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('stfc_b4b1',repeat('x',60),'STAFF','ACTIVE',false) RETURNING account_id;");
        var customerId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.customers(customer_code,customer_name,customer_type,phone,email,email_verified_at,is_active) VALUES ('CUS_B4B1','Khách B4B1','INDIVIDUAL','0902000001','b4b1@example.invalid',@t,true) RETURNING customer_id;",
            ("t", now));
        var vtLight = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3,is_active) VALUES ('LT_B4B1','Xe 1.5t',1500,8,true) RETURNING vehicle_type_id;");
        var wsNext = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.work_schedules(schedule_code,period_start,period_end,status,published_at) VALUES ('WS_B4B1',@ps,@pe,'PUBLISHED',@t) RETURNING work_schedule_id;",
            ("ps", monday.ToDateTime(TimeOnly.MinValue)),
            ("pe", monday.AddDays(6).ToDateTime(TimeOnly.MinValue)),
            ("t", now));
        var (drv1Acc, drv1Id) = await SeedDriverAsync(connStr, "e1", vtLight, wsNext, monday, shiftDays: 5);
        var (_, drv2Id) = await SeedDriverAsync(connStr, "e2", vtLight, wsNext, monday);

        // Trip 1: Assigned (Staff A, Driver 1)
        var r1 = await SeedStandardPaidRequestAsync(connStr, adminId, staffAId, customerId, now, "TE1");
        var (t1, _) = await SeedAssignedTripAsync(connStr, r1.RequestId, drv1Id, startUtc, startUtc, now, "TRP-TE1");
        await ExecAsync(connStr, "SELECT public.log33_sync_fulfillment(@r, @a, 'assign');", ("r", r1.RequestId), ("a", adminId));

        // Trip 2: InProgress with stops, cargo, GPS (Staff A, Driver 1)
        var r2 = await SeedStandardPaidRequestAsync(connStr, adminId, staffAId, customerId, now, "TE2");
        var (t2, a2) = await SeedAssignedTripAsync(connStr, r2.RequestId, drv1Id, startUtc.AddDays(1), startUtc.AddDays(1), now, "TRP-TE2");
        await ExecAsync(connStr, "SELECT public.log33_sync_fulfillment(@r, @a, 'assign');", ("r", r2.RequestId), ("a", adminId));
        var t2Pickup = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.trip_stops(trip_id,request_stop_id,planned_sequence,stop_type,address,latitude,longitude,status) VALUES (@tr,@rs,1,'PICKUP','123 Pickup St, HCMC',10.77,106.69,'PENDING') RETURNING trip_stop_id;",
            ("tr", t2), ("rs", r2.PickupStopId));
        await ExecAsync(connStr,
            "INSERT INTO public.trip_stops(trip_id,request_stop_id,planned_sequence,stop_type,address,latitude,longitude,status) VALUES (@tr,@rs,2,'DELIVERY','456 Delivery St, HCMC',10.78,106.70,'PENDING');",
            ("tr", t2), ("rs", r2.DeliveryStopId));
        await ExecAsync(connStr,
            """
            UPDATE public.trips SET status='IN_PROGRESS', current_driver_id=@d, actual_start_at=@s WHERE trip_id=@tr;
            UPDATE public.trip_assignments SET started_at=@s WHERE trip_assignment_id=@aid;
            INSERT INTO public.gps_locations(trip_id,driver_id,latitude,longitude,source,recorded_at,received_at) VALUES (@tr,@d,10.77,106.69,'REAL',@g,@g);
            """,
            ("d", drv1Id), ("s", now.AddMinutes(-20)), ("tr", t2), ("aid", a2), ("g", now.AddMinutes(-10)));
        await ExecAsync(connStr,
            "INSERT INTO public.attachments(uploaded_by_account_id,entity_type,entity_id,file_name,storage_path,content_type,file_size_bytes,file_hash) VALUES (@da,'TRIP_STOP',@ps,'t2p.jpg','w2b4b/t2p.jpg','image/jpeg',123,'w2b4b-t2p-hash');",
            ("da", drv1Acc), ("ps", t2Pickup));

        // Trip 3: Completed (Staff B, Driver 1)
        var r3 = await SeedStandardPaidRequestAsync(connStr, adminId, staffBId, customerId, now, "TE3");
        var (t3, a3) = await SeedAssignedTripAsync(connStr, r3.RequestId, drv1Id, startUtc.AddDays(2), startUtc.AddDays(2), now, "TRP-TE3");
        await ExecAsync(connStr, "SELECT public.log33_sync_fulfillment(@r, @a, 'assign');", ("r", r3.RequestId), ("a", adminId));
        var t3Start = now.AddMinutes(-25);
        var t3End = now.AddMinutes(-5);
        var t3p = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.trip_stops(trip_id,request_stop_id,planned_sequence,stop_type,address,latitude,longitude,status) VALUES (@tr,@rs,1,'PICKUP','123 Pickup St, HCMC',10.77,106.69,'PENDING') RETURNING trip_stop_id;",
            ("tr", t3), ("rs", r3.PickupStopId));
        await ExecAsync(connStr,
            "INSERT INTO public.stop_cargo_results(trip_stop_id,cargo_lot_id,result_status,expected_quantity,actual_quantity,expected_weight_kg,actual_weight_kg) VALUES (@ps,@lot,'FULL',10,10,100,100);",
            ("ps", t3p), ("lot", r3.LotId));
        await ExecAsync(connStr,
            "INSERT INTO public.attachments(uploaded_by_account_id,entity_type,entity_id,file_name,storage_path,content_type,file_size_bytes,file_hash) VALUES (@a,'TRIP_STOP',@ps,'t3p.jpg','w2b4b/t3p.jpg','image/jpeg',100,'w2b4b-t3p-hash');",
            ("a", adminId), ("ps", t3p));
        await ExecAsync(connStr,
            "UPDATE public.trip_stops SET status='COMPLETED', actual_sequence=1, arrived_at=@arr, completed_at=@done WHERE trip_stop_id=@ps;",
            ("ps", t3p), ("arr", t3Start.AddMinutes(5)), ("done", t3Start.AddMinutes(10)));
        var t3d = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.trip_stops(trip_id,request_stop_id,planned_sequence,stop_type,address,latitude,longitude,status) VALUES (@tr,@rs,2,'DELIVERY','456 Delivery St, HCMC',10.78,106.70,'PENDING') RETURNING trip_stop_id;",
            ("tr", t3), ("rs", r3.DeliveryStopId));
        await ExecAsync(connStr,
            "INSERT INTO public.stop_cargo_results(trip_stop_id,cargo_lot_id,result_status,expected_quantity,actual_quantity,expected_weight_kg,actual_weight_kg) VALUES (@ds,@lot,'FULL',10,10,100,100);",
            ("ds", t3d), ("lot", r3.LotId));
        await ExecAsync(connStr,
            "INSERT INTO public.attachments(uploaded_by_account_id,entity_type,entity_id,file_name,storage_path,content_type,file_size_bytes,file_hash) VALUES (@a,'TRIP_STOP',@ds,'t3d.jpg','w2b4b/t3d.jpg','image/jpeg',100,'w2b4b-t3d-hash');",
            ("a", adminId), ("ds", t3d));
        await ExecAsync(connStr,
            "UPDATE public.trip_stops SET status='COMPLETED', actual_sequence=2, arrived_at=@arr, completed_at=@done WHERE trip_stop_id=@ds;",
            ("ds", t3d), ("arr", t3End.AddMinutes(-5)), ("done", t3End));
        await ExecAsync(connStr,
            """
            UPDATE public.trips SET status='AWAITING_RECONCILIATION', actual_start_at=@s, customer_completed_at=@e, work_completed_at=@e,
                work_end_latitude=10.78, work_end_longitude=106.70, work_end_address='456 Delivery St, HCMC', work_end_source=@src WHERE trip_id=@tr;
            UPDATE public.trip_assignments SET started_at=@s, ended_at=@e, is_current=false WHERE trip_assignment_id=@aid;
            UPDATE public.trips SET status='COMPLETED', completed_at=CURRENT_TIMESTAMP, completed_by_account_id=@a WHERE trip_id=@tr;
            """,
            ("s", t3Start), ("e", t3End), ("src", $"TripStop:{t3d}"), ("tr", t3), ("aid", a3), ("a", adminId));
        await ExecAsync(connStr, "SELECT public.log33_sync_fulfillment(@r, @a, 'complete');", ("r", r3.RequestId), ("a", adminId));

        // Trip 4: Assigned first (before Trip 5), then failed after Trip 5 to avoid P3106 on assigning Trip 5.
        var r4 = await SeedStandardPaidRequestAsync(connStr, adminId, staffBId, customerId, now, "TE4");
        var (t4, a4) = await SeedAssignedTripAsync(connStr, r4.RequestId, drv1Id, startUtc.AddDays(3), startUtc.AddDays(3), now, "TRP-TE4");
        var inc4 = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.incidents(trip_id,reported_by_account_id,incident_type,severity,status,description,continuation_status,related_driver_id) VALUES (@tr,@a,'OTHER','HIGH','OPEN','Fail T4','CANNOT_CONTINUE',@d) RETURNING incident_id;",
            ("tr", t4), ("a", adminId), ("d", drv1Id));

        // Trip 5: Failed with failed_trip_depot_arrivals (Staff B, Driver 1)
        var r5 = await SeedStandardPaidRequestAsync(connStr, adminId, staffBId, customerId, now, "TE5");
        var (t5, a5) = await SeedAssignedTripAsync(connStr, r5.RequestId, drv1Id, startUtc.AddDays(4), startUtc.AddDays(4), now, "TRP-TE5");
        var inc5 = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.incidents(trip_id,reported_by_account_id,incident_type,severity,status,description,continuation_status,related_driver_id) VALUES (@tr,@a,'OTHER','HIGH','OPEN','Fail T5','CANNOT_CONTINUE',@d) RETURNING incident_id;",
            ("tr", t5), ("a", adminId), ("d", drv1Id));
        await using (var conn = new NpgsqlConnection(connStr))
        {
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await using (var c = new NpgsqlCommand("""
                UPDATE public.trips SET status='IN_PROGRESS', current_driver_id=@d, actual_start_at=@s WHERE trip_id=@tr;
                UPDATE public.trip_assignments SET started_at=@s WHERE trip_assignment_id=@aid;
                INSERT INTO public.gps_locations(trip_id,driver_id,latitude,longitude,source,recorded_at,received_at) VALUES (@tr,@d,10.77,106.69,'REAL',@g,@g);
                UPDATE public.trips SET status='FAILED', failed_at=@f, failed_by_account_id=@a, failure_incident_id=@i WHERE trip_id=@tr;
                UPDATE public.trip_assignments SET is_current=false, ended_at=@f WHERE trip_assignment_id=@aid;
                """, conn, tx))
            {
                c.Parameters.AddWithValue("d", drv1Id);
                c.Parameters.AddWithValue("s", now.AddMinutes(-20));
                c.Parameters.AddWithValue("f", now.AddMinutes(-5));
                c.Parameters.AddWithValue("a", adminId);
                c.Parameters.AddWithValue("i", inc5);
                c.Parameters.AddWithValue("tr", t5);
                c.Parameters.AddWithValue("aid", a5);
                c.Parameters.AddWithValue("g", now.AddMinutes(-10));
                await c.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
        }

        await ExecAsync(connStr,
            "INSERT INTO public.failed_trip_depot_arrivals(trip_id,driver_id,confirmed_at,latitude,longitude,address,location_source) VALUES (@tr,@d,@t,10.85,106.75,'502 Tô Ngọc Vân, HCMC','wave2-b4b');",
            ("tr", t5), ("d", drv1Id), ("t", now.AddMinutes(-1)));

        // Now fail Trip 4 with Admin-recorded return_handovers metadata (Staff B, Driver 1).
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
                c.Parameters.AddWithValue("d", drv1Id);
                c.Parameters.AddWithValue("s", now.AddMinutes(-20));
                c.Parameters.AddWithValue("tr", t4);
                c.Parameters.AddWithValue("aid", a4);
                c.Parameters.AddWithValue("g", now.AddMinutes(-10));
                await c.ExecuteNonQueryAsync();
            }

            await using (var ps = new NpgsqlCommand("""
                WITH p AS (
                    INSERT INTO public.trip_stops(trip_id,request_stop_id,planned_sequence,stop_type,address,latitude,longitude,status,arrived_at,service_started_at)
                    VALUES (@tr,@rs,1,'PICKUP','123 Pickup St, HCMC',10.77,106.69,'IN_SERVICE',@s,@s)
                    RETURNING trip_stop_id
                )
                INSERT INTO public.stop_cargo_results(trip_stop_id,cargo_lot_id,expected_quantity,actual_quantity,expected_weight_kg,actual_weight_kg,result_status)
                SELECT p.trip_stop_id,@lot,10,10,100,100,'FULL' FROM p;
                INSERT INTO public.attachments(uploaded_by_account_id,entity_type,entity_id,file_name,storage_path,content_type,file_size_bytes,file_hash)
                SELECT @da,'TRIP_STOP',ts.trip_stop_id,'t4p.jpg','w2b4b/t4p.jpg','image/jpeg',123,'w2b4b-t4p-hash' FROM public.trip_stops ts WHERE ts.trip_id=@tr;
                UPDATE public.trip_stops SET status='COMPLETED', completed_at=@s WHERE trip_id=@tr;
                """, conn, tx))
            {
                ps.Parameters.AddWithValue("tr", t4);
                ps.Parameters.AddWithValue("rs", r4.PickupStopId);
                ps.Parameters.AddWithValue("lot", r4.LotId);
                ps.Parameters.AddWithValue("s", now.AddMinutes(-15));
                ps.Parameters.AddWithValue("da", drv1Acc);
                await ps.ExecuteNonQueryAsync();
            }

            await using (var f = new NpgsqlCommand("""
                UPDATE public.trips SET status='FAILED', failed_at=@f, failed_by_account_id=@a, failure_incident_id=@i WHERE trip_id=@tr;
                UPDATE public.trip_assignments SET is_current=false, ended_at=@f WHERE trip_assignment_id=@aid;
                INSERT INTO public.return_handovers(trip_id,driver_id,status,recorded_source,recorded_by_account_id,recorded_reason,recorded_at)
                VALUES (@tr,@d,'PENDING','ADMIN',@a,'Admin recorded handover',@ra);
                """, conn, tx))
            {
                f.Parameters.AddWithValue("f", now.AddMinutes(-4));
                f.Parameters.AddWithValue("aid", a4);
                f.Parameters.AddWithValue("a", adminId);
                f.Parameters.AddWithValue("i", inc4);
                f.Parameters.AddWithValue("tr", t4);
                f.Parameters.AddWithValue("d", drv1Id);
                f.Parameters.AddWithValue("ra", now.AddMinutes(-2));
                await f.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
        }

        // Trip 6: Assigned to Driver 2 (Staff B — invisible to Driver 1 and Staff A)
        var r6 = await SeedStandardPaidRequestAsync(connStr, adminId, staffBId, customerId, now, "TE6");
        var (t6, _) = await SeedAssignedTripAsync(connStr, r6.RequestId, drv2Id, startUtc, startUtc, now, "TRP-TE6");
        await ExecAsync(connStr, "SELECT public.log33_sync_fulfillment(@r, @a, 'assign');", ("r", r6.RequestId), ("a", adminId));

        var counter = new QueryCounterInterceptor();
        await using var db = CreateDb(connStr, counter);
        var service = new TripExecutionService(db, clock, DepotOptions(), EmptyFileStore());

        // Admin sees all 6 with bounded queries and exact parity vs ReadAsync.
        counter.Reset();
        var adminList = await service.ListAsync(adminId, default);
        Assert.Equal(6, adminList.Count);
        Assert.True(counter.Count <= 25, $"Expected Admin ListAsync <= 25 queries, got {counter.Count}");
        var adminT4 = Assert.Single(adminList, x => x.TripId == t4);
        Assert.NotNull(adminT4.Handover);
        Assert.Equal("ADMIN", adminT4.Handover!.RecordedSource);
        Assert.Equal(adminId, adminT4.Handover.RecordedByAccountId);
        Assert.Equal("adm_b4b1", adminT4.Handover.RecordedByName);
        Assert.Equal("Admin recorded handover", adminT4.Handover.RecordedReason);
        Assert.Equal(inc4, adminT4.FailureIncidentId);
        foreach (var item in adminList)
        {
            var single = await service.ReadAsync(adminId, item.TripId, default);
            Assert.Equal(JsonSerializer.Serialize(single), JsonSerializer.Serialize(item));
        }

        // Staff A sees only t1, t2.
        counter.Reset();
        var staffAList = await service.ListAsync(staffAId, default);
        Assert.Equal([t2, t1], staffAList.Select(x => x.TripId).ToArray());
        Assert.True(counter.Count <= 25, $"Expected Staff ListAsync <= 25 queries, got {counter.Count}");
        foreach (var item in staffAList)
        {
            var single = await service.ReadAsync(staffAId, item.TripId, default);
            Assert.Equal(JsonSerializer.Serialize(single), JsonSerializer.Serialize(item));
        }

        // Driver 1 sees t5..t1 (never t6), with exact parity vs ReadAsync.
        counter.Reset();
        var drv1List = await service.ListAsync(drv1Acc, default);
        Assert.Equal([t5, t4, t3, t2, t1], drv1List.Select(x => x.TripId).ToArray());
        Assert.DoesNotContain(drv1List, x => x.TripId == t6);
        Assert.True(counter.Count <= 30, $"Expected Driver ListAsync <= 30 queries, got {counter.Count}");
        foreach (var item in drv1List)
        {
            var single = await service.ReadAsync(drv1Acc, item.TripId, default);
            Assert.Equal(JsonSerializer.Serialize(single), JsonSerializer.Serialize(item));
        }

        // Empty set for Staff C.
        Assert.Empty(await service.ListAsync(staffCId, default));
    }

    [DbUpFact]
    public async Task TripExecution_HistoryAsync_FiltersByReplannedExecutionStartAtWindow()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase("test_dbup_");
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var connStr = owned.ConnectionString;
        var now = TrimToSeconds(DateTimeOffset.UtcNow);
        var clock = new MutableClock(now);
        var monday = NextMonday(now);
        var mondayStartUtc = new DateTimeOffset(monday.ToDateTime(new TimeOnly(9, 0)), VnOffset).ToUniversalTime();

        var adminId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('adm_b4b2',repeat('x',60),'ADMIN','ACTIVE',false) RETURNING account_id;");
        var customerId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.customers(customer_code,customer_name,customer_type,phone,email,email_verified_at,is_active) VALUES ('CUS_B4B2','Khách B4B2','INDIVIDUAL','0902000002','b4b2@example.invalid',@t,true) RETURNING customer_id;",
            ("t", now));
        var vtLight = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3,is_active) VALUES ('LT_B4B2','Xe 1.5t',1500,8,true) RETURNING vehicle_type_id;");
        var wsNext = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.work_schedules(schedule_code,period_start,period_end,status,published_at) VALUES ('WS_B4B2',@ps,@pe,'PUBLISHED',@t) RETURNING work_schedule_id;",
            ("ps", monday.ToDateTime(TimeOnly.MinValue)),
            ("pe", monday.AddDays(6).ToDateTime(TimeOnly.MinValue)),
            ("t", now));
        var (drvAcc, drvId) = await SeedDriverAsync(connStr, "hist", vtLight, wsNext, monday, shiftDays: 4);

        // Trip 1: PlannedStartAt 5 days BEFORE Monday (outside), ExecutionStartAt ON Monday (inside).
        var r1 = await SeedStandardPaidRequestAsync(connStr, adminId, adminId, customerId, now, "HIS1");
        var (t1, _) = await SeedAssignedTripAsync(connStr, r1.RequestId, drvId, mondayStartUtc.AddDays(-5), mondayStartUtc, now, "TRP-HIS1");

        // Trip 2: PlannedStartAt ON Monday (inside), ExecutionStartAt 3 days AFTER Monday (outside).
        var r2 = await SeedStandardPaidRequestAsync(connStr, adminId, adminId, customerId, now, "HIS2");
        var (t2, _) = await SeedAssignedTripAsync(connStr, r2.RequestId, drvId, mondayStartUtc, mondayStartUtc.AddDays(3), now, "TRP-HIS2");

        await using var db = CreateDb(connStr);
        var service = new TripExecutionService(db, clock, DepotOptions(), EmptyFileStore());
        var page = await service.HistoryAsync(drvAcc, new DriverTripHistoryQuery(FromDate: monday, ToDate: monday, Status: "ALL", Page: 1, PageSize: 20), default);

        Assert.Equal(1, page.Total);
        var item = Assert.Single(page.Items);
        Assert.Equal(t1, item.TripId);
        Assert.NotEqual(t2, item.TripId);
    }

    [DbUpFact]
    public async Task IncidentService_ListAsync_BoundedQueries_ExactParityWithGetAsync_RoleVisibility_AndDeterministicTies()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase("test_dbup_");
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var connStr = owned.ConnectionString;
        var now = TrimToSeconds(DateTimeOffset.UtcNow);
        var clock = new MutableClock(now);
        var monday = NextMonday(now);
        var startUtc = new DateTimeOffset(monday.ToDateTime(new TimeOnly(9, 0)), VnOffset).ToUniversalTime();

        var adminId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('adm_b4b3',repeat('x',60),'ADMIN','ACTIVE',false) RETURNING account_id;");
        var staffAId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('stfa_b4b3',repeat('x',60),'STAFF','ACTIVE',false) RETURNING account_id;");
        var staffBId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('stfb_b4b3',repeat('x',60),'STAFF','ACTIVE',false) RETURNING account_id;");
        var staffCId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('stfc_b4b3',repeat('x',60),'STAFF','ACTIVE',false) RETURNING account_id;");
        var customerId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.customers(customer_code,customer_name,customer_type,phone,email,email_verified_at,is_active) VALUES ('CUS_B4B3','Khách B4B3','INDIVIDUAL','0902000003','b4b3@example.invalid',@t,true) RETURNING customer_id;",
            ("t", now));
        var vtLight = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3,is_active) VALUES ('LT_B4B3','Xe 1.5t',1500,8,true) RETURNING vehicle_type_id;");
        var wsNext = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.work_schedules(schedule_code,period_start,period_end,status,published_at) VALUES ('WS_B4B3',@ps,@pe,'PUBLISHED',@t) RETURNING work_schedule_id;",
            ("ps", monday.ToDateTime(TimeOnly.MinValue)),
            ("pe", monday.AddDays(6).ToDateTime(TimeOnly.MinValue)),
            ("t", now));
        var (drv1Acc, drv1Id) = await SeedDriverAsync(connStr, "i1", vtLight, wsNext, monday);
        var (drv2Acc, drv2Id) = await SeedDriverAsync(connStr, "i2", vtLight, wsNext, monday);

        var rA = await SeedStandardPaidRequestAsync(connStr, adminId, staffAId, customerId, now, "INCA");
        var (tA, _) = await SeedAssignedTripAsync(connStr, rA.RequestId, drv1Id, startUtc, startUtc, now, "TRP-INCA");
        var stopA = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.trip_stops(trip_id,request_stop_id,planned_sequence,stop_type,address,latitude,longitude,status) VALUES (@tr,@rs,1,'PICKUP','123 Pickup St, HCMC',10.77,106.69,'PENDING') RETURNING trip_stop_id;",
            ("tr", tA), ("rs", rA.PickupStopId));

        var rB = await SeedStandardPaidRequestAsync(connStr, adminId, staffBId, customerId, now, "INCB");
        var (tB, _) = await SeedAssignedTripAsync(connStr, rB.RequestId, drv2Id, startUtc, startUtc, now, "TRP-INCB");

        var tieTime = now.AddMinutes(-10);
        // 6 incidents: 2 tied at tieTime on Staff A / Driver 1; 1 with stopId + updates + attachments; 3 on Staff B / Driver 2.
        var inc1 = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.incidents(trip_id,reported_by_account_id,incident_type,severity,status,description,continuation_status,related_driver_id,reported_at) VALUES (@tr,@a,'TRAFFIC','MEDIUM','OPEN','Tie 1','CAN_CONTINUE',@d,@rt) RETURNING incident_id;",
            ("tr", tA), ("a", drv1Acc), ("d", drv1Id), ("rt", tieTime));
        var inc2 = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.incidents(trip_id,trip_stop_id,reported_by_account_id,incident_type,severity,status,description,continuation_status,related_driver_id,reported_at) VALUES (@tr,@st,@a,'STOP_ISSUE','MEDIUM','OPEN','Tie 2 with stop','CAN_CONTINUE',@d,@rt) RETURNING incident_id;",
            ("tr", tA), ("st", stopA), ("a", drv1Acc), ("d", drv1Id), ("rt", tieTime));
        var inc3 = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.incidents(trip_id,reported_by_account_id,incident_type,severity,status,description,continuation_status,related_driver_id,reported_at) VALUES (@tr,@a,'OTHER','MEDIUM','OPEN','Older A','UNKNOWN',NULL,@rt) RETURNING incident_id;",
            ("tr", tA), ("a", adminId), ("rt", now.AddMinutes(-30)));
        var inc4 = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.incidents(trip_id,reported_by_account_id,incident_type,severity,status,description,continuation_status,related_driver_id,reported_at) VALUES (@tr,@a,'TRAFFIC','MEDIUM','OPEN','B1','CAN_CONTINUE',@d,@rt) RETURNING incident_id;",
            ("tr", tB), ("a", drv2Acc), ("d", drv2Id), ("rt", now.AddMinutes(-5)));
        var inc5 = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.incidents(trip_id,reported_by_account_id,incident_type,severity,status,description,continuation_status,related_driver_id,reported_at) VALUES (@tr,@a,'OTHER','MEDIUM','OPEN','B2','UNKNOWN',@d,@rt) RETURNING incident_id;",
            ("tr", tB), ("a", adminId), ("d", drv2Id), ("rt", now.AddMinutes(-20)));
        var inc6 = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.incidents(trip_id,reported_by_account_id,incident_type,severity,status,description,continuation_status,related_driver_id,reported_at) VALUES (@tr,@a,'OTHER','MEDIUM','OPEN','B3 admin reported','UNKNOWN',@d,@rt) RETURNING incident_id;",
            ("tr", tB), ("a", adminId), ("d", drv2Id), ("rt", now.AddMinutes(-40)));

        // Add 2 updates and 2 attachments on inc2.
        await ExecAsync(connStr,
            "INSERT INTO public.incident_updates(incident_id,author_account_id,request_id,description,created_at) VALUES (@i,@a,@r1,'Update 1',@t1),(@i,@a,@r2,'Update 2',@t2);",
            ("i", inc2), ("a", adminId), ("r1", Guid.NewGuid()), ("r2", Guid.NewGuid()), ("t1", now.AddMinutes(-8)), ("t2", now.AddMinutes(-7)));
        await ExecAsync(connStr,
            "INSERT INTO public.attachments(uploaded_by_account_id,entity_type,entity_id,file_name,storage_path,content_type,file_size_bytes,file_hash) VALUES (@a,'INCIDENT',@i,'inc1.jpg','w2b4b/inc1.jpg','image/jpeg',100,'w2b4b-inc1-hash'),(@a,'INCIDENT',@i,'inc2.jpg','w2b4b/inc2.jpg','image/jpeg',200,'w2b4b-inc2-hash');",
            ("a", drv1Acc), ("i", inc2));

        var counter = new QueryCounterInterceptor();
        await using var db = CreateDb(connStr, counter);
        var service = new IncidentService(db, clock, EmptyFileStore());

        // Admin sees all 6, deterministic tie order (inc2 before inc1 at tieTime), bounded queries.
        counter.Reset();
        var adminList = await service.ListAsync(adminId, default);
        Assert.Equal([inc4, inc2, inc1, inc5, inc3, inc6], adminList.Select(x => x.Id).ToArray());
        Assert.True(counter.Count <= 12, $"Expected Admin Incident ListAsync <= 12 queries, got {counter.Count}");
        foreach (var item in adminList)
        {
            var single = await service.GetAsync(adminId, item.Id, default);
            Assert.Equal(JsonSerializer.Serialize(single), JsonSerializer.Serialize(item));
        }

        // Staff A sees only tA incidents (inc2, inc1, inc3).
        var staffAList = await service.ListAsync(staffAId, default);
        Assert.Equal([inc2, inc1, inc3], staffAList.Select(x => x.Id).ToArray());

        // Driver 1 sees related or reported (inc2, inc1 — NOT inc3/inc4/inc5/inc6).
        var drv1List = await service.ListAsync(drv1Acc, default);
        Assert.Equal([inc2, inc1], drv1List.Select(x => x.Id).ToArray());

        // Driver 2 sees tB incidents (inc4, inc5, inc6).
        var drv2List = await service.ListAsync(drv2Acc, default);
        Assert.Equal([inc4, inc5, inc6], drv2List.Select(x => x.Id).ToArray());

        // Staff C sees empty set.
        Assert.Empty(await service.ListAsync(staffCId, default));
    }
}
