using System.Text.RegularExpressions;
using Logistics.IntegrationTests.Support;
using Npgsql;

namespace Logistics.IntegrationTests.Quotations;

public sealed class Log25UpgradeFactAttribute : FactAttribute
{
    public Log25UpgradeFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LOGISTICS_LOG25_UPGRADE_DATABASE"))
            || Environment.GetEnvironmentVariable("LOGISTICS_LOG25_ALLOW_WRITE_TESTS") != "YES")
            Skip = "Requires a separately created EMPTY test_log25_upgrade_* DB and explicit write opt-in. Never reuses workflow/manual DB.";
    }
}

// Opt-in only. This test APPLIES DDL in an empty, dedicated upgrade DB when the
// operator explicitly selects it. It never creates/drops a DB or cleans existing data.
[Collection(PostgreSqlCollection.Name)]
public sealed class QuotationPostgreSqlUpgradeTests
{
    [Log25UpgradeFact]
    public async Task Legacy_fixture_survives_final_manifest_and_incompatible_money_stops_without_rewrite()
    {
        var settings = QuotationTestDatabaseGuard.Validate(Environment.GetEnvironmentVariable("LOGISTICS_LOG25_UPGRADE_DATABASE"));
        if (!Regex.IsMatch(settings.Database!, @"\Atest_log25_upgrade_[a-z0-9][a-z0-9_]*\z") || settings.Username != "log25_runner")
            throw new InvalidOperationException("Use a separate empty test_log25_upgrade_* DB as log25_runner.");
        await using var connection = new NpgsqlConnection(settings.ConnectionString);
        await connection.OpenAsync();
        async Task Identity()
        {
            await using var cmd = new NpgsqlCommand("SELECT current_database()", connection);
            QuotationTestDatabaseGuard.VerifyConnectedDatabase(settings.Database!, (string?)await cmd.ExecuteScalarAsync());
            cmd.CommandText = "SELECT current_setting('server_version_num')::int/10000";
            Assert.Equal(18, (int)(await cmd.ExecuteScalarAsync())!);
        }
        async Task<object?> Scalar(string sql, NpgsqlTransaction? tx = null)
        {
            await using var cmd = new NpgsqlCommand(sql, connection, tx); return await cmd.ExecuteScalarAsync();
        }
        await Identity();
        Assert.Equal(0L, (long)(await Scalar("SELECT count(*) FROM pg_tables WHERE schemaname='public'"))!);
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName,"database","reference","logistics_schema_reference.sql"))) root=root.Parent;
        Assert.NotNull(root);
        async Task Apply(string relative)
        {
            await Identity(); // Before every migration, never application configuration fallback.
            var sql=await File.ReadAllTextAsync(Path.Combine(root!.FullName,relative));
            // Only psql restrict markers from the checked-in baseline are removed.
            sql=Regex.Replace(sql,@"(?m)^\\(?:un)?restrict[^\r\n]*\r?$","");
            // Legacy wrappers are lifted into this caller-owned transaction; function/DO
            // BEGIN blocks (without a semicolon) are retained verbatim.
            sql=Regex.Replace(sql,@"(?im)^\s*(?:BEGIN|COMMIT)\s*;[ \t]*\r?$","");
            await using var tx=await connection.BeginTransactionAsync();
            await using var cmd=new NpgsqlCommand(sql,connection,tx) {CommandTimeout=120};
            await cmd.ExecuteNonQueryAsync(); await tx.CommitAsync();
        }
        await Apply("database/reference/logistics_schema_reference.sql");
        await Scalar("SET check_function_bodies=true");
        foreach(var name in new[] {"20261006_log17_gps_realtime_outbox.sql","20261006_log17_offer_realtime_outbox.sql",
            "LOG-20_customer_code_sequence.sql","LOG-21_request_stop_location_confirmation.sql",
            "20261017_log23_weekly_schedule.sql","20261018_request_review_soft_delete.sql"})
            await Apply("database/migrations/"+name);

        // Synthetic legacy data using a real pricing-rule row, never a fake rule in a product flow.
        await Identity();
        var customer=(long)(await Scalar("INSERT INTO public.customers(customer_code,customer_name,customer_type,phone,email,email_verified_at) VALUES ('Q25-UPGRADE','Synthetic upgrade fixture','INDIVIDUAL','0901234567','upgrade@example.invalid',CURRENT_TIMESTAMP) RETURNING customer_id"))!;
        var request=(long)(await Scalar($"INSERT INTO public.transport_requests(request_code,customer_id,source_type,status,approved_at) VALUES ('Q25-UPGRADE',{customer},'MANUAL','APPROVED',CURRENT_TIMESTAMP) RETURNING request_id"))!;
        var pricing=(long)(await Scalar("INSERT INTO public.pricing_rules(rule_code,price_per_kg,effective_from) VALUES ('Q25-UPGRADE',800,CURRENT_TIMESTAMP) RETURNING pricing_rule_id"))!;
        var quote=(long)(await Scalar($"INSERT INTO public.quotations(quotation_number,request_id,pricing_rule_id,version_number,subtotal_amount,total_amount,valid_until) VALUES ('QUO-UPGRADE',{request},{pricing},1,100,100,CURRENT_TIMESTAMP+interval '7 days') RETURNING quotation_id"))!;
        await Scalar($"INSERT INTO public.quotation_charge_items(quotation_id,charge_type,description,quantity,unit_price,amount,sequence_number) VALUES ({quote},'ADJUSTMENT','Synthetic legacy fee',0.125,800,100,1)");
        await Scalar($"UPDATE public.quotations SET status='ACCEPTED' WHERE quotation_id={quote}");
        await Scalar($"""
            INSERT INTO public.contracts(contract_number,request_id,quotation_id,version_number,customer_snapshot,total_amount,deposit_percentage,deposit_amount,remaining_amount)
            SELECT 'Q25-UPGRADE',request_id,quotation_id,1,jsonb_build_object('fixture',true),100,30,30,70
            FROM public.quotations WHERE quotation_id={quote}
            """);
        // Synthetic FK history only, no provider call or payment success is fabricated.
        await Identity();
        var contract=(long)(await Scalar("SELECT contract_id FROM public.contracts WHERE contract_number='Q25-UPGRADE'"))!;
        await Scalar($"INSERT INTO public.payment_transactions(contract_id,purpose,expected_amount) VALUES ({contract},'DEPOSIT',30)");
        var mail=(long)(await Scalar($"INSERT INTO public.email_delivery_logs(customer_id,email_type,recipient_email,template_name,related_entity_type,related_entity_id) VALUES ({customer},'QUOTATION','upgrade@example.invalid','synthetic-upgrade','QUOTATION',{quote}) RETURNING email_delivery_log_id"))!;
        await Scalar($"INSERT INTO public.email_action_tokens(email_delivery_log_id,scope,related_entity_id,recipient_email,token_hash,expires_at) VALUES ({mail},'QUOTATION',{quote},'upgrade@example.invalid',repeat('a',64),CURRENT_TIMESTAMP+interval '7 days')");
        await Scalar($"INSERT INTO public.audit_logs(actor_type,action,entity_type,entity_id,description) VALUES ('SYSTEM','SYNTHETIC_UPGRADE_FIXTURE','CONTRACT',{contract},'Synthetic migration history fixture; no external transaction')");
        var fingerprintSql="""
            SELECT jsonb_build_object('quote',(SELECT jsonb_build_array(quotation_id,quotation_number,pricing_rule_id,version_number,status,subtotal_amount,total_amount,row_version) FROM public.quotations),
              'line',(SELECT to_jsonb(l) FROM public.quotation_charge_items l),
              'payments',(SELECT jsonb_agg(to_jsonb(p)) FROM public.payment_transactions p),
              'tokens',(SELECT jsonb_agg(to_jsonb(t)) FROM public.email_action_tokens t),
              'audit',(SELECT jsonb_agg(to_jsonb(a)) FROM public.audit_logs a),
              'contract',(SELECT jsonb_build_array(contract_id,quotation_id,status,total_amount,deposit_percentage,deposit_amount,remaining_amount,customer_snapshot,row_version) FROM public.contracts))::text
            """;
        var before=(string)(await Scalar(fingerprintSql))!;

        // A fractional legacy draft is created only inside a rolled-back test transaction.
        await Identity();
        await using(var tx=await connection.BeginTransactionAsync())
        {
            var bad=(long)(await Scalar($"INSERT INTO public.quotations(quotation_number,request_id,pricing_rule_id,version_number,subtotal_amount,total_amount,valid_until) VALUES ('QUO-UPGRADE-BAD',{request},{pricing},2,12.5,12.5,CURRENT_TIMESTAMP+interval '7 days') RETURNING quotation_id",tx))!;
            await Scalar($"INSERT INTO public.quotation_charge_items(quotation_id,charge_type,description,quantity,unit_price,amount,sequence_number) VALUES ({bad},'ADJUSTMENT','Fractional legacy fixture',0.125,100,12.5,1)",tx);
            var sql=await File.ReadAllTextAsync(Path.Combine(root!.FullName,"database/migrations/20261029_120001_LOG-25_manual_quotation_and_contracts.sql"));
            await using var cmd=new NpgsqlCommand(sql,connection,tx);
            var error=await Assert.ThrowsAsync<PostgresException>(()=>cmd.ExecuteNonQueryAsync());
            Assert.Contains("Legacy quotation money requires review",error.MessageText);
            await tx.RollbackAsync();
        }
        Assert.Equal(before,(string)(await Scalar(fingerprintSql))!);
        await Apply("database/migrations/20261029_120001_LOG-25_manual_quotation_and_contracts.sql");
        Assert.Equal(before,(string)(await Scalar(fingerprintSql))!);
        Assert.Equal(0L,(long)(await Scalar("SELECT count(*) FROM public.current_contracts"))!);
        Assert.Equal(0L,(long)(await Scalar("SELECT count(*) FROM public.contract_snapshots"))!);
        Assert.Equal(0L,(long)(await Scalar("SELECT count(*) FROM public.contract_signing_records"))!);
        Assert.Equal(0L,(long)(await Scalar("SELECT count(*) FROM public.contracts WHERE deposit_due_at IS NOT NULL"))!);
    }
}
