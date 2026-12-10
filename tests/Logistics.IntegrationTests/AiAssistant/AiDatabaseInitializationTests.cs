using Logistics.Infrastructure.Persistence.Migrations;
using Npgsql;
using Xunit.Abstractions;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed class AiDatabaseInitializationTests(ITestOutputHelper output)
{
    [Log36PostgreSqlFact]
    public async Task ConfiguredDatabaseBootstrapIsComplete()
    {
        var fixture = new AiPostgreSqlFixture(); await fixture.InitializeAsync();
        await AssertCompleteAsync(AiPostgreSqlFixture.DatabaseName);
        output.WriteLine($"Configured database verified: {AiPostgreSqlFixture.DatabaseName}; Admin {fixture.AdminId}.");
    }

    [Log36PostgreSqlFact]
    public async Task ConcurrentCallersBootstrapTwoFreshDatabasesAndReplayWithoutDuplicateDdl()
    {
        for (var run = 0; run < 2; run++)
        {
            var database = await AiTestDatabase.CreateFreshAsync("race");
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var callers = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
            { await start.Task; return await AiTestDatabase.InitializeAsync(database); })).ToArray();
            start.SetResult();
            var admins = await Task.WhenAll(callers).WaitAsync(TimeSpan.FromSeconds(120));
            Assert.Single(admins.Distinct()); await AssertCompleteAsync(database);
            Assert.Equal(admins[0], await AiTestDatabase.InitializeAsync(database));
            await AssertCompleteAsync(database);
            output.WriteLine($"Fresh race {run + 1}: {database}; 8 concurrent initializers + replay; one catalog and one Admin.");
        }
    }

    [Log36PostgreSqlFact]
    public async Task UnjournaledPartialSchemaFailsWithoutReplayOrReset()
    {
        var database = await AiTestDatabase.CreateFreshAsync("partial");
        await using var connection = new NpgsqlConnection(AiTestDatabase.ConnectionFor(database)); await connection.OpenAsync();
        await new NpgsqlCommand("CREATE TABLE public.ai_conversations (id uuid)", connection).ExecuteNonQueryAsync();
        var error = await Assert.ThrowsAsync<MigrationValidationException>(() => AiTestDatabase.InitializeAsync(database));
        Assert.Contains("Unjournaled", error.Message);
        Assert.Equal(1L, await new NpgsqlCommand("SELECT count(*) FROM information_schema.columns WHERE table_name='ai_conversations'", connection).ExecuteScalarAsync());
        Assert.True((bool)(await new NpgsqlCommand("SELECT to_regclass('logistics_migrations.history') IS NULL", connection).ExecuteScalarAsync())!);
        output.WriteLine($"Partial unjournaled schema refused without reset: {database}.");
    }

    [Log36PostgreSqlFact]
    public async Task JournaledUpgradePreservesDataAndMissingManagedColumnIsNotTreatedAsReady()
    {
        var database = await AiTestDatabase.CreateFreshAsync("resume");
        var catalog = new MigrationCatalog();
        var before = new MigrationCatalog(catalog.Scripts.TakeWhile(s => !s.Name.Contains("LOG_36")), catalog.ExpectedLegacySchemaHash);
        new DatabaseMigrationRunner(before).Run(AiTestDatabase.ConfigurationFor(database), MigrationOperation.Bootstrap);
        await using var connection = new NpgsqlConnection(AiTestDatabase.ConnectionFor(database)); await connection.OpenAsync();
        await new NpgsqlCommand("""
            INSERT INTO customers(customer_code,customer_name,customer_type,phone,email)
            VALUES('AI-INIT-PRESERVE','Preserve initialized data','INDIVIDUAL','0901234567','init-preserve@example.invalid')
            """, connection).ExecuteNonQueryAsync();
        await AiTestDatabase.InitializeAsync(database); await AssertCompleteAsync(database);
        Assert.Equal("Preserve initialized data", await new NpgsqlCommand("SELECT customer_name FROM customers WHERE customer_code='AI-INIT-PRESERVE'", connection).ExecuteScalarAsync());
        // This newly owned test DB alone simulates a damaged schema with a completed journal.
        await new NpgsqlCommand("ALTER TABLE public.ai_turns DROP COLUMN action", connection).ExecuteNonQueryAsync();
        var error = await Assert.ThrowsAsync<MigrationValidationException>(() => AiTestDatabase.InitializeAsync(database));
        Assert.Contains("incomplete: ai_turns", error.Message);
        Assert.Equal("Preserve initialized data", await new NpgsqlCommand("SELECT customer_name FROM customers WHERE customer_code='AI-INIT-PRESERVE'", connection).ExecuteScalarAsync());
        output.WriteLine($"Journaled upgrade preserved data; damaged managed schema refused: {database}.");
    }

    [Theory]
    [InlineData("LogisticsDB")]
    [InlineData("test_logistics_week1")]
    [InlineData("log36_ai_test;DROP DATABASE x")]
    public void DatabaseGuardRejectsOperationalOrUntrustedNames(string name) =>
        Assert.Throws<InvalidOperationException>(() => AiTestDatabase.ConnectionFor(name));

    private static async Task AssertCompleteAsync(string database)
    {
        await using var connection = new NpgsqlConnection(AiTestDatabase.ConnectionFor(database)); await connection.OpenAsync();
        var count = new MigrationCatalog().Scripts.Count;
        Assert.Equal((long)count, await new NpgsqlCommand("SELECT count(*) FROM logistics_migrations.history", connection).ExecuteScalarAsync());
        Assert.Equal((long)count, await new NpgsqlCommand("SELECT count(DISTINCT script_name) FROM logistics_migrations.history", connection).ExecuteScalarAsync());
        Assert.Equal(5L, await new NpgsqlCommand("SELECT count(*) FROM information_schema.tables WHERE table_schema='public' AND table_name IN ('ai_conversations','ai_turns','ai_proposals','ai_draft_commands','ai_conversation_cards')", connection).ExecuteScalarAsync());
        Assert.Equal(1L, await new NpgsqlCommand("SELECT count(*) FROM pg_proc WHERE pronamespace='public'::regnamespace AND proname='assert_driver_schedule_coverage'", connection).ExecuteScalarAsync());
        Assert.Equal(1L, await new NpgsqlCommand("SELECT count(*) FROM accounts WHERE role='ADMIN' AND username='log36-admin'", connection).ExecuteScalarAsync());
    }
}
