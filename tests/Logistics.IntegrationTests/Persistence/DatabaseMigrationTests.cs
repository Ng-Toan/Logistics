using System.Diagnostics;
using Logistics.Infrastructure.Persistence.Migrations;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Logistics.IntegrationTests.Persistence;

public sealed class DbUpFactAttribute : FactAttribute
{
    public DbUpFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LOGISTICS_DBUP_TEST_DATABASE")))
            Skip = "Set LOGISTICS_DBUP_TEST_DATABASE to a disposable test_dbup_* database/server; never use an application database.";
    }
}

public sealed class DatabaseMigrationTests
{
    // Legacy adoption tests exercise precisely the released baseline, independently
    // of forward migrations shipped later. Full-catalog tests below cover LOG-25.
    private static MigrationCatalog LegacyCatalog()
    {
        var packaged = new MigrationCatalog();
        return new([packaged.Scripts[0]], packaged.ExpectedLegacySchemaHash);
    }

    [DbUpFact]
    public void FullCatalogCanVerifyAndAdoptOnlyLegacyThenUpgradeButNeverAdoptsManualLog25()
    {
        using var db = new OwnedDatabase();
        var catalog = new MigrationCatalog();
        db.Run(LegacyCatalog(), MigrationOperation.Bootstrap);
        db.Execute("DROP SCHEMA logistics_migrations CASCADE");
        var verified = db.Run(catalog, MigrationOperation.VerifyLegacy);
        Assert.Equal(MigrationCatalog.Log25Name, verified.Pending[0]);
        Assert.Equal(MigrationCatalog.Log26Name, verified.Pending[1]);
        db.Run(catalog, MigrationOperation.AdoptLegacy, verified.VerificationToken);
        var log25 = Assert.Single(catalog.Scripts, s => s.Name == MigrationCatalog.Log25Name);
        db.Execute("BEGIN;\n" + log25.Sql + "\nCOMMIT;"); // Emulate manual application in this owned DB only.
        foreach (var operation in new[] { MigrationOperation.Status, MigrationOperation.Migrate })
            Assert.Contains("Unjournaled LOG-25", Assert.Throws<MigrationValidationException>(() => db.Run(catalog, operation)).Message);
        Assert.Throws<MigrationValidationException>(() => db.Run(catalog, MigrationOperation.AdoptLegacy, verified.VerificationToken));
        Assert.Equal(1L, db.Scalar("SELECT count(*) FROM logistics_migrations.history"));
        Assert.Equal(59L, db.Scalar("SELECT count(*) FROM pg_tables WHERE schemaname='public'"));
    }

    [DbUpFact]
    public void FullCatalogBootstrapsLog25ExactlyOnceAndPreservesJournalIdentity()
    {
        using var db = new OwnedDatabase();
        var catalog = new MigrationCatalog();
        db.Run(catalog, MigrationOperation.Bootstrap);
        Assert.Equal(84L, db.Scalar("SELECT count(*) FROM pg_tables WHERE schemaname='public'"));
        Assert.Equal((long)catalog.Scripts.Count, db.Scalar("SELECT count(*) FROM logistics_migrations.history"));
        Assert.Equal(MigrationCatalog.Log25Name, db.Scalar("SELECT script_name FROM logistics_migrations.history WHERE ordinal=1"));
        Assert.Equal(MigrationCatalog.Log25Sha256, db.Scalar("SELECT sha256 FROM logistics_migrations.history WHERE ordinal=1"));
        var before = db.Scalar("SELECT applied_at::text FROM logistics_migrations.history WHERE ordinal=1");
        Assert.Empty(db.Run(catalog, MigrationOperation.Status).Pending);
        Assert.Empty(db.Run(catalog, MigrationOperation.Migrate).Pending);
        Assert.Equal(before, db.Scalar("SELECT applied_at::text FROM logistics_migrations.history WHERE ordinal=1"));
    }

    [DbUpFact]
    public void Log29DistinguishesExistingReleasedDocumentsFromDraftsWithoutCreatingReviewHistory()
    {
        using var db = new OwnedDatabase();
        var catalog = new MigrationCatalog();
        var log29 = Assert.Single(catalog.Scripts, script => script.Name == "20261117_025046_LOG_29_staff_workflow.sql");
        db.Run(new MigrationCatalog(catalog.Scripts.TakeWhile(s => s.Name != log29.Name), catalog.ExpectedLegacySchemaHash),
            MigrationOperation.Bootstrap);
        db.Execute("""
            INSERT INTO public.customers(customer_code,customer_name,customer_type,phone,email,email_verified_at)
                VALUES ('LOG29-LEGACY','Synthetic upgrade customer','INDIVIDUAL','0901234567','upgrade@example.invalid',CURRENT_TIMESTAMP);
            INSERT INTO public.transport_requests(request_code,customer_id,source_type,status,approved_at)
                SELECT 'LOG29-LEGACY',customer_id,'MANUAL','APPROVED',CURRENT_TIMESTAMP FROM public.customers WHERE customer_code='LOG29-LEGACY';
            INSERT INTO public.quotations(quotation_number,request_id,version_number,subtotal_amount,total_amount,valid_until)
                SELECT 'LOG29-RELEASED',request_id,1,100,100,CURRENT_TIMESTAMP+interval '7 days' FROM public.transport_requests WHERE request_code='LOG29-LEGACY'
                UNION ALL
                SELECT 'LOG29-DRAFT',request_id,2,100,100,CURRENT_TIMESTAMP+interval '7 days' FROM public.transport_requests WHERE request_code='LOG29-LEGACY';
            UPDATE public.quotations SET status='ACCEPTED' WHERE quotation_number='LOG29-RELEASED';
            INSERT INTO public.contracts(contract_number,request_id,quotation_id,version_number,status,customer_snapshot,
                total_amount,deposit_percentage,deposit_amount,remaining_amount)
                SELECT 'LOG29-LEGACY',request_id,quotation_id,1,'PENDING_CONFIRMATION',jsonb_build_object('fixture',true),100,30,30,70
                FROM public.quotations WHERE quotation_number='LOG29-RELEASED';
            """);
        var version = db.Scalar("SELECT row_version FROM public.quotations WHERE quotation_number='LOG29-RELEASED'");

        Assert.Equal(catalog.Scripts.SkipWhile(s => s.Name != log29.Name).Select(s => s.Name), db.Run(catalog, MigrationOperation.Status).Pending);
        db.Run(catalog, MigrationOperation.Migrate);
        Assert.Equal(version, db.Scalar("SELECT row_version FROM public.quotations WHERE quotation_number='LOG29-RELEASED'"));
        Assert.Equal(true, db.Scalar("SELECT internal_review_legacy_release AND status='ACCEPTED' FROM public.quotations WHERE quotation_number='LOG29-RELEASED'"));
        Assert.Equal(false, db.Scalar("SELECT internal_review_legacy_release FROM public.quotations WHERE quotation_number='LOG29-DRAFT'"));
        Assert.Equal(2L, db.Scalar("""
            SELECT count(*) FROM public.quotations
            WHERE created_by_account_id IS NULL AND internal_review_status='NOT_SUBMITTED'
              AND internal_review_submitted_by IS NULL AND internal_review_decided_by IS NULL
            """));
        Assert.Equal(true, db.Scalar("""
            SELECT internal_review_legacy_release AND status='PENDING_CONFIRMATION'
                AND internal_review_status='NOT_SUBMITTED' AND created_by_account_id IS NULL
                AND internal_review_submitted_by IS NULL AND internal_review_decided_by IS NULL
            FROM public.contracts WHERE contract_number='LOG29-LEGACY'
            """));
        Assert.Equal(0L, db.Scalar("SELECT count(*) FROM public.audit_logs"));
        Assert.Empty(db.Run(catalog, MigrationOperation.Migrate).Pending);
    }

    [DbUpFact]
    public void JournaledLegacyUpgradesToLog25ButManualOrPartialApplicationIsNeverReplayedOrAdopted()
    {
        using var db = new OwnedDatabase();
        var catalog = new MigrationCatalog();
        db.Run(LegacyCatalog(), MigrationOperation.Bootstrap);
        Assert.Equal(MigrationCatalog.Log25Name, db.Run(catalog, MigrationOperation.Status).Pending[0]);
        db.Execute("CREATE TABLE public.contract_snapshots(synthetic_partial_application integer)");
        foreach (var operation in new[] { MigrationOperation.Status, MigrationOperation.Migrate })
            Assert.Contains("Unjournaled LOG-25", Assert.Throws<MigrationValidationException>(() => db.Run(catalog, operation)).Message);
        Assert.Equal(1L, db.Scalar("SELECT count(*) FROM logistics_migrations.history"));
        Assert.Equal(true, db.Scalar("SELECT to_regclass('public.quotation_email_outbox') IS NULL"));
        db.Execute("DROP TABLE public.contract_snapshots"); // This test's own synthetic marker only.
        db.Run(catalog, MigrationOperation.Migrate);
        Assert.Equal((long)catalog.Scripts.Count, db.Scalar("SELECT count(*) FROM logistics_migrations.history"));
    }

    [DbUpFact]
    public void ManuallyAppliedLog25WithoutAnyJournalNeedsReviewAndCannotUseLegacyAdoption()
    {
        using var db = new OwnedDatabase();
        var catalog = new MigrationCatalog();
        db.Run(catalog, MigrationOperation.Bootstrap);
        db.Execute("DROP SCHEMA logistics_migrations CASCADE"); // Owned disposable fixture, emulate manual SQL history.
        Assert.Equal("NeedsLegacyVerification", db.Run(catalog, MigrationOperation.Status).State);
        foreach (var operation in new[] { MigrationOperation.Migrate, MigrationOperation.VerifyLegacy, MigrationOperation.AdoptLegacy })
            Assert.Throws<MigrationValidationException>(() => db.Run(catalog, operation));
        Assert.Equal(true, db.Scalar("SELECT to_regclass('logistics_migrations.history') IS NULL"));
        Assert.Equal(84L, db.Scalar("SELECT count(*) FROM pg_tables WHERE schemaname='public'"));
    }

    [DbUpFact]
    public void BootstrapFailureRollsBackSchemaAndJournalTogether()
    {
        using var db = new OwnedDatabase();
        const string sql = "CREATE TABLE public.dbup_bootstrap_failure(id integer); SELECT 1/0;";
        var broken = new MigrationCatalog([new MigrationScript(MigrationCatalog.LegacyName, sql, MigrationCatalog.Hash(sql))], "unused");
        Assert.Throws<MigrationValidationException>(() => db.Run(broken, MigrationOperation.Bootstrap));
        Assert.Equal(true, db.Scalar("SELECT to_regclass('public.dbup_bootstrap_failure') IS NULL AND to_regclass('logistics_migrations.history') IS NULL"));
        Assert.Equal("EmptyNeedsBootstrap", db.Run(LegacyCatalog(), MigrationOperation.Status).State);
    }

    [DbUpFact]
    public void BootstrapReplayAndAppendUseOneHistoryWithoutSeed()
    {
        using var db = new OwnedDatabase();
        var catalog = LegacyCatalog();
        Assert.Equal("EmptyNeedsBootstrap", db.Run(catalog, MigrationOperation.Status).State);
        Assert.Equal(0L, db.Scalar("SELECT count(*) FROM pg_namespace WHERE nspname='logistics_migrations'"));
        Assert.Throws<MigrationValidationException>(() => db.Run(catalog, MigrationOperation.Migrate));
        db.Run(catalog, MigrationOperation.Bootstrap);
        Assert.Equal(49L, db.Scalar("SELECT count(*) FROM pg_tables WHERE schemaname='public'"));
        Assert.Equal(0L, db.Scalar("SELECT count(*) FROM public.accounts"));
        Assert.Equal(0L, db.Scalar("SELECT count(*) FROM public.vehicle_types"));
        var before = db.Scalar("SELECT applied_at::text FROM logistics_migrations.history WHERE ordinal=0");
        Assert.Empty(db.Run(catalog, MigrationOperation.Migrate).Pending);
        Assert.Equal(before, db.Scalar("SELECT applied_at::text FROM logistics_migrations.history WHERE ordinal=0"));
        var next = Append(catalog, "20261022_100001_LOG_55_append.sql", "CREATE TABLE public.dbup_append(id integer PRIMARY KEY);");
        Assert.Single(db.Run(next, MigrationOperation.Status).Pending);
        db.Run(next, MigrationOperation.Migrate);
        Assert.Equal(2L, db.Scalar("SELECT count(*) FROM logistics_migrations.history"));
        Assert.Empty(db.Run(next, MigrationOperation.Status).Pending);
    }

    [DbUpFact]
    public void FailedSqlAndFailedJournalRollBackDdlAndDoNotLeakSensitiveErrors()
    {
        using var db = new OwnedDatabase();
        var catalog = LegacyCatalog();
        db.Run(catalog, MigrationOperation.Bootstrap);
        var broken = Append(catalog, "20261022_100001_LOG_55_failure.sql",
            "CREATE TABLE public.dbup_failed(id integer); DO $$ BEGIN RAISE EXCEPTION 'SYNTHETIC_SECRET_DO_NOT_LOG'; END $$;");
        var error = Assert.Throws<MigrationValidationException>(() => db.Run(broken, MigrationOperation.Migrate));
        Assert.Contains("P0001", error.Message);
        Assert.DoesNotContain("SYNTHETIC_SECRET", error.ToString());
        Assert.Equal(true, db.Scalar("SELECT to_regclass('public.dbup_failed') IS NULL"));
        Assert.Equal(1L, db.Scalar("SELECT count(*) FROM logistics_migrations.history"));
        // A failure after SQL but during DbUp's journal INSERT must roll the SQL back too.
        db.Execute("ALTER TABLE logistics_migrations.history ADD CONSTRAINT test_reject_new CHECK (ordinal=0)");
        var valid = Append(catalog, "20261022_100001_LOG_55_failure.sql", "CREATE TABLE public.dbup_failed(id integer);");
        Assert.Throws<MigrationValidationException>(() => db.Run(valid, MigrationOperation.Migrate));
        Assert.Equal(true, db.Scalar("SELECT to_regclass('public.dbup_failed') IS NULL"));
        db.Execute("ALTER TABLE logistics_migrations.history DROP CONSTRAINT test_reject_new");
        db.Run(valid, MigrationOperation.Migrate);
        Assert.Equal(2L, db.Scalar("SELECT count(*) FROM logistics_migrations.history"));
    }

    [DbUpFact]
    public void ChecksumsUnknownHistoryAndBackInsertionFailBeforeApplyingSql()
    {
        using var db = new OwnedDatabase();
        var catalog = LegacyCatalog();
        db.Run(catalog, MigrationOperation.Bootstrap);
        var one = Append(catalog, "20261022_100002_LOG_55_one.sql", "CREATE TABLE public.dbup_one(id integer);");
        db.Run(one, MigrationOperation.Migrate);
        var changed = Append(catalog, "20261022_100002_LOG_55_one.sql", "CREATE TABLE public.dbup_one(id bigint);");
        Assert.Throws<MigrationValidationException>(() => db.Run(changed, MigrationOperation.Status));
        var renamed = Append(catalog, "20261022_100002_LOG_55_one_renamed.sql", one.Scripts[1].Sql);
        Assert.Throws<MigrationValidationException>(() => db.Run(renamed, MigrationOperation.Migrate));
        var inserted = Append(Append(catalog, "20261022_100001_LOG_55_inserted.sql", "SELECT 1;"), one.Scripts[1].Name, one.Scripts[1].Sql);
        Assert.Throws<MigrationValidationException>(() => db.Run(inserted, MigrationOperation.Migrate));
        Assert.Throws<MigrationValidationException>(() => db.Run(catalog, MigrationOperation.Migrate));
        Assert.Equal(2L, db.Scalar("SELECT count(*) FROM logistics_migrations.history"));
    }

    [DbUpFact]
    public void UnjournaledLegacyRequiresFullVerificationAndExplicitTokenBeforeUpgrade()
    {
        using var db = new OwnedDatabase();
        var catalog = LegacyCatalog();
        db.Run(catalog, MigrationOperation.Bootstrap);
        db.Execute("DROP SCHEMA logistics_migrations CASCADE"); // Owned fixture only: emulate manual SQL history.
        Assert.Equal("NeedsLegacyVerification", db.Run(catalog, MigrationOperation.Status).State);
        Assert.Throws<MigrationValidationException>(() => db.Run(catalog, MigrationOperation.Migrate));
        Assert.Throws<MigrationValidationException>(() => db.Run(catalog, MigrationOperation.Bootstrap));
        // psql preserves CRLF inside stored function bodies from Windows checkouts.
        // Normalize line endings before JSON serialization/fingerprinting, without ignoring SQL changes.
        var definitions = (string)db.Scalar("SELECT string_agg(pg_get_functiondef(oid),E';\n') || ';' FROM pg_proc WHERE pronamespace='public'::regnamespace AND prokind='f'")!;
        db.Execute(definitions.Replace("\n", "\r\n"));
        var verification = db.Run(catalog, MigrationOperation.VerifyLegacy);
        Assert.NotNull(verification.VerificationToken);
        Assert.Equal(0L, db.Scalar("SELECT count(*) FROM pg_namespace WHERE nspname='logistics_migrations'"));
        Assert.Throws<MigrationValidationException>(() => db.Run(catalog, MigrationOperation.AdoptLegacy));
        db.Execute("ALTER TABLE public.customers ADD COLUMN synthetic_drift integer");
        Assert.Throws<MigrationValidationException>(() => db.Run(catalog, MigrationOperation.AdoptLegacy, verification.VerificationToken));
        db.Execute("ALTER TABLE public.customers DROP COLUMN synthetic_drift");
        db.Run(catalog, MigrationOperation.AdoptLegacy, verification.VerificationToken);
        Assert.Equal("adopted", db.Scalar("SELECT origin FROM logistics_migrations.history"));
        var next = Append(catalog, "20261022_100001_LOG_55_after_adoption.sql", "CREATE TABLE public.dbup_adopted(id integer);");
        db.Run(next, MigrationOperation.Migrate);
        Assert.Equal(2L, db.Scalar("SELECT count(*) FROM logistics_migrations.history"));
    }

    [DbUpFact]
    public async Task ConcurrentConnectionsSerializeTheWholeRunAndTimeoutWithoutWrites()
    {
        using var db = new OwnedDatabase();
        var catalog = LegacyCatalog();
        db.Run(catalog, MigrationOperation.Bootstrap);
        var next = Append(catalog, "20261022_100001_LOG_55_concurrent.sql",
            "CREATE TABLE public.dbup_concurrent(id integer); SELECT pg_sleep(2);");
        var applying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Task.Run(() => new DatabaseMigrationRunner(next).Run(db.Configuration(), MigrationOperation.Migrate,
            message => { if (message.StartsWith("Applying ", StringComparison.Ordinal)) applying.TrySetResult(); }));
        await applying.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var clock = Stopwatch.StartNew();
        var second = Task.Run(() => db.Run(next, MigrationOperation.Migrate));
        await Task.WhenAll(first, second);
        Assert.True(clock.Elapsed >= TimeSpan.FromSeconds(1), "Second connection must wait while first script holds the lock.");
        Assert.Equal(2L, db.Scalar("SELECT count(*) FROM logistics_migrations.history"));
        using var blocker = new NpgsqlConnection(db.ConnectionString);
        blocker.Open();
        using (var command = new NpgsqlCommand($"SELECT pg_advisory_lock({DatabaseMigrationRunner.AdvisoryLockKey})", blocker)) command.ExecuteNonQuery();
        var config = db.Configuration();
        config["Migrations:LockTimeoutSeconds"] = "1";
        Assert.Contains("lock timeout", Assert.Throws<MigrationValidationException>(() => new DatabaseMigrationRunner(next).Run(config, MigrationOperation.Migrate)).Message);
        blocker.Close();
        Assert.Empty(db.Run(next, MigrationOperation.Migrate).Pending);
    }

    [DbUpFact]
    public async Task TerminatingTheMigrationSessionRollsBackAndReleasesTheLock()
    {
        using var db = new OwnedDatabase();
        var catalog = LegacyCatalog();
        db.Run(catalog, MigrationOperation.Bootstrap);
        var next = Append(catalog, "20261022_100001_LOG_55_crash.sql",
            "CREATE TABLE public.dbup_crash(id integer); SELECT pg_sleep(20);");
        var running = Task.Run(() => Assert.Throws<MigrationValidationException>(() => db.Run(next, MigrationOperation.Migrate)));
        var killed = false;
        for (var i = 0; i < 100 && !killed; i++)
        {
            // Exact owned database only; never target an application session.
            killed = (bool)db.Scalar("SELECT COALESCE(bool_or(pg_terminate_backend(pid)),false) FROM pg_stat_activity WHERE datname=current_database() AND pid<>pg_backend_pid() AND wait_event='PgSleep'")!;
            if (!killed) await Task.Delay(100);
        }
        Assert.True(killed);
        await running.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(true, db.Scalar("SELECT to_regclass('public.dbup_crash') IS NULL"));
        Assert.Equal(1L, db.Scalar("SELECT count(*) FROM logistics_migrations.history"));
        Assert.Single(db.Run(next, MigrationOperation.Status).Pending);
    }

    internal static MigrationCatalog Append(MigrationCatalog catalog, string name, string sql) =>
        new(catalog.Scripts.Append(new MigrationScript(name, sql, MigrationCatalog.Hash(sql))), catalog.ExpectedLegacySchemaHash);

    internal sealed class OwnedDatabase : IDisposable
    {
        private readonly string admin;
        private readonly string name;
        public string ConnectionString { get; }

        public OwnedDatabase(string prefix = "test_dbup_")
        {
            if (prefix is not ("test_dbup_" or "test_log25_"))
                throw new InvalidOperationException("Only automated disposable test DB prefixes are allowed.");
            name = prefix + Guid.NewGuid().ToString("N");
            var source = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("LOGISTICS_DBUP_TEST_DATABASE")) { Pooling = false };
            if (source.Database?.StartsWith("test_dbup_", StringComparison.Ordinal) != true)
                throw new InvalidOperationException("DbUp integration tests require a dedicated test_dbup_* server/database.");
            using (var check = new NpgsqlConnection(source.ConnectionString))
            {
                check.Open();
                using var identity = new NpgsqlCommand("SELECT current_database()", check);
                Assert.Equal(source.Database, identity.ExecuteScalar());
            }
            source.Database = "postgres";
            admin = source.ConnectionString;
            using var connection = new NpgsqlConnection(admin);
            connection.Open();
            using var command = new NpgsqlCommand($"CREATE DATABASE \"{name}\" TEMPLATE template0", connection)
            {
                CommandTimeout = 120
            };
            command.ExecuteNonQuery(); // No IF NOT EXISTS: ownership only after successful CREATE.
            source.Database = name;
            ConnectionString = source.ConnectionString;
        }

        public IConfigurationRoot Configuration(string? token = null) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = ConnectionString,
            ["Migrations:ExpectedDatabase"] = name,
            ["Migrations:AdoptionToken"] = token
        }).Build();
        public MigrationResult Run(MigrationCatalog catalog, MigrationOperation operation, string? token = null) =>
            new DatabaseMigrationRunner(catalog).Run(Configuration(token), operation);
        public object? Scalar(string sql)
        {
            using var connection = new NpgsqlConnection(ConnectionString);
            connection.Open();
            using var command = new NpgsqlCommand(sql, connection);
            return command.ExecuteScalar();
        }
        public void Execute(string sql) => Scalar(sql);
        public void Dispose()
        {
            using var connection = new NpgsqlConnection(admin);
            connection.Open();
            using var command = new NpgsqlCommand($"DROP DATABASE \"{name}\"", connection)
            {
                CommandTimeout = 120
            };
            command.ExecuteNonQuery();
        }
    }
}
