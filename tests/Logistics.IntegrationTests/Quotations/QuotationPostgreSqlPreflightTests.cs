using Npgsql;

namespace Logistics.IntegrationTests.Quotations;

public sealed class Log25PostgreSqlFactAttribute : FactAttribute
{
    public Log25PostgreSqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LOGISTICS_LOG25_TEST_DATABASE")))
            Skip = "Requires explicitly prepared, separate test_log25_* PostgreSQL 18 database; no schema is applied by tests.";
    }
}

public sealed class Log25PostgreSqlWriteFactAttribute : FactAttribute
{
    public Log25PostgreSqlWriteFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LOGISTICS_LOG25_TEST_DATABASE"))
            || Environment.GetEnvironmentVariable("LOGISTICS_LOG25_ALLOW_WRITE_TESTS") != "YES")
            Skip = "Requires dedicated LOGISTICS_LOG25_TEST_DATABASE plus explicit LOGISTICS_LOG25_ALLOW_WRITE_TESTS=YES; never application/team DB.";
    }
}

// Newly written, NOT executed during preparation. Only reads catalog on an opted-in DB.
public sealed class QuotationPostgreSqlPreflightTests
{
    [Log25PostgreSqlFact]
    public async Task Dedicated_database_is_postgresql18_and_has_required_quote_schema()
    {
        var settings = QuotationTestDatabaseGuard.Validate(Environment.GetEnvironmentVariable("LOGISTICS_LOG25_TEST_DATABASE"));
        await using var connection = new NpgsqlConnection(settings.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT current_database()", connection);
        QuotationTestDatabaseGuard.VerifyConnectedDatabase(settings.Database!, (string?)await command.ExecuteScalarAsync());
        command.CommandText = "SHOW server_version_num";
        var version = int.Parse((string)(await command.ExecuteScalarAsync())!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(version, 180000, 189999);
        command.CommandText = """
            SELECT
                EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema='public'
                    AND table_name='quotations' AND column_name='pricing_rule_id' AND is_nullable='YES')
                AND EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema='public'
                    AND table_name='request_stops' AND column_name='location_confirmed_at')
                AND EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema='public'
                    AND table_name='transport_requests' AND column_name='deleted_at')
            """;
        Assert.True((bool)(await command.ExecuteScalarAsync())!, "Test DB must have manually reviewed LOG-21/review/nullable pricing migrations.");
        command.CommandText = """
            SELECT pg_get_constraintdef(oid) FROM pg_constraint
            WHERE conrelid='public.quotation_charge_items'::regclass AND conname='ck_quote_charge_amount'
            """;
        var definition = (string?)await command.ExecuteScalarAsync();
        Assert.NotNull(definition);
        Assert.Contains("round", definition, StringComparison.OrdinalIgnoreCase);
    }
}
