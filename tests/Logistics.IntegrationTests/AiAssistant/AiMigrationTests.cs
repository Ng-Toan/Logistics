using Logistics.Infrastructure.Persistence.Migrations;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Logistics.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed class AiMigrationTests
{
    [Log36PostgreSqlFact]
    public async Task AdditiveModelColumnsTypesAndConcurrencyMatchActualMigratedSchema()
    {
        var fixture = new AiPostgreSqlFixture(); await fixture.InitializeAsync();
        await using var db = fixture.Db();
        await using var connection = new NpgsqlConnection(AiPostgreSqlFixture.Connection); await connection.OpenAsync();
        foreach (var type in new[] { typeof(AiConversation), typeof(AiTurn), typeof(AiProposal), typeof(AiDraftCommand), typeof(AiConversationCard) })
        {
            var entity = db.GetService<IDesignTimeModel>().Model.FindEntityType(type)!;
            await using var command = new NpgsqlCommand("SELECT column_name, data_type, is_nullable FROM information_schema.columns WHERE table_schema='public' AND table_name=@table", connection);
            command.Parameters.AddWithValue("table", entity.GetTableName()!);
            await using var reader = await command.ExecuteReaderAsync();
            var actual = new Dictionary<string, (string Type, bool Nullable)>();
            while (await reader.ReadAsync()) actual.Add(reader.GetString(0), (reader.GetString(1), reader.GetString(2) == "YES"));
            Assert.Equal(entity.GetProperties().Select(p => p.GetColumnName()!).Order(), actual.Keys.Order());
            foreach (var property in entity.GetProperties())
            {
                var column = actual[property.GetColumnName()!];
                Assert.Equal(property.IsNullable, column.Nullable);
                Assert.Equal(property.GetColumnType()!.Replace("timestamptz", "timestamp with time zone"), column.Type);
            }
            Assert.Equal(ValueGenerated.Never, entity.FindProperty("Id")!.ValueGenerated);
            if (entity.FindProperty("Version") is { } version) Assert.True(version.IsConcurrencyToken);
        }
    }
    [Log36PostgreSqlFact]
    public async Task RealRunnerBootstrapsThenUpgradesAndPreservesExistingBusinessData()
    {
        var database = await AiTestDatabase.CreateFreshAsync("upgrade");
        var settings = new NpgsqlConnectionStringBuilder(AiTestDatabase.ConnectionFor(database));
        var configuration = AiTestDatabase.ConfigurationFor(database);
        var catalog = new MigrationCatalog();
        var before = new MigrationCatalog(catalog.Scripts.TakeWhile(s => !s.Name.Contains("LOG_36")), catalog.ExpectedLegacySchemaHash);
        new DatabaseMigrationRunner(before).Run(configuration, MigrationOperation.Bootstrap);
        await using var connection = new NpgsqlConnection(settings.ConnectionString); await connection.OpenAsync();
        await new NpgsqlCommand("""
            INSERT INTO customers(customer_code,customer_name,customer_type,phone,email)
            VALUES('AI-UPGRADE','Preserve this customer','INDIVIDUAL','0901234567','preserve@example.invalid')
            """, connection).ExecuteNonQueryAsync();
        new DatabaseMigrationRunner(catalog).Run(configuration, MigrationOperation.Migrate);
        var status = new DatabaseMigrationRunner(catalog).Run(configuration, MigrationOperation.Status);
        Assert.Empty(status.Pending);
        Assert.Equal("Preserve this customer", await new NpgsqlCommand("SELECT customer_name FROM customers WHERE customer_code='AI-UPGRADE'", connection).ExecuteScalarAsync());
        Assert.Equal(5L, await new NpgsqlCommand("SELECT count(*) FROM information_schema.tables WHERE table_schema='public' AND table_name IN ('ai_conversations','ai_turns','ai_proposals','ai_draft_commands','ai_conversation_cards')", connection).ExecuteScalarAsync());
        var error = await Assert.ThrowsAsync<PostgresException>(() => new NpgsqlCommand("""
            INSERT INTO ai_conversations(id,admin_id,title,version,created_at,updated_at)
            VALUES('11111111-1111-1111-1111-111111111111',999999999,'Invalid owner',1,now(),now())
            """, connection).ExecuteNonQueryAsync());
        Assert.Equal("23503", error.SqlState);
        Assert.True((bool)(await new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM pg_indexes WHERE schemaname='public' AND tablename='ai_turns' AND indexdef LIKE '%UNIQUE%' AND indexdef LIKE '%client_message_id%')", connection).ExecuteScalarAsync())!);
    }
}
