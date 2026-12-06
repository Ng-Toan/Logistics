using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Contracts;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.Infrastructure.TransportRequests;
using Logistics.Infrastructure.Trips;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Logistics.IntegrationTests.Trips;

public sealed partial class TripExecutionPostgreSqlTests
{
    [Log31Fact]
    public async Task FulfillmentDispatchAssignmentIsAtomicAndAuditedAndKeepsSavedPlanCurrent()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var seed=await TripExecutionSeed.CreateAsync(f.Connection);
        var start=f.Day.AddHours(2);var service=new TripManagementService(f.Db,f.Clock);
        Assert.Equal(TransportRequestStatus.ReadyForDispatch,(await f.Db.TransportRequests.AsNoTracking().SingleAsync(r=>r.Id==seed.Request)).Status);
        var created=await service.CreateAsync(new(seed.Request,start,start.AddHours(1),true,"Synthetic agreed start"),f.Admin,default);
        Assert.Equal("READY_FOR_DISPATCH",(await Progress(f,seed.Request)).RootStatus);
        var preview=await f.Planning.PreviewTripAsync(created.Trip.Id,default);
        await f.Planning.ApplyAsync(created.Trip.Id,new(created.Trip.RowVersion,preview.Basis,start),f.Admin,default);
        f.Db.ChangeTracker.Clear();var trip=await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==created.Trip.Id);
        var tracked=await f.Db.TransportRequests.SingleAsync(r=>r.Id==seed.Request);
        var candidate=(await f.Planning.CandidatesAsync(trip.Id,default)).Single(c=>c.DriverId==f.Driver);Assert.Equal("Eligible",candidate.Outcome);
        var assign=new DirectAssignmentService(f.Db,f.Clock,f.Planning);
        await Assert.ThrowsAsync<ForbiddenException>(()=>assign.AssignAsync(trip.Id,f.Driver,f.DriverAccount,trip.RowVersion,trip.PlanningBasis!,candidate.ChainBasis!,default));
        await Assert.ThrowsAsync<ConflictException>(()=>assign.AssignAsync(trip.Id,f.Driver,f.Admin,trip.RowVersion-1,trip.PlanningBasis!,candidate.ChainBasis!,default));
        var auditCount=await f.Db.AuditLogs.CountAsync();
        await f.Sql("CREATE FUNCTION dispatch_audit_failure() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN IF NEW.action=''REQUEST_FULFILLMENT_STATUS'' THEN RAISE EXCEPTION ''synthetic dispatch rollback''; END IF; RETURN NEW; END'; CREATE TRIGGER dispatch_audit_failure BEFORE INSERT ON audit_logs FOR EACH ROW EXECUTE FUNCTION dispatch_audit_failure()");
        try
        {
            await Assert.ThrowsAsync<PostgresException>(()=>assign.AssignAsync(trip.Id,f.Driver,f.Admin,trip.RowVersion,trip.PlanningBasis!,candidate.ChainBasis!,default));
            f.Db.ChangeTracker.Clear();
            Assert.Equal("READY_FOR_DISPATCH",(await Progress(f,seed.Request)).RootStatus);
            Assert.False(await f.Db.TripAssignments.AnyAsync(a=>a.TripId==trip.Id));Assert.Equal(auditCount,await f.Db.AuditLogs.CountAsync());
            Assert.Equal(trip.RowVersion,(await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip.Id)).RowVersion);
        }
        finally{await f.Sql("DROP TRIGGER dispatch_audit_failure ON audit_logs;DROP FUNCTION dispatch_audit_failure()");}
        tracked=await f.Db.TransportRequests.SingleAsync(r=>r.Id==seed.Request);
        await assign.AssignAsync(trip.Id,f.Driver,f.Admin,trip.RowVersion,trip.PlanningBasis!,candidate.ChainBasis!,default);
        var dispatched=await Progress(f,seed.Request);Assert.Equal("DISPATCHED",dispatched.RootStatus);Assert.True(dispatched.RootDispatched);Assert.False(dispatched.RootStarted);
        Assert.Equal(TransportRequestStatus.Dispatched,tracked.Status);Assert.Equal(dispatched.RootRowVersion,tracked.RowVersion);
        Assert.False(dispatched.CanAssessFinalCollection);Assert.True((await f.Planning.ReadTripPlanAsync(trip.Id,default)).IsCurrent);
        var committedAudits=await f.Db.AuditLogs.CountAsync();
        await Assert.ThrowsAsync<BadRequestException>(()=>assign.AssignAsync(trip.Id,f.Driver,f.Admin,trip.RowVersion,trip.PlanningBasis!,candidate.ChainBasis!,default));
        Assert.Equal(1,await f.Db.TripAssignments.CountAsync(a=>a.TripId==trip.Id));Assert.Equal(committedAudits,await f.Db.AuditLogs.CountAsync());
        Assert.Equal("P1240",(await Assert.ThrowsAsync<PostgresException>(()=>f.Sql($"UPDATE transport_requests SET status='READY_FOR_DISPATCH' WHERE request_id={seed.Request}"))).SqlState);
        f.Clock.Now=start;await f.CommandAsync(trip.Id,"start");Assert.Equal("IN_PROGRESS",(await Progress(f,seed.Request)).RootStatus);
        Assert.True((await f.Planning.ReadTripPlanAsync(trip.Id,default)).IsCurrent);
        Assert.Equal(trip.PlanningBasis,(await f.Db.Trips.AsNoTracking().SingleAsync(t=>t.Id==trip.Id)).PlanningBasis);
    }

    [Log31Fact]
    public async Task FulfillmentDispatchUpgradePreservesHistoricalRowsAndReconcilesWithVersionBasisAndReplay()
    {
        await using var f=await ReturnSourceFixture.CreateAsync(beforeDispatched:true);
        var request=await RequestFor(f,await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10));
        var old=await Progress(f,request);Assert.Equal("READY_FOR_DISPATCH",old.RootStatus);
        var beforeAudit=await f.Db.AuditLogs.CountAsync();
        await f.ApplyAsync(new MigrationCatalog().Scripts.Single(s=>s.Name.Contains("request_dispatched_status")));
        var pending=await Progress(f,request);Assert.Equal(old.RootRowVersion,pending.RootRowVersion);Assert.Equal("READY_FOR_DISPATCH",pending.RootStatus);
        Assert.Equal(beforeAudit,await f.Db.AuditLogs.CountAsync());Assert.True(pending.RootDispatched);Assert.True(pending.NeedsStatusReconciliation);
        var input=new ReconcileRequestFulfillment(pending.RequestRowVersion,Guid.NewGuid(),pending.Basis,"Đối chiếu phân công lịch sử tổng hợp");
        var service=new RequestFulfillmentService(f.Db,f.Clock);
        await Assert.ThrowsAsync<ConflictException>(()=>service.ReconcileAsync(request,input with{RowVersion=input.RowVersion-1},f.Admin));
        await Assert.ThrowsAsync<ConflictException>(()=>service.ReconcileAsync(request,input with{Basis="old"},f.Admin));
        var result=await service.ReconcileAsync(request,input,f.Admin);Assert.Equal("DISPATCHED",result.RootStatus);Assert.False(result.NeedsStatusReconciliation);
        var audited=await f.Db.AuditLogs.CountAsync();await service.ReconcileAsync(request,input,f.Admin);Assert.Equal(audited,await f.Db.AuditLogs.CountAsync());
    }

    private static Task AddFinalReceipt(ReturnSourceFixture f,long contract)=>f.Sql($"""
        INSERT INTO payment_transactions(contract_id,purpose,status,amount_comparison_status,expected_amount,paid_amount,paid_at,provider_reference)
        SELECT c.contract_id,'FINAL_PAYMENT','SUCCESS','EXACT',c.total_amount-paid.amount,c.total_amount-paid.amount,now(),'synthetic-final-'||c.contract_id
        FROM contracts c CROSS JOIN LATERAL(SELECT COALESCE(sum(p.paid_amount),0) AS amount FROM payment_transactions p WHERE p.contract_id=c.contract_id AND p.status='SUCCESS' AND p.amount_comparison_status='EXACT' AND p.paid_amount=p.expected_amount AND p.paid_at IS NOT NULL AND p.provider_reference IS NOT NULL AND p.provider_reference<>'') paid
        WHERE c.contract_id={contract}
        """);

    [Log31Fact]
    public async Task FulfillmentPaymentBoundaryRequiresTransportAndActualReceiptsAndRollsBackWithCaller()
    {
        await using var f=await ReturnSourceFixture.CreateAsync();var trip=await f.AssignAsync(f.Day.AddHours(2),manifestQuantity:10);var request=await RequestFor(f,trip);
        var service=new RequestFulfillmentService(f.Db,f.Clock);var before=await Progress(f,request);var contract=before.CurrentContractId!.Value;
        var payments=await f.Db.PaymentTransactions.CountAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(()=>service.CloseAfterPaymentAsync(request,before.RootRowVersion,before.Basis,f.Admin));
        await using(var tx=await f.Db.Database.BeginTransactionAsync())
        {
            await AddFinalReceipt(f,contract);
            await Assert.ThrowsAsync<ConflictException>(()=>service.CloseAfterPaymentAsync(request,before.RootRowVersion,before.Basis,f.Admin));
            await tx.RollbackAsync();
        }
        Assert.Equal(payments,await f.Db.PaymentTransactions.CountAsync());Assert.Equal("DISPATCHED",(await Progress(f,request)).RootStatus);
        f.Clock.Now=f.Day.AddHours(2);await FulfillmentRun(f,trip,10);await CloseOperationally(f,trip);
        var done=await Progress(f,request);Assert.True(done.CanAssessFinalCollection);Assert.Equal("COMPLETED",done.RootStatus);
        await using(var tx=await f.Db.Database.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<ConflictException>(()=>service.CloseAfterPaymentAsync(request,done.RootRowVersion,done.Basis,f.Admin));
            await Assert.ThrowsAsync<ForbiddenException>(()=>service.CloseAfterPaymentAsync(request,done.RootRowVersion,done.Basis,f.DriverAccount));
            await AddFinalReceipt(f,contract);
            await Assert.ThrowsAsync<ConflictException>(()=>service.CloseAfterPaymentAsync(request,done.RootRowVersion-1,done.Basis,f.Admin));
            Assert.Equal("CLOSED",(await service.CloseAfterPaymentAsync(request,done.RootRowVersion,done.Basis,f.Admin)).RootStatus);
            await tx.RollbackAsync();
        }
        f.Db.ChangeTracker.Clear();Assert.Equal("COMPLETED",(await Progress(f,request)).RootStatus);Assert.Equal(payments,await f.Db.PaymentTransactions.CountAsync());
        Assert.False(await f.Db.AuditLogs.AnyAsync(a=>a.Action=="REQUEST_CLOSED_AFTER_PAYMENT"));
        await using(var tx=await f.Db.Database.BeginTransactionAsync())
        {
            await AddFinalReceipt(f,contract);
            Assert.Equal("CLOSED",(await service.CloseAfterPaymentAsync(request,done.RootRowVersion,done.Basis,f.Admin)).RootStatus);await tx.CommitAsync();
        }
        await using(var replay=await f.Db.Database.BeginTransactionAsync())
        {
            Assert.Equal("CLOSED",(await service.CloseAfterPaymentAsync(request,done.RootRowVersion,done.Basis,f.Admin)).RootStatus);await replay.CommitAsync();
        }
        Assert.Equal(1,await f.Db.AuditLogs.CountAsync(a=>a.Action=="REQUEST_CLOSED_AFTER_PAYMENT"));Assert.Equal(payments+1,await f.Db.PaymentTransactions.CountAsync());
        Assert.Equal(ContractStatus.Active,(await f.Db.Contracts.AsNoTracking().SingleAsync(c=>c.Id==contract)).Status);
    }
}
