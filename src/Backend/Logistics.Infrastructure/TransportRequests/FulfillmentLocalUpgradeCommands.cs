using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Logistics.Contracts.TransportRequests;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Logistics.Infrastructure.TransportRequests;

// User-run deployment procedure. IConfiguration is supplied by the API's existing builder.
// No configuration file or credential store is inspected by this command itself.
public static class FulfillmentLocalUpgradeCommands
{
    static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web){WriteIndented=true};
    static string Work="",Profile="",Password="";
    const string Pg="C:/Program Files/PostgreSQL/18/bin";
    static string Ask(string label){Console.Write(label+": ");return Console.ReadLine()?.Trim()??"";}
    private sealed class ProcedureException(string message):Exception(message);
    static void Need(bool ok,string message){if(!ok)throw new ProcedureException(message);}
    static void Save(string name,object value)=>File.WriteAllText(Path.Combine(Work,name),JsonSerializer.Serialize(value,Json));
    static async Task<object?> Scalar(NpgsqlConnection c,string sql)=>await new NpgsqlCommand(sql,c){CommandTimeout=60}.ExecuteScalarAsync();
    static async Task Execute(NpgsqlConnection c,string sql)=>await new NpgsqlCommand(sql,c){CommandTimeout=60}.ExecuteNonQueryAsync();
    static NpgsqlConnectionStringBuilder ForDb(NpgsqlConnectionStringBuilder c,string name)=>new(c.ConnectionString){Database=name,Pooling=false,Multiplexing=false,IncludeErrorDetail=false,SearchPath="public,pg_catalog"};
    static IConfiguration Config(NpgsqlConnectionStringBuilder c)=>new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
        ["ConnectionStrings:DefaultConnection"]=c.ConnectionString,["Migrations:ExpectedDatabase"]=c.Database}).Build();
    static async Task<string> PgTool(string executable,NpgsqlConnectionStringBuilder c,params string[] extra)
    {
        var start=new ProcessStartInfo(Path.Combine(Pg,executable)){UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true};
        start.Environment.Clear();start.Environment["SystemRoot"]="C:/Windows";start.Environment["PATH"]=Pg+";C:/Windows/System32";
        start.Environment["HOME"]=Profile;start.Environment["USERPROFILE"]=Profile;start.Environment["APPDATA"]=Profile;
        start.Environment["PGPASSFILE"]=string.IsNullOrWhiteSpace(c.Passfile)?Path.Combine(Profile,"empty-pgpass"):c.Passfile;
        if(Password.Length>0)start.Environment["PGPASSWORD"]=Password;
        if(!extra.Contains("--list"))foreach(var x in new[]{"--host",c.Host!,"--port",c.Port.ToString(),"--username",c.Username!,"--no-password"})start.ArgumentList.Add(x);
        foreach(var x in extra)start.ArgumentList.Add(x);
        using var process=Process.Start(start)??throw new InvalidOperationException("Cannot start PostgreSQL tool.");
        var output=process.StandardOutput.ReadToEndAsync();var error=process.StandardError.ReadToEndAsync();await process.WaitForExitAsync();
        var result=await output;await error; // Do not log provider stderr or credentials.
        Need(process.ExitCode==0,$"{executable} failed (exit {process.ExitCode}); no live migration/apply allowed. Inspect locally without sharing secrets.");return result;
    }
    static async Task<Dictionary<string,string>> Fingerprints(NpgsqlConnection c)
    {
        var values=new Dictionary<string,string>();
        foreach(var table in new[]{"cargo_lots","stop_cargo_results","return_handovers","return_handover_items","payment_transactions","payment_adjustments","trips","trip_assignments","contracts","current_contracts"})
            values[table]=(string)(await Scalar(c,$"SELECT md5(COALESCE(string_agg(rowhash,'' ORDER BY rowhash),'')) FROM (SELECT md5(to_jsonb(t)::text) AS rowhash FROM public.{table} t) s"))!;
        return values;
    }
    static async Task<List<State>> States(NpgsqlConnection c)
    {
        var rows=new List<State>();await using var command=new NpgsqlCommand("SELECT request_id,request_code,status,row_version FROM public.transport_requests ORDER BY request_id",c);
        await using var reader=await command.ExecuteReaderAsync();while(await reader.ReadAsync())rows.Add(new(reader.GetInt64(0),reader.GetString(1),reader.GetString(2),reader.GetInt64(3)));return rows;
    }
    static async Task<string> Journal(NpgsqlConnection c)=>(string)(await Scalar(c,"SELECT COALESCE(jsonb_agg(to_jsonb(h) ORDER BY ordinal),'[]'::jsonb)::text FROM logistics_migrations.history h"))!;
    static async Task<FulfillmentMaintenancePlan> Preview(NpgsqlConnectionStringBuilder c,long actor)
    {
        await using var db=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(c.ConnectionString).Options);
        var service=new RequestFulfillmentMaintenanceService(db);var rows=new List<FulfillmentMaintenanceFamily>();long after=0;
        while(true){var page=await service.PreviewAsync(actor,after);rows.AddRange(page.Families);if(page.NextAfterId is not {} next)break;after=next;}
        return new(1,Guid.NewGuid(),c.Database!,actor,DateTimeOffset.UtcNow,rows);
    }
    static async Task<FulfillmentMaintenanceReport> Apply(NpgsqlConnectionStringBuilder c,FulfillmentMaintenancePlan plan,string reason)
    {
        await using var db=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(c.ConnectionString).Options);
        return await new RequestFulfillmentMaintenanceService(db).ApplyAsync(plan,plan.ActorId,reason);
    }
    static void Counts(string label,FulfillmentMaintenancePlan p)=>Console.WriteLine($"{label}: A={p.Families.Count(r=>r.Group=="A")}, B={p.Families.Count(r=>r.Group=="B")}, C={p.Families.Count(r=>r.Group=="C")}");
    public static async Task<int> ExecuteAsync(IConfiguration configuration)
    {
        try
        {
            Console.WriteLine("LOG-33 LOCAL: using the backend configuration already loaded by the API; no connection settings or secrets are printed.");
            var connection=configuration.GetConnectionString("DefaultConnection");Need(!string.IsNullOrWhiteSpace(connection),"Backend DefaultConnection is unavailable. Use the same launch profile/environment as your backend.");
            var settings=new NpgsqlConnectionStringBuilder(connection){Pooling=false,Multiplexing=false,IncludeErrorDetail=false,SearchPath="public,pg_catalog",ApplicationName="LOG33-local-maintenance"};
            var host=settings.Host!;var port=settings.Port;var name=settings.Database!;
            Console.WriteLine($"Local connection target: {host}:{port}; database={name}. Password/connection string are never logged.");
            Need(host is "127.0.0.1" or "localhost" or "::1","Refusing a non-loopback database. This procedure is only for the authorized local DB.");
            Need(!string.IsNullOrWhiteSpace(name)&&name is not ("postgres" or "template0" or "template1"),"Backend must configure the existing Logistics database.");
            var expected=configuration["Migrations:ExpectedDatabase"];
            Need(string.IsNullOrWhiteSpace(expected)||expected==name,"Configured ExpectedDatabase differs; stop for review.");
            Password=settings.Password??"";
            var admin=configuration["maintenance-admin-id"];
            var adminUsername=configuration["maintenance-admin-username"];
            if(string.IsNullOrEmpty(admin)&&string.IsNullOrWhiteSpace(adminUsername))admin=Ask("ID Admin thuc hien audit (khong phai tai khoan DB; khong can mat khau)");
            long actor=0;
            Need(!string.IsNullOrWhiteSpace(adminUsername)||long.TryParse(admin,out actor)&&actor>0,"An explicit existing Admin ID or username is required for audit; no automatic selection.");
            var repo=Directory.GetCurrentDirectory();for(var i=0;i<8&&!File.Exists(Path.Combine(repo,"Logistics.sln"));i++)repo=Directory.GetParent(repo)?.FullName??repo;
            Need(File.Exists(Path.Combine(repo,"Logistics.sln")),"Run this local procedure from the Logistics repository.");
            var backupRoot=configuration["maintenance-backup-root"]??Path.Combine(Directory.GetParent(repo)!.FullName,"Logistics-Backups");
            Need(Path.IsPathFullyQualified(backupRoot),"Absolute backup folder required.");
            Need(!Path.GetFullPath(backupRoot).StartsWith(repo.TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)&&Path.GetFullPath(backupRoot)!=repo,"Backup must be outside repository.");
            Work=Path.Combine(backupRoot,"log33-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N")[..8]);Directory.CreateDirectory(Work);
            Profile=Path.Combine(Work,"tool-profile");Directory.CreateDirectory(Profile);File.WriteAllText(Path.Combine(Profile,"empty-pgpass"),"");
            Need(File.Exists(Path.Combine(Pg,"pg_dump.exe")),"PostgreSQL tools not found.");
            File.WriteAllText(Path.Combine(repo,".artifacts/local-fulfillment-20261206/operator-result-path.txt"),Work);
            await using var live=new NpgsqlConnection(settings.ConnectionString);await live.OpenAsync();
            var identity=(string)(await Scalar(live,"SELECT jsonb_build_object('database',current_database(),'user',current_user,'serverAddress',inet_server_addr(),'serverPort',inet_server_port(),'databaseOid',(SELECT oid FROM pg_database WHERE datname=current_database()),'serverVersion',current_setting('server_version'),'serverStarted',pg_postmaster_start_time())::text"))!;
            var id=JsonDocument.Parse(identity).RootElement;Need(id.GetProperty("database").GetString()==name,"Database identity mismatch.");
            Save("identity.json",id);Console.WriteLine($"Connected to existing database: {name}; server port: {id.GetProperty("serverPort")}.");
            if(string.IsNullOrEmpty(settings.Username))settings.Username=id.GetProperty("user").GetString();
            await using(var account=new NpgsqlCommand("SELECT account_id FROM public.accounts WHERE (account_id=@actor OR username=@username) AND role='ADMIN' AND status='ACTIVE' AND NOT must_change_password",live))
            {account.Parameters.AddWithValue("actor",actor);account.Parameters.AddWithValue("username",adminUsername??"");var value=await account.ExecuteScalarAsync();Need(value is long,"Explicit Admin is not eligible.");actor=(long)value!;}
            Save("actor.json",new{actorId=actor});
            var catalog=new MigrationCatalog();var runner=new DatabaseMigrationRunner(catalog);var config=Config(settings);var status=runner.Run(config,MigrationOperation.Status);
            Save("migration-before.json",status);Need(status.State=="Managed","Existing DB not Managed; stop for history review, no adoption/bootstrap.");
            var allowed=new[]{"20261206_160230_LOG_33_request_dispatched_status.sql","20261206_175907_LOG_33_fulfillment_maintenance.sql"};
            Need(status.Pending.All(allowed.Contains),"Pending migrations outside authorized LOG-33 upgrade; stop for review.");
            var journalBefore=await Journal(live);File.WriteAllText(Path.Combine(Work,"journal-before.json"),journalBefore);
            var before=await States(live);Save("states-before.json",before);var fingerprints=await Fingerprints(live);Save("invariants-before.json",fingerprints);
            var backup=Path.Combine(Work,"database-before.dump");await PgTool("pg_dump.exe",settings,"--dbname",name,"--format=custom","--file",backup);
            var listing=await PgTool("pg_restore.exe",settings,"--list",backup);Need(listing.Contains("TABLE DATA"),"Backup archive lacks data.");
            string sha;using(var file=File.OpenRead(backup))sha=Convert.ToHexString(await SHA256.HashDataAsync(file));
            Save("backup.json",new{path=backup,sha256=sha,bytes=new FileInfo(backup).Length,format="PostgreSQL custom",note="Database only; external attachment files not included."});
            File.WriteAllText(Path.Combine(Work,"RESTORE-INSTRUCTIONS.txt"),"Retain database-before.dump and backup.json outside Git. Restore only into a NEW empty database, never overwrite the application database.\nUse the same PostgreSQL tool version and verified host/port/user from identity.json:\ncreatedb --host <verified-host> --port <verified-port> --username <verified-user> -W <NEW-empty-recovery-database>\npg_restore --host <verified-host> --port <verified-port> --username <verified-user> -W --dbname <NEW-empty-recovery-database> --no-owner --no-privileges --exit-on-error database-before.dump\nThe dump includes database objects/data and original ownership metadata; this restore uses the operator role. External attachment files and cluster globals/roles are not in this database dump. Do not send the dump or credentials to chat.\n");
            var cloneName="log33_restore_"+Guid.NewGuid().ToString("N");var cloneSettings=ForDb(settings,cloneName);
            await Execute(live,$"CREATE DATABASE {cloneName} TEMPLATE template0");Save("restore-target.json",new{database=cloneName,host,port});
            await PgTool("pg_restore.exe",cloneSettings,"--dbname",cloneName,"--no-owner","--no-privileges","--exit-on-error",backup);
            await using(var restored=new NpgsqlConnection(cloneSettings.ConnectionString))
            {
                await restored.OpenAsync();Need((string?)await Scalar(restored,"SELECT current_database()") == cloneName,"Restore target mismatch.");
                Need(before.SequenceEqual(await States(restored)),"Restored request states/versions differ from backup baseline; stop.");
                Need(journalBefore==await Journal(restored),"Restored migration journal mismatch.");
                Need(fingerprints.OrderBy(k=>k.Key).SequenceEqual((await Fingerprints(restored)).OrderBy(k=>k.Key)),"Restored cargo/payment/contract/trip fingerprints differ; stop.");
            }
            var cloneRunner=new DatabaseMigrationRunner(catalog);cloneRunner.Run(Config(cloneSettings),MigrationOperation.Migrate);
            var rehearsal=await Preview(cloneSettings,actor);Save("restore-preview.json",rehearsal);
            var rehearsalReport=await Apply(cloneSettings,rehearsal,"Restore rehearsal of local LOG-33 upgrade");Save("restore-apply.json",rehearsalReport);
            Need(!rehearsalReport.Families.Any(r=>r.Outcome is "Failed" or "Conflict" or "Forbidden"),"Restored rehearsal has failures; live DB unchanged.");
            Save("ready.json",new{phase="BackupRestoredAndRehearsed",database=name,actorId=actor,backupSha256=sha,pending=status.Pending,restoreDatabase=cloneName});
            Counts("Restored real-data rehearsal",rehearsal);Console.WriteLine("Backup restored and rehearsal complete. Evidence folder: "+Work);
            Need(journalBefore==await Journal(live),"Live journal changed since backup; stop for revalidation.");
            Need(before.SequenceEqual(await States(live)),"Live states changed since backup; create a new backup/preview.");
            Need(fingerprints.OrderBy(k=>k.Key).SequenceEqual((await Fingerprints(live)).OrderBy(k=>k.Key)),"Live evidence/money changed since backup; stop for a new backup/preview.");
            runner.Run(config,MigrationOperation.Migrate);var current=runner.Run(config,MigrationOperation.Status);Save("migration-after.json",current);
            Need(current.State=="Managed"&&current.Pending.Length==0,"Migration did not reach Managed/Pending=[].");
            var oldJournal=JsonDocument.Parse(journalBefore).RootElement.EnumerateArray().Select(e=>e.GetRawText()).ToArray();
            var newJournal=await Journal(live);File.WriteAllText(Path.Combine(Work,"journal-after.json"),newJournal);
            Need(oldJournal.SequenceEqual(JsonDocument.Parse(newJournal).RootElement.EnumerateArray().Take(oldJournal.Length).Select(e=>e.GetRawText())),"Prior migration journal changed; stop.");
            var previewStates=await States(live);var previewAudits=await Scalar(live,"SELECT count(*) FROM audit_logs");
            var plan=await Preview(settings,actor);Save("live-preview.json",plan);Counts("LIVE preview",plan);
            Need(previewStates.SequenceEqual(await States(live))&&Equals(previewAudits,await Scalar(live,"SELECT count(*) FROM audit_logs")),"Preview observed request/version/audit changes; stop for review.");
            Save("preview-ready.json",new{phase="LivePreviewReadOnly",planId=plan.PlanId,actorId=actor});
            foreach(var family in plan.Families.Where(f=>f.Group!="A"))
            {
                Console.WriteLine($"{family.RequestCode} [{family.Group}]: {string.Join("; ",family.Reasons)}");
                foreach(var change in family.Changes)Console.WriteLine($"  {change.RequestCode}: {change.Before} -> {change.After}");
            }
            if(configuration["maintenance-apply-reviewed"]!="true"&&Ask("Nhap APPLY de ap nhom B da preview, hoac Enter de dung")!="APPLY")
            {Console.WriteLine("Stopped after verified backup/migration/preview; request statuses were not applied. Evidence: "+Work);return 0;}
            var report=await Apply(settings,plan,"User-authorized local LOG-33 historical status upgrade; restored backup and reviewed preview");Save("live-apply.json",report);
            Save("states-after.json",await States(live));var afterPlan=await Preview(settings,actor);Save("live-preview-after.json",afterPlan);Counts("LIVE after",afterPlan);
            var invariantsAfter=await Fingerprints(live);Save("invariants-after.json",invariantsAfter);
            Need(fingerprints.OrderBy(k=>k.Key).SequenceEqual(invariantsAfter.OrderBy(k=>k.Key)),"Evidence/payment/trip/contract changed; investigate, do not retry blindly.");
            Need(!report.Families.Any(r=>r.Outcome is "Failed" or "Conflict" or "Forbidden"),"Some families failed/conflicted; read report before continuing.");
            var replayStates=await States(live);var replayAudits=await Scalar(live,"SELECT count(*) FROM audit_logs");
            Save("live-replay.json",await Apply(settings,plan,"Controlled replay verification after successful local upgrade"));
            Need(replayStates.SequenceEqual(await States(live))&&Equals(replayAudits,await Scalar(live,"SELECT count(*) FROM audit_logs")),"Replay changed state/version/audit; stop.");
            await using(var audit=new NpgsqlCommand("SELECT COALESCE(jsonb_agg(jsonb_build_object('entityId',entity_id,'actorId',actor_account_id,'action',action,'reason',reason,'metadata',metadata,'createdAt',created_at) ORDER BY audit_log_id),'[]'::jsonb)::text FROM audit_logs WHERE action='REQUEST_FULFILLMENT_UPGRADED' AND metadata->>'planId'=@id",live))
            {audit.Parameters.AddWithValue("id",plan.PlanId.ToString());File.WriteAllText(Path.Combine(Work,"upgrade-audit.json"),(string)(await audit.ExecuteScalarAsync())!);}
            Save("applied.json",new{phase="LiveApplied",planId=plan.PlanId,report.Families,apiVerified=false,wpfVerified=false});
            Console.WriteLine("DB apply complete. Restart the backend normally, refresh request/contract WPF views, then verify API/WPF separately; this command does not claim UI verification.");
            Console.WriteLine("Finished. Backup/restored clone retained. Evidence: "+Work);return 0;
        }
        catch(Exception e)
        {
            var message=e is ProcedureException?e.Message:e is PostgresException p?"PostgreSQL SQLSTATE "+p.SqlState:e is MigrationValidationException?"Migration history/configuration validation failed; review catalog without sharing secrets.":string.Join(" -> ",SafeFailure(e));
            Console.Error.WriteLine("STOP: "+message+". No blind retry. Prior commits may persist; inspect files/read back.");if(Work.Length>0)Save("stopped.json",new{at=DateTimeOffset.UtcNow,message});return 1;
        }
        finally{Password="";}
    }
    static IEnumerable<string> SafeFailure(Exception error)
    {
        for(Exception? e=error;e!=null;e=e.InnerException)
            yield return e is System.Net.Sockets.SocketException s?$"SocketError:{s.SocketErrorCode}":e is PostgresException p?$"SQLSTATE:{p.SqlState}":e.GetType().Name;
    }
    sealed record State(long Id,string Code,string Status,long Version);
}
