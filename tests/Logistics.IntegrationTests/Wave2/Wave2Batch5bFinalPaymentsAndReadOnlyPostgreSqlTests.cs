using System.Data.Common;
using System.Text.Json;
using Logistics.Api.Controllers;
using Logistics.Application.Realtime;
using Logistics.Application.TransportRequests;
using Logistics.Application.Trips;
using Logistics.Contracts.Notifications;
using Logistics.Contracts.TransportRequests;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Dashboard;
using Logistics.Infrastructure.Notifications;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Realtime;
using Logistics.IntegrationTests.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Logistics.IntegrationTests.Wave2;

public sealed class Wave2Batch5bFinalPaymentsAndReadOnlyPostgreSqlTests
{
    private sealed class MutableClock(DateTimeOffset current) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => current.ToUniversalTime();
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class ReadOnlyCommandRecorder : DbCommandInterceptor
    {
        private int _readOnlyCount;
        public int ReadOnlyCount => Volatile.Read(ref _readOnlyCount);
        public void Reset() => Interlocked.Exchange(ref _readOnlyCount, 0);

        private void Check(DbCommand command)
        {
            if (command.CommandText.Contains("SET TRANSACTION READ ONLY", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref _readOnlyCount);
            }
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result)
        {
            Check(command);
            return base.NonQueryExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Check(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class FulfillmentSpy(
        LogisticsDbContext db,
        IReadOnlyDictionary<long, RequestFulfillment> responses) : IRequestFulfillmentService
    {
        public List<long[]> Batches { get; } = [];
        public List<(bool HasTx, string ReadOnlySetting)> TxObservations { get; } = [];

        public void Reset()
        {
            Batches.Clear();
            TxObservations.Clear();
        }

        public async Task<IReadOnlyDictionary<long, RequestFulfillment>> ReadManyAsync(
            IReadOnlyCollection<long> requestIds,
            CancellationToken ct = default)
        {
            var ids = requestIds.ToArray();
            Batches.Add(ids);
            var hasTx = db.Database.CurrentTransaction is not null;
            var setting = await db.Database
                .SqlQuery<string>($"SELECT current_setting('transaction_read_only') AS \"Value\"")
                .SingleAsync(ct);
            TxObservations.Add((hasTx, setting));
            return ids.ToDictionary(id => id, id => responses[id]);
        }

        public Task<RequestFulfillment> ReadAsync(long requestId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<RequestFulfillment> ReadForUpdateAsync(long requestId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<RequestFulfillment> CloseAfterPaymentAsync(long requestId, long rootRowVersion, string basis, long actor, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<RequestFulfillment> CloseAfterVerifiedGatewayPaymentAsync(long requestId, long rootRowVersion, string basis, long paymentId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<RequestFulfillment> ReconcileAsync(long requestId, ReconcileRequestFulfillment input, long actor, CancellationToken ct = default) =>
            throw new NotSupportedException();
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

    private static async Task<long> ExecSeedScalarLongAsync(string connStr, string sql, params (string Name, object Value)[] args)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        // Isolated disposable test database only: bypass workflow transition triggers while seeding snapshots.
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
        // Isolated disposable test database only: bypass workflow transition triggers while seeding snapshots.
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

    private static RequestFulfillment MakeStandardFulfillment(long reqId, long contractId, string rootStatus) => new()
    {
        RequestId = reqId,
        RootRequestId = reqId,
        RootStatus = rootStatus,
        RootExpectedStatus = rootStatus,
        RootStarted = true,
        RootObligationsComplete = true,
        RootTripsCompleted = true,
        CurrentContractId = contractId,
        CurrentContractActive = true
    };

    private static RequestFulfillment MakeFrameworkFulfillment(long reqId, long agreementId, decimal agreedAmount) => new()
    {
        RequestId = reqId,
        RootRequestId = reqId,
        RootStatus = "COMPLETED",
        RootExpectedStatus = "COMPLETED",
        RootStarted = true,
        RootObligationsComplete = true,
        RootTripsCompleted = true,
        FrameworkAgreementId = agreementId,
        FrameworkSettlementReady = true,
        AgreedTotalAmount = agreedAmount
    };

    [DbUpFact]
    public async Task FinalPaymentsController_List_PreFiltersStateBeforeFulfillmentReadMany_AndRunsInReadOnlySnapshot()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase("test_dbup_");
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var connStr = owned.ConnectionString;
        var now = DateTimeOffset.Parse("2026-12-20T09:00:00+07:00").ToUniversalTime();

        var adminId = await ExecSeedScalarLongAsync(
            connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('adm_b5b1',repeat('x',60),'ADMIN','ACTIVE',false) RETURNING account_id;");
        var vtId = await ExecSeedScalarLongAsync(
            connStr,
            "INSERT INTO public.vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3,is_active) VALUES ('VT_B5B','Xe 1.5t',1500,8,true) RETURNING vehicle_type_id;");
        var stdCusId = await ExecSeedScalarLongAsync(
            connStr,
            "INSERT INTO public.customers(customer_code,customer_name,customer_type,phone,email,email_verified_at,is_regular,is_active) VALUES ('CUS_B5B_S','Khach Le B5B','INDIVIDUAL','0906000001','s-b5b@example.invalid',@t,false,true) RETURNING customer_id;",
            ("t", now));
        var regCusId = await ExecSeedScalarLongAsync(
            connStr,
            "INSERT INTO public.customers(customer_code,customer_name,customer_type,phone,email,email_verified_at,is_regular,is_active) VALUES ('CUS_B5B_R','Khach Quen B5B','INDIVIDUAL','0906000002','r-b5b@example.invalid',@t,true,true) RETURNING customer_id;",
            ("t", now));
        var faId = await ExecSeedScalarLongAsync(
            connStr,
            """
            INSERT INTO public.customer_framework_agreements(
                agreement_number,customer_id,status,effective_from,effective_to,
                activated_at,activated_by_account_id,created_by_account_id)
            VALUES ('FA_B5B',@c,'ACTIVE',@ef,@et,@ef,@a,@a)
            RETURNING agreement_id;
            """,
            ("c", regCusId), ("ef", now.AddDays(-30)), ("et", now.AddDays(300)), ("a", adminId));

        // Req 1: Standard CLOSED + paid
        var req1 = await ExecSeedScalarLongAsync(
            connStr,
            """
            INSERT INTO public.transport_requests(request_code,customer_id,request_type,source_type,status,created_by_account_id,approved_at,approved_by_account_id)
            VALUES ('REQ-B5B-1',@c,'NORMAL','MANUAL','CLOSED',@a,@t,@a)
            RETURNING request_id;
            """,
            ("c", stdCusId), ("a", adminId), ("t", now));
        var q1 = await ExecSeedScalarLongAsync(
            connStr,
            "INSERT INTO public.quotations(quotation_number,request_id,version_number,subtotal_amount,total_amount,valid_until,status,created_by_account_id,created_at) VALUES ('QT-B5B-1',@r,1,1000000,1000000,@v,'ACCEPTED',@a,@t) RETURNING quotation_id;",
            ("r", req1), ("v", now.AddDays(7)), ("a", adminId), ("t", now));
        var c1 = await ExecSeedScalarLongAsync(
            connStr,
            """
            INSERT INTO public.contracts(contract_number,request_id,quotation_id,version_number,customer_snapshot,total_amount,deposit_percentage,deposit_amount,remaining_amount,status,accepted_at,created_by_account_id)
            VALUES ('CT-B5B-1',@r,@q,1,'{}'::jsonb,1000000,30,300000,700000,'ACTIVE',@t,@a)
            RETURNING contract_id;
            """,
            ("r", req1), ("q", q1), ("t", now), ("a", adminId));
        await ExecSeedAsync(
            connStr,
            """
            INSERT INTO public.payment_transactions(contract_id,purpose,provider,status,amount_comparison_status,expected_amount,paid_amount,provider_reference,paid_at,created_at,updated_at)
            VALUES (@c,'FINAL_PAYMENT','VNPAY_SANDBOX','SUCCESS','EXACT',700000,700000,'VNP-B5B-1',@t,@t,@t);
            """,
            ("c", c1), ("t", now));

        // Req 2: Standard COMPLETED + pending
        var req2 = await ExecSeedScalarLongAsync(
            connStr,
            """
            INSERT INTO public.transport_requests(request_code,customer_id,request_type,source_type,status,created_by_account_id,approved_at,approved_by_account_id)
            VALUES ('REQ-B5B-2',@c,'NORMAL','MANUAL','COMPLETED',@a,@t,@a)
            RETURNING request_id;
            """,
            ("c", stdCusId), ("a", adminId), ("t", now));
        var q2 = await ExecSeedScalarLongAsync(
            connStr,
            "INSERT INTO public.quotations(quotation_number,request_id,version_number,subtotal_amount,total_amount,valid_until,status,created_by_account_id,created_at) VALUES ('QT-B5B-2',@r,1,1200000,1200000,@v,'ACCEPTED',@a,@t) RETURNING quotation_id;",
            ("r", req2), ("v", now.AddDays(7)), ("a", adminId), ("t", now));
        var c2 = await ExecSeedScalarLongAsync(
            connStr,
            """
            INSERT INTO public.contracts(contract_number,request_id,quotation_id,version_number,customer_snapshot,total_amount,deposit_percentage,deposit_amount,remaining_amount,status,accepted_at,created_by_account_id)
            VALUES ('CT-B5B-2',@r,@q,1,'{}'::jsonb,1200000,30,360000,840000,'ACTIVE',@t,@a)
            RETURNING contract_id;
            """,
            ("r", req2), ("q", q2), ("t", now), ("a", adminId));
        await ExecSeedAsync(
            connStr,
            """
            INSERT INTO public.payment_transactions(contract_id,purpose,provider,merchant_reference,gateway_created_at,gateway_expires_at,gateway_ip,payment_url,status,expected_amount,created_at,updated_at)
            VALUES (@c,'FINAL_PAYMENT','VNPAY_SANDBOX','MR-B5B-2',@t,@ge,'127.0.0.1','https://example.invalid/pay','PENDING',840000,@t,@t);
            """,
            ("c", c2), ("t", now), ("ge", now.AddMinutes(30)));

        // Req 3: Regular framework COMPLETED + waiting (no final payment)
        var req3 = await ExecSeedScalarLongAsync(
            connStr,
            """
            INSERT INTO public.transport_requests(
                request_code,customer_id,request_type,source_type,status,
                framework_agreement_id,agreed_total_amount,pricing_vehicle_type_id,framework_price_basis,framework_priced_at,
                created_by_account_id,approved_at,approved_by_account_id)
            VALUES ('REQ-B5B-3',@c,'NORMAL','MANUAL','COMPLETED',@fa,950000,@vt,'{"fixture":true}'::jsonb,@t,@a,@t,@a)
            RETURNING request_id;
            """,
            ("c", regCusId), ("fa", faId), ("vt", vtId), ("t", now), ("a", adminId));

        await using var db = CreateDb(connStr);
        var spy = new FulfillmentSpy(db, new Dictionary<long, RequestFulfillment>
        {
            [req1] = MakeStandardFulfillment(req1, c1, "CLOSED"),
            [req2] = MakeStandardFulfillment(req2, c2, "COMPLETED"),
            [req3] = MakeFrameworkFulfillment(req3, faId, 950000m)
        });
        var controller = new FinalPaymentsController(db, spy, null!);

        async Task<JsonElement[]> InvokeListAsync(string? filterState)
        {
            spy.Reset();
            var action = await controller.List(null, filterState, default);
            var ok = Assert.IsType<OkObjectResult>(action);
            Assert.NotEmpty(spy.TxObservations);
            Assert.All(spy.TxObservations, obs =>
            {
                Assert.True(obs.HasTx);
                Assert.Equal("on", obs.ReadOnlySetting);
            });
            var json = JsonSerializer.Serialize(ok.Value);
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToArray();
        }

        // waiting: spy ONLY receives req3.
        var waiting = await InvokeListAsync("waiting");
        Assert.Equal([req3], spy.Batches.SelectMany(b => b).ToArray());
        Assert.Single(waiting);
        Assert.Equal(req3, waiting[0].GetProperty("RequestId").GetInt64());
        Assert.Equal("waiting", waiting[0].GetProperty("State").GetString());
        Assert.True(waiting[0].GetProperty("IsFramework").GetBoolean());

        // pending: spy ONLY receives req2.
        var pending = await InvokeListAsync("pending");
        Assert.Equal([req2], spy.Batches.SelectMany(b => b).ToArray());
        Assert.Single(pending);
        Assert.Equal(req2, pending[0].GetProperty("RequestId").GetInt64());
        Assert.Equal("pending", pending[0].GetProperty("State").GetString());
        Assert.False(pending[0].GetProperty("IsFramework").GetBoolean());

        // paid: spy ONLY receives req1.
        var paid = await InvokeListAsync("paid");
        Assert.Equal([req1], spy.Batches.SelectMany(b => b).ToArray());
        Assert.Single(paid);
        Assert.Equal(req1, paid[0].GetProperty("RequestId").GetInt64());
        Assert.Equal("paid", paid[0].GetProperty("State").GetString());
        Assert.False(paid[0].GetProperty("IsFramework").GetBoolean());

        // all: returns [req3, req2, req1] in RequestId DESC order.
        var all = await InvokeListAsync(null);
        Assert.Equal([req3, req2, req1], all.Select(x => x.GetProperty("RequestId").GetInt64()).ToArray());
    }

    [DbUpFact]
    public async Task ScopedReadOnlyTransactions_EnforceReadOnlyOnOwnedReads_AndPreserveWritableMutationsAndCallerTx()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase("test_dbup_");
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var connStr = owned.ConnectionString;
        var now = DateTimeOffset.Parse("2026-12-20T12:00:00Z");
        var clock = new MutableClock(now);

        var adminId = await ExecSeedScalarLongAsync(
            connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('adm_b5b2',repeat('x',60),'ADMIN','ACTIVE',false) RETURNING account_id;");
        var n1 = await ExecSeedScalarLongAsync(
            connStr,
            """
            INSERT INTO public.notifications(account_id,notification_type,title,message,is_read,created_at,updated_at)
            VALUES (@a,'SYSTEM','Title 1','Message 1',false,@t,@t)
            RETURNING notification_id;
            """,
            ("a", adminId), ("t", now.AddMinutes(-5)));
        await ExecSeedAsync(
            connStr,
            """
            INSERT INTO public.notifications(account_id,notification_type,title,message,is_read,created_at,updated_at)
            VALUES (@a,'SYSTEM','Title 2','Message 2',false,@t,@t);
            """,
            ("a", adminId), ("t", now.AddMinutes(-2)));

        var recorder = new ReadOnlyCommandRecorder();
        await using var db = CreateDb(connStr, recorder);

        // 1. CurrentContractReader.ReadAsync
        recorder.Reset();
        await new CurrentContractReader(db).ReadAsync(1, default);
        Assert.Equal(1, recorder.ReadOnlyCount);

        // 2. DashboardReadService.ReadAsync
        recorder.Reset();
        await new DashboardReadService(db, clock).ReadAsync(7, default);
        Assert.Equal(1, recorder.ReadOnlyCount);

        // 3. NotificationInboxService.ReadInboxAsync
        var inbox = new NotificationInboxService(db, clock);
        recorder.Reset();
        var inboxRes = await inbox.ReadInboxAsync(adminId, new NotificationInboxQuery(), default);
        Assert.Equal(2, inboxRes.UnreadCount);
        Assert.Equal(1, recorder.ReadOnlyCount);

        // 4. NotificationReadService.ReadAsync
        recorder.Reset();
        await new NotificationReadService(db, clock, new OperationalAlertReader(db)).ReadAsync(new NotificationFeedQuery(), default);
        Assert.Equal(1, recorder.ReadOnlyCount);

        // 5. SimulationMonitoringService.SnapshotAsync
        var sim = new SimulationMonitoringService(
            db,
            new StaticOptionsMonitor<GpsSimulationOptions>(new GpsSimulationOptions { Enabled = true }),
            null!,
            clock);
        recorder.Reset();
        await sim.SnapshotAsync(adminId, default);
        Assert.Equal(1, recorder.ReadOnlyCount);

        // 6. Mutation txs on NotificationInboxService must NOT emit SET TRANSACTION READ ONLY.
        recorder.Reset();
        var markOne = await inbox.MarkReadAsync(adminId, n1, default);
        Assert.True(markOne.IsRead);
        Assert.Equal(1, markOne.UnreadCount);
        var markAll = await inbox.MarkAllReadAsync(adminId, default);
        Assert.Equal(1, markAll.MarkedCount);
        Assert.Equal(0, markAll.UnreadCount);
        Assert.Equal(0, recorder.ReadOnlyCount);

        // 7. Caller-owned writable tx stays writable when CurrentContractReader.ReadAsync runs inside it.
        recorder.Reset();
        await using (var callerTx = await db.Database.BeginTransactionAsync())
        {
            await new CurrentContractReader(db).ReadAsync(1, default);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO public.audit_logs(actor_account_id,actor_type,action,entity_type,description,created_at) VALUES ({adminId},'ADMIN','WAVE2_B5B_WRITABLE_CHECK','SYSTEM','Caller tx stayed writable',{now})");
            await callerTx.CommitAsync();
        }

        Assert.Equal(0, recorder.ReadOnlyCount);
        var auditCount = await ExecSeedScalarLongAsync(
            connStr,
            "SELECT count(*) FROM public.audit_logs WHERE action='WAVE2_B5B_WRITABLE_CHECK';");
        Assert.Equal(1, auditCount);
    }
}
