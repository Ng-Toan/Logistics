using Logistics.Application.Contracts;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Contracts;

// Called within the Trip creator's transaction after the Request row has been locked.
public sealed class TripDepositGuard(LogisticsDbContext db) : ITripDepositGuard
{
    public async Task EnsureEligibleAsync(long requestId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Trip deposit guard requires the caller's transaction.");
        var request = await db.TransportRequests.AsNoTracking().Where(r => r.Id == requestId)
            .Select(r => new { r.ParentRequestId, r.RequestType, r.Status, r.ApprovedAt, r.DeletedAt, r.CustomerId })
            .SingleOrDefaultAsync(ct) ?? throw new ContractUnavailableException("Yêu cầu không tồn tại.");
        if (request.DeletedAt is not null || request.ApprovedAt is null
            || request.Status != TransportRequestStatus.ReadyForDispatch)
            throw new ContractUnavailableException("Yêu cầu chưa sẵn sàng điều phối.");
        var rootId = requestId;
        if (request.RequestType == TransportRequestType.Redelivery)
        {
            var next = request.ParentRequestId;
            var seen = new HashSet<long> { requestId };
            while (next is { } ancestorId && seen.Add(ancestorId))
            {
                var ancestor = await db.TransportRequests.AsNoTracking().Where(r => r.Id == ancestorId)
                    .Select(r => new { r.ParentRequestId, r.RequestType, r.CustomerId, r.DeletedAt, r.Status })
                    .SingleOrDefaultAsync(ct) ?? throw new ContractUnavailableException("Chuỗi yêu cầu nguồn không hợp lệ.");
                if (ancestor.DeletedAt is not null || ancestor.Status == TransportRequestStatus.Cancelled || ancestor.CustomerId != request.CustomerId)
                    throw new ContractUnavailableException("Chuỗi yêu cầu khác khách hàng.");
                if (ancestor.RequestType == TransportRequestType.Normal && ancestor.ParentRequestId is null)
                { rootId = ancestorId; next = null; break; }
                if (ancestor.RequestType != TransportRequestType.Redelivery)
                    throw new ContractUnavailableException("Chuỗi yêu cầu nguồn không hợp lệ.");
                next = ancestor.ParentRequestId;
            }
            if (rootId == requestId) throw new ContractUnavailableException("Chưa tìm được yêu cầu gốc hợp lệ.");
        }
        else if (request.RequestType != TransportRequestType.Normal || request.ParentRequestId is not null)
            throw new ContractUnavailableException("Yêu cầu gốc không hợp lệ.");
        var current = await db.CurrentContractRecords.AsNoTracking().Where(c => c.RequestId == rootId)
            .Select(c => (long?)c.ContractId).SingleOrDefaultAsync(ct);
        if (current is null) throw new ContractUnavailableException("Chưa chọn hợp đồng hiện hành.");
        var contract = await db.Contracts.AsNoTracking().SingleAsync(c => c.Id == current.Value, ct);
        if (contract.Status != ContractStatus.Active || contract.AcceptedAt is null)
            throw new ContractUnavailableException("Hợp đồng hiện hành chưa hiệu lực.");
        var paid = await PaidRequestIds(db).AnyAsync(id => id == rootId, ct);
        if (!paid) throw new ContractUnavailableException("Chưa xác nhận đủ tiền cọc.");
    }

    internal static IQueryable<long> PaidRequestIds(LogisticsDbContext db) =>
        from current in db.CurrentContractRecords
        join contract in db.Contracts on current.ContractId equals contract.Id
        where contract.Status == ContractStatus.Active && contract.AcceptedAt != null
            && db.PaymentTransactions.Any(p => p.ContractId == contract.Id
                && p.Purpose == PaymentPurpose.Deposit && p.Status == PaymentStatus.Success
                && p.ExpectedAmount == contract.DepositAmount
                && p.PaidAmount == contract.DepositAmount && p.PaidAt != null
                && p.ProviderReference != null && p.ProviderReference != ""
                && p.AmountComparisonStatus == AmountComparisonStatus.Exact)
        select current.RequestId;

    internal static async Task<bool> HasPaidRootAsync(LogisticsDbContext db,long requestId,CancellationToken ct)
    {
        var seen=new HashSet<long>();long? next=requestId;long? customer=null;
        while(next is {} id&&seen.Add(id)){
            var r=await db.TransportRequests.AsNoTracking().SingleOrDefaultAsync(r=>r.Id==id,ct);
            if(r==null||r.DeletedAt!=null||r.Status==TransportRequestStatus.Cancelled||customer!=null&&r.CustomerId!=customer)return false;
            customer??=r.CustomerId;
            if(r.RequestType==TransportRequestType.Normal&&r.ParentRequestId==null)return await PaidRequestIds(db).ContainsAsync(r.Id,ct);
            if(r.RequestType!=TransportRequestType.Redelivery)return false;next=r.ParentRequestId;
        }
        return false;
    }
}
