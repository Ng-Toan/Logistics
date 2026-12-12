using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using Npgsql;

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
