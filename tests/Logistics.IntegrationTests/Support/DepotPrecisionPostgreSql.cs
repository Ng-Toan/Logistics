using Npgsql;

namespace Logistics.IntegrationTests.Support;

// Strict native disposable target shared by depot precision and the LOG-31/33 regression suite.
internal static class DepotPrecisionPostgreSql
{
    internal static async Task<NpgsqlConnection> OpenVerifiedAsync()
    {
        if(Environment.GetEnvironmentVariable("LOGISTICS_DEPOT_PRECISION_NATIVE")!="1")
            return await Log31PostgreSql.OpenVerifiedAsync();
        if(Environment.GetEnvironmentVariable("LOGISTICS_LOG31_DISPOSABLE")!="1")
            throw new InvalidOperationException("Disposable precision tests require explicit opt-in.");
        var root=new DirectoryInfo(AppContext.BaseDirectory);
        while(root!=null&&!File.Exists(Path.Combine(root.FullName,"Logistics.sln")))root=root.Parent;
        if(root==null)throw new InvalidOperationException("Cannot locate the workspace for test-cluster verification.");
        var expected=Path.GetFullPath(Environment.GetEnvironmentVariable("LOGISTICS_DEPOT_PRECISION_DATA_DIRECTORY")??throw new InvalidOperationException("Missing task-owned cluster path."));
        var relative=Path.GetRelativePath(root.FullName,expected).Replace('\\','/');
        if(!System.Text.RegularExpressions.Regex.IsMatch(relative,@"\A\.artifacts/log33-depot-pg-[a-f0-9]{32}/data\z"))
            throw new InvalidOperationException("Refusing a cluster outside the task-owned disposable directory.");
        var connection=new NpgsqlConnection("Host=127.0.0.1;Port=55433;Database=test_log31_execution;Username=log31_test;Password=log31-test-only;Pooling=false");
        try
        {
            await connection.OpenAsync();
            await using var command=new NpgsqlCommand("SELECT current_database(),current_user,inet_server_port(),current_setting('data_directory')",connection);
            await using var reader=await command.ExecuteReaderAsync();
            if(!await reader.ReadAsync()||reader.GetString(0)!="test_log31_execution"||reader.GetString(1)!="log31_test"||reader.GetInt32(2)!=55433
                ||!string.Equals(Path.GetFullPath(reader.GetString(3)),expected,StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Refusing schema writes: disposable database/user/port/data-directory mismatch.");
            return connection;
        }
        catch{await connection.DisposeAsync();throw;}
    }
}
