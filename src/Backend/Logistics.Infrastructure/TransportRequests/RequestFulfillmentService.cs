using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Staff;
using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Staff;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Logistics.Infrastructure.TransportRequests;

public sealed class RequestFulfillmentService(LogisticsDbContext db,TimeProvider? clock=null,IStaffWorkflowActor? actorContext=null):IRequestFulfillmentService
{
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    private const string ConcurrencyMessage="Hồ sơ đang được xử lý đồng thời hoặc căn cứ đã thay đổi. Hãy tải lại tiến độ và kiểm tra kết quả trước khi xác nhận lại; không tự gửi lại thao tác ghi.";
    // Follow the existing command services: inspect the exception chain, not all database failures.
    private static bool IsConcurrencyConflict(Exception error)
    {
        if(error is ConflictException)return false; // A shared lock/sync helper already translated it.
        for(Exception? current=error;current!=null;current=current.InnerException)
            if(current is Npgsql.PostgresException {SqlState:"55P03" or "40P01" or "40001"})return true;
        return false;
    }
    public async Task<RequestFulfillment> ReadAsync(long requestId,CancellationToken ct=default)
    {
        if(!await db.TransportRequests.ForStaff(actorContext).AnyAsync(r=>r.Id==requestId&&r.DeletedAt==null,ct))
            throw new NotFoundException("Không tìm thấy hồ sơ trong phạm vi.");
        return (await LoadAsync(db,[requestId],actorContext,ct))[requestId];
    }
    public async Task<IReadOnlyDictionary<long,RequestFulfillment>> ReadManyAsync(IReadOnlyCollection<long> requestIds,CancellationToken ct=default)
    {
        var ids=requestIds.Distinct().ToArray();
        if(ids.Length>100||ids.Any(id=>id<=0))throw new BadRequestException("Đọc tiến độ theo nhóm tối đa 100 hồ sơ hợp lệ.");
        if(ids.Length==0)return new Dictionary<long,RequestFulfillment>();
        await using var snapshot=await ReadSnapshotAsync(db,ct);
        var visible=await db.TransportRequests.ForStaff(actorContext).Where(r=>ids.Contains(r.Id)&&r.DeletedAt==null).Select(r=>r.Id).ToArrayAsync(ct);
        if(visible.Length!=ids.Length)throw new NotFoundException("Một hoặc nhiều hồ sơ ngoài phạm vi được xem.");
        return await LoadAsync(db,ids,actorContext,ct);
    }
    public async Task<RequestFulfillment> ReadForUpdateAsync(long requestId,CancellationToken ct=default)
    {
        try{return await ReadForUpdateCoreAsync(requestId,ct);}
        catch(Exception e) when(IsConcurrencyConflict(e)){throw new ConflictException(ConcurrencyMessage,e);}
    }
    private async Task<RequestFulfillment> ReadForUpdateCoreAsync(long requestId,CancellationToken ct)
    {
        if(db.Database.CurrentTransaction==null)throw new InvalidOperationException("The payment caller must own the write transaction.");
        await ReadAsync(requestId,ct); // Scope check before taking locks.
        await LockAsync(db,requestId,ct);
        var selected=await ReadAsync(requestId,ct);
        if(selected.RootRequestId is not {} root)throw new ConflictException("Chưa có căn cứ hồ sơ gốc để kiểm tra thu tiền.");
        var evidence=await ReadAsync(root,ct);
        if(evidence.CurrentContractId is {} contract)
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.contracts WHERE contract_id={contract} FOR UPDATE",ct);
        else if(evidence.FrameworkAgreementId is {} faId)
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM public.customer_framework_agreements WHERE agreement_id={faId} FOR SHARE",ct);
        return await ReadAsync(root,ct);
    }
    internal static async Task<IDbContextTransaction?> ReadSnapshotAsync(LogisticsDbContext db,CancellationToken ct)
    {
        if(!db.Database.IsNpgsql()||db.Database.CurrentTransaction!=null)return null;
        var tx=await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead,ct);
        await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY",ct);return tx;
    }
    public async Task<RequestFulfillment> CloseAfterPaymentAsync(long requestId,long rootRowVersion,string basis,long actor,CancellationToken ct=default)
    {
        try{return await CloseAfterPaymentCoreAsync(requestId,rootRowVersion,basis,actor,null,ct);}
        catch(Exception e) when(IsConcurrencyConflict(e)){throw new ConflictException(ConcurrencyMessage,e);}
    }
    public async Task<RequestFulfillment> CloseAfterVerifiedGatewayPaymentAsync(long requestId,long rootRowVersion,string basis,long paymentId,CancellationToken ct=default)
    {
        try{return await CloseAfterPaymentCoreAsync(requestId,rootRowVersion,basis,null,paymentId,ct);}
        catch(Exception e) when(IsConcurrencyConflict(e)){throw new ConflictException(ConcurrencyMessage,e);}
    }
    private async Task<RequestFulfillment> CloseAfterPaymentCoreAsync(long requestId,long rootRowVersion,string basis,long? actor,long? verifiedPaymentId,CancellationToken ct)
    {
        if(db.Database.CurrentTransaction==null)throw new InvalidOperationException("Payment caller must own the write transaction.");
        if(verifiedPaymentId==null&&!await db.Accounts.AnyAsync(a=>a.Id==actor&&a.Role==AccountRole.Admin&&a.Status==AccountStatus.Active&&!a.MustChangePassword,ct))
            throw new ForbiddenException("Chỉ Admin đang hoạt động được xác nhận kết quả thanh toán.");
        var p=await ReadForUpdateAsync(requestId,ct);
        if(!p.TransportCompleted||(!p.CurrentContractActive&&!p.FrameworkSettlementReady)||p.RootStatus is not ("COMPLETED" or "CLOSED"))
            throw new ConflictException("Chưa đủ căn cứ hoàn tất vận chuyển hoặc hợp đồng hiện hành không hợp lệ.");

        decimal paid;
        object auditMetadata;
        if(p.CurrentContractId is { } contractId && p.CurrentContractActive)
        {
            if(verifiedPaymentId is long paymentId && !await db.PaymentCallbackLogs.AnyAsync(l=>l.PaymentTransactionId==paymentId &&
                l.IsSignatureValid && l.ProcessingStatus==PaymentCallbackProcessingStatus.Processed &&
                (l.CallbackType==PaymentCallbackType.Ipn || l.CallbackType==PaymentCallbackType.QueryDr) &&
                l.PaymentTransaction!.ContractId==contractId && l.PaymentTransaction.Purpose==PaymentPurpose.FinalPayment &&
                l.PaymentTransaction.Provider=="VNPAY_SANDBOX" && l.PaymentTransaction.Status==PaymentStatus.Success,ct))
                throw new ConflictException("Thiếu kết quả VNPay đã xác minh cho hợp đồng hiện hành.");
            var contract=await db.Contracts.AsNoTracking().SingleAsync(c=>c.Id==contractId,ct);
            paid=await db.PaymentTransactions.Where(t=>t.ContractId==contract.Id&&t.Status==PaymentStatus.Success
                &&t.AmountComparisonStatus==AmountComparisonStatus.Exact&&t.PaidAmount==t.ExpectedAmount&&t.PaidAmount>0
                &&t.PaidAt!=null&&((t.Provider=="MANUAL"&&t.ConfirmedByAccountId!=null)||(t.ProviderReference!=null&&t.ProviderReference.Trim()!=""))).SumAsync(t=>t.PaidAmount,ct)??0;
            if(contract.TotalAmount<=0||paid<contract.TotalAmount)throw new ConflictException("Chưa xác nhận đủ số tiền thực thu hợp lệ của hợp đồng hiện hành.");
            auditMetadata=new{basis,rootRowVersion,contractId=contract.Id,contractVersion=contract.RowVersion,paid};
        }
        else if(p.FrameworkSettlementReady && p.FrameworkAgreementId is { } faId && p.AgreedTotalAmount is { } agreedTotal)
        {
            if(verifiedPaymentId is long paymentId && !await db.PaymentCallbackLogs.AnyAsync(l=>l.PaymentTransactionId==paymentId &&
                l.IsSignatureValid && l.ProcessingStatus==PaymentCallbackProcessingStatus.Processed &&
                (l.CallbackType==PaymentCallbackType.Ipn || l.CallbackType==PaymentCallbackType.QueryDr) &&
                l.PaymentTransaction!.RequestId==p.RootRequestId && l.PaymentTransaction.ContractId==null &&
                l.PaymentTransaction.Purpose==PaymentPurpose.FinalPayment &&
                l.PaymentTransaction.Provider=="VNPAY_SANDBOX" && l.PaymentTransaction.Status==PaymentStatus.Success,ct))
                throw new ConflictException("Thiếu kết quả VNPay đã xác minh cho đơn hợp đồng nguyên tắc.");
            paid=await db.PaymentTransactions.Where(t=>t.RequestId==p.RootRequestId&&t.ContractId==null
                &&t.Purpose==PaymentPurpose.FinalPayment&&t.Status==PaymentStatus.Success
                &&t.AmountComparisonStatus==AmountComparisonStatus.Exact&&t.PaidAmount==t.ExpectedAmount&&t.PaidAmount>0
                &&t.PaidAt!=null&&((t.Provider=="MANUAL"&&t.ConfirmedByAccountId!=null)||(t.ProviderReference!=null&&t.ProviderReference.Trim()!=""))).SumAsync(t=>t.PaidAmount,ct)??0;
            if(agreedTotal<=0||paid<agreedTotal)throw new ConflictException("Chưa xác nhận đủ số tiền thực thu hợp lệ của đơn hợp đồng nguyên tắc.");
            auditMetadata=new{basis,rootRowVersion,frameworkAgreementId=faId,agreedTotalAmount=agreedTotal,paid};
        }
        else
        {
            throw new ConflictException("Chưa có căn cứ hợp đồng hoặc hợp đồng nguyên tắc hợp lệ để đóng hồ sơ.");
        }

        if(p.RootStatus=="CLOSED")return p; // Naturally idempotent; caller also retains its payment CommandId.
        if(p.RootRowVersion!=rootRowVersion||string.IsNullOrWhiteSpace(basis)||p.Basis!=basis)
            throw new ConflictException("Căn cứ hoàn tất hoặc hợp đồng đã thay đổi. Tải lại trước khi xác nhận thanh toán.");
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.transport_requests SET status='CLOSED' WHERE request_id={p.RootRequestId}",ct);
        db.AuditLogs.Add(new(){ActorAccountId=actor,ActorType=actor.HasValue?AuditActorType.Admin:AuditActorType.System,Action="REQUEST_CLOSED_AFTER_PAYMENT",EntityType="TRANSPORT_REQUEST",EntityId=p.RootRequestId,
            Description="Đóng yêu cầu gốc sau khi xác minh vận chuyển và thực thu hợp lệ",CreatedAt=(clock??TimeProvider.System).GetUtcNow(),
            Metadata=JsonSerializer.SerializeToDocument(auditMetadata)});
        await db.SaveChangesAsync(ct);
        foreach(var entry in db.ChangeTracker.Entries<TransportRequest>().Where(e=>e.State==EntityState.Unchanged).ToArray())await entry.ReloadAsync(ct);
        return await ReadAsync(p.RootRequestId!.Value,ct);
    }
    internal static async Task<IReadOnlyDictionary<long,RequestFulfillment>> LoadAsync(LogisticsDbContext db,long[] ids,IStaffWorkflowActor? actor,CancellationToken ct)
    {
        if(ids.Length==0)return new Dictionary<long,RequestFulfillment>();
        // In-memory test providers have no SQL evidence; never infer completion from a legacy status label.
        if(!db.Database.IsNpgsql())return ids.Distinct().ToDictionary(id=>id,id=>new RequestFulfillment{RequestId=id,Issues=["TransportEvidenceUnavailable"]});
        var payloads=await db.Database.SqlQuery<string>($"SELECT payload::text AS \"Value\" FROM public.log33_fulfillment({ids})").ToListAsync(ct);
        var result=payloads.Select(p=>JsonSerializer.Deserialize<RequestFulfillment>(p,Json)??throw new InvalidOperationException("Invalid fulfillment snapshot.")).ToDictionary(p=>p.RequestId);
        if(actor.IsStaff())
        {
            var linked=result.Values.SelectMany(p=>p.Executions.Select(e=>e.RequestId)).Concat(result.Values.Where(p=>p.RootRequestId.HasValue).Select(p=>p.RootRequestId!.Value)).Distinct().ToArray();
            var visible=(await db.TransportRequests.ForStaff(actor).Where(r=>linked.Contains(r.Id)).Select(r=>r.Id).ToArrayAsync(ct)).ToHashSet();
            foreach(var id in result.Keys.ToArray())
            {
                var p=result[id];p=p with{Executions=p.Executions.Where(e=>visible.Contains(e.RequestId)).ToArray()};
                if(p.RootRequestId is {} root&&!visible.Contains(root))p=p with{RootRequestId=null,RootRequestCode=null,RootStatus=null,RootRowVersion=0,RootStarted=false,RootDispatched=false,RootExpectedStatus=null,RootObligationsComplete=false,RootTripsCompleted=false,RootLines=[],CurrentContractId=null,CurrentContractRowVersion=null,CurrentContractActive=false,FrameworkAgreementId=null,FrameworkAgreementNumber=null,AgreedTotalAmount=null,FrameworkSettlementReady=false,Basis="",Issues=["RootOutsideReadScope"]};
                result[id]=p;
            }
        }
        return result;
    }
    internal static async Task LockAsync(LogisticsDbContext db,long request,CancellationToken ct)
    {
        if(db.Database.CurrentTransaction==null)throw new InvalidOperationException("Fulfillment lock requires a command transaction.");
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout='5s'",ct);
        try{await db.Database.SqlQuery<long>($"SELECT public.log33_lock_fulfillment({request}) AS \"Value\"").SingleAsync(ct);}
        catch(Npgsql.PostgresException e) when(e.SqlState=="P1240"){throw new ConflictException("Chuỗi hồ sơ gốc đã thay đổi hoặc không hợp lệ. Cần đối chiếu trước khi tiếp tục.",e);}
        catch(Exception e) when(IsConcurrencyConflict(e)){throw new ConflictException(ConcurrencyMessage,e);}
    }
    internal static async Task LockTripAsync(LogisticsDbContext db,long trip,CancellationToken ct)
    {
        var request=await db.Trips.AsNoTracking().Where(t=>t.Id==trip).Select(t=>(long?)t.RequestId).SingleOrDefaultAsync(ct)
            ??throw new NotFoundException("Không tìm thấy chuyến.");
        await LockAsync(db,request,ct);
    }
    internal static async Task SyncAsync(LogisticsDbContext db,long request,long actor,string reason,CancellationToken ct)
    {
        try{await db.Database.ExecuteSqlInterpolatedAsync($"SELECT public.log33_sync_fulfillment({request},{actor},{reason})",ct);}
        catch(Npgsql.PostgresException e) when(e.SqlState=="P1240"){throw new ConflictException("Điều kiện thực hiện hoặc căn cứ tiến độ đã thay đổi. Cần tải lại để đối chiếu.",e);}
        catch(Exception e) when(IsConcurrencyConflict(e)){throw new ConflictException(ConcurrencyMessage,e);}
        // SQL owns status and row_version; do not leave stale request entities in command callers.
        foreach(var entry in db.ChangeTracker.Entries<TransportRequest>().Where(e=>e.State==EntityState.Unchanged).ToArray())
            await entry.ReloadAsync(ct);
    }
    internal static async Task SyncTripAsync(LogisticsDbContext db,long trip,long actor,string reason,CancellationToken ct)
    {
        var request=await db.Trips.AsNoTracking().Where(t=>t.Id==trip).Select(t=>t.RequestId).SingleAsync(ct);
        await SyncAsync(db,request,actor,reason,ct);
    }
    public async Task<RequestFulfillment> ReconcileAsync(long requestId,ReconcileRequestFulfillment input,long actor,CancellationToken ct=default)
    {
        // The core owns the transaction: disposal/rollback finishes before translating an error.
        try{return await ReconcileCoreAsync(requestId,input,actor,ct);}
        catch(Exception e) when(IsConcurrencyConflict(e)){throw new ConflictException(ConcurrencyMessage,e);}
    }
    private async Task<RequestFulfillment> ReconcileCoreAsync(long requestId,ReconcileRequestFulfillment input,long actor,CancellationToken ct)
    {
        if(input.CommandId==Guid.Empty||string.IsNullOrWhiteSpace(input.Basis)||string.IsNullOrWhiteSpace(input.Reason)||input.Reason.Trim().Length>1000)
            throw new BadRequestException("Cần mã thao tác, căn cứ hiện hành và lý do đối chiếu (tối đa 1000 ký tự).");
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        if(!await db.Accounts.AnyAsync(a=>a.Id==actor&&a.Role==AccountRole.Admin&&a.Status==AccountStatus.Active&&!a.MustChangePassword,ct))throw new ForbiddenException("Chỉ Admin được đồng bộ lịch sử.");
        await LockAsync(db,requestId,ct);
        var path=$"/api/transport-requests/{requestId}/fulfillment/reconcile";var key=input.CommandId.ToString("N");
        var hash=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input,Json)));
        var replay=await db.IdempotencyRequests.SingleOrDefaultAsync(i=>i.AccountId==actor&&i.HttpMethod==IdempotencyHttpMethod.Post&&i.RequestPath==path&&i.IdempotencyKey==key,ct);
        if(replay!=null)
        {
            if(replay.RequestHash!=hash||replay.ProcessingStatus!=IdempotencyProcessingStatus.Completed)throw new ConflictException("Mã đối chiếu đã dùng với nội dung khác hoặc chưa rõ kết quả.");
        }
        else
        {
            var before=(await LoadAsync(db,[requestId],null,ct))[requestId];
            var version=await db.TransportRequests.Where(r=>r.Id==requestId).Select(r=>r.RowVersion).SingleAsync(ct);
            if(version!=input.RowVersion||before.Basis!=input.Basis)throw new ConflictException("Căn cứ đã thay đổi; đọc lại tiến độ trước khi đối chiếu.");
            if(before.Issues.Count>0)throw new ConflictException("Chưa đủ căn cứ đồng bộ lịch sử: "+string.Join(", ",before.Issues));
            await SyncAsync(db,requestId,actor,input.Reason.Trim(),ct);
            var now=(clock??TimeProvider.System).GetUtcNow();
            db.IdempotencyRequests.Add(new(){AccountId=actor,RequestPath=path,HttpMethod=IdempotencyHttpMethod.Post,IdempotencyKey=key,RequestHash=hash,ProcessingStatus=IdempotencyProcessingStatus.Completed,ResponseStatusCode=200,ResponseBody=JsonSerializer.SerializeToDocument(new{requestId}),CreatedAt=now,UpdatedAt=now,CompletedAt=now,ExpiresAt=now.AddDays(30)});
            db.AuditLogs.Add(new(){ActorAccountId=actor,ActorType=AuditActorType.Admin,Action="REQUEST_FULFILLMENT_RECONCILED",EntityType="TRANSPORT_REQUEST",EntityId=requestId,Description="Đối chiếu tiến độ từ chứng cứ hiện có",Reason=input.Reason.Trim(),CreatedAt=now});
            await db.SaveChangesAsync(ct);
        }
        var result=(await LoadAsync(db,[requestId],null,ct))[requestId];await tx.CommitAsync(ct);return result;
    }
}
