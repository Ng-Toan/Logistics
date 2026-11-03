using System.Diagnostics;
using DbUp;
using DbUp.Engine;
using DbUp.Engine.Output;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Logistics.Infrastructure.Persistence.Migrations;

public enum MigrationOperation { Status, Migrate, Bootstrap, VerifyLegacy, AdoptLegacy }
public sealed record MigrationResult(string State, string[] Pending, string? VerificationToken = null,
    string? VerifiedSchemaSha256 = null, string? VerifiedLegacySqlSha256 = null);

public sealed class DatabaseMigrationRunner(MigrationCatalog catalog)
{
    public const long AdvisoryLockKey = 76420261022001;

    public static bool ShouldMigrateOnStartup(IConfiguration configuration, IHostEnvironment environment)
    {
        var enabled = configuration.GetValue<bool>("Migrations:AutoMigrate");
        if (enabled && !environment.IsDevelopment())
            throw new MigrationValidationException("Startup migration is allowed only in Development. Use the migration CLI for deployment.");
        return enabled;
    }

    public MigrationResult Run(IConfiguration configuration, MigrationOperation operation, Action<string>? log = null)
    {
        try { return RunCore(configuration, operation, log ?? (_ => { })); }
        catch (Exception error)
        {
            // Never pass provider exception text, SQL, connection details or an inner exception to host logging.
            var postgres = FindPostgres(error);
            throw new MigrationValidationException(postgres is null
                ? error is MigrationValidationException ? error.Message : "Migration failed (connection/configuration/provider error)."
                : $"Migration failed (PostgreSQL SQLSTATE {postgres.SqlState}). No successful journal record was written for the failed script.");
        }
    }

    private MigrationResult RunCore(IConfiguration configuration, MigrationOperation operation, Action<string> log)
    {
        var connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new MigrationValidationException("DefaultConnection is required.");
        var expectedDatabase = configuration["Migrations:ExpectedDatabase"];
        if (string.IsNullOrWhiteSpace(expectedDatabase))
            throw new MigrationValidationException("Set Migrations:ExpectedDatabase explicitly before connecting.");
        var timeout = configuration.GetValue("Migrations:LockTimeoutSeconds", 30);
        if (timeout is < 1 or > 600) throw new MigrationValidationException("Migration lock timeout must be 1..600 seconds.");
        // A real physical session is essential: no multiplexing, no pooled session lock surviving a lease.
        var settings = new NpgsqlConnectionStringBuilder(connectionString)
        { Pooling = false, Multiplexing = false, IncludeErrorDetail = false, SearchPath = "public,pg_catalog" };
        if (settings.Database != expectedDatabase)
            throw new MigrationValidationException("Configured and expected database differ.");
        using var connection = new NpgsqlConnection(settings.ConnectionString);
        connection.Open();
        if ((string?)LegacySchemaVerifier.Scalar(connection, "SELECT current_database()") != expectedDatabase)
            throw new MigrationValidationException("Actual database identity differs from expected database.");
        var timer = Stopwatch.StartNew();
        while (!(bool)LegacySchemaVerifier.Scalar(connection, $"SELECT pg_try_advisory_lock({AdvisoryLockKey})")!)
        {
            if (timer.Elapsed.TotalSeconds >= timeout) throw new MigrationValidationException("Migration lock timeout; no SQL was applied.");
            Thread.Sleep(100);
        }
        log("Migration session lock acquired.");
        // The same session holds the lock until disposal, including preflight, every script and journal write.
        var hasJournal = (bool)LegacySchemaVerifier.Scalar(connection, "SELECT to_regclass('logistics_migrations.history') IS NOT NULL")!;
        var hasObjects = (bool)LegacySchemaVerifier.Scalar(connection, """
            SELECT EXISTS (SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                WHERE n.nspname !~ '^pg_' AND n.nspname<>'information_schema')
            OR EXISTS (SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                WHERE n.nspname !~ '^pg_' AND n.nspname<>'information_schema')
            OR EXISTS (SELECT 1 FROM pg_type t JOIN pg_namespace n ON n.oid=t.typnamespace
                WHERE n.nspname !~ '^pg_' AND n.nspname<>'information_schema' AND t.typtype IN ('e','d'))
            OR EXISTS (SELECT 1 FROM pg_namespace WHERE nspname !~ '^pg_'
                AND nspname NOT IN ('public','information_schema'))
            """)!;
        if (operation is MigrationOperation.VerifyLegacy or MigrationOperation.AdoptLegacy)
        {
            if (hasJournal) throw new MigrationValidationException("Legacy adoption requires an unjournaled database.");
            using var transaction = connection.BeginTransaction();
            // Verify is strictly read-only. Adoption reruns verification while blocking writes/DDL to public tables.
            Execute(connection, operation == MigrationOperation.VerifyLegacy ? "SET TRANSACTION READ ONLY" : "SET LOCAL lock_timeout='5s'");
            if (operation == MigrationOperation.AdoptLegacy)
            {
                using var tables = new NpgsqlCommand("SELECT quote_ident(relname) FROM pg_class WHERE relnamespace='public'::regnamespace AND relkind IN ('r','p') ORDER BY relname", connection);
                var names = new List<string>();
                using (var reader = tables.ExecuteReader()) while (reader.Read()) names.Add("public." + reader.GetString(0));
                if (names.Count > 0) Execute(connection, "LOCK TABLE " + string.Join(",", names) + " IN ACCESS EXCLUSIVE MODE");
            }
            LegacySchemaVerifier.Verify(connection, catalog);
            var identity = (string)LegacySchemaVerifier.Scalar(connection,
                "SELECT current_database() || ':' || oid::text || ':' || COALESCE(inet_server_addr()::text,'local') || ':' || COALESCE(inet_server_port()::text,'local') FROM pg_database WHERE datname=current_database()")!;
            var token = MigrationCatalog.Hash(identity + "\n" + catalog.Scripts[0].Sha256 + "\n" + catalog.ExpectedLegacySchemaHash);
            if (operation == MigrationOperation.VerifyLegacy)
            {
                transaction.Rollback();
                return new("VerifiedLegacy", catalog.Scripts.Skip(1).Select(s => s.Name).ToArray(), token,
                    catalog.ExpectedLegacySchemaHash, catalog.Scripts[0].Sha256);
            }
            if (configuration["Migrations:AdoptionToken"] != token)
                throw new MigrationValidationException("Review the verify-legacy report, then explicitly supply its AdoptionToken to adopt-legacy. No history was written.");
            Execute(connection, ChecksumJournal.CreateSql);
            using var insert = new NpgsqlCommand("INSERT INTO logistics_migrations.history(ordinal,script_name,sha256,origin) VALUES(0,@name,@hash,'adopted')", connection);
            insert.Parameters.AddWithValue("name", catalog.Scripts[0].Name);
            insert.Parameters.AddWithValue("hash", catalog.Scripts[0].Sha256);
            insert.ExecuteNonQuery();
            transaction.Commit();
            return new("AdoptedLegacy", catalog.Scripts.Skip(1).Select(s => s.Name).ToArray());
        }

        var executed = new List<string>();
        if (hasJournal)
        {
            using var command = new NpgsqlCommand("SELECT ordinal,script_name,sha256 FROM logistics_migrations.history ORDER BY ordinal", connection);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var index = executed.Count;
                if (index >= catalog.Scripts.Count || reader.GetInt32(0) != index ||
                    (reader.GetString(1) != catalog.Scripts[index].Name &&
                     !MigrationCatalog.IsHistoricalLog26Name(reader.GetString(1), catalog.Scripts[index])) ||
                    reader.GetString(2) != catalog.Scripts[index].Sha256)
                    throw new MigrationValidationException("Migration history/checksum mismatch or insertion into released history. Review before proceeding.");
                executed.Add(catalog.Scripts[index].Name);
            }
            if (executed.Count == 0) throw new MigrationValidationException("Empty journal is not a verified baseline. Review before proceeding.");
        }
        // A journaled legacy baseline can coexist with manually applied LOG-25.
        // Detect even a partial application before executing ANY pending SQL. This
        // is a refusal to replay, never evidence sufficient to adopt the migration.
        if (hasJournal && catalog.Scripts.Skip(executed.Count).Any(s => s.Name == MigrationCatalog.Log25Name)
            && (bool)LegacySchemaVerifier.Scalar(connection, """
                SELECT EXISTS (SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                    WHERE n.nspname='public' AND c.relname IN (
                        'quotation_email_outbox','quotation_email_attempts','current_contracts',
                        'contract_snapshots','contract_document_sets','contract_document_files',
                        'contract_signing_records','contract_pdf_exports','contract_email_jobs','contract_email_attempts'))
                OR EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema='public'
                    AND ((table_name='contracts' AND column_name='deposit_due_at')
                        OR (table_name='contract_responses' AND column_name='recorded_by')
                        OR (table_name='quotations' AND column_name='pricing_rule_id' AND is_nullable='YES')))
                """)!)
            throw new MigrationValidationException("Unjournaled LOG-25 schema detected. Stop for database history/schema review; no SQL was replayed and no history was adopted.");
        if (operation == MigrationOperation.Status)
            return new(hasJournal ? "Managed" : hasObjects ? "NeedsLegacyVerification" : "EmptyNeedsBootstrap",
                catalog.Scripts.Skip(executed.Count).Select(s => s.Name).ToArray());
        if (!hasJournal && (hasObjects || operation != MigrationOperation.Bootstrap))
            throw new MigrationValidationException(hasObjects
                ? "Unjournaled schema detected. Run verify-legacy and review before adopt-legacy; SQL was not replayed."
                : "Empty database requires the explicit bootstrap command first.");
        if (operation == MigrationOperation.Bootstrap && hasJournal)
            throw new MigrationValidationException("Bootstrap requires an empty database without a journal.");

        var pending = catalog.Scripts.Skip(executed.Count).ToArray();
        foreach (var script in pending)
        {
            timer.Restart();
            log($"Applying {script.Name}.");
            var engine = DeployChanges.To.PostgresqlDatabase(new LockedConnectionManager(connection))
                .WithScripts(new SqlScript(script.Name, script.Sql))
                .JournalTo(new ChecksumJournal(catalog.Scripts, executed.ToArray()))
                .WithVariablesDisabled().WithTransactionPerScript()
                .LogTo(new SilentUpgradeLog()).Build();
            var result = engine.PerformUpgrade();
            if (!result.Successful)
            {
                var postgres = FindPostgres(result.Error);
                log($"Failed {script.Name} after {timer.ElapsedMilliseconds} ms ({(postgres is null ? "provider failure" : "SQLSTATE " + postgres.SqlState)}).");
                throw result.Error;
            }
            executed.Add(script.Name);
            log($"Applied {script.Name} in {timer.ElapsedMilliseconds} ms.");
        }
        return new("Managed", []);
    }

    private static void Execute(NpgsqlConnection connection, string sql)
    {
        using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 60 };
        command.ExecuteNonQuery();
    }

    private static PostgresException? FindPostgres(Exception exception) =>
        exception as PostgresException ?? (exception.InnerException is null ? null : FindPostgres(exception.InnerException));

    // DbUp/provider may include complete SQL and server DETAIL in their log arguments. Suppress them.
    private sealed class SilentUpgradeLog : IUpgradeLog
    {
        public void LogTrace(string format, params object[] args) { }
        public void LogDebug(string format, params object[] args) { }
        public void LogInformation(string format, params object[] args) { }
        public void LogWarning(string format, params object[] args) { }
        public void LogError(string format, params object[] args) { }
        public void LogError(Exception exception, string format, params object[] args) { }
    }
}
