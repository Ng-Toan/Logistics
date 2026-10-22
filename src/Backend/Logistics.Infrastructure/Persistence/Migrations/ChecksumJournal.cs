using System.Data;
using DbUp.Engine;

namespace Logistics.Infrastructure.Persistence.Migrations;

internal sealed class ChecksumJournal(IReadOnlyList<MigrationScript> scripts, string[] executed) : IJournal
{
    internal const string CreateSql = """
        CREATE SCHEMA IF NOT EXISTS logistics_migrations;
        CREATE TABLE IF NOT EXISTS logistics_migrations.history (
            ordinal integer PRIMARY KEY CHECK (ordinal >= 0),
            script_name text NOT NULL UNIQUE,
            sha256 varchar(64) NOT NULL CHECK (sha256 ~ '^[A-F0-9]{64}$'),
            applied_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            origin text NOT NULL CHECK (origin IN ('executed', 'adopted'))
        );
        """;

    public string[] GetExecutedScripts() => executed;

    public void EnsureTableExistsAndIsLatestVersion(Func<IDbCommand> dbCommandFactory)
    {
        using var command = dbCommandFactory();
        command.CommandText = CreateSql;
        command.ExecuteNonQuery();
    }

    public void StoreExecutedScript(SqlScript script, Func<IDbCommand> dbCommandFactory)
    {
        var index = scripts.Select((x, i) => (x, i)).Single(p => p.x.Name == script.Name).i;
        using var command = dbCommandFactory();
        command.CommandText = "INSERT INTO logistics_migrations.history(ordinal,script_name,sha256,origin) VALUES (@ordinal,@name,@hash,'executed')";
        Add(command, "ordinal", index);
        Add(command, "name", script.Name);
        Add(command, "hash", scripts[index].Sha256);
        command.ExecuteNonQuery();
    }

    internal static void Add(IDbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
