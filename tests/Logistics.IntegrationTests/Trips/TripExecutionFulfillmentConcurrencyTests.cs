using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.TransportRequests;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.TransportRequests;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Logistics.IntegrationTests.Trips;

public sealed partial class TripExecutionPostgreSqlTests
{
    private static async Task<(string Status,long Version,int Audits,int Commands)> ReconcileState(ReturnSourceFixture f,long request)
    {
        var row=await f.Db.TransportRequests.AsNoTracking().SingleAsync(r=>r.Id==request);
        return(row.Status.ToString(),row.RowVersion,await f.Db.AuditLogs.CountAsync(),await f.Db.IdempotencyRequests.CountAsync());
    }

    [Log31Fact]
    public async Task FulfillmentReconcileLockTimeoutIs409AndSameCommandSucceedsAfterReleaseWithoutDuplicateWrites()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();
        var request=await RequestFor(f,await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10));
        var progress=await Progress(f,request);
        var command=new ReconcileRequestFulfillment(progress.RequestRowVersion,Guid.NewGuid(),progress.Basis,"Kiểm tra cạnh tranh bằng dữ liệu tổng hợp");
        var before=await ReconcileState(f,request);
        await using var app=new TripExecutionApiFactory();using var http=app.CreateClient();
        http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",await app.TokenAsync(f.Admin));
        var path=$"/api/transport-requests/{request}/fulfillment/reconcile";
        await using(var held=await f.Connection.BeginTransactionAsync())
        {
            await new NpgsqlCommand($"SELECT 1 FROM transport_requests WHERE request_id={request} FOR UPDATE",f.Connection,held).ExecuteScalarAsync();
            var response=await http.PostAsJsonAsync(path,command);
            Assert.Equal(HttpStatusCode.Conflict,response.StatusCode);
            var error=await response.Content.ReadAsStringAsync();
            Assert.Contains("tải lại",System.Text.RegularExpressions.Regex.Unescape(error));
            Assert.DoesNotContain("55P03",error);Assert.DoesNotContain("Npgsql",error);
            await held.RollbackAsync();
        }
        Assert.Equal(before,await ReconcileState(f,request));
        Assert.Null(f.Db.Database.CurrentTransaction);
        var fresh=(await http.GetFromJsonAsync<RequestFulfillment>($"/api/transport-requests/{request}/fulfillment"))!;
        Assert.Equal(command.Basis,fresh.Basis);Assert.Equal(command.RowVersion,fresh.RequestRowVersion);
        // No commit occurred: the same command can be deliberately confirmed after re-reading.
        Assert.Equal(HttpStatusCode.OK,(await http.PostAsJsonAsync(path,command)).StatusCode);
        var committed=await ReconcileState(f,request);
        Assert.Equal(before.Audits+1,committed.Audits);Assert.Equal(before.Commands+1,committed.Commands);
        Assert.Equal(HttpStatusCode.OK,(await http.PostAsJsonAsync(path,command)).StatusCode);
        Assert.Equal(committed,await ReconcileState(f,request));
        Assert.Equal(1,await f.Db.IdempotencyRequests.CountAsync(i=>i.IdempotencyKey==command.CommandId.ToString("N")));
    }

    [Log31Fact]
    public async Task FulfillmentReconcileWrappedWriteConflictsRollbackAndUnrelatedDatabaseErrorStays500()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();
        var request=await RequestFor(f,await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10));
        await using var app=new TripExecutionApiFactory();using var http=app.CreateClient();
        http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",await app.TokenAsync(f.Admin));
        var path=$"/api/transport-requests/{request}/fulfillment/reconcile";
        foreach(var code in new[]{"55P03","40P01","40001","23514"})
        {
            var p=await Progress(f,request);
            var command=new ReconcileRequestFulfillment(p.RequestRowVersion,Guid.NewGuid(),p.Basis,"Synthetic write conflict");
            var before=await ReconcileState(f,request);
            // Exercise real PostgreSQL transaction failure at EF SaveChanges (wrapped in DbUpdateException).
            // These codes are injected deterministically, not a claim of scheduling a natural deadlock.
            await f.Sql($"CREATE FUNCTION reconcile_write_failure() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN IF NEW.action=''REQUEST_FULFILLMENT_RECONCILED'' THEN RAISE EXCEPTION ''synthetic regression'' USING ERRCODE=''{code}''; END IF; RETURN NEW; END'; CREATE TRIGGER reconcile_write_failure BEFORE INSERT ON audit_logs FOR EACH ROW EXECUTE FUNCTION reconcile_write_failure()");
            try
            {
                var response=await http.PostAsJsonAsync(path,command);
                Assert.Equal(code=="23514"?HttpStatusCode.InternalServerError:HttpStatusCode.Conflict,response.StatusCode);
                Assert.Equal(before,await ReconcileState(f,request));
                Assert.False(await f.Db.IdempotencyRequests.AnyAsync(i=>i.IdempotencyKey==command.CommandId.ToString("N")));
            }
            finally{await f.Sql("DROP TRIGGER reconcile_write_failure ON audit_logs; DROP FUNCTION reconcile_write_failure()");}
            Assert.Equal(HttpStatusCode.OK,(await http.PostAsJsonAsync(path,command)).StatusCode);
            var committed=await ReconcileState(f,request);
            Assert.Equal(HttpStatusCode.OK,(await http.PostAsJsonAsync(path,command)).StatusCode);
            Assert.Equal(committed,await ReconcileState(f,request));
        }
    }

    [Log31Fact]
    public async Task FulfillmentReadForUpdateContractLockConflictRequiresCallerRollbackThenRecovers()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();
        var request=await RequestFor(f,await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10));
        var contract=(await Progress(f,request)).CurrentContractId;Assert.NotNull(contract);
        await using var connection=await Logistics.IntegrationTests.Support.Log31PostgreSql.OpenVerifiedAsync();
        await using var db=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(connection).Options);
        var service=new RequestFulfillmentService(db,f.Clock);
        await using(var held=await f.Connection.BeginTransactionAsync())
        {
            await new NpgsqlCommand($"SELECT 1 FROM contracts WHERE contract_id={contract} FOR UPDATE",f.Connection,held).ExecuteScalarAsync();
            await using(var tx=await db.Database.BeginTransactionAsync())
            {
                var error=await Assert.ThrowsAsync<ConflictException>(()=>service.ReadForUpdateAsync(request));
                Assert.Equal("55P03",Assert.IsType<PostgresException>(error.InnerException).SqlState);
                await tx.RollbackAsync(); // The caller owns this transaction, including failure cleanup.
            }
            await held.RollbackAsync();
        }
        Assert.Null(db.Database.CurrentTransaction);
        await using var retry=await db.Database.BeginTransactionAsync();
        Assert.Equal(request,(await service.ReadForUpdateAsync(request)).RequestId);
        await retry.RollbackAsync();
    }

    [Log31Fact]
    public async Task FulfillmentReconcileHttpValidationVersionBasisAndPermissionsRemainEnforced()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();
        var request=await RequestFor(f,await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10));
        var p=await Progress(f,request);var before=await ReconcileState(f,request);
        var valid=new ReconcileRequestFulfillment(p.RequestRowVersion,Guid.NewGuid(),p.Basis,"Synthetic validation");
        await using var app=new TripExecutionApiFactory();using var http=app.CreateClient();
        var path=$"/api/transport-requests/{request}/fulfillment/reconcile";
        http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",await app.TokenAsync(f.DriverAccount));
        Assert.Equal(HttpStatusCode.Forbidden,(await http.PostAsJsonAsync(path,valid)).StatusCode);
        http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",await app.TokenAsync(f.Admin));
        foreach(var bad in new[]{valid with{CommandId=Guid.Empty},valid with{Basis=" "},valid with{Reason=" "},valid with{Reason=new string('x',1001)}})
            Assert.Equal(HttpStatusCode.BadRequest,(await http.PostAsJsonAsync(path,bad)).StatusCode);
        foreach(var stale in new[]{valid with{RowVersion=p.RequestRowVersion+1},valid with{Basis="stale-basis"}})
            Assert.Equal(HttpStatusCode.Conflict,(await http.PostAsJsonAsync(path,stale)).StatusCode);
        // Preserve P1240 and reject malformed root evidence without any partial command.
        var malformed=await f.Id($"INSERT INTO transport_requests(request_code,customer_id,parent_request_id,request_type,source_type,status,created_by_account_id) SELECT 'RECONCILE-CYCLE',customer_id,request_id,'REDELIVERY','MANUAL','DRAFT',{f.Admin} FROM transport_requests WHERE request_id={request} RETURNING request_id");
        await f.Sql($"UPDATE transport_requests SET parent_request_id=request_id WHERE request_id={malformed}");
        Assert.Equal(HttpStatusCode.Conflict,(await http.PostAsJsonAsync($"/api/transport-requests/{malformed}/fulfillment/reconcile",valid)).StatusCode);
        var after=await ReconcileState(f,request);Assert.Equal(before.Audits,after.Audits);Assert.Equal(before.Commands,after.Commands);
    }
}
