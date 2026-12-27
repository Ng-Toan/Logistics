using System.Data.Common;
using System.Text;
using System.Text.Json;
using Logistics.Api.Quotations;
using Logistics.Application.Abstractions.Email;
using Logistics.Application.Contracts;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Drivers;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Quotations;
using Logistics.IntegrationTests.Persistence;
using Logistics.IntegrationTests.Quotations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Logistics.IntegrationTests.Wave2;

public sealed class Wave2Batch2bWorkersPostgreSqlTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private sealed class MutableClock(DateTimeOffset current) : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = current.ToUniversalTime();
        public override DateTimeOffset GetUtcNow() => Current.ToUniversalTime();
    }

    private sealed class CancelOnSendEmailSender(CancellationTokenSource cts) : IEmailSender
    {
        public int Calls { get; private set; }

        public Task SendAsync(string email, string subject, string html, CancellationToken ct = default)
        {
            Calls++;
            cts.Cancel();
            return Task.CompletedTask;
        }
    }

    private sealed class TestContractProtector : IContractEmailProtector
    {
        public string Protect(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
        public string Unprotect(string value) => Encoding.UTF8.GetString(Convert.FromBase64String(value));
    }

    private sealed class FakeDepositGateway : IContractDepositGateway
    {
        public Task<Logistics.Application.Contracts.ContractDepositLink> GetOrCreateAsync(long contractId, CancellationToken ct) =>
            Task.FromResult(new Logistics.Application.Contracts.ContractDepositLink(contractId, $"https://payment.example.invalid/deposit?token=contract-{contractId}"));

        public Task<ContractDepositState> ReadAsync(long contractId, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class RecordingContractTransport : IContractEmailTransport
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public Task<ContractTransportResult> SendAsync(ContractEmailPayload payload, string paymentLink, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new ContractTransportResult("SENT", null));
        }
    }

    private sealed class RefreshTokenUpdateCounter : DbCommandInterceptor
    {
        private int _updateCount;
        public int UpdateCount => Volatile.Read(ref _updateCount);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("refresh_tokens", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref _updateCount);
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

    private static async Task<string?> ExecScalarStringAsync(string connStr, string sql, params (string Name, object Value)[] args)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        var result = await cmd.ExecuteScalarAsync();
        return result is DBNull or null ? null : Convert.ToString(result);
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

    private static async Task<long> SeedPendingContractEmailJobAsync(
        string connStr,
        long adminId,
        long customerId,
        string recipientEmail,
        DateTimeOffset now,
        IContractEmailProtector protector,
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
            "INSERT INTO public.cargo_lots(request_id,pickup_stop_id,delivery_stop_id,cargo_code,cargo_name,quantity,unit,weight_kg,volume_m3) VALUES (@r,@p,@d,'LOT1','Goods',1,'BOX',10,NULL);",
            ("r", reqId), ("p", pickup), ("d", delivery));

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
            "INSERT INTO public.quotation_charge_items(quotation_id,charge_type,description,quantity,unit_price,amount,sequence_number) VALUES (@q,'ADJUSTMENT','W2B2B fixture',1,1000000,1000000,1);",
            ("q", qId));
        await ExecAsync(connStr, "UPDATE public.quotations SET status='ACCEPTED' WHERE quotation_id=@q;", ("q", qId));

        var contractNumber = "CT-" + tag;
        var contractId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.contracts(contract_number,request_id,quotation_id,version_number,customer_snapshot,total_amount,deposit_percentage,deposit_amount,remaining_amount,status,created_by_account_id) VALUES (@cn,@r,@q,1,'{\"fixture\":true}'::jsonb,1000000,30,300000,700000,'DRAFT',@a) RETURNING contract_id;",
            ("cn", contractNumber), ("r", reqId), ("q", qId), ("a", adminId));
        await ExecAsync(connStr, "INSERT INTO public.current_contracts(request_id,contract_id) VALUES (@r,@c);", ("r", reqId), ("c", contractId));

        var signedAt = TrimToSeconds(now);
        var setId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.contract_document_sets(contract_id,purpose,created_at,created_by) VALUES (@c,'SIGNED_EVIDENCE',@t,@a) RETURNING id;",
            ("c", contractId), ("t", signedAt), ("a", adminId));
        await ExecAsync(
            connStr,
            "INSERT INTO public.contract_document_files(set_id,contract_id,position,storage_key,original_name,content_type,byte_length,sha256,uploaded_at,uploaded_by) VALUES (@s,@c,1,@k,'ev.pdf','application/pdf',100,repeat('a',64),@t,@a);",
            ("s", setId), ("c", contractId), ("k", "w2b2b/" + Guid.NewGuid().ToString("N")), ("t", signedAt), ("a", adminId));
        await ExecAsync(connStr, "UPDATE public.contract_document_sets SET frozen_at=@t,frozen_by=@a WHERE id=@s;", ("t", signedAt), ("a", adminId), ("s", setId));
        await ExecAsync(connStr, "UPDATE public.contracts SET status='PENDING_CONFIRMATION',accepted_at=@t WHERE contract_id=@c;", ("t", signedAt), ("c", contractId));
        await ExecAsync(
            connStr,
            "INSERT INTO public.contract_signing_records(contract_id,evidence_set_id,recorded_by,recorded_at,completed_signing_at,pages_and_signatures_confirmed) VALUES (@c,@s,@a,@t,@t,true);",
            ("c", contractId), ("s", setId), ("a", adminId), ("t", signedAt));

        var payload = new ContractEmailPayload(
            contractId,
            contractNumber,
            1,
            recipientEmail,
            1_000_000m,
            300_000m,
            signedAt,
            []);
        var protectedPayload = protector.Protect(JsonSerializer.Serialize(payload, WebJson));

        long jobId;
        await using (var conn = new NpgsqlConnection(connStr))
        {
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await using (var cmd1 = new NpgsqlCommand("UPDATE public.contracts SET status='ACTIVE' WHERE contract_id=@c;", conn, tx))
            {
                cmd1.Parameters.AddWithValue("c", contractId);
                await cmd1.ExecuteNonQueryAsync();
            }

            await using (var cmd2 = new NpgsqlCommand(
                "INSERT INTO public.contract_email_jobs(contract_id,protected_payload,state,available_at,created_at) VALUES (@c,@p,'PENDING',@t,@t) RETURNING id;",
                conn,
                tx))
            {
                cmd2.Parameters.AddWithValue("c", contractId);
                cmd2.Parameters.AddWithValue("p", protectedPayload);
                cmd2.Parameters.AddWithValue("t", signedAt);
                jobId = Convert.ToInt64(await cmd2.ExecuteScalarAsync());
            }

            await tx.CommitAsync();
        }

        return jobId;
    }

    [DbUpFact]
    public async Task QuotationOutboxProcessor_PersistsSentAtAndDeliveryLog_WhenStoppingTokenCancelsAfterSmtpSuccess()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase("test_log25_");
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var fixture = await QuotationPostgreSqlFixture.Create(owned.ConnectionString);
        var draft = await fixture.CreateDraft();
        await fixture.Publish(draft);

        using var cts = new CancellationTokenSource();
        var sender = new CancelOnSendEmailSender(cts);

        await using (var db = await fixture.Db())
        {
            var processor = fixture.Worker(db, sender);
            var processed = await processor.ProcessNextAsync(cts.Token);
            Assert.True(processed);
        }

        Assert.True(cts.IsCancellationRequested);
        Assert.Equal(1, sender.Calls);

        await using var verify = await fixture.Db();
        var job = await verify.QuotationEmailOutbox.AsNoTracking()
            .SingleAsync(o => o.QuotationId == draft.Quotation.Id && o.Kind == "INITIAL");
        Assert.Equal("SENT", job.State);
        Assert.NotNull(job.CompletedAt);
        Assert.Null(job.ClaimedBy);
        Assert.Null(job.LeaseUntil);

        var attempt = await verify.QuotationEmailAttempts.AsNoTracking()
            .SingleAsync(a => a.OutboxId == job.Id && a.AttemptNumber == job.AttemptCount);
        Assert.Equal("SENT", attempt.Outcome);
        Assert.NotNull(attempt.CompletedAt);

        var log = await verify.EmailDeliveryLogs.AsNoTracking()
            .SingleAsync(l => l.Id == job.EmailDeliveryLogId);
        Assert.Equal(EmailDeliveryStatus.Sent, log.Status);
        Assert.NotNull(log.SentAt);

        var quote = await verify.Quotations.AsNoTracking()
            .SingleAsync(q => q.Id == draft.Quotation.Id);
        Assert.NotNull(quote.SentAt);
    }

    [DbUpFact]
    public async Task ContractEmailWorker_DrainCycle_ProcessesMultipleQueuedJobsWithoutSleeping()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase("test_dbup_");
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var connStr = owned.ConnectionString;
        var now = TrimToSeconds(DateTimeOffset.UtcNow);
        var clock = new MutableClock(now);
        var protector = new TestContractProtector();
        var transport = new RecordingContractTransport();
        var recipientEmail = "contract-drain@example.invalid";

        var adminId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('admin_w2b2b',repeat('x',60),'ADMIN','ACTIVE',false) RETURNING account_id;");
        var customerId = await ExecScalarLongAsync(
            connStr,
            "INSERT INTO public.customers(customer_code,customer_name,customer_type,phone,email,email_verified_at,is_active) VALUES ('CUS_W2B2B','Khách hàng drain','INDIVIDUAL','0901900099',@email,@t,true) RETURNING customer_id;",
            ("email", recipientEmail), ("t", now));

        var jobIds = new List<long>();
        for (var i = 0; i < 3; i++)
        {
            jobIds.Add(await SeedPendingContractEmailJobAsync(
                connStr,
                adminId,
                customerId,
                recipientEmail,
                now,
                protector,
                $"DRAIN{i}_{Guid.NewGuid().ToString("N")[..6]}"));
        }

        var emailOptions = Options.Create(new ContractEmailOptions
        {
            Enabled = true,
            PaymentPublicOrigin = "https://payment.example.invalid",
            PollSeconds = 60,
            LeaseSeconds = 120,
            SmtpTimeoutSeconds = 60
        });

        var services = new ServiceCollection();
        services.AddScoped(_ => new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(connStr).Options));
        services.AddSingleton<IContractEmailProtector>(protector);
        services.AddSingleton<IContractDepositGateway>(new FakeDepositGateway());
        services.AddSingleton<IContractEmailTransport>(transport);
        services.AddSingleton<IOptions<ContractEmailOptions>>(emailOptions);
        services.AddSingleton<TimeProvider>(clock);
        services.AddScoped<ContractEmailProcessor>();

        await using var provider = services.BuildServiceProvider();
        var worker = new ContractEmailWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            emailOptions,
            NullLogger<ContractEmailWorker>.Instance);

        var processed = await worker.DrainCycleAsync(CancellationToken.None);
        Assert.Equal(3, processed);
        Assert.Equal(3, transport.Calls);

        foreach (var jobId in jobIds)
        {
            var state = await ExecScalarStringAsync(connStr, "SELECT state FROM public.contract_email_jobs WHERE id=@id;", ("id", jobId));
            Assert.Equal("SENT", state);
            var firstSent = await ExecScalarStringAsync(connStr, "SELECT first_sent_at::text FROM public.contract_email_jobs WHERE id=@id;", ("id", jobId));
            Assert.False(string.IsNullOrWhiteSpace(firstSent));
        }
    }

    [DbUpFact]
    public async Task TemporaryPasswordExpiryService_LimitsBatchTo100_BulkRevokesRefreshTokens_AndWorkerDrainsRemaining()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase("test_dbup_");
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var connStr = owned.ConnectionString;
        var now = TrimToSeconds(DateTimeOffset.UtcNow);
        var clock = new MutableClock(now);

        var expiredIds = new List<long>(105);
        await using (var conn = new NpgsqlConnection(connStr))
        {
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();

            for (var i = 0; i < 105; i++)
            {
                long accountId;
                await using (var cmd = new NpgsqlCommand("""
                    INSERT INTO public.accounts(
                        username, password_hash, role, status, must_change_password,
                        temporary_password_expires_at, created_at, updated_at)
                    VALUES (@u, repeat('h', 60), 'STAFF', 'ACTIVE', true, @exp, @created, @created)
                    RETURNING account_id;
                    """, conn, tx))
                {
                    cmd.Parameters.AddWithValue("u", $"staff_exp_{i:D3}");
                    cmd.Parameters.AddWithValue("exp", now.AddHours(-1));
                    cmd.Parameters.AddWithValue("created", now.AddHours(-2));
                    accountId = Convert.ToInt64(await cmd.ExecuteScalarAsync());
                }

                expiredIds.Add(accountId);
                await using (var tokenCmd = new NpgsqlCommand("""
                    INSERT INTO public.refresh_tokens(account_id, token_hash, created_at, expires_at)
                    VALUES (@acc, @hash, @created, @exp);
                    """, conn, tx))
                {
                    tokenCmd.Parameters.AddWithValue("acc", accountId);
                    tokenCmd.Parameters.AddWithValue("hash", Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"));
                    tokenCmd.Parameters.AddWithValue("created", now.AddHours(-2));
                    tokenCmd.Parameters.AddWithValue("exp", now.AddDays(7));
                    await tokenCmd.ExecuteNonQueryAsync();
                }
            }

            long controlId;
            await using (var ctrlCmd = new NpgsqlCommand("""
                INSERT INTO public.accounts(
                    username, password_hash, role, status, must_change_password,
                    temporary_password_expires_at, created_at, updated_at)
                VALUES ('staff_ctrl_valid', repeat('h', 60), 'STAFF', 'ACTIVE', true, @exp, @created, @created)
                RETURNING account_id;
                """, conn, tx))
            {
                ctrlCmd.Parameters.AddWithValue("exp", now.AddHours(1));
                ctrlCmd.Parameters.AddWithValue("created", now.AddHours(-2));
                controlId = Convert.ToInt64(await ctrlCmd.ExecuteScalarAsync());
            }

            await using (var ctrlTokenCmd = new NpgsqlCommand("""
                INSERT INTO public.refresh_tokens(account_id, token_hash, created_at, expires_at)
                VALUES (@acc, @hash, @created, @exp);
                """, conn, tx))
            {
                ctrlTokenCmd.Parameters.AddWithValue("acc", controlId);
                ctrlTokenCmd.Parameters.AddWithValue("hash", Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"));
                ctrlTokenCmd.Parameters.AddWithValue("created", now.AddHours(-2));
                ctrlTokenCmd.Parameters.AddWithValue("exp", now.AddDays(7));
                await ctrlTokenCmd.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
        }

        // First batch: LIMIT 100 and a single bulk UPDATE on refresh_tokens.
        var counter = new RefreshTokenUpdateCounter();
        await using (var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>()
            .UseNpgsql(connStr)
            .AddInterceptors(counter)
            .Options))
        {
            var service = new TemporaryPasswordExpiryService(db, clock);
            var lockedFirst = await service.LockExpiredAccountsAsync(CancellationToken.None);
            Assert.Equal(100, lockedFirst);
        }

        Assert.Equal(1, counter.UpdateCount);
        Assert.Equal(100, await ExecScalarLongAsync(connStr, "SELECT count(*) FROM public.accounts WHERE role='STAFF' AND status='LOCKED';"));
        Assert.Equal(6, await ExecScalarLongAsync(connStr, "SELECT count(*) FROM public.accounts WHERE role='STAFF' AND status='ACTIVE';"));
        Assert.Equal(100, await ExecScalarLongAsync(connStr, "SELECT count(*) FROM public.refresh_tokens WHERE revoked_at IS NOT NULL;"));
        Assert.Equal(6, await ExecScalarLongAsync(connStr, "SELECT count(*) FROM public.refresh_tokens WHERE revoked_at IS NULL;"));
        Assert.Equal(100, await ExecScalarLongAsync(connStr, "SELECT count(*) FROM public.audit_logs WHERE action='STAFF_TEMP_PASSWORD_EXPIRED';"));

        // Worker drains the remaining 5 expired accounts in the next cycle, leaving control active.
        var services = new ServiceCollection();
        services.AddScoped(_ => new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(connStr).Options));
        services.AddSingleton<TimeProvider>(clock);
        services.AddScoped<TemporaryPasswordExpiryService>();

        await using (var provider = services.BuildServiceProvider())
        {
            var worker = new TemporaryPasswordExpiryWorker(
                provider.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<TemporaryPasswordExpiryWorker>.Instance);
            var drained = await worker.RunCycleAsync(CancellationToken.None);
            Assert.Equal(5, drained);
        }

        Assert.Equal(105, await ExecScalarLongAsync(connStr, "SELECT count(*) FROM public.accounts WHERE role='STAFF' AND status='LOCKED';"));
        Assert.Equal(1, await ExecScalarLongAsync(connStr, "SELECT count(*) FROM public.accounts WHERE role='STAFF' AND status='ACTIVE' AND username='staff_ctrl_valid';"));
        Assert.Equal(105, await ExecScalarLongAsync(connStr, "SELECT count(*) FROM public.refresh_tokens WHERE revoked_at IS NOT NULL;"));
        Assert.Equal(1, await ExecScalarLongAsync(connStr, "SELECT count(*) FROM public.refresh_tokens WHERE revoked_at IS NULL;"));
        Assert.Equal(105, await ExecScalarLongAsync(connStr, "SELECT count(*) FROM public.audit_logs WHERE action='STAFF_TEMP_PASSWORD_EXPIRED';"));

        // Calling again when 0 expired accounts remain returns 0 cleanly.
        await using (var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(connStr).Options))
        {
            var service = new TemporaryPasswordExpiryService(db, clock);
            Assert.Equal(0, await service.LockExpiredAccountsAsync(CancellationToken.None));
        }

        Assert.Equal(105, expiredIds.Count);
    }
}
