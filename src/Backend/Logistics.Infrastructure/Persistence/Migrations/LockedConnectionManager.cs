using System.Data;
using DbUp.Engine.Transactions;
using DbUp.Postgresql;
using Npgsql;

namespace Logistics.Infrastructure.Persistence.Migrations;

// DbUp owns only this lease. The runner owns the actual session and its advisory lock.
// SQL and journal use the SAME session; losing it also terminates execution and releases the lock.
internal sealed class LockedConnectionManager(NpgsqlConnection connection)
    : DatabaseConnectionManager(_ => new Lease(connection))
{
    public override IEnumerable<string> SplitScriptIntoCommands(string scriptContents) =>
        new PostgresqlConnectionManager("Host=unused").SplitScriptIntoCommands(scriptContents);

    private sealed class Lease(NpgsqlConnection connection) : IDbConnection
    {
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public string ConnectionString { get => ""; set => throw new NotSupportedException(); }
        public int ConnectionTimeout => connection.ConnectionTimeout;
        public string Database => connection.Database;
        public ConnectionState State => connection.State;
        public IDbTransaction BeginTransaction() => connection.BeginTransaction();
        public IDbTransaction BeginTransaction(IsolationLevel il) => connection.BeginTransaction(il);
        public void ChangeDatabase(string databaseName) => throw new NotSupportedException();
        public void Close() { }
        public IDbCommand CreateCommand() => connection.CreateCommand();
        public void Open() { if (connection.State != ConnectionState.Open) throw new InvalidOperationException("Migration session lost."); }
        public void Dispose() { }
    }
}
