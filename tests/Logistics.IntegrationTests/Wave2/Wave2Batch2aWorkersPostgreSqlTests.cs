using System.Collections.Concurrent;
using System.Data.Common;
using Logistics.Api.Realtime;
using Logistics.Application.Realtime;
using Logistics.Contracts.Realtime;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Logistics.IntegrationTests.Wave2;

public sealed class Wave2Batch2aWorkersPostgreSqlTests
{
    private static readonly TimeSpan VnOffset = TimeSpan.FromHours(7);

    private sealed class MutableClock(DateTimeOffset current) : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = current.ToUniversalTime();
        public override DateTimeOffset GetUtcNow() => Current.ToUniversalTime();
    }

    private sealed class ScriptedPublisher(
        Func<long, DriverAssigned, CancellationToken, Task> onPublish) : IRealtimeEventPublisher
    {
        public Task PublishLocationAsync(DriverLocationUpdated update, CancellationToken token) => Task.CompletedTask;
        public Task PublishTripStatusAsync(TripStatusUpdated update, CancellationToken token) => Task.CompletedTask;
        public Task PublishDriverAssignedAsync(long accountId, DriverAssigned update, CancellationToken token) =>
            onPublish(accountId, update, token);
    }

    private sealed class FaultOnceUpdateInterceptor(string sqlContains) : DbCommandInterceptor
    {
        private int _triggered;

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains(sqlContains, StringComparison.OrdinalIgnoreCase)
                && Interlocked.Exchange(ref _triggered, 1) == 0)
            {
                throw new InvalidOperationException("Simulated DB acknowledgement failure");
            }

            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private static DateTimeOffset TrimToSeconds(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, utc.Second, TimeSpan.Zero);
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

    private static async Task<long> SeedActiveReadyRequestAsync(string connStr, long adminId, long customerId, DateTimeOffset now, string tag)
    {
        var reqId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.transport_requests(request_code,customer_id,request_type,source_type,status,total_weight_kg,total_volume_m3,created_by_account_id,approved_at,approved_by_account_id) VALUES (@rc,@c,'NORMAL','MANUAL','APPROVED',100,0,@a,@t,@a) RETURNING request_id;",
            ("rc", "REQ-" + tag), ("c", customerId), ("a", adminId), ("t", now));
        var pickup = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.request_stops(request_id,stop_type,sequence_number,handling_provider,contact_name,contact_phone,address,latitude,longitude,location_confirmed_at) VALUES (@r,'PICKUP',1,'CUSTOMER','Sender','0901900010','123 Pickup St, HCMC',10.77,106.69,@t) RETURNING request_stop_id;",
            ("r", reqId), ("t", now));
        var delivery = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.request_stops(request_id,stop_type,sequence_number,handling_provider,contact_name,contact_phone,address,latitude,longitude,location_confirmed_at) VALUES (@r,'DELIVERY',2,'CUSTOMER','Receiver','0901900011','456 Delivery St, HCMC',10.78,106.70,@t) RETURNING request_stop_id;",
            ("r", reqId), ("t", now));
        await ExecAsync(connStr,
            "INSERT INTO public.cargo_lots(request_id,pickup_stop_id,delivery_stop_id,cargo_code,cargo_name,quantity,unit,weight_kg,volume_m3) VALUES (@r,@p,@d,'LOT1','Goods',1,'BOX',10,NULL);",
            ("r", reqId), ("p", pickup), ("d", delivery));

        var prId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.pricing_rules(rule_code,price_per_kg,effective_from) VALUES (@p,2000,@t) RETURNING pricing_rule_id;",
            ("p", "PR-" + tag), ("t", now));
        var qId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.quotations(quotation_number,request_id,pricing_rule_id,version_number,subtotal_amount,total_amount,valid_until,status,created_by_account_id) VALUES (@q,@r,@pr,1,1000000,1000000,@v,'DRAFT',@a) RETURNING quotation_id;",
            ("q", "QT-" + tag), ("r", reqId), ("pr", prId), ("v", now.AddDays(7)), ("a", adminId));
        await ExecAsync(connStr,
            "INSERT INTO public.quotation_charge_items(quotation_id,charge_type,description,quantity,unit_price,amount,sequence_number) VALUES (@q,'ADJUSTMENT','W2 fixture',1,1000000,1000000,1);",
            ("q", qId));
        await ExecAsync(connStr, "UPDATE public.quotations SET status='ACCEPTED' WHERE quotation_id=@q;", ("q", qId));
        var cId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.contracts(contract_number,request_id,quotation_id,version_number,customer_snapshot,total_amount,deposit_percentage,deposit_amount,remaining_amount,status,created_by_account_id) VALUES (@cn,@r,@q,1,'{\"fixture\":true}'::jsonb,1000000,30,300000,700000,'DRAFT',@a) RETURNING contract_id;",
            ("cn", "CT-" + tag), ("r", reqId), ("q", qId), ("a", adminId));
        var due = TrimToSeconds(now.AddDays(2));
        var sentAt = due.AddHours(-48);
        await ExecAsync(connStr, "INSERT INTO public.current_contracts(request_id,contract_id) VALUES (@r,@c);", ("r", reqId), ("c", cId));
        var setId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.contract_document_sets(contract_id,purpose,created_at,created_by) VALUES (@c,'SIGNED_EVIDENCE',@t,@a) RETURNING id;",
            ("c", cId), ("t", sentAt), ("a", adminId));
        await ExecAsync(connStr,
            "INSERT INTO public.contract_document_files(set_id,contract_id,position,storage_key,original_name,content_type,byte_length,sha256,uploaded_at,uploaded_by) VALUES (@s,@c,1,@k,'ev.pdf','application/pdf',100,repeat('a',64),@t,@a);",
            ("s", setId), ("c", cId), ("k", "w2b2a/" + Guid.NewGuid().ToString("N")), ("t", sentAt), ("a", adminId));
        await ExecAsync(connStr, "UPDATE public.contract_document_sets SET frozen_at=@t,frozen_by=@a WHERE id=@s;", ("t", sentAt), ("a", adminId), ("s", setId));
        await ExecAsync(connStr, "UPDATE public.contracts SET status='PENDING_CONFIRMATION',accepted_at=@t WHERE contract_id=@c;", ("t", sentAt), ("c", cId));
        await ExecAsync(connStr,
            "INSERT INTO public.contract_signing_records(contract_id,evidence_set_id,recorded_by,recorded_at,completed_signing_at,pages_and_signatures_confirmed) VALUES (@c,@s,@a,@t,@t,true);",
            ("c", cId), ("s", setId), ("a", adminId), ("t", sentAt));
        await using (var conn = new NpgsqlConnection(connStr))
        {
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await using (var cmd1 = new NpgsqlCommand("UPDATE public.contracts SET status='ACTIVE',sent_at=@sent,deposit_due_at=@due WHERE contract_id=@c;", conn, tx))
            {
                cmd1.Parameters.AddWithValue("sent", sentAt);
                cmd1.Parameters.AddWithValue("due", due);
                cmd1.Parameters.AddWithValue("c", cId);
                await cmd1.ExecuteNonQueryAsync();
            }
            await using (var cmd2 = new NpgsqlCommand("INSERT INTO public.contract_email_jobs(contract_id,protected_payload,state,available_at,first_sent_at,created_at) VALUES (@c,'fixture','SENT',@sent,@sent,@sent);", conn, tx))
            {
                cmd2.Parameters.AddWithValue("c", cId);
                cmd2.Parameters.AddWithValue("sent", sentAt);
                await cmd2.ExecuteNonQueryAsync();
            }
            await tx.CommitAsync();
        }
        await ExecAsync(connStr,
            "INSERT INTO public.payment_transactions(contract_id,purpose,provider,merchant_reference,provider_reference,gateway_created_at,gateway_expires_at,gateway_ip,payment_url,status,expected_amount,paid_amount,amount_comparison_status,paid_at,created_at,updated_at) VALUES (@c,'DEPOSIT','VNPAY_SANDBOX',@mr,@pr,@gc,@ge,'127.0.0.1','https://example.invalid/pay','SUCCESS',300000,300000,'EXACT',@t,@t,@t);",
            ("c", cId), ("mr", "W2B2A" + tag), ("pr", "VNP" + tag), ("gc", now.AddMinutes(-5)), ("ge", now.AddMinutes(10)), ("t", now));
        await ExecAsync(connStr, "UPDATE public.transport_requests SET status='READY_FOR_DISPATCH' WHERE request_id=@r;", ("r", reqId));
        return reqId;
    }

    private sealed record AssignmentFixture(long AssignmentId, long DriverAccountId, long TripId, long DriverId);

    private static async Task<AssignmentFixture> SeedOutboxRowAsync(
        string connStr,
        long adminId,
        long customerId,
        long vtId,
        long schedId,
        DateTimeOffset now,
        string tag,
        bool isCurrent = true,
        DateTimeOffset? assignedAt = null)
    {
        var reqId = await SeedActiveReadyRequestAsync(connStr, adminId, customerId, now, tag);
        var drvAcc = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES (@u,repeat('x',60),'DRIVER','ACTIVE',false) RETURNING account_id;",
            ("u", "drv_" + tag));
        var drvSuffix = (Math.Abs(tag.GetHashCode()) % 900000 + 100000).ToString("D6");
        var drvId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.drivers(account_id,driver_code,full_name,phone,email,license_number,license_expires_at,vehicle_type_id,employment_status,hired_at) VALUES (@a,@c,@n,@p,@e,@l,DATE '2100-01-01',@v,'ACTIVE',DATE '2025-01-01') RETURNING driver_id;",
            ("a", drvAcc), ("c", "DRV" + drvSuffix), ("n", "Driver " + tag), ("p", "0902" + drvSuffix),
            ("e", "drv" + drvSuffix + "@example.invalid"), ("l", "012345" + drvSuffix), ("v", vtId));
        var monday = new DateOnly(2099, 2, 2);
        await ExecAsync(connStr,
            "INSERT INTO public.work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at) VALUES (@s,@d,'SHIFT','MORNING',@b,@e);",
            ("s", schedId), ("d", drvId),
            ("b", new DateTimeOffset(monday.ToDateTime(new TimeOnly(6, 0)), VnOffset).ToUniversalTime()),
            ("e", new DateTimeOffset(monday.ToDateTime(new TimeOnly(14, 0)), VnOffset).ToUniversalTime()));
        var start = new DateTimeOffset(monday.ToDateTime(new TimeOnly(7, 0)), VnOffset).ToUniversalTime();
        var end = start.AddHours(2);
        var tripId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.trips(trip_code,request_id,status,planned_start_at,planned_end_at,execution_start_at,execution_completion_at,occupied_until,planning_basis,planning_snapshot,planning_policy_version) VALUES (@tc,@r,'WAITING_ASSIGNMENT',@s,@e,@s,@e,@occ,'w2-basis','{\"PolicyVersion\":2,\"BufferSeconds\":1800}'::jsonb,2) RETURNING trip_id;",
            ("tc", "TRP-" + tag), ("r", reqId), ("s", start), ("e", end), ("occ", end.AddMinutes(30)));
        var assignId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.trip_assignments(trip_id,driver_id,assigned_at,is_current) VALUES (@tr,@d,@t,true) RETURNING trip_assignment_id;",
            ("tr", tripId), ("d", drvId), ("t", assignedAt ?? now));
        if (!isCurrent)
        {
            await ExecAsync(connStr,
                "UPDATE public.trip_assignments SET is_current=false, ended_at=@t, unassigned_at=@t, unassignment_reason='Fixture reassignment' WHERE trip_assignment_id=@id;",
                ("t", now.AddSeconds(1)), ("id", assignId));
        }
        await ExecAsync(connStr,
            "INSERT INTO public.direct_assignment_outbox(assignment_id,driver_account_id,next_attempt_at) VALUES (@id,@a,@next);",
            ("id", assignId), ("a", drvAcc), ("next", now));
        return new AssignmentFixture(assignId, drvAcc, tripId, drvId);
    }

    private static DirectAssignmentOutboxWorker CreateWorker(
        string connStr,
        IRealtimeEventPublisher publisher,
        TimeProvider clock,
        DbCommandInterceptor? interceptor = null)
    {
        var services = new ServiceCollection();
        services.AddDbContext<LogisticsDbContext>(o =>
        {
            o.UseNpgsql(connStr);
            if (interceptor is not null)
            {
                o.AddInterceptors(interceptor);
            }
        });
        services.AddSingleton(publisher);
        var provider = services.BuildServiceProvider();
        return new DirectAssignmentOutboxWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<DirectAssignmentOutboxWorker>.Instance,
            clock);
    }

    [Fact]
    public void ComputeBackoffDelay_CapsExponentBeforeShiftAndNeverOverflows()
    {
        Assert.Equal(TimeSpan.FromSeconds(1), DirectAssignmentOutboxWorker.ComputeBackoffDelay(0));
        Assert.Equal(TimeSpan.FromSeconds(2), DirectAssignmentOutboxWorker.ComputeBackoffDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(256), DirectAssignmentOutboxWorker.ComputeBackoffDelay(8));
        Assert.Equal(TimeSpan.FromSeconds(256), DirectAssignmentOutboxWorker.ComputeBackoffDelay(12));
        Assert.Equal(TimeSpan.FromSeconds(256), DirectAssignmentOutboxWorker.ComputeBackoffDelay(int.MaxValue));
        Assert.Equal(TimeSpan.FromSeconds(1), DirectAssignmentOutboxWorker.ComputeBackoffDelay(-5));
    }

    [DbUpFact]
    public async Task DirectAssignmentOutboxWorker_HandlesConcurrencyPoisonAckFailureCancelStaleAndRetention()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase();
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var connStr = owned.ConnectionString;
        var now = TrimToSeconds(DateTimeOffset.UtcNow);
        var clock = new MutableClock(now);

        var adminId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('b2aadm',repeat('x',60),'ADMIN','ACTIVE',false) RETURNING account_id;");
        var customerId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.customers(customer_code,customer_name,customer_type,phone,email,email_verified_at) VALUES ('CB2A','Khách B2a','INDIVIDUAL','0902000111','cb2a@example.invalid',@t) RETURNING customer_id;",
            ("t", now));
        var vtId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3,is_active) VALUES ('B2AVT','Xe B2a',1000,10,true) RETURNING vehicle_type_id;");
        var monday = new DateOnly(2099, 2, 2);
        var schedId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.work_schedules(schedule_code,period_start,period_end,status,published_at) VALUES ('WS-B2A',@w,@wend,'PUBLISHED',@t) RETURNING work_schedule_id;",
            ("w", monday), ("wend", monday.AddDays(6)), ("t", now));

        // 1. Poison row followed by healthy row -> poison is deferred and healthy publishes immediately without sleeping.
        var poison = await SeedOutboxRowAsync(connStr, adminId, customerId, vtId, schedId, now, "POIS1");
        var healthy = await SeedOutboxRowAsync(connStr, adminId, customerId, vtId, schedId, now, "HLTH1");
        var delivered = new ConcurrentQueue<long>();
        var worker = CreateWorker(connStr, new ScriptedPublisher((_, update, _) =>
        {
            if (update.AssignmentId == poison.AssignmentId)
            {
                throw new InvalidOperationException("Transient poison error");
            }
            delivered.Enqueue(update.AssignmentId);
            return Task.CompletedTask;
        }), clock);

        Assert.Equal(DirectAssignmentProcessResult.Deferred, await worker.ProcessOneAsync(default));
        Assert.Equal(1L, await ExecScalarLongAsync(connStr, "SELECT attempt_count FROM public.direct_assignment_outbox WHERE assignment_id=@id;", ("id", poison.AssignmentId)));
        Assert.Equal(DirectAssignmentProcessResult.Published, await worker.ProcessOneAsync(default));
        Assert.Equal([healthy.AssignmentId], delivered.ToArray());

        // 2. Concurrent SKIP LOCKED workers deliver 2 ready rows once each.
        await ExecAsync(connStr, "DELETE FROM public.direct_assignment_outbox;");
        var conc1 = await SeedOutboxRowAsync(connStr, adminId, customerId, vtId, schedId, now, "CONC1");
        var conc2 = await SeedOutboxRowAsync(connStr, adminId, customerId, vtId, schedId, now, "CONC2");
        var concurrentDelivered = new ConcurrentBag<long>();
        var barrier = new SemaphoreSlim(0, 2);
        var arrived = 0;
        var concWorker1 = CreateWorker(connStr, new ScriptedPublisher(async (_, u, _) =>
        {
            concurrentDelivered.Add(u.AssignmentId);
            if (Interlocked.Increment(ref arrived) == 2) barrier.Release(2);
            await barrier.WaitAsync(TimeSpan.FromSeconds(5));
        }), clock);
        var concWorker2 = CreateWorker(connStr, new ScriptedPublisher(async (_, u, _) =>
        {
            concurrentDelivered.Add(u.AssignmentId);
            if (Interlocked.Increment(ref arrived) == 2) barrier.Release(2);
            await barrier.WaitAsync(TimeSpan.FromSeconds(5));
        }), clock);
        var concResults = await Task.WhenAll(concWorker1.ProcessOneAsync(default), concWorker2.ProcessOneAsync(default));
        Assert.All(concResults, r => Assert.Equal(DirectAssignmentProcessResult.Published, r));
        Assert.Equal([conc1.AssignmentId, conc2.AssignmentId], concurrentDelivered.OrderBy(x => x).ToArray());

        // 3. Publish success followed by DB ack failure -> redelivered at-least-once with same AssignmentId.
        var ackRow = await SeedOutboxRowAsync(connStr, adminId, customerId, vtId, schedId, now, "ACKF1");
        var ackDeliveries = new ConcurrentQueue<long>();
        var ackWorker = CreateWorker(
            connStr,
            new ScriptedPublisher((_, u, _) => { ackDeliveries.Enqueue(u.AssignmentId); return Task.CompletedTask; }),
            clock,
            new FaultOnceUpdateInterceptor("SET published_at"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ackWorker.ProcessOneAsync(default));
        Assert.Equal(1L, await ExecScalarLongAsync(connStr, "SELECT count(*) FROM public.direct_assignment_outbox WHERE assignment_id=@id AND published_at IS NULL;", ("id", ackRow.AssignmentId)));
        Assert.Equal(DirectAssignmentProcessResult.Published, await ackWorker.ProcessOneAsync(default));
        Assert.Equal([ackRow.AssignmentId, ackRow.AssignmentId], ackDeliveries.ToArray());

        // 4. Cancellation during publish rolls back without incrementing attempt_count;
        // cancellation right after publish succeeds still commits published_at via independent finalization token.
        var cancelDuring = await SeedOutboxRowAsync(connStr, adminId, customerId, vtId, schedId, now, "CNCL1");
        using (var cts = new CancellationTokenSource())
        {
            var cancelWorker = CreateWorker(connStr, new ScriptedPublisher((_, _, ct) =>
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            }), clock);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelWorker.ProcessOneAsync(cts.Token));
        }
        Assert.Equal(0L, await ExecScalarLongAsync(connStr, "SELECT attempt_count FROM public.direct_assignment_outbox WHERE assignment_id=@id;", ("id", cancelDuring.AssignmentId)));
        Assert.Equal(1L, await ExecScalarLongAsync(connStr, "SELECT count(*) FROM public.direct_assignment_outbox WHERE assignment_id=@id AND published_at IS NULL;", ("id", cancelDuring.AssignmentId)));

        using (var cts = new CancellationTokenSource())
        {
            var postCancelWorker = CreateWorker(connStr, new ScriptedPublisher((_, _, _) =>
            {
                cts.Cancel();
                return Task.CompletedTask;
            }), clock);
            Assert.Equal(DirectAssignmentProcessResult.Published, await postCancelWorker.ProcessOneAsync(cts.Token));
        }
        Assert.Equal(0L, await ExecScalarLongAsync(connStr, "SELECT count(*) FROM public.direct_assignment_outbox WHERE assignment_id=@id AND published_at IS NULL;", ("id", cancelDuring.AssignmentId)));

        // 5. Stale assignment (is_current = false) marks published without invoking publisher.
        var stale = await SeedOutboxRowAsync(connStr, adminId, customerId, vtId, schedId, now, "STLE1", isCurrent: false);
        var staleCalls = 0;
        var staleWorker = CreateWorker(connStr, new ScriptedPublisher((_, _, _) =>
        {
            Interlocked.Increment(ref staleCalls);
            return Task.CompletedTask;
        }), clock);
        Assert.Equal(DirectAssignmentProcessResult.Published, await staleWorker.ProcessOneAsync(default));
        Assert.Equal(0, staleCalls);
        Assert.Equal(0L, await ExecScalarLongAsync(connStr, "SELECT count(*) FROM public.direct_assignment_outbox WHERE assignment_id=@id AND published_at IS NULL;", ("id", stale.AssignmentId)));

        // 6. Retention deletes only published rows older than cutoff; leaves unpublished & recent published rows intact.
        var unpublished = await SeedOutboxRowAsync(connStr, adminId, customerId, vtId, schedId, now, "RETN1");
        await using var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(connStr).Options);
        var removedRecent = await GpsRetentionWorker.CleanupDirectAssignmentOutboxAsync(db, now.AddHours(1), default, retentionHours: 24);
        Assert.Equal(0, removedRecent);
        var removedOld = await GpsRetentionWorker.CleanupDirectAssignmentOutboxAsync(db, now.AddHours(25), default, retentionHours: 24);
        Assert.True(removedOld >= 1);
        Assert.Equal(1L, await ExecScalarLongAsync(connStr, "SELECT count(*) FROM public.direct_assignment_outbox WHERE assignment_id=@id AND published_at IS NULL;", ("id", unpublished.AssignmentId)));
    }

    [DbUpFact]
    public async Task GpsRetentionWorker_CleansFinishedFailedAndCancelledTripsButPreservesPendingFailedHandover()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase();
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var connStr = owned.ConnectionString;
        var now = TrimToSeconds(DateTimeOffset.UtcNow);

        var adminId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('gpsadm',repeat('x',60),'ADMIN','ACTIVE',false) RETURNING account_id;");
        var customerId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.customers(customer_code,customer_name,customer_type,phone,email,email_verified_at) VALUES ('CGPS','Khách GPS','INDIVIDUAL','0902000222','cgps@example.invalid',@t) RETURNING customer_id;",
            ("t", now));
        var vtId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3,is_active) VALUES ('GPSVT','Xe GPS',1000,10,true) RETURNING vehicle_type_id;");
        var monday = new DateOnly(2099, 2, 2);
        var schedId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.work_schedules(schedule_code,period_start,period_end,status,published_at) VALUES ('WS-GPS',@w,@wend,'PUBLISHED',@t) RETURNING work_schedule_id;",
            ("w", monday), ("wend", monday.AddDays(6)), ("t", now));

        // Failed trip 1: done operations (no pending handover) -> GPS cleaned after cutoff.
        var fDone = await SeedOutboxRowAsync(connStr, adminId, customerId, vtId, schedId, now, "FDON1", assignedAt: now.AddMinutes(-30));
        var incDone = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.incidents(trip_id,reported_by_account_id,incident_type,severity,status,description,continuation_status,related_driver_id) VALUES (@tr,@a,'OTHER','HIGH','OPEN','Fail done','CANNOT_CONTINUE',@d) RETURNING incident_id;",
            ("tr", fDone.TripId), ("a", adminId), ("d", fDone.DriverId));
        var startedAt = now.AddMinutes(-20);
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
                c.Parameters.AddWithValue("d", fDone.DriverId);
                c.Parameters.AddWithValue("s", startedAt);
                c.Parameters.AddWithValue("tr", fDone.TripId);
                c.Parameters.AddWithValue("aid", fDone.AssignmentId);
                c.Parameters.AddWithValue("g", now.AddMinutes(-10));
                await c.ExecuteNonQueryAsync();
            }
            await using (var fail = new NpgsqlCommand("""
                UPDATE public.trips SET status='FAILED', failed_at=@f, failed_by_account_id=@a, failure_incident_id=@i WHERE trip_id=@tr;
                UPDATE public.trip_assignments SET is_current=false, ended_at=@f WHERE trip_assignment_id=@aid;
                """, conn, tx))
            {
                fail.Parameters.AddWithValue("f", now.AddMinutes(-5));
                fail.Parameters.AddWithValue("aid", fDone.AssignmentId);
                fail.Parameters.AddWithValue("a", adminId);
                fail.Parameters.AddWithValue("i", incDone);
                fail.Parameters.AddWithValue("tr", fDone.TripId);
                await fail.ExecuteNonQueryAsync();
            }
            await tx.CommitAsync();
        }
        // Mark failed operations done via failed_trip_depot_arrivals (empty cargo / no handover).
        await ExecAsync(connStr,
            "INSERT INTO public.failed_trip_depot_arrivals(trip_id,driver_id,confirmed_at,latitude,longitude,address,location_source) VALUES (@tr,@d,@t,10.85,106.75,'502 Tô Ngọc Vân, HCMC','wave2-fixture');",
            ("tr", fDone.TripId), ("d", fDone.DriverId), ("t", now.AddMinutes(-1)));

        // Failed trip 2: pending handover -> GPS MUST be preserved even past cutoff!
        var fPending = await SeedOutboxRowAsync(connStr, adminId, customerId, vtId, schedId, now, "FPEN1", assignedAt: now.AddMinutes(-30));
        var incPending = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.incidents(trip_id,reported_by_account_id,incident_type,severity,status,description,continuation_status,related_driver_id) VALUES (@tr,@a,'OTHER','HIGH','OPEN','Fail pending','CANNOT_CONTINUE',@d) RETURNING incident_id;",
            ("tr", fPending.TripId), ("a", adminId), ("d", fPending.DriverId));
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
                c.Parameters.AddWithValue("d", fPending.DriverId);
                c.Parameters.AddWithValue("s", startedAt);
                c.Parameters.AddWithValue("tr", fPending.TripId);
                c.Parameters.AddWithValue("aid", fPending.AssignmentId);
                c.Parameters.AddWithValue("g", now.AddMinutes(-10));
                await c.ExecuteNonQueryAsync();
            }
            await using (var pickupCargo = new NpgsqlCommand("""
                WITH ps AS (
                    INSERT INTO public.trip_stops(trip_id, request_stop_id, planned_sequence, stop_type, address, latitude, longitude, status, arrived_at, service_started_at)
                    SELECT @tr, rs.request_stop_id, 1, 'PICKUP', rs.address, rs.latitude, rs.longitude, 'IN_SERVICE', @s, @s
                    FROM public.trips t
                    JOIN public.request_stops rs ON rs.request_id = t.request_id AND rs.stop_type = 'PICKUP'
                    WHERE t.trip_id = @tr
                    RETURNING trip_stop_id
                )
                INSERT INTO public.stop_cargo_results(trip_stop_id, cargo_lot_id, expected_quantity, actual_quantity, expected_weight_kg, actual_weight_kg, result_status)
                SELECT ps.trip_stop_id, cl.cargo_lot_id, cl.quantity, 1, cl.weight_kg, 10, 'FULL'
                FROM ps
                JOIN public.trips t ON t.trip_id = @tr
                JOIN public.cargo_lots cl ON cl.request_id = t.request_id;
                INSERT INTO public.attachments(uploaded_by_account_id, entity_type, entity_id, file_name, storage_path, content_type, file_size_bytes, file_hash)
                SELECT @da, 'TRIP_STOP', ts.trip_stop_id, 'pickup.jpg', 'w2/fpend-pickup.jpg', 'image/jpeg', 123, 'w2-fpend-pickup-hash'
                FROM public.trip_stops ts
                WHERE ts.trip_id = @tr AND ts.stop_type = 'PICKUP';
                UPDATE public.trip_stops SET status = 'COMPLETED', completed_at = @s WHERE trip_id = @tr AND stop_type = 'PICKUP';
                """, conn, tx))
            {
                pickupCargo.Parameters.AddWithValue("tr", fPending.TripId);
                pickupCargo.Parameters.AddWithValue("s", startedAt);
                pickupCargo.Parameters.AddWithValue("da", fPending.DriverAccountId);
                await pickupCargo.ExecuteNonQueryAsync();
            }
            await using (var fail = new NpgsqlCommand("""
                UPDATE public.trips SET status='FAILED', failed_at=@f, failed_by_account_id=@a, failure_incident_id=@i WHERE trip_id=@tr;
                UPDATE public.trip_assignments SET is_current=false, ended_at=@f WHERE trip_assignment_id=@aid;
                INSERT INTO public.return_handovers(trip_id,driver_id,status) VALUES (@tr,@d,'PENDING');
                """, conn, tx))
            {
                fail.Parameters.AddWithValue("f", now.AddMinutes(-5));
                fail.Parameters.AddWithValue("aid", fPending.AssignmentId);
                fail.Parameters.AddWithValue("a", adminId);
                fail.Parameters.AddWithValue("i", incPending);
                fail.Parameters.AddWithValue("tr", fPending.TripId);
                fail.Parameters.AddWithValue("d", fPending.DriverId);
                await fail.ExecuteNonQueryAsync();
            }
            await tx.CommitAsync();
        }

        // Cancelled trip with residual GPS row (anomalous historical sample): cleaned after updated_at cutoff.
        var regCustomerId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.customers(customer_code,customer_name,customer_type,phone,email,email_verified_at,is_regular) VALUES ('CREG','Khách Reg','INDIVIDUAL','0902000333','creg@example.invalid',@t,true) RETURNING customer_id;",
            ("t", now));
        var faId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.customer_framework_agreements(agreement_number,customer_id,status,effective_from,effective_to,activated_at,activated_by_account_id,created_by_account_id) VALUES ('FA-CNCLG1',@c,'ACTIVE',@f,@to,@t,@a,@a) RETURNING agreement_id;",
            ("c", regCustomerId), ("f", now.AddDays(-1)), ("to", now.AddDays(30)), ("t", now), ("a", adminId));
        var cancelReq = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.transport_requests(request_code,customer_id,request_type,source_type,status,total_weight_kg,total_volume_m3,created_by_account_id,framework_agreement_id) VALUES ('REQ-CNCLG1',@c,'NORMAL','MANUAL','DRAFT',100,0,@a,@fa) RETURNING request_id;",
            ("c", regCustomerId), ("a", adminId), ("fa", faId));
        var cancelPickup = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.request_stops(request_id,stop_type,sequence_number,handling_provider,contact_name,contact_phone,address,latitude,longitude,location_confirmed_at) VALUES (@r,'PICKUP',1,'CUSTOMER','Sender','0901900010','123 Pickup St, HCMC',10.77,106.69,@t) RETURNING request_stop_id;",
            ("r", cancelReq), ("t", now));
        var cancelDelivery = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.request_stops(request_id,stop_type,sequence_number,handling_provider,contact_name,contact_phone,address,latitude,longitude,location_confirmed_at) VALUES (@r,'DELIVERY',2,'CUSTOMER','Receiver','0901900011','456 Delivery St, HCMC',10.78,106.70,@t) RETURNING request_stop_id;",
            ("r", cancelReq), ("t", now));
        await ExecAsync(connStr,
            "INSERT INTO public.cargo_lots(request_id,pickup_stop_id,delivery_stop_id,cargo_code,cargo_name,quantity,unit,weight_kg,volume_m3) VALUES (@r,@p,@d,'LOT1','Goods',1,'BOX',10,NULL);",
            ("r", cancelReq), ("p", cancelPickup), ("d", cancelDelivery));
        await ExecAsync(connStr, "UPDATE public.transport_requests SET status='PENDING_REVIEW' WHERE request_id=@r;", ("r", cancelReq));
        await ExecAsync(connStr,
            "UPDATE public.transport_requests SET status='READY_FOR_DISPATCH', approved_at=@t, approved_by_account_id=@a, agreed_total_amount=1000000, pricing_vehicle_type_id=@vt, framework_price_basis='{\"fixture\":true}'::jsonb, framework_priced_at=@t WHERE request_id=@r;",
            ("r", cancelReq), ("t", now), ("a", adminId), ("vt", vtId));
        var cancelTrip = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.trips(trip_code,request_id,status,planned_start_at,planned_end_at,execution_start_at,execution_completion_at,occupied_until,planning_basis,planning_snapshot,planning_policy_version) VALUES ('TRP-CNCLG1',@r,'WAITING_ASSIGNMENT',@s,@e,@s,@e,@occ,'w2-basis','{\"PolicyVersion\":2,\"BufferSeconds\":1800}'::jsonb,2) RETURNING trip_id;",
            ("r", cancelReq),
            ("s", new DateTimeOffset(monday.ToDateTime(new TimeOnly(7, 0)), VnOffset).ToUniversalTime()),
            ("e", new DateTimeOffset(monday.ToDateTime(new TimeOnly(9, 0)), VnOffset).ToUniversalTime()),
            ("occ", new DateTimeOffset(monday.ToDateTime(new TimeOnly(9, 30)), VnOffset).ToUniversalTime()));
        await ExecAsync(connStr,
            "UPDATE public.customer_framework_agreements SET status='SUSPENDED', status_reason='Suspended for fixture' WHERE agreement_id=@fa;",
            ("fa", faId));
        await using (var conn = new NpgsqlConnection(connStr))
        {
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await using (var upd = new NpgsqlCommand("""
                UPDATE public.trips SET status='CANCELLED' WHERE trip_id=@tr;
                UPDATE public.transport_requests SET status='CANCELLED', cancelled_at=@t, cancellation_reason='Wave2 retention fixture' WHERE request_id=@r;
                ALTER TABLE public.gps_locations DISABLE TRIGGER USER;
                INSERT INTO public.gps_locations(trip_id,driver_id,latitude,longitude,source,recorded_at,received_at) VALUES (@tr,@d,10.77,106.69,'REAL',@g,@g);
                ALTER TABLE public.gps_locations ENABLE TRIGGER USER;
                """, conn, tx))
            {
                upd.Parameters.AddWithValue("t", now);
                upd.Parameters.AddWithValue("g", now.AddMinutes(-10));
                upd.Parameters.AddWithValue("r", cancelReq);
                upd.Parameters.AddWithValue("tr", cancelTrip);
                upd.Parameters.AddWithValue("d", fDone.DriverId);
                await upd.ExecuteNonQueryAsync();
            }
            await tx.CommitAsync();
        }

        // Verify log39_failed_operations_done + cancelled trip updated_at cutoff semantics.
        await using var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(connStr).Options);
        Assert.Equal((0, 0), await GpsRetentionWorker.CleanupAsync(db, now.AddHours(2), default, retentionHours: 24));
        var cleanup = await GpsRetentionWorker.CleanupAsync(db, now.AddHours(25), default, retentionHours: 24);
        Assert.Equal(2, cleanup.Gps);
        Assert.Equal(0L, await ExecScalarLongAsync(connStr, "SELECT count(*) FROM public.gps_locations WHERE trip_id=@tr;", ("tr", fDone.TripId)));
        Assert.Equal(0L, await ExecScalarLongAsync(connStr, "SELECT count(*) FROM public.gps_locations WHERE trip_id=@tr;", ("tr", cancelTrip)));
        Assert.Equal(1L, await ExecScalarLongAsync(connStr, "SELECT count(*) FROM public.gps_locations WHERE trip_id=@tr;", ("tr", fPending.TripId)));
    }
}
