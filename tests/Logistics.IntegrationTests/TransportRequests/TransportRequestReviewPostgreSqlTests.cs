using Logistics.Application.Authentication.Abstractions;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Domain.ValueObjects;
using Logistics.Infrastructure.Customers;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.TransportRequests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using System.Data.Common;
using System.Data;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net;
using System.Text.Json;

namespace Logistics.IntegrationTests.TransportRequests;

public sealed partial class TransportRequestPostgreSqlTests
{
    private static TransportRequestReviewService Reviewer(LogisticsDbContext db, IServiceAreaValidator? area=null,
        ITransportRequestReadService? read=null) => new(db,read??new TransportRequestReadService(db),
            new CustomerService(db,new(),Options.Create(new CustomerEmailVerificationOptions
                { VerificationUrl="https://example.invalid/verify",TokenLifetimeHours=24 }),TimeProvider.System,new NoMail()),
            area??new Area(),TimeProvider.System);

    private static async Task<long> ReviewActor()
    {
        await using var db=Db();
        var admin=await db.Accounts.SingleOrDefaultAsync(a=>a.Role==AccountRole.Admin);
        if(admin is not null)return admin.Id;
        admin=new Account { Username="review-test-admin",PasswordHash=new string('x',60),Role=AccountRole.Admin,MustChangePassword=false };
        db.Accounts.Add(admin);await db.SaveChangesAsync();return admin.Id;
    }

    private static async Task<TransportRequestDetailResponse> PendingReview()
    {
        var customer=await Customer();await using var db=Db();
        var draft=await Service(db).CreateDraftAsync(Input(customer));
        return await Service(db).SubmitAsync(draft.Request.Id,new(){RowVersion=draft.Request.RowVersion});
    }

    private sealed class ReviewArea(bool? inside, bool fail=false) : IServiceAreaValidator
    {
        public int Calls;
        public ServiceAreaResult Validate(GeoCoordinate point)
        { Calls++;if(fail)throw new GeoProviderException(GeoFailure.ServiceAreaUnavailable);return new(point,inside,null,"test"); }
    }

    [Log21PostgreSqlFact]
    public async Task ApprovePersistsMetadataVersionAuditAndWarnsForPastTimes()
    {
        var actor=await ReviewActor();var pending=await PendingReview();
        await using(var setup=Db())await setup.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.transport_requests SET requested_pickup_at=now()-interval '2 hours',requested_delivery_at=now()-interval '1 hour' WHERE request_id={pending.Request.Id}");
        await using var db=Db();pending=await new TransportRequestReadService(db).GetByIdAsync(pending.Request.Id);
        var approved=await Reviewer(db).ApproveAsync(pending.Request.Id,new(){RowVersion=pending.Request.RowVersion},actor);
        Assert.Equal("Approved",approved.Request.Status);Assert.NotNull(approved.Request.ApprovedAt);
        Assert.True(approved.Request.RowVersion>pending.Request.RowVersion);
        Assert.Equal(pending.RequestedPickupAt,approved.RequestedPickupAt);
        Assert.Contains(approved.ReviewWarnings,w=>w.Code=="RequestedTimeElapsed");
        await using var check=Db();var root=await check.TransportRequests.SingleAsync(r=>r.Id==pending.Request.Id);
        Assert.Equal(actor,root.ApprovedByAccountId);
        var audit=await check.AuditLogs.SingleAsync(a=>a.EntityType=="TRANSPORT_REQUEST"&&a.EntityId==root.Id);
        Assert.Equal("REQUEST_APPROVED",audit.Action);Assert.Equal(actor,audit.ActorAccountId);Assert.Equal(root.ApprovedAt,audit.CreatedAt);
        Assert.False(await check.Quotations.AnyAsync(q=>q.RequestId==root.Id));Assert.False(await check.Trips.AnyAsync(t=>t.RequestId==root.Id));
    }

    [Log21PostgreSqlFact]
    public async Task ApprovalRechecksOutsideAndUnknownButRejectNeverCallsArea()
    {
        var actor=await ReviewActor();var pending=await PendingReview();
        await using(var db=Db())
        {
            var outside=new ReviewArea(false);
            var warning=await Assert.ThrowsAsync<RequestReviewAcknowledgmentException>(()=>Reviewer(db,outside).ApproveAsync(pending.Request.Id,new(){RowVersion=pending.Request.RowVersion},actor));
            Assert.Contains(warning.Warnings,w=>w.Code=="OutsideServiceArea"&&w.StopIds.Count==2);
        }
        await using(var db=Db())
            await Assert.ThrowsAsync<GeoProviderException>(()=>Reviewer(db,new ReviewArea(null)).ApproveAsync(pending.Request.Id,new(){RowVersion=pending.Request.RowVersion,AcknowledgeOutsideWarning=true},actor));
        await using(var db=Db())
        {
            var result=await Reviewer(db,new ReviewArea(false)).ApproveAsync(pending.Request.Id,new(){RowVersion=pending.Request.RowVersion,AcknowledgeOutsideWarning=true},actor);
            Assert.Equal("OutsideWarning",result.GeographicStatus);Assert.Null(result.GeographicOverrideReason);
            var audit=await db.AuditLogs.AsNoTracking().SingleAsync(a=>a.EntityId==pending.Request.Id&&a.Action=="REQUEST_APPROVED");
            var decision=audit.Metadata!.RootElement.GetProperty("decision");
            Assert.True(decision.GetProperty("acknowledgeOutsideWarning").GetBoolean());
            Assert.Equal(pending.Stops.Select(s=>s.Id).Order(),decision.GetProperty("outsideStopIds").EnumerateArray().Select(v=>v.GetInt64()).Order());
        }
        var reject=await PendingReview();var failedArea=new ReviewArea(null,true);
        await using(var db=Db())
        {
            var result=await Reviewer(db,failedArea).RejectAsync(reject.Request.Id,new(){RowVersion=reject.Request.RowVersion,Reason="  Không phù hợp  "},actor);
            Assert.Equal("Không phù hợp",result.Request.RejectionReason);Assert.NotNull(result.Request.RejectedAt);Assert.Equal(0,failedArea.Calls);
        }
    }

    [Log21PostgreSqlFact]
    public async Task ApprovalRechecksCustomerStructureAndLocationConfirmation()
    {
        var actor=await ReviewActor();var pending=await PendingReview();
        await using(var setup=Db())await setup.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.customers SET is_active=false WHERE customer_id={pending.Request.CustomerId}");
        await using(var db=Db())await Assert.ThrowsAsync<BadRequestException>(()=>Reviewer(db).ApproveAsync(pending.Request.Id,new(){RowVersion=pending.Request.RowVersion},actor));
        await using(var setup=Db())
        {
            await setup.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.customers SET is_active=true WHERE customer_id={pending.Request.CustomerId}");
            await setup.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.request_stops SET location_confirmed_at=NULL WHERE request_id={pending.Request.Id}");
        }
        await using(var db=Db())await Assert.ThrowsAsync<ValidationException>(()=>Reviewer(db).ApproveAsync(pending.Request.Id,new(){RowVersion=pending.Request.RowVersion},actor));
        await using var check=Db();Assert.Empty(await check.AuditLogs.Where(a=>a.EntityId==pending.Request.Id&&a.EntityType=="TRANSPORT_REQUEST").ToArrayAsync());
    }

    [Log21PostgreSqlFact]
    public async Task ActionsRejectStaleVersionWrongStatesAndInvalidActors()
    {
        var actor=await ReviewActor();var pending=await PendingReview();
        foreach(var action in new[]{"approve","reject","delete"})
        {
            await using var db=Db();
            await Assert.ThrowsAsync<ConflictException>(()=>action=="approve"
                ? (Task)Reviewer(db).ApproveAsync(pending.Request.Id,new(){RowVersion=pending.Request.RowVersion+99},actor)
                : action=="reject" ? Reviewer(db).RejectAsync(pending.Request.Id,new(){RowVersion=pending.Request.RowVersion+99,Reason="Lý do kiểm thử"},actor)
                : Reviewer(db).DeleteDraftAsync(pending.Request.Id,new(){RowVersion=pending.Request.RowVersion},actor));
        }
        await using(var db=Db())await Assert.ThrowsAsync<ForbiddenException>(()=>Reviewer(db).RejectAsync(pending.Request.Id,new(){RowVersion=pending.Request.RowVersion,Reason="Lý do kiểm thử"},long.MaxValue));
        await using(var setup=Db())await setup.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.accounts SET status='LOCKED' WHERE account_id={actor}");
        try { await using var db=Db();await Assert.ThrowsAsync<ForbiddenException>(()=>Reviewer(db).RejectAsync(pending.Request.Id,new(){RowVersion=pending.Request.RowVersion,Reason="Lý do kiểm thử"},actor)); }
        finally {await using var setup=Db();await setup.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.accounts SET status='ACTIVE' WHERE account_id={actor}");}
        await using(var db=Db())
        {
            var result=await Reviewer(db).RejectAsync(pending.Request.Id,new(){RowVersion=pending.Request.RowVersion,Reason="Lý do kiểm thử"},actor);
            await Assert.ThrowsAsync<ConflictException>(()=>Reviewer(db).RejectAsync(result.Request.Id,new(){RowVersion=result.Request.RowVersion,Reason="Lý do kiểm thử lần hai"},actor));
            await Assert.ThrowsAsync<ConflictException>(()=>Reviewer(db).ApproveAsync(result.Request.Id,new(){RowVersion=result.Request.RowVersion},actor));
        }
    }

    private sealed class FailAudit : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result,CancellationToken token=default)
        {
            if(eventData.Context!.ChangeTracker.Entries<AuditLog>().Any(e=>e.State==EntityState.Added))throw new IOException("Synthetic audit failure");
            return ValueTask.FromResult(result);
        }
    }
    private static LogisticsDbContext Intercepted(params IInterceptor[] interceptors)
    {
        var cs=Environment.GetEnvironmentVariable("LOGISTICS_LOG21_TEST_DATABASE");
        if(new NpgsqlConnectionStringBuilder(cs).Database?.StartsWith("test_log21_",StringComparison.Ordinal)!=true)throw new InvalidOperationException("Dedicated DB required.");
        return new(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(cs).AddInterceptors(interceptors).Options);
    }

    [Log21PostgreSqlFact]
    public async Task AuditOrResponseFailureRollsBackDecisionAndVersion()
    {
        var actor=await ReviewActor();var pending=await PendingReview();
        await using(var db=Intercepted(new FailAudit()))await Assert.ThrowsAsync<IOException>(()=>Reviewer(db).RejectAsync(pending.Request.Id,new(){RowVersion=pending.Request.RowVersion,Reason="Lý do kiểm thử"},actor));
        await using(var db=Db())await Assert.ThrowsAsync<IOException>(()=>Reviewer(db,read:new FailingRead()).ApproveAsync(pending.Request.Id,new(){RowVersion=pending.Request.RowVersion},actor));
        await using var check=Db();var root=await check.TransportRequests.SingleAsync(r=>r.Id==pending.Request.Id);
        Assert.Equal(TransportRequestStatus.PendingReview,root.Status);Assert.Equal(pending.Request.RowVersion,root.RowVersion);
        Assert.Null(root.ApprovedAt);Assert.Null(root.RejectedAt);Assert.False(await check.AuditLogs.AnyAsync(a=>a.EntityId==root.Id&&a.EntityType=="TRANSPORT_REQUEST"));
    }

    [Log21PostgreSqlFact]
    public async Task DeleteHidesEveryReadWriteAndPreservesChildrenAndSourceType()
    {
        var actor=await ReviewActor();var customer=await Customer();TransportRequestDetailResponse draft;
        await using(var setup=Db())draft=await Service(setup).CreateDraftAsync(Input(customer));
        await using(var setup=Db())await setup.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.transport_requests SET source_type='EXCEL' WHERE request_id={draft.Request.Id}");
        await using(var read=Db())draft=await new TransportRequestReadService(read).GetByIdAsync(draft.Request.Id);
        await using(var db=Db())
        {
            var deleted=await Reviewer(db).DeleteDraftAsync(draft.Request.Id,new(){RowVersion=draft.Request.RowVersion},actor);
            Assert.True(deleted.RowVersion>draft.Request.RowVersion);
        }
        await using(var check=Db())
        {
            var root=await check.TransportRequests.Include(r=>r.Stops).Include(r=>r.CargoLots).SingleAsync(r=>r.Id==draft.Request.Id);
            Assert.Equal(TransportRequestStatus.Draft,root.Status);Assert.Equal(actor,root.DeletedByAccountId);
            Assert.Equal(draft.Stops.Select(s=>s.Id).Order(),root.Stops.Select(s=>s.Id).Order());Assert.Equal(draft.CargoLots.Single().Quantity,root.CargoLots.Single().Quantity);
            var read=new TransportRequestReadService(check);
            Assert.DoesNotContain(await read.GetListAsync(),r=>r.Id==root.Id);
            var page=await read.GetPageAsync(new(){CustomerId=customer,Search=draft.Request.RequestCode,Status="Draft",PageSize=1});
            Assert.Equal(0,page.TotalCount);Assert.Empty(page.Items);
            await Assert.ThrowsAsync<NotFoundException>(()=>read.GetByIdAsync(root.Id));
        }
        // Fresh contexts for each failed operation; an old Map receipt cannot bypass active root lookup.
        await using(var db=Db())await Assert.ThrowsAsync<NotFoundException>(()=>Service(db).UpdateDraftAsync(draft.Request.Id,Update(draft)));
        await using(var db=Db())await Assert.ThrowsAsync<NotFoundException>(()=>Service(db).SubmitAsync(draft.Request.Id,new(){RowVersion=draft.Request.RowVersion}));
        await using(var db=Db())await Assert.ThrowsAsync<NotFoundException>(()=>Reviewer(db).RejectAsync(draft.Request.Id,new(){RowVersion=draft.Request.RowVersion,Reason="Lý do kiểm thử"},actor));
        await using(var db=Db())await Assert.ThrowsAsync<NotFoundException>(()=>Reviewer(db).ApproveAsync(draft.Request.Id,new(){RowVersion=draft.Request.RowVersion},actor));
        await using(var db=Db())await Assert.ThrowsAsync<NotFoundException>(()=>Reviewer(db).DeleteDraftAsync(draft.Request.Id,new(){RowVersion=draft.Request.RowVersion},actor));
    }

    private sealed class RootGate : DbCommandInterceptor
    {
        private int entered;
        public TaskCompletionSource Locked {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,CommandExecutedEventData eventData,
            DbDataReader result,CancellationToken token=default)
        {
            if(command.CommandText.Contains("transport_requests",StringComparison.Ordinal)&&command.CommandText.Contains("FOR UPDATE",StringComparison.Ordinal)&&Interlocked.Exchange(ref entered,1)==0)
            {Locked.TrySetResult();await Release.Task.WaitAsync(TimeSpan.FromSeconds(20),token);}
            return result;
        }
    }
    private static async Task WaitForBlocked(int pid)
    {
        await using var observer=Db();await observer.Database.OpenConnectionAsync();
        var connection=(NpgsqlConnection)observer.Database.GetDbConnection();var watch=Stopwatch.StartNew();
        while(watch.Elapsed<TimeSpan.FromSeconds(10))
        {
            await using var cmd=new NpgsqlCommand("SELECT cardinality(pg_blocking_pids(@pid))>0",connection);cmd.Parameters.AddWithValue("pid",pid);
            if(await cmd.ExecuteScalarAsync() is true)return;
            await Task.Delay(20); // Poll observed lock state; elapsed time is never used as proof of ordering.
        }
        throw new TimeoutException("Expected PostgreSQL lock wait was not observed.");
    }
    private static async Task<bool> Decision(Task task)
    {try{await task;return true;}catch(ConflictException){return false;}catch(NotFoundException){return false;}}

    [Log21PostgreSqlFact]
    public async Task RealConnections_ApproveVsReject_ExactlyOneDecisionAndAudit()
    {
        var actor=await ReviewActor();var pending=await PendingReview();var gate=new RootGate();
        await using var first=Intercepted(gate);await using var second=Db();await second.Database.OpenConnectionAsync();
        var approve=Decision(Reviewer(first).ApproveAsync(pending.Request.Id,new(){RowVersion=pending.Request.RowVersion},actor));
        await gate.Locked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var reject=Decision(Reviewer(second).RejectAsync(pending.Request.Id,new(){RowVersion=pending.Request.RowVersion,Reason="Lý do kiểm thử"},actor));
        try{await WaitForBlocked(((NpgsqlConnection)second.Database.GetDbConnection()).ProcessID);}finally{gate.Release.TrySetResult();}
        Assert.Equal(new[]{true,false},await Task.WhenAll(approve,reject));
        await using var check=Db();Assert.Equal(1,await check.AuditLogs.CountAsync(a=>a.EntityType=="TRANSPORT_REQUEST"&&a.EntityId==pending.Request.Id));
    }

    private static async Task DeleteRace(bool submit)
    {
        var actor=await ReviewActor();var customer=await Customer();TransportRequestDetailResponse draft;
        await using(var setup=Db())draft=await Service(setup).CreateDraftAsync(Input(customer));
        var gate=new RootGate();await using var first=Intercepted(gate);await using var second=Db();await second.Database.OpenConnectionAsync();
        var delete=Decision(Reviewer(first).DeleteDraftAsync(draft.Request.Id,new(){RowVersion=draft.Request.RowVersion},actor));
        await gate.Locked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var other=Decision(submit?Service(second).SubmitAsync(draft.Request.Id,new(){RowVersion=draft.Request.RowVersion}):Service(second).UpdateDraftAsync(draft.Request.Id,Update(draft)));
        try{await WaitForBlocked(((NpgsqlConnection)second.Database.GetDbConnection()).ProcessID);}finally{gate.Release.TrySetResult();}
        Assert.Equal(new[]{true,false},await Task.WhenAll(delete,other));
    }
    [Log21PostgreSqlFact] public Task RealConnections_DeleteVsSubmit()=>DeleteRace(true);
    [Log21PostgreSqlFact] public Task RealConnections_DeleteVsUpdate()=>DeleteRace(false);

    [Log21PostgreSqlFact]
    public async Task RealLockTimeoutRollsBackThenFreshDecisionSucceeds()
    {
        var actor=await ReviewActor();var pending=await PendingReview();
        await using var holder=Db();await using var tx=await holder.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await holder.TransportRequests.FromSqlInterpolated($"SELECT * FROM public.transport_requests WHERE request_id={pending.Request.Id} FOR UPDATE").ToListAsync();
        await using(var db=Db())await Assert.ThrowsAsync<ConflictException>(()=>Reviewer(db).ApproveAsync(pending.Request.Id,new(){RowVersion=pending.Request.RowVersion},actor));
        await tx.RollbackAsync();
        await using var fresh=Db();var result=await Reviewer(fresh).RejectAsync(pending.Request.Id,new(){RowVersion=pending.Request.RowVersion,Reason="Lý do kiểm thử"},actor);
        Assert.Equal("Rejected",result.Request.Status);
    }

    [Log21PostgreSqlFact]
    public async Task RealDeadlockVictimRollsBackAuditAndDecision()
    {
        var actor=await ReviewActor();var pending=await PendingReview();var gate=new RootGate();
        await using var holder=Db();await using var held=await holder.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await holder.Database.ExecuteSqlRawAsync("SET LOCAL deadlock_timeout='10s'");
        await holder.Accounts.FromSqlInterpolated($"SELECT * FROM public.accounts WHERE account_id={actor} FOR UPDATE").ToListAsync();
        await using var victim=Intercepted(gate);await victim.Database.OpenConnectionAsync();
        await victim.Database.ExecuteSqlRawAsync("SET deadlock_timeout='100ms'");
        var review=Reviewer(victim).ApproveAsync(pending.Request.Id,new(){RowVersion=pending.Request.RowVersion},actor);
        await gate.Locked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var blocked=holder.TransportRequests.FromSqlInterpolated($"SELECT * FROM public.transport_requests WHERE request_id={pending.Request.Id} FOR UPDATE").ToListAsync();
        try{await WaitForBlocked(((NpgsqlConnection)holder.Database.GetDbConnection()).ProcessID);}finally{gate.Release.TrySetResult();}
        await Assert.ThrowsAsync<ConflictException>(()=>review);await blocked;await held.RollbackAsync();
        await using var check=Db();var root=await check.TransportRequests.SingleAsync(r=>r.Id==pending.Request.Id);
        Assert.Equal(TransportRequestStatus.PendingReview,root.Status);Assert.Equal(pending.Request.RowVersion,root.RowVersion);
        Assert.False(await check.AuditLogs.AnyAsync(a=>a.EntityType=="TRANSPORT_REQUEST"&&a.EntityId==root.Id));
    }
}

public sealed partial class TransportRequestPostgreSqlTests
{
    private sealed class QuotaFixture : IAsyncDisposable
    {
        public LogisticsDbContext Setup {get;}=Db();
        public long Actor,Source,Origin,Child,Lot;public string Kind="";
        public NpgsqlConnection Connection=>(NpgsqlConnection)Setup.Database.GetDbConnection();
        public async Task<long> Scalar(string sql,params NpgsqlParameter[] parameters)
        {await using var cmd=new NpgsqlCommand(sql,Connection);cmd.Parameters.AddRange(parameters);return Convert.ToInt64(await cmd.ExecuteScalarAsync());}
        public Task<long> NewChild(string suffix)=>Scalar("SELECT pg_temp.make_request(@code,@source)",new NpgsqlParameter("code","R-"+suffix+Guid.NewGuid().ToString("N")[..10]),new NpgsqlParameter("source",Source));
        public async Task<TransportRequestDetailResponse> Detail()
        {await using var db=Db();return await new Logistics.Infrastructure.TransportRequests.TransportRequestReadService(db).GetByIdAsync(Child);}
        public Task<long> ActiveTotal()=>Scalar("SELECT COALESCE(sum(c.quantity),0)::bigint FROM public.cargo_lots c JOIN public.transport_requests r ON r.request_id=c.request_id AND r.deleted_at IS NULL WHERE c.origin_cargo_lot_id=@origin AND c.supplement_source=@kind",new NpgsqlParameter("origin",Origin),new NpgsqlParameter("kind",Kind));
        public ValueTask DisposeAsync()=>Setup.DisposeAsync();
    }

    private static async Task<QuotaFixture> QuotaSetup(bool warehouse,decimal quantity=3)
    {
        var f=new QuotaFixture { Actor=await ReviewActor(),Kind=warehouse?"WAREHOUSE_RETURN":"UNCOLLECTED" };
        try
        {
            await f.Setup.Database.OpenConnectionAsync();await using var tx=await f.Setup.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            var sql=File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"TransportRequests","Sql","request_review_schema_fixture.sql"));
            sql=sql[sql.IndexOf("CREATE TEMP TABLE",StringComparison.Ordinal)..sql.IndexOf("DO $tests$",StringComparison.Ordinal)];
            // Literal fixture DDL contains JSON braces, not EF composite-format placeholders.
            await using(var fixtureCommand=new NpgsqlCommand(sql,f.Connection))
                await fixtureCommand.ExecuteNonQueryAsync();
            var customer=await Customer();var tag=Guid.NewGuid().ToString("N")[..14];
            await f.Setup.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO pg_temp.review_ids(name,id) VALUES('customer',{customer})");
            var account=await f.Scalar("INSERT INTO public.accounts(username,password_hash,role,must_change_password) VALUES(@code,repeat('x',60),'DRIVER',false) RETURNING account_id",new NpgsqlParameter("code","DR-"+tag));
            var driver=await f.Scalar("INSERT INTO public.drivers(account_id,driver_code,full_name,phone,license_number,license_expires_at) VALUES(@account,@code,'Synthetic Driver',@phone,@license,current_date+365) RETURNING driver_id",new NpgsqlParameter("account",account),new NpgsqlParameter("code","DR-"+tag),new NpgsqlParameter("phone","09"+account.ToString("D8")),new NpgsqlParameter("license","LIC-"+tag));
            await f.Setup.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO pg_temp.review_ids(name,id) VALUES('driver',{driver})");
            var pricing=await f.Scalar("INSERT INTO public.pricing_rules(rule_code,price_per_kg,effective_from) VALUES(@code,1,now()) RETURNING pricing_rule_id",new NpgsqlParameter("code","PR-"+tag));
            await f.Setup.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO pg_temp.review_ids(name,id) VALUES('pricing',{pricing})");
            await using(var command=new NpgsqlCommand("SELECT pg_temp.make_source(@code,true)::text",f.Connection))
            {
                command.Parameters.AddWithValue("code","S-"+tag);
                using var result=System.Text.Json.JsonDocument.Parse((string)(await command.ExecuteScalarAsync())!);
                f.Source=result.RootElement.GetProperty("request").GetInt64();f.Origin=result.RootElement.GetProperty("lot").GetInt64();
            }
            f.Child=await f.NewChild("DELETE");
            f.Lot=await f.Scalar("SELECT pg_temp.add_lot(@child,@origin,@kind,@qty)",new NpgsqlParameter("child",f.Child),new NpgsqlParameter("origin",f.Origin),new NpgsqlParameter("kind",f.Kind),new NpgsqlParameter("qty",quantity));
            await tx.CommitAsync();return f;
        }
        catch{await f.DisposeAsync();throw;}
    }

    private static async Task QuotaReleaseAndRollback(bool warehouse)
    {
        await using var f=await QuotaSetup(warehouse);var before=await f.Detail();
        await using(var failing=Intercepted(new FailAudit()))
            await Assert.ThrowsAsync<IOException>(()=>Reviewer(failing).DeleteDraftAsync(f.Child,new(){RowVersion=before.Request.RowVersion},f.Actor));
        Assert.Equal(3,await f.ActiveTotal());
        var unchanged=await f.Detail();Assert.Equal(before.Request.RowVersion,unchanged.Request.RowVersion);
        await using(var db=Db())await Reviewer(db).DeleteDraftAsync(f.Child,new(){RowVersion=before.Request.RowVersion},f.Actor);
        Assert.Equal(0,await f.ActiveTotal());
        await f.Scalar("SELECT pg_temp.add_lot(pg_temp.make_request(@code,@source),@origin,@kind,3)",new NpgsqlParameter("code","REPLACE-"+Guid.NewGuid().ToString("N")[..10]),new NpgsqlParameter("source",f.Source),new NpgsqlParameter("origin",f.Origin),new NpgsqlParameter("kind",f.Kind));
        Assert.Equal(3,await f.ActiveTotal());
        await using var check=Db();Assert.Equal(before.CargoLots.Single().Quantity,(await check.CargoLots.SingleAsync(c=>c.Id==f.Lot)).Quantity);
        Assert.Equal(2,await check.RequestStops.CountAsync(s=>s.RequestId==f.Child));
    }
    [Log21PostgreSqlFact] public Task BackendDelete_UncollectedReleaseAndAuditFailureRollback()=>QuotaReleaseAndRollback(false);
    [Log21PostgreSqlFact] public Task BackendDelete_WarehouseReleaseAndAuditFailureRollback()=>QuotaReleaseAndRollback(true);

    private static async Task InsertAllocation(LogisticsDbContext db,QuotaFixture f,long child)
    {
        await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        var code="ALLOC-"+child;
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO public.cargo_lots(request_id,pickup_stop_id,delivery_stop_id,origin_cargo_lot_id,cargo_code,cargo_name,quantity,unit,weight_kg,supplement_source) SELECT {child},p.request_stop_id,d.request_stop_id,{f.Origin},{code},'Synthetic concurrent allocation',3,'bag',30,{f.Kind} FROM public.request_stops p JOIN public.request_stops d ON p.request_id=d.request_id WHERE p.request_id={child} AND p.stop_type='PICKUP' AND d.stop_type='DELIVERY'");
        await tx.CommitAsync();
    }
    private static async Task DeleteVsAllocation(bool warehouse)
    {
        await using var f=await QuotaSetup(warehouse);var draft=await f.Detail();var replacement=await f.NewChild("ALLOC");
        await using var holder=await f.Setup.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await f.Setup.CargoLots.FromSqlInterpolated($"SELECT * FROM public.cargo_lots WHERE cargo_lot_id={f.Origin} FOR UPDATE").ToListAsync();
        await using var deleting=Db();await deleting.Database.OpenConnectionAsync();
        await using var allocating=Db();await allocating.Database.OpenConnectionAsync();
        var delete=Reviewer(deleting).DeleteDraftAsync(f.Child,new(){RowVersion=draft.Request.RowVersion},f.Actor);
        await WaitForBlocked(((NpgsqlConnection)deleting.Database.GetDbConnection()).ProcessID);
        var allocation=InsertAllocation(allocating,f,replacement);
        await WaitForBlocked(((NpgsqlConnection)allocating.Database.GetDbConnection()).ProcessID);
        await holder.CommitAsync();await delete;await allocation;
        Assert.Equal(3,await f.ActiveTotal());
        Assert.Equal(6,await f.Scalar("SELECT sum(quantity)::bigint FROM public.cargo_lots WHERE origin_cargo_lot_id=@origin AND supplement_source=@kind",new NpgsqlParameter("origin",f.Origin),new NpgsqlParameter("kind",f.Kind)));
    }
    [Log21PostgreSqlFact] public Task RealConnections_DeleteVsAllocationUncollected()=>DeleteVsAllocation(false);
    [Log21PostgreSqlFact] public Task RealConnections_DeleteVsAllocationWarehouse()=>DeleteVsAllocation(true);

    private static async Task DeleteVsDispatch(bool warehouse)
    {
        await using var f=await QuotaSetup(warehouse,1);var draft=await f.Detail();var dispatchRoot=await f.NewChild("DISPATCH");
        await f.Scalar("SELECT pg_temp.add_lot(@child,@origin,@kind,2,CASE WHEN @kind='UNCOLLECTED' THEN now() END)",new NpgsqlParameter("child",dispatchRoot),new NpgsqlParameter("origin",f.Origin),new NpgsqlParameter("kind",f.Kind));
        await f.Setup.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.transport_requests SET status='READY_FOR_DISPATCH',approved_at=now() WHERE request_id={dispatchRoot}");
        await using var holder=await f.Setup.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await f.Setup.CargoLots.FromSqlInterpolated($"SELECT * FROM public.cargo_lots WHERE cargo_lot_id={f.Origin} FOR UPDATE").ToListAsync();
        await using var deleting=Db();await deleting.Database.OpenConnectionAsync();
        await using var dispatching=Db();await dispatching.Database.OpenConnectionAsync();
        var delete=Reviewer(deleting).DeleteDraftAsync(f.Child,new(){RowVersion=draft.Request.RowVersion},f.Actor);
        await WaitForBlocked(((NpgsqlConnection)deleting.Database.GetDbConnection()).ProcessID);
        var code="T-RACE-"+dispatchRoot;
        var dispatch=dispatching.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO public.trips(trip_code,request_id,planned_start_at,planned_end_at) VALUES({code},{dispatchRoot},now()+interval '1 day',now()+interval '1 day 1 hour')");
        await WaitForBlocked(((NpgsqlConnection)dispatching.Database.GetDbConnection()).ProcessID);
        await holder.CommitAsync();await delete;Assert.Equal(1,await dispatch);Assert.Equal(2,await f.ActiveTotal());
    }
    [Log21PostgreSqlFact] public Task RealConnections_DeleteVsDispatchUncollected()=>DeleteVsDispatch(false);
    [Log21PostgreSqlFact] public Task RealConnections_DeleteVsDispatchWarehouse()=>DeleteVsDispatch(true);

    [Log21PostgreSqlFact]
    public async Task DeleteDependencyConflictDoesNotCascadeOrReleaseHistory()
    {
        await using var f=await QuotaSetup(false);
        await f.Setup.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.transport_requests SET status='DRAFT' WHERE request_id={f.Source}");
        await using var db=Db();var root=await db.TransportRequests.AsNoTracking().SingleAsync(r=>r.Id==f.Source);
        await Assert.ThrowsAsync<ConflictException>(()=>Reviewer(db).DeleteDraftAsync(root.Id,new(){RowVersion=root.RowVersion},f.Actor));
        Assert.Equal(3,await f.ActiveTotal());Assert.True(await db.Trips.AnyAsync(t=>t.RequestId==f.Source));
        Assert.Null((await db.TransportRequests.AsNoTracking().SingleAsync(r=>r.Id==f.Source)).DeletedAt);
    }
}

public sealed partial class TransportRequestPostgreSqlTests
{
    private sealed class ReviewPgFactory(string connection) : WebApplicationFactory<Program>
    {
        private Dictionary<string,string?> Configuration()=>new()
        {
            ["ConnectionStrings:DefaultConnection"]=connection,
            ["Jwt:Issuer"]="review-http-tests",["Jwt:Audience"]="review-http-tests",["Jwt:SigningKey"]="synthetic-review-http-signing-key-at-least-32-characters",
            ["Jwt:AccessTokenMinutes"]="15",["Jwt:PasswordChangeTokenMinutes"]="10",["Jwt:RefreshTokenDays"]="7",["Jwt:MaxFailedLoginAttempts"]="5",["Jwt:LockoutMinutes"]="15",
            ["Smtp:Host"]="smtp.example.invalid",["Smtp:Port"]="587",["Smtp:Username"]="synthetic",["Smtp:Password"]="synthetic-only",["Smtp:FromEmail"]="synthetic@example.invalid",["Smtp:FromName"]="Synthetic",
            ["CustomerEmailVerification:TokenLifetimeHours"]="24",["CustomerEmailVerification:VerificationUrl"]="https://example.invalid/verify"
        };
        protected override IHost CreateHost(IHostBuilder builder)
        {builder.ConfigureHostConfiguration(c=>c.AddInMemoryCollection(Configuration()));return base.CreateHost(builder);}
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            var settings=new NpgsqlConnectionStringBuilder(connection);
            if(settings.Database?.StartsWith("test_log21_",StringComparison.Ordinal)!=true)throw new InvalidOperationException("Dedicated test database required.");
            builder.UseEnvironment("Testing");builder.ConfigureLogging(l=>l.ClearProviders());
            builder.ConfigureAppConfiguration((_,c)=>{c.Sources.Clear();c.AddInMemoryCollection(Configuration());});
            builder.ConfigureTestServices(s=>
            {
                foreach(var worker in s.Where(d=>d.ServiceType==typeof(IHostedService)&&d.ImplementationType?.Namespace?.StartsWith("Logistics.",StringComparison.Ordinal)==true).ToArray())s.Remove(worker);
                s.RemoveAll<LogisticsDbContext>();s.RemoveAll<DbContextOptions<LogisticsDbContext>>();s.RemoveAll<IDbContextOptionsConfiguration<LogisticsDbContext>>();
                s.AddDbContext<LogisticsDbContext>(o=>o.UseNpgsql(connection));
                s.RemoveAll<IServiceAreaValidator>();s.AddSingleton<IServiceAreaValidator>(new Area());
            });
        }
    }
    [Log21PostgreSqlFact]
    public async Task HttpToRealBackendAndPostgreSql_CreateConfirmSubmitApproveRejectDelete()
    {
        // Db verifies exact current_database/schema before the HTTP host can start.
        await using var guard=Db();var actor=await ReviewActor();
        using var factory=new ReviewPgFactory(Environment.GetEnvironmentVariable("LOGISTICS_LOG21_TEST_DATABASE")!);
        using var client=factory.CreateClient();
        var account=await guard.Accounts.AsNoTracking().SingleAsync(a=>a.Id==actor);
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",factory.Services.GetRequiredService<IJwtTokenService>().CreateAccessToken(account).Token);
        async Task<TransportRequestDetailResponse> Create()
        {
            var input=Input(await Customer(),false);
            var confirmed=new List<RequestStopInput>();
            foreach(var stop in input.Stops)
            {
                using var confirmation=await client.PostAsJsonAsync("/api/transport-requests/location-confirmations",new ConfirmRequestLocationRequest{ClientKey=stop.ClientKey,Address=stop.Address,Latitude=stop.Latitude,Longitude=stop.Longitude});
                Assert.Equal(HttpStatusCode.OK,confirmation.StatusCode);
                confirmed.Add(new(){ClientKey=stop.ClientKey,StopType=stop.StopType,SequenceNumber=stop.SequenceNumber,ContactName=stop.ContactName,ContactPhone=stop.ContactPhone,Address=stop.Address,Latitude=stop.Latitude,Longitude=stop.Longitude,LocationConfirmationToken=(await confirmation.Content.ReadFromJsonAsync<RequestLocationConfirmationResponse>())!.Token});
            }
            using var response=await client.PostAsJsonAsync("/api/transport-requests",new CreateTransportRequestDraftRequest{CustomerId=input.CustomerId,Stops=confirmed,CargoLots=input.CargoLots});Assert.Equal(HttpStatusCode.Created,response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<TransportRequestDetailResponse>())!;
        }
        foreach(var action in new[]{"approve","reject"})
        {
            var draft=await Create();var reopened=await client.GetFromJsonAsync<TransportRequestDetailResponse>($"/api/transport-requests/{draft.Request.Id}");Assert.All(reopened!.Stops,s=>Assert.NotNull(s.LocationConfirmedAt));
            using var submit=await client.PostAsJsonAsync($"/api/transport-requests/{draft.Request.Id}/submit",new SubmitTransportRequestRequest{RowVersion=reopened.Request.RowVersion});Assert.Equal(HttpStatusCode.OK,submit.StatusCode);
            var pending=(await submit.Content.ReadFromJsonAsync<TransportRequestDetailResponse>())!;
            using var decision=await client.PostAsJsonAsync($"/api/transport-requests/{draft.Request.Id}/{action}",new{rowVersion=pending.Request.RowVersion,reason=" Lý do tổng hợp HTTP → PG "});Assert.Equal(HttpStatusCode.OK,decision.StatusCode);
            var final=(await decision.Content.ReadFromJsonAsync<TransportRequestDetailResponse>())!;Assert.Equal(action=="approve"?"Approved":"Rejected",final.Request.Status);Assert.True(final.Request.RowVersion>pending.Request.RowVersion);
            var stored=await guard.TransportRequests.AsNoTracking().SingleAsync(r=>r.Id==draft.Request.Id);
            Assert.Equal(final.Request.RowVersion,stored.RowVersion);Assert.Equal(actor,action=="approve"?stored.ApprovedByAccountId:stored.RejectedByAccountId);
            if(action=="reject")Assert.Equal("Lý do tổng hợp HTTP → PG",stored.RejectionReason);
            Assert.False(await guard.Quotations.AnyAsync(q=>q.RequestId==stored.Id));Assert.False(await guard.Contracts.AnyAsync(q=>q.RequestId==stored.Id));Assert.False(await guard.Trips.AnyAsync(q=>q.RequestId==stored.Id));
        }
        var deleted=await Create();using var deletion=await client.DeleteAsync($"/api/transport-requests/{deleted.Request.Id}?rowVersion={deleted.Request.RowVersion}");Assert.Equal(HttpStatusCode.OK,deletion.StatusCode);
        using var missing=await client.GetAsync($"/api/transport-requests/{deleted.Request.Id}");Assert.Equal(HttpStatusCode.NotFound,missing.StatusCode);
        Assert.NotNull((await guard.TransportRequests.AsNoTracking().SingleAsync(r=>r.Id==deleted.Request.Id)).DeletedAt);Assert.Equal(deleted.Stops.Count,await guard.RequestStops.CountAsync(s=>s.RequestId==deleted.Request.Id));
    }
}
