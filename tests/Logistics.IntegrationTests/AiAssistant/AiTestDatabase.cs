using System.Text.RegularExpressions;
using Logistics.Domain.Entities;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Logistics.IntegrationTests.AiAssistant;

internal static class AiTestDatabase
{
    // Separate from the production runner's advisory key. Held across status, bootstrap/migrate,
    // verification and Admin seed on a physical connection, including across test processes.
    internal const long InitializationLock = 76420261205036;
    internal static string ConnectionFor(string database)
    {
        if (!Regex.IsMatch(database, @"\Alog36_ai_[a-z0-9_]{1,45}\z", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("LOG-36 only accepts owned log36_ai_* test database names.");
        return new NpgsqlConnectionStringBuilder { Host = "127.0.0.1", Port = 55436, Database = database,
            Username = "log36_test", Pooling = false, IncludeErrorDetail = false }.ConnectionString;
    }
    internal static IConfiguration ConfigurationFor(string database) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["ConnectionStrings:DefaultConnection"] = ConnectionFor(database), ["Migrations:ExpectedDatabase"] = database,
        ["Migrations:LockTimeoutSeconds"] = "120"
    }).Build();

    internal static async Task<long> InitializeAsync(string database)
    {
        RequireOptIn();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var ct = timeout.Token;
        await using var connection = new NpgsqlConnection(ConnectionFor(database)); await connection.OpenAsync(ct);
        Assert.Equal(database, await new NpgsqlCommand("SELECT current_database()", connection).ExecuteScalarAsync(ct));
        Assert.Equal("log36_test", await new NpgsqlCommand("SELECT current_user", connection).ExecuteScalarAsync(ct));
        await new NpgsqlCommand($"SELECT pg_advisory_lock({InitializationLock})", connection) { CommandTimeout = 120 }.ExecuteNonQueryAsync(ct);
        // The first schema inspection happens AFTER this lock; no table-exists TOCTOU decision.
        var config = ConfigurationFor(database);
        var runner = new DatabaseMigrationRunner(new MigrationCatalog());
        var status = runner.Run(config, MigrationOperation.Status);
        if (status.State == "EmptyNeedsBootstrap") runner.Run(config, MigrationOperation.Bootstrap);
        else if (status.State == "Managed") runner.Run(config, MigrationOperation.Migrate);
        else throw new MigrationValidationException("Unjournaled or incomplete test schema. Use a new owned test database; no SQL replay/reset was attempted.");
        var complete = runner.Run(config, MigrationOperation.Status);
        if (complete.State != "Managed" || complete.Pending.Length != 0) throw new MigrationValidationException("Test migration history is incomplete.");
        await VerifySchemaAsync(connection, ct);
        var admin = await new NpgsqlCommand("SELECT username FROM accounts WHERE role='ADMIN'", connection).ExecuteScalarAsync(ct);
        if (admin is not null && (string)admin != "log36-admin") throw new InvalidOperationException("Database has an Admin outside the LOG-36 fixture.");
        return Convert.ToInt64(await new NpgsqlCommand("""
            INSERT INTO accounts(username,password_hash,role,status,must_change_password)
            SELECT 'log36-admin',repeat('x',60),'ADMIN','ACTIVE',false WHERE NOT EXISTS(SELECT 1 FROM accounts WHERE role='ADMIN');
            SELECT account_id FROM accounts WHERE role='ADMIN';
            """, connection).ExecuteScalarAsync(ct));
        // Pooling=false guarantees session disposal releases the advisory lock on all paths.
    }

    private static async Task VerifySchemaAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        using var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(connection.ConnectionString).Options);
        foreach (var type in new[] { typeof(AiConversation), typeof(AiTurn), typeof(AiProposal), typeof(AiDraftCommand), typeof(AiConversationCard) })
        {
            var entity = db.Model.FindEntityType(type)!;
            var columns = entity.GetProperties().Select(p => p.GetColumnName()!).ToArray();
            await using var command = new NpgsqlCommand("SELECT count(*) FROM information_schema.columns WHERE table_schema='public' AND table_name=@table AND column_name=ANY(@columns)", connection);
            command.Parameters.AddWithValue("table", entity.GetTableName()!); command.Parameters.AddWithValue("columns", columns);
            if (Convert.ToInt32(await command.ExecuteScalarAsync(ct)) != columns.Length)
                throw new MigrationValidationException("Managed test schema is incomplete: " + entity.GetTableName() + ". No reset performed.");
        }
    }
    internal static async Task<string> CreateFreshAsync(string label)
    {
        RequireOptIn();
        var name = "log36_ai_" + label + "_" + Guid.NewGuid().ToString("N")[..10];
        var settings = new NpgsqlConnectionStringBuilder(ConnectionFor(name)) { Database = "postgres" };
        await using var connection = new NpgsqlConnection(settings.ConnectionString); await connection.OpenAsync();
        Assert.Equal("postgres", await new NpgsqlCommand("SELECT current_database()", connection).ExecuteScalarAsync());
        Assert.Equal("log36_test", await new NpgsqlCommand("SELECT current_user", connection).ExecuteScalarAsync());
        // Name was allowlisted by ConnectionFor and contains only ASCII identifier characters.
        await new NpgsqlCommand("CREATE DATABASE " + name, connection).ExecuteNonQueryAsync();
        return name;
    }
    private static void RequireOptIn()
    {
        if (Environment.GetEnvironmentVariable("LOGISTICS_LOG36_DISPOSABLE") != "1")
            throw new InvalidOperationException("LOG-36 disposable cluster opt-in is required.");
    }
}
