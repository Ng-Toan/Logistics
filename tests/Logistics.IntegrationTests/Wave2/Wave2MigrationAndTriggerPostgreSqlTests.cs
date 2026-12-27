using Logistics.Application.Authentication.Abstractions;
using Logistics.Application.Authentication.Models;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Staff;
using Logistics.Contracts.Staff;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Drivers;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.Staff;
using Logistics.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Logistics.IntegrationTests.Wave2;

public sealed class Wave2MigrationAndTriggerPostgreSqlTests
{
    private const string Wave2MigrationName = "20261226_153000_LOG_43_wave2_indexes_triggers_and_outbox.sql";

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = now.ToUniversalTime();
        public override DateTimeOffset GetUtcNow() => Current.ToUniversalTime();
    }

    private sealed class Actor(long? AccountId, AccountRole? Role = AccountRole.Admin) : IStaffWorkflowActor
    {
        public long? AccountId { get; } = AccountId;
        public AccountRole? Role { get; } = Role;
    }

    private sealed class StubHasher : IPasswordHasher
    {
        public string HashPassword(Account account, string password) => repeat60('h');
        public PasswordVerificationOutcome VerifyPassword(Account account, string password, string passwordHash) => PasswordVerificationOutcome.Failed;
        private static string repeat60(char c) => new(c, 60);
    }

    private static LogisticsDbContext CreateDb(string connStr) =>
        new(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(connStr).Options);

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

        return (await cmd.ExecuteScalarAsync())?.ToString();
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

    private static DateTimeOffset TrimToSeconds(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, utc.Second, TimeSpan.Zero);
    }

    private static MigrationCatalog PreWave2Catalog(MigrationCatalog full)
    {
        var prior = full.Scripts.TakeWhile(s => s.Name != Wave2MigrationName).ToArray();
        Assert.NotEmpty(prior);
        Assert.True(prior.Length < full.Scripts.Count, "Wave 2 migration was not found in catalog.");
        return new MigrationCatalog(prior, full.ExpectedLegacySchemaHash);
    }

    private static async Task<long> SeedActiveContractAsync(string connStr, long adminId, long customerId, DateTimeOffset now, string tag)
    {
        var reqId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.transport_requests(request_code,customer_id,request_type,source_type,status,total_weight_kg,total_volume_m3,created_by_account_id,approved_at,approved_by_account_id) VALUES (@rc,@c,'NORMAL','MANUAL','APPROVED',100,0,@a,@t,@a) RETURNING request_id;",
            ("rc", "REQ-" + tag), ("c", customerId), ("a", adminId), ("t", now));
        var prId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.pricing_rules(rule_code,price_per_kg,effective_from) VALUES (@p,2000,@t) RETURNING pricing_rule_id;",
            ("p", "PR-" + tag), ("t", now));
        var qId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.quotations(quotation_number,request_id,pricing_rule_id,version_number,subtotal_amount,total_amount,valid_until,status,created_by_account_id) VALUES (@q,@r,@pr,1,1000000,1000000,@v,'DRAFT',@a) RETURNING quotation_id;",
            ("q", "QT-" + tag), ("r", reqId), ("pr", prId), ("v", now.AddDays(7)), ("a", adminId));
        await ExecAsync(connStr,
            "INSERT INTO public.quotation_charge_items(quotation_id,charge_type,description,quantity,unit_price,amount,sequence_number) VALUES (@q,'ADJUSTMENT','Wave2 fixture',1,1000000,1000000,1);",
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
            ("s", setId), ("c", cId), ("k", "w2/" + Guid.NewGuid().ToString("N")), ("t", sentAt), ("a", adminId));
        await ExecAsync(connStr, "UPDATE public.contract_document_sets SET frozen_at=@t,frozen_by=@a WHERE id=@s;", ("t", sentAt), ("a", adminId), ("s", setId));
        await ExecAsync(connStr, "UPDATE public.contracts SET status='PENDING_CONFIRMATION',accepted_at=@t WHERE contract_id=@c;", ("t", sentAt), ("c", cId));
        await ExecAsync(connStr,
            "INSERT INTO public.contract_signing_records(contract_id,evidence_set_id,recorded_by,recorded_at,completed_signing_at,pages_and_signatures_confirmed) VALUES (@c,@s,@a,@t,@t,true);",
            ("c", cId), ("s", setId), ("a", adminId), ("t", sentAt));
        await using var conn = new NpgsqlConnection(connStr);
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
        return cId;
    }

    [DbUpFact]
    public async Task Populated_upgrade_preserves_existing_rows_and_fresh_bootstrap_succeeds()
    {
        var full = new MigrationCatalog();
        var pre = PreWave2Catalog(full);
        var now = TrimToSeconds(DateTimeOffset.UtcNow);

        // Fresh bootstrap
        using (var fresh = new DatabaseMigrationTests.OwnedDatabase())
        {
            fresh.Run(full, MigrationOperation.Bootstrap);
            Assert.Empty(fresh.Run(full, MigrationOperation.Status).Pending);
        }

        // Populated pre-Wave-2 upgrade
        using var upgrade = new DatabaseMigrationTests.OwnedDatabase();
        upgrade.Run(pre, MigrationOperation.Bootstrap);
        var connStr = upgrade.ConnectionString;
        var staffId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('w2staff',repeat('x',60),'STAFF','ACTIVE',false) RETURNING account_id;");
        await ExecAsync(connStr,
            "INSERT INTO public.staff_profiles(account_id,staff_code,full_name,updated_at,row_version) VALUES (@a,'NV-000001','Staff Legacy',@t,1);",
            ("a", staffId), ("t", now));
        var adminId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('w2adm',repeat('x',60),'ADMIN','ACTIVE',false) RETURNING account_id;");
        var driverAccId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('w2drv',repeat('x',60),'DRIVER','ACTIVE',false) RETURNING account_id;");
        var vtId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3,is_active) VALUES ('W2VT','Xe W2',1000,10,true) RETURNING vehicle_type_id;");
        var driverId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.drivers(account_id,driver_code,full_name,phone,email,license_number,license_expires_at,vehicle_type_id,employment_status,hired_at) VALUES (@a,'DRV900001','Driver W2','0901900001','drv900001@example.invalid','012345900001',DATE '2100-01-01',@v,'ACTIVE',DATE '2025-01-01') RETURNING driver_id;",
            ("a", driverAccId), ("v", vtId));
        var customerId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.customers(customer_code,customer_name,customer_type,phone,email,email_verified_at) VALUES ('CW2UPG','Khách W2','INDIVIDUAL','0901900002','cw2@example.invalid',@t) RETURNING customer_id;",
            ("t", now));
        var contractId = await SeedActiveContractAsync(connStr, adminId, customerId, now, "W2UPG");
        await ExecAsync(connStr,
            "INSERT INTO public.payment_transactions(contract_id,purpose,provider,merchant_reference,provider_reference,gateway_created_at,gateway_expires_at,gateway_ip,payment_url,status,expected_amount,paid_amount,amount_comparison_status,paid_at,created_at,updated_at) VALUES (@c,'DEPOSIT','VNPAY_SANDBOX','W2UPGREF','VNPW2UPG',@gc,@ge,'127.0.0.1','https://example.invalid/pay','SUCCESS',300000,300000,'EXACT',@t,@t,@t);",
            ("c", contractId), ("gc", now.AddMinutes(-5)), ("ge", now.AddMinutes(10)), ("t", now));
        var reqForOutbox = await ExecScalarLongAsync(connStr,
            "SELECT request_id FROM public.contracts WHERE contract_id=@c;",
            ("c", contractId));
        var outPickup = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.request_stops(request_id,stop_type,sequence_number,handling_provider,contact_name,contact_phone,address,latitude,longitude,location_confirmed_at) VALUES (@r,'PICKUP',1,'CUSTOMER','Sender W2','0901900010','123 Pickup St, HCMC',10.77,106.69,@t) RETURNING request_stop_id;",
            ("r", reqForOutbox), ("t", now));
        var outDelivery = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.request_stops(request_id,stop_type,sequence_number,handling_provider,contact_name,contact_phone,address,latitude,longitude,location_confirmed_at) VALUES (@r,'DELIVERY',2,'CUSTOMER','Receiver W2','0901900011','456 Delivery St, HCMC',10.78,106.70,@t) RETURNING request_stop_id;",
            ("r", reqForOutbox), ("t", now));
        await ExecAsync(connStr,
            "INSERT INTO public.cargo_lots(request_id,pickup_stop_id,delivery_stop_id,cargo_code,cargo_name,quantity,unit,weight_kg,volume_m3) VALUES (@r,@p,@d,'LOT-W2','Goods',1,'BOX',10,NULL);",
            ("r", reqForOutbox), ("p", outPickup), ("d", outDelivery));
        await ExecAsync(connStr,
            "UPDATE public.transport_requests SET status='READY_FOR_DISPATCH' WHERE request_id=@r;",
            ("r", reqForOutbox));
        var monday = new DateOnly(2099, 2, 2);
        var vnOffset = TimeSpan.FromHours(7);
        var schedId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.work_schedules(schedule_code,period_start,period_end,status,published_at) VALUES ('WS-W2UPG',@w,@wend,'PUBLISHED',@t) RETURNING work_schedule_id;",
            ("w", monday), ("wend", monday.AddDays(6)), ("t", now));
        await ExecAsync(connStr,
            "INSERT INTO public.work_schedule_entries(work_schedule_id,driver_id,entry_type,shift_type,start_at,end_at) VALUES (@s,@d,'SHIFT','MORNING',@b,@e);",
            ("s", schedId),
            ("d", driverId),
            ("b", new DateTimeOffset(monday.ToDateTime(new TimeOnly(6, 0)), vnOffset).ToUniversalTime()),
            ("e", new DateTimeOffset(monday.ToDateTime(new TimeOnly(14, 0)), vnOffset).ToUniversalTime()));
        var tripStart = new DateTimeOffset(monday.ToDateTime(new TimeOnly(7, 0)), vnOffset).ToUniversalTime();
        var tripEnd = tripStart.AddHours(2);
        var tripId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.trips(trip_code,request_id,status,planned_start_at,planned_end_at,execution_start_at,execution_completion_at,occupied_until,planning_basis,planning_snapshot,planning_policy_version) VALUES ('TRP-W2OUT',@r,'WAITING_ASSIGNMENT',@s,@e,@s,@e,@occ,'wave2-fixture','{\"PolicyVersion\":2,\"BufferSeconds\":1800}'::jsonb,2) RETURNING trip_id;",
            ("r", reqForOutbox), ("s", tripStart), ("e", tripEnd), ("occ", tripEnd.AddMinutes(30)));
        var assignId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.trip_assignments(trip_id,driver_id,assigned_at,is_current) VALUES (@tr,@d,@t,true) RETURNING trip_assignment_id;",
            ("tr", tripId), ("d", driverId), ("t", now));
        await ExecAsync(connStr,
            "INSERT INTO public.direct_assignment_outbox(assignment_id,driver_account_id) VALUES (@id,@a);",
            ("id", assignId), ("a", driverAccId));

        upgrade.Run(full, MigrationOperation.Migrate);
        Assert.Empty(upgrade.Run(full, MigrationOperation.Status).Pending);

        // Existing rows unchanged; new outbox retry columns defaulted cleanly.
        Assert.Equal("NV-000001", await ExecScalarStringAsync(connStr, "SELECT staff_code FROM public.staff_profiles WHERE account_id=@a;", ("a", staffId)));
        Assert.Equal(1L, await ExecScalarLongAsync(connStr, "SELECT row_version FROM public.staff_profiles WHERE account_id=@a;", ("a", staffId)));
        Assert.Equal("SUCCESS", await ExecScalarStringAsync(connStr, "SELECT status FROM public.payment_transactions WHERE contract_id=@c;", ("c", contractId)));
        Assert.Equal(0L, await ExecScalarLongAsync(connStr, "SELECT attempt_count FROM public.direct_assignment_outbox WHERE assignment_id=@id;", ("id", assignId)));
        Assert.Equal("0", await ExecScalarStringAsync(connStr, "SELECT count(*) FROM public.direct_assignment_outbox WHERE assignment_id=@id AND next_attempt_at IS NULL;", ("id", assignId)));
        Assert.True(driverId > 0);
    }

    [DbUpFact]
    public async Task Payment_delete_protection_blocks_direct_and_cascade_success_deletes_but_allows_non_success()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase();
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var connStr = owned.ConnectionString;
        var now = TrimToSeconds(DateTimeOffset.UtcNow);

        var adminId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('payadm',repeat('x',60),'ADMIN','ACTIVE',false) RETURNING account_id;");
        var customerId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.customers(customer_code,customer_name,customer_type,phone,email,email_verified_at) VALUES ('CPAY','Khách Pay','INDIVIDUAL','0901888111','cpay@example.invalid',@t) RETURNING customer_id;",
            ("t", now));
        var contractId = await SeedActiveContractAsync(connStr, adminId, customerId, now, "W2PAY");
        var contractFailId = await SeedActiveContractAsync(connStr, adminId, customerId, now, "W2PAYF");

        var successPayId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.payment_transactions(contract_id,purpose,provider,merchant_reference,provider_reference,gateway_created_at,gateway_expires_at,gateway_ip,payment_url,status,expected_amount,paid_amount,amount_comparison_status,paid_at,created_at,updated_at) VALUES (@c,'DEPOSIT','VNPAY_SANDBOX','W2PAYOK','VNPW2OK',@gc,@ge,'127.0.0.1','https://example.invalid/pay','SUCCESS',300000,300000,'EXACT',@t,@t,@t) RETURNING payment_transaction_id;",
            ("c", contractId), ("gc", now.AddMinutes(-5)), ("ge", now.AddMinutes(10)), ("t", now));
        var failedPayId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.payment_transactions(contract_id,purpose,provider,merchant_reference,gateway_created_at,gateway_expires_at,gateway_ip,payment_url,status,expected_amount,failure_code,failure_message,created_at,updated_at) VALUES (@c,'DEPOSIT','VNPAY_SANDBOX','W2PAYFAIL',@gc,@ge,'127.0.0.1','https://example.invalid/pay','FAILED',300000,'02','Declined',@t,@t) RETURNING payment_transaction_id;",
            ("c", contractFailId), ("gc", now.AddMinutes(-5)), ("ge", now.AddMinutes(10)), ("t", now));

        // Direct delete of standard contract SUCCESS payment fails with P1043.
        var directEx = await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(connStr, "DELETE FROM public.payment_transactions WHERE payment_transaction_id=@p;", ("p", successPayId)));
        Assert.Equal("P1043", directEx.SqlState);

        // Parent delete via contract FK fails (RESTRICT) and simulated ON DELETE CASCADE path hits P1043 inside the disposable test DB.
        await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(connStr, "DELETE FROM public.contracts WHERE contract_id=@c;", ("c", contractId)));
        await using (var conn = new NpgsqlConnection(connStr))
        {
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await using (var drop = new NpgsqlCommand("ALTER TABLE public.payment_transactions DROP CONSTRAINT payment_transactions_contract_id_fkey;", conn, tx))
            {
                await drop.ExecuteNonQueryAsync();
            }
            await using (var addCascade = new NpgsqlCommand("ALTER TABLE public.payment_transactions ADD CONSTRAINT payment_transactions_contract_id_fkey FOREIGN KEY (contract_id) REFERENCES public.contracts(contract_id) ON DELETE CASCADE;", conn, tx))
            {
                await addCascade.ExecuteNonQueryAsync();
            }
            await using (var delOther1 = new NpgsqlCommand("""
                ALTER TABLE public.contracts DISABLE TRIGGER USER;
                ALTER TABLE public.contract_signing_records DISABLE TRIGGER USER;
                ALTER TABLE public.contract_document_files DISABLE TRIGGER USER;
                ALTER TABLE public.contract_document_sets DISABLE TRIGGER USER;
                ALTER TABLE public.contract_email_jobs DISABLE TRIGGER USER;
                ALTER TABLE public.current_contracts DISABLE TRIGGER USER;
                DELETE FROM public.contract_signing_records WHERE contract_id=@c;
                DELETE FROM public.contract_document_files WHERE contract_id=@c;
                DELETE FROM public.contract_document_sets WHERE contract_id=@c;
                DELETE FROM public.contract_email_jobs WHERE contract_id=@c;
                DELETE FROM public.current_contracts WHERE contract_id=@c;
                """, conn, tx))
            {
                delOther1.Parameters.AddWithValue("c", contractId);
                await delOther1.ExecuteNonQueryAsync();
            }
            await using var delContract = new NpgsqlCommand("DELETE FROM public.contracts WHERE contract_id=@c;", conn, tx);
            delContract.Parameters.AddWithValue("c", contractId);
            var cascadeEx = await Assert.ThrowsAsync<PostgresException>(() => delContract.ExecuteNonQueryAsync());
            Assert.Equal("P1043", cascadeEx.SqlState);
            await tx.RollbackAsync();
        }

        // Non-SUCCESS row delete still succeeds.
        await ExecAsync(connStr, "DELETE FROM public.payment_transactions WHERE payment_transaction_id=@p;", ("p", failedPayId));
        Assert.Equal(0L, await ExecScalarLongAsync(connStr, "SELECT count(*) FROM public.payment_transactions WHERE payment_transaction_id=@p;", ("p", failedPayId)));
    }

    [DbUpFact]
    public async Task Template_fk_allows_whole_template_cascade_blocks_referenced_stop_delete_and_composite_key_updates()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase();
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var connStr = owned.ConnectionString;
        var now = TrimToSeconds(DateTimeOffset.UtcNow);

        var customerId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.customers(customer_code,customer_name,customer_type,phone,email,email_verified_at) VALUES ('CTPL','Khách TPL','INDIVIDUAL','0901777111','ctpl@example.invalid',@t) RETURNING customer_id;",
            ("t", now));
        var t1 = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.customer_order_templates(customer_id,template_code,template_name) VALUES (@c,'TPL-W2-1','Template W2 1') RETURNING template_id;",
            ("c", customerId));
        var t2 = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.customer_order_templates(customer_id,template_code,template_name) VALUES (@c,'TPL-W2-2','Template W2 2') RETURNING template_id;",
            ("c", customerId));

        var p1 = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.customer_order_template_stops(template_id,sequence_number,stop_type,address,latitude,longitude,location_confirmed_at,contact_name,contact_phone,handling_provider) VALUES (@t,1,'PICKUP','123 Pickup St, HCMC',10.77,106.69,@at,'Sender A','0901111222','CUSTOMER') RETURNING template_stop_id;",
            ("t", t1), ("at", now));
        var d1 = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.customer_order_template_stops(template_id,sequence_number,stop_type,address,latitude,longitude,location_confirmed_at,contact_name,contact_phone,handling_provider) VALUES (@t,2,'DELIVERY','456 Delivery St, HCMC',10.78,106.70,@at,'Receiver A','0901111333','COMPANY') RETURNING template_stop_id;",
            ("t", t1), ("at", now));
        var unusedStop = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.customer_order_template_stops(template_id,sequence_number,stop_type,address,latitude,longitude,location_confirmed_at,contact_name,contact_phone,handling_provider) VALUES (@t,3,'DELIVERY','789 Unused St, HCMC',10.79,106.71,@at,'Receiver B','0901111444','CUSTOMER') RETURNING template_stop_id;",
            ("t", t1), ("at", now));

        // Multiple lots sharing pickup & delivery stops.
        await ExecAsync(connStr,
            "INSERT INTO public.customer_order_template_lots(template_id,pickup_template_stop_id,delivery_template_stop_id,cargo_name,unit,quantity,weight_kg) VALUES (@t,@p,@d,'Lot 1','BOX',1,10),(@t,@p,@d,'Lot 2','BOX',2,20);",
            ("t", t1), ("p", p1), ("d", d1));

        // Direct delete of referenced pickup or delivery stop fails with 23503.
        Assert.Equal("23503", (await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(connStr, "DELETE FROM public.customer_order_template_stops WHERE template_stop_id=@s;", ("s", p1)))).SqlState);
        Assert.Equal("23503", (await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(connStr, "DELETE FROM public.customer_order_template_stops WHERE template_stop_id=@s;", ("s", d1)))).SqlState);

        // Unused stop can be deleted cleanly.
        await ExecAsync(connStr, "DELETE FROM public.customer_order_template_stops WHERE template_stop_id=@s;", ("s", unusedStop));

        // Every component of both composite FKs rejects update with 23001 (ON UPDATE RESTRICT).
        Assert.Equal("23001", (await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(connStr, "UPDATE public.customer_order_template_stops SET stop_type='DELIVERY' WHERE template_stop_id=@s;", ("s", p1)))).SqlState);
        Assert.Equal("23001", (await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(connStr, "UPDATE public.customer_order_template_stops SET stop_type='PICKUP' WHERE template_stop_id=@s;", ("s", d1)))).SqlState);
        Assert.Equal("23001", (await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(connStr, "UPDATE public.customer_order_template_stops SET template_id=@t2 WHERE template_stop_id=@s;", ("t2", t2), ("s", p1)))).SqlState);
        Assert.Equal("23001", (await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(connStr, "UPDATE public.customer_order_template_stops SET template_id=@t2 WHERE template_stop_id=@s;", ("t2", t2), ("s", d1)))).SqlState);
        await using (var conn = new NpgsqlConnection(connStr))
        {
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await using (var alter = new NpgsqlCommand("ALTER TABLE public.customer_order_template_stops ALTER COLUMN template_stop_id SET GENERATED BY DEFAULT;", conn, tx))
            {
                await alter.ExecuteNonQueryAsync();
            }
            await using (var upd1 = new NpgsqlCommand("UPDATE public.customer_order_template_stops SET template_stop_id=999999 WHERE template_stop_id=@s;", conn, tx))
            {
                upd1.Parameters.AddWithValue("s", p1);
                Assert.Equal("23001", (await Assert.ThrowsAsync<PostgresException>(() => upd1.ExecuteNonQueryAsync())).SqlState);
            }
            await tx.RollbackAsync();
        }
        await using (var conn = new NpgsqlConnection(connStr))
        {
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await using (var alter = new NpgsqlCommand("ALTER TABLE public.customer_order_template_stops ALTER COLUMN template_stop_id SET GENERATED BY DEFAULT;", conn, tx))
            {
                await alter.ExecuteNonQueryAsync();
            }
            await using (var upd2 = new NpgsqlCommand("UPDATE public.customer_order_template_stops SET template_stop_id=999998 WHERE template_stop_id=@s;", conn, tx))
            {
                upd2.Parameters.AddWithValue("s", d1);
                Assert.Equal("23001", (await Assert.ThrowsAsync<PostgresException>(() => upd2.ExecuteNonQueryAsync())).SqlState);
            }
            await tx.RollbackAsync();
        }

        // Deleting whole template cascades cleanly to both stops and lots.
        await ExecAsync(connStr, "DELETE FROM public.customer_order_templates WHERE template_id=@t;", ("t", t1));
        Assert.Equal(0L, await ExecScalarLongAsync(connStr, "SELECT count(*) FROM public.customer_order_template_stops WHERE template_id=@t;", ("t", t1)));
        Assert.Equal(0L, await ExecScalarLongAsync(connStr, "SELECT count(*) FROM public.customer_order_template_lots WHERE template_id=@t;", ("t", t1)));
    }

    [DbUpFact]
    public async Task Staff_profile_triggers_enforce_bidirectional_role_version_concurrency_and_preflight()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase();
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var connStr = owned.ConnectionString;
        var now = TrimToSeconds(DateTimeOffset.UtcNow);
        var clock = new MutableClock(now);

        var adminId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('spadm',repeat('x',60),'ADMIN','ACTIVE',false) RETURNING account_id;");
        var staff1 = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('spstaff1',repeat('x',60),'STAFF','ACTIVE',false) RETURNING account_id;");
        var staff2 = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('spstaff2',repeat('x',60),'STAFF','ACTIVE',false) RETURNING account_id;");
        var staffNoProfile = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('spnop',repeat('x',60),'STAFF','ACTIVE',false) RETURNING account_id;");
        var driverAcc = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('spdrv',repeat('x',60),'DRIVER','ACTIVE',false) RETURNING account_id;");

        // Inserting staff_profile for non-STAFF fails with P1601.
        Assert.Equal("P1601", (await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(connStr, "INSERT INTO public.staff_profiles(account_id,staff_code,full_name,updated_at,row_version) VALUES (@a,'NV-BAD','Bad Staff',@t,0);", ("a", driverAcc), ("t", now)))).SqlState);

        // Service successive updates & DB readback match DB-generated updated_at and row_version.
        await using (var db = CreateDb(connStr))
        {
            var svc = new StaffAccountService(
                db,
                new StubHasher(),
                clock,
                Options.Create(new DriverAccountOptions()),
                Options.Create(new StaffWorkflowOptions { Enabled = true }),
                new Actor(adminId));

            var r1 = await svc.UpdateAsync(staff1, new UpdateStaffProfileRequest(0, new("Nhân viên 1", "0901234567", "nv1@example.invalid", "OPS", "Dispatcher")), default);
            Assert.Equal(1, r1.ProfileRowVersion);
            var dbTs1 = await ExecScalarStringAsync(connStr, "SELECT updated_at::text FROM public.staff_profiles WHERE account_id=@a;", ("a", staff1));
            Assert.Equal(1L, await ExecScalarLongAsync(connStr, "SELECT row_version FROM public.staff_profiles WHERE account_id=@a;", ("a", staff1)));

            clock.Current = now.AddMinutes(5);
            var r2 = await svc.UpdateAsync(staff1, new UpdateStaffProfileRequest(1, new("Nhân viên 1 Updated", "0901234567", "nv1@example.invalid", "OPS", "Lead")), default);
            Assert.Equal(2, r2.ProfileRowVersion);
            var dbTs2 = await ExecScalarStringAsync(connStr, "SELECT updated_at::text FROM public.staff_profiles WHERE account_id=@a;", ("a", staff1));
            Assert.Equal(2L, await ExecScalarLongAsync(connStr, "SELECT row_version FROM public.staff_profiles WHERE account_id=@a;", ("a", staff1)));
            Assert.NotEqual(dbTs1, dbTs2);

            await Assert.ThrowsAsync<ConflictException>(() =>
                svc.UpdateAsync(staff1, new UpdateStaffProfileRequest(1, new("Stale", "0901234567", "nv1@example.invalid", "OPS", "Lead")), default));
        }

        // Changing account role away from STAFF while profile exists fails with P1601.
        Assert.Equal("P1601", (await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(connStr, "UPDATE public.accounts SET role='DRIVER' WHERE account_id=@a;", ("a", staff1)))).SqlState);

        // Reassigning profile to non-STAFF fails with P1601.
        Assert.Equal("P1601", (await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(connStr, "UPDATE public.staff_profiles SET account_id=@d WHERE account_id=@s;", ("d", driverAcc), ("s", staff1)))).SqlState);

        // Case-insensitive staff_code uniqueness blocks duplicate casing.
        Assert.Equal("23505", (await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(connStr, "INSERT INTO public.staff_profiles(account_id,staff_code,full_name,updated_at,row_version) VALUES (@a,@code,'Dup Case',@t,0);",
                ("a", staff2), ("code", $"nv-{staff1:D6}"), ("t", now)))).SqlState);

        // Account deletion: blocked when profile exists (23503), allowed when no profile exists.
        Assert.Equal("23503", (await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(connStr, "DELETE FROM public.accounts WHERE account_id=@a;", ("a", staff1)))).SqlState);
        await ExecAsync(connStr, "DELETE FROM public.accounts WHERE account_id=@a;", ("a", staffNoProfile));

        // Concurrent order 1: profile insert holds FOR SHARE on account -> role update blocks until commit, then fails P1601.
        await using (var c1 = new NpgsqlConnection(connStr))
        await using (var c2 = new NpgsqlConnection(connStr))
        {
            await c1.OpenAsync();
            await c2.OpenAsync();
            await using var tx1 = await c1.BeginTransactionAsync();
            await using (var ins = new NpgsqlCommand("INSERT INTO public.staff_profiles(account_id,staff_code,full_name,updated_at,row_version) VALUES (@a,'NV-CONC1','Conc 1',@t,0);", c1, tx1))
            {
                ins.Parameters.AddWithValue("a", staff2);
                ins.Parameters.AddWithValue("t", now);
                await ins.ExecuteNonQueryAsync();
            }
            var roleTask = Task.Run(async () =>
            {
                await using var upd = new NpgsqlCommand("UPDATE public.accounts SET role='DRIVER' WHERE account_id=@a;", c2);
                upd.Parameters.AddWithValue("a", staff2);
                return await Assert.ThrowsAsync<PostgresException>(() => upd.ExecuteNonQueryAsync());
            });
            await Task.Delay(150);
            Assert.False(roleTask.IsCompleted);
            await tx1.CommitAsync();
            Assert.Equal("P1601", (await roleTask).SqlState);
        }

        // Concurrent order 2: account role change locks row first -> profile insert blocks until commit, then fails P1601.
        var staff3 = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('spstaff3',repeat('x',60),'STAFF','ACTIVE',false) RETURNING account_id;");
        await using (var c1 = new NpgsqlConnection(connStr))
        await using (var c2 = new NpgsqlConnection(connStr))
        {
            await c1.OpenAsync();
            await c2.OpenAsync();
            await using var tx1 = await c1.BeginTransactionAsync();
            await using (var upd = new NpgsqlCommand("UPDATE public.accounts SET role='DRIVER' WHERE account_id=@a;", c1, tx1))
            {
                upd.Parameters.AddWithValue("a", staff3);
                await upd.ExecuteNonQueryAsync();
            }
            var insTask = Task.Run(async () =>
            {
                await using var ins = new NpgsqlCommand("INSERT INTO public.staff_profiles(account_id,staff_code,full_name,updated_at,row_version) VALUES (@a,'NV-CONC2','Conc 2',@t,0);", c2);
                ins.Parameters.AddWithValue("a", staff3);
                ins.Parameters.AddWithValue("t", now);
                return await Assert.ThrowsAsync<PostgresException>(() => ins.ExecuteNonQueryAsync());
            });
            await Task.Delay(150);
            Assert.False(insTask.IsCompleted);
            await tx1.CommitAsync();
            Assert.Equal("P1601", (await insTask).SqlState);
        }

        // Preflight rejects pre-existing duplicate case-variant staff_code with P1602 (never silently renames).
        var full = new MigrationCatalog();
        using var dupDb = new DatabaseMigrationTests.OwnedDatabase();
        dupDb.Run(PreWave2Catalog(full), MigrationOperation.Bootstrap);
        var dupA = await ExecScalarLongAsync(dupDb.ConnectionString,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('dupa',repeat('x',60),'STAFF','ACTIVE',false) RETURNING account_id;");
        var dupB = await ExecScalarLongAsync(dupDb.ConnectionString,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('dupb',repeat('x',60),'STAFF','ACTIVE',false) RETURNING account_id;");
        await ExecAsync(dupDb.ConnectionString,
            "INSERT INTO public.staff_profiles(account_id,staff_code,full_name,updated_at,row_version) VALUES (@a,'NV-DUP','Dup A',@t,0),(@b,'nv-dup','Dup B',@t,0);",
            ("a", dupA), ("b", dupB), ("t", now));
        var preflightEx = Assert.Throws<MigrationValidationException>(() => dupDb.Run(full, MigrationOperation.Migrate));
        Assert.Contains("P1602", preflightEx.Message, StringComparison.Ordinal);
        Assert.Equal("NV-DUP", await ExecScalarStringAsync(dupDb.ConnectionString, "SELECT staff_code FROM public.staff_profiles WHERE account_id=@a;", ("a", dupA)));
        Assert.Equal("nv-dup", await ExecScalarStringAsync(dupDb.ConnectionString, "SELECT staff_code FROM public.staff_profiles WHERE account_id=@b;", ("b", dupB)));
    }

    [DbUpFact]
    public async Task Payroll_supplements_and_incident_updates_are_immutable_including_noop_updates()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase();
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);
        var connStr = owned.ConnectionString;
        var now = TrimToSeconds(DateTimeOffset.UtcNow);

        var adminId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('immadm',repeat('x',60),'ADMIN','ACTIVE',false) RETURNING account_id;");
        var driverAcc = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.accounts(username,password_hash,role,status,must_change_password) VALUES ('immdrv',repeat('x',60),'DRIVER','ACTIVE',false) RETURNING account_id;");
        var vtId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.vehicle_types(vehicle_type_code,vehicle_type_name,maximum_weight_kg,maximum_volume_m3,is_active) VALUES ('IMMVT','Xe IMM',1000,10,true) RETURNING vehicle_type_id;");
        var driverId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.drivers(account_id,driver_code,full_name,phone,email,license_number,license_expires_at,vehicle_type_id,employment_status,hired_at) VALUES (@a,'DRV910001','Driver IMM','0901910001','drv910001@example.invalid','012345910001',DATE '2100-01-01',@v,'ACTIVE',DATE '2025-01-01') RETURNING driver_id;",
            ("a", driverAcc), ("v", vtId));

        var draftStmt = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.driver_payroll_statements(driver_id,month_start,standard_hours,status,snapshot) VALUES (@d,DATE '2026-10-01',160,'DRAFT','{}'::jsonb) RETURNING statement_id;",
            ("d", driverId));
        var paidStmt = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.driver_payroll_statements(driver_id,month_start,standard_hours,status,snapshot,approved_at,paid_at) VALUES (@d,DATE '2026-09-01',160,'PAID','{}'::jsonb,@t,@t) RETURNING statement_id;",
            ("d", driverId), ("t", now));

        // Insert supplement on DRAFT fails P1391.
        Assert.Equal("P1391", (await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(connStr, "INSERT INTO public.driver_payroll_supplements(statement_id,amount_vnd,reason,operation_id,recorded_by) VALUES (@s,100000,'Bonus',@op,@a);",
                ("s", draftStmt), ("op", Guid.NewGuid()), ("a", adminId)))).SqlState);

        // Insert supplement on PAID succeeds; UPDATE (even no-op) and DELETE fail P1390.
        var supId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.driver_payroll_supplements(statement_id,amount_vnd,reason,operation_id,recorded_by) VALUES (@s,100000,'Bonus',@op,@a) RETURNING supplement_id;",
            ("s", paidStmt), ("op", Guid.NewGuid()), ("a", adminId));
        Assert.Equal("P1390", (await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(connStr, "UPDATE public.driver_payroll_supplements SET reason=reason WHERE supplement_id=@id;", ("id", supId)))).SqlState);
        Assert.Equal("P1390", (await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(connStr, "DELETE FROM public.driver_payroll_supplements WHERE supplement_id=@id;", ("id", supId)))).SqlState);

        // incident_updates UPDATE (even no-op) and DELETE fail P1392.
        var customerId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.customers(customer_code,customer_name,customer_type,phone,email,email_verified_at) VALUES ('CIMM','Khách IMM','INDIVIDUAL','0901910002','cimm@example.invalid',@t) RETURNING customer_id;",
            ("t", now));
        var immContractId = await SeedActiveContractAsync(connStr, adminId, customerId, now, "W2IMM");
        await ExecAsync(connStr,
            "INSERT INTO public.payment_transactions(contract_id,purpose,provider,merchant_reference,provider_reference,gateway_created_at,gateway_expires_at,gateway_ip,payment_url,status,expected_amount,paid_amount,amount_comparison_status,paid_at,created_at,updated_at) VALUES (@c,'DEPOSIT','VNPAY_SANDBOX','W2IMMREF','VNPW2IMM',@gc,@ge,'127.0.0.1','https://example.invalid/pay','SUCCESS',300000,300000,'EXACT',@t,@t,@t);",
            ("c", immContractId), ("gc", now.AddMinutes(-5)), ("ge", now.AddMinutes(10)), ("t", now));
        var reqId = await ExecScalarLongAsync(connStr,
            "SELECT request_id FROM public.contracts WHERE contract_id=@c;",
            ("c", immContractId));
        var immPickup = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.request_stops(request_id,stop_type,sequence_number,handling_provider,contact_name,contact_phone,address,latitude,longitude,location_confirmed_at) VALUES (@r,'PICKUP',1,'CUSTOMER','Sender IMM','0901910010','123 Pickup St, HCMC',10.77,106.69,@t) RETURNING request_stop_id;",
            ("r", reqId), ("t", now));
        var immDelivery = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.request_stops(request_id,stop_type,sequence_number,handling_provider,contact_name,contact_phone,address,latitude,longitude,location_confirmed_at) VALUES (@r,'DELIVERY',2,'CUSTOMER','Receiver IMM','0901910011','456 Delivery St, HCMC',10.78,106.70,@t) RETURNING request_stop_id;",
            ("r", reqId), ("t", now));
        await ExecAsync(connStr,
            "INSERT INTO public.cargo_lots(request_id,pickup_stop_id,delivery_stop_id,cargo_code,cargo_name,quantity,unit,weight_kg,volume_m3) VALUES (@r,@p,@d,'LOT-IMM','Goods',1,'BOX',10,NULL);",
            ("r", reqId), ("p", immPickup), ("d", immDelivery));
        await ExecAsync(connStr,
            "UPDATE public.transport_requests SET status='READY_FOR_DISPATCH' WHERE request_id=@r;",
            ("r", reqId));
        var tripId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.trips(trip_code,request_id,status,planned_start_at) VALUES ('TRP-IMM',@r,'WAITING_ASSIGNMENT',@t) RETURNING trip_id;",
            ("r", reqId), ("t", now.AddDays(1)));
        var incId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.incidents(trip_id,reported_by_account_id,incident_type,severity,status,description) VALUES (@tr,@a,'OTHER','LOW','OPEN','Incident W2') RETURNING incident_id;",
            ("tr", tripId), ("a", adminId));
        var updId = await ExecScalarLongAsync(connStr,
            "INSERT INTO public.incident_updates(incident_id,author_account_id,request_id,description) VALUES (@i,@a,@rid,'Update W2') RETURNING incident_update_id;",
            ("i", incId), ("a", adminId), ("rid", Guid.NewGuid()));
        Assert.Equal("P1392", (await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(connStr, "UPDATE public.incident_updates SET description=description WHERE incident_update_id=@id;", ("id", updId)))).SqlState);
        Assert.Equal("P1392", (await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(connStr, "DELETE FROM public.incident_updates WHERE incident_update_id=@id;", ("id", updId)))).SqlState);
    }

    [DbUpFact]
    public async Task All_wave2_indexes_are_valid_ready_and_match_expected_definitions()
    {
        using var owned = new DatabaseMigrationTests.OwnedDatabase();
        owned.Run(new MigrationCatalog(), MigrationOperation.Bootstrap);

        var expected = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["ux_staff_profiles_code_lower"] = ["UNIQUE INDEX", "ON public.staff_profiles", "lower((staff_code)::text)"],
            ["ix_direct_assignment_outbox_ready"] = ["ON public.direct_assignment_outbox", "(next_attempt_at, assignment_id)", "WHERE (published_at IS NULL)"],
            ["ix_direct_assignment_outbox_published"] = ["ON public.direct_assignment_outbox", "(published_at)", "WHERE (published_at IS NOT NULL)"],
            ["ix_audit_logs_created_desc"] = ["ON public.audit_logs", "(created_at DESC, audit_log_id DESC)"],
            ["ix_notifications_account_created_desc"] = ["ON public.notifications", "(account_id, created_at DESC, notification_id DESC)"],
            ["ix_payments_exact_success_paid_at"] = ["ON public.payment_transactions", "(paid_at DESC)", "'SUCCESS'", "'EXACT'"],
            ["ix_payments_pending_deposit_expires"] = ["ON public.payment_transactions", "(gateway_expires_at, contract_id)", "'DEPOSIT'", "'PENDING'", "contract_id IS NOT NULL"],
            ["ix_trips_status_planned_start"] = ["ON public.trips", "(status, planned_start_at)"],
            ["ix_trips_failed_at"] = ["ON public.trips", "(failed_at)", "'FAILED'"],
            ["ix_trip_assignments_trip_assigned"] = ["ON public.trip_assignments", "(trip_id, assigned_at DESC, trip_assignment_id DESC)"],
            ["ix_incidents_status_reported"] = ["ON public.incidents", "(status, reported_at DESC, incident_id DESC)"],
            ["ix_incidents_related_driver"] = ["ON public.incidents", "(related_driver_id, reported_at DESC)", "WHERE (related_driver_id IS NOT NULL)"],
            ["ix_transport_requests_parent"] = ["ON public.transport_requests", "(parent_request_id)", "WHERE (parent_request_id IS NOT NULL)"],
            ["ix_transport_requests_status_created"] = ["ON public.transport_requests", "(status, created_at DESC)", "WHERE (deleted_at IS NULL)"],
            ["ix_driver_payroll_statements_month_status"] = ["ON public.driver_payroll_statements", "(month_start, status)"],
            ["ix_cargo_lots_origin"] = ["ON public.cargo_lots", "(origin_cargo_lot_id)", "WHERE (origin_cargo_lot_id IS NOT NULL)"],
            ["ix_stop_cargo_results_lot"] = ["ON public.stop_cargo_results", "(cargo_lot_id, trip_stop_id)"]
        };

        await using var conn = new NpgsqlConnection(owned.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT c.relname, i.indisvalid, i.indisready, pg_get_indexdef(i.indexrelid)
            FROM pg_index i
            JOIN pg_class c ON c.oid = i.indexrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'public' AND c.relname = ANY(@names);
            """, conn);
        cmd.Parameters.AddWithValue("names", expected.Keys.ToArray());

        var found = new Dictionary<string, (bool Valid, bool Ready, string Def)>(StringComparer.Ordinal);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            found[reader.GetString(0)] = (reader.GetBoolean(1), reader.GetBoolean(2), reader.GetString(3));
        }

        Assert.Equal(expected.Count, found.Count);
        foreach (var (name, fragments) in expected)
        {
            Assert.True(found.TryGetValue(name, out var info), $"Missing index {name}");
            Assert.True(info.Valid, $"Index {name} is not valid");
            Assert.True(info.Ready, $"Index {name} is not ready");
            foreach (var fragment in fragments)
            {
                Assert.Contains(fragment, info.Def, StringComparison.Ordinal);
            }
        }
    }
}
