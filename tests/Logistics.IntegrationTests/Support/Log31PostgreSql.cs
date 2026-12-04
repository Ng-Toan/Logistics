using Npgsql;

namespace Logistics.IntegrationTests.Support;

// A fixed loopback test target, shared by local Docker and the CI service container.
// Never accept an application connection string or fall back to IConfiguration.
internal static class Log31PostgreSql
{
    internal static string ConnectionString => Environment.GetEnvironmentVariable("LOGISTICS_DEPOT_PRECISION_NATIVE")=="1"
        ? "Host=127.0.0.1;Port=55433;Database=test_log31_execution;Username=log31_test;Password=log31-test-only;Pooling=false"
        : "Host=127.0.0.1;Port=55431;Database=test_log31_execution;Username=log31_test;Password=log31-test-only";

    internal static async Task<NpgsqlConnection> OpenVerifiedAsync()
    {
        // Native tests still verify database, user, port AND the task-owned cluster directory before any write.
        if(Environment.GetEnvironmentVariable("LOGISTICS_DEPOT_PRECISION_NATIVE")=="1")
            return await DepotPrecisionPostgreSql.OpenVerifiedAsync();
        if (Environment.GetEnvironmentVariable("LOGISTICS_LOG31_DISPOSABLE") != "1")
            throw new InvalidOperationException("LOG-31 disposable tests require explicit opt-in.");
        var settings = new NpgsqlConnectionStringBuilder(ConnectionString);
        if (settings.Host != "127.0.0.1" || settings.Port != 55431
            || settings.Database != "test_log31_execution" || settings.Username != "log31_test")
            throw new InvalidOperationException("Refusing a non-LOG-31 test endpoint.");
        var connection = new NpgsqlConnection(settings.ConnectionString);
        try
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT current_database(),current_user,inet_server_port()", connection);
            await using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync() || reader.GetString(0) != "test_log31_execution"
                || reader.GetString(1) != "log31_test" || reader.GetInt32(2) != 5432)
                throw new InvalidOperationException("Refusing schema changes: disposable database/user/server port mismatch.");
            return connection;
        }
        catch { await connection.DisposeAsync(); throw; }
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class Log31PostgreSqlCollection
{
    public const string Name = "LOG-31 disposable PostgreSQL";
}
