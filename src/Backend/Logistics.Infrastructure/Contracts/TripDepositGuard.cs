using Logistics.Application.Contracts;
using Logistics.Application.RegularCustomers;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Contracts;

// Called within the Trip creator's transaction after the Request row has been locked.
public sealed class TripDepositGuard(LogisticsDbContext db, TimeProvider? clock = null) : ITripDepositGuard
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

        var root = await db.TransportRequests.AsNoTracking()
            .Where(r => r.Id == rootId)
            .Select(r => new
            {
                r.Id,
                r.CustomerId,
                r.FrameworkAgreementId,
                r.ApprovedAt,
                r.AgreedTotalAmount
            })
            .SingleAsync(ct);

        if (root.FrameworkAgreementId is { } faId)
        {
            var agreement = db.Database.IsNpgsql()
                ? (await db.CustomerFrameworkAgreements
                    .FromSqlInterpolated($"SELECT * FROM public.customer_framework_agreements WHERE agreement_id = {faId} FOR SHARE")
                    .AsNoTracking()
                    .ToListAsync(ct))
                    .SingleOrDefault()
                : await db.CustomerFrameworkAgreements
                    .AsNoTracking()
                    .SingleOrDefaultAsync(a => a.Id == faId, ct);

            var decisionNow = (clock ?? TimeProvider.System).GetUtcNow();
            if (agreement is null
                || root.ApprovedAt is null
                || root.AgreedTotalAmount is not > 0
                || agreement.CustomerId != root.CustomerId)
            {
                throw new ContractUnavailableException("Căn cứ hợp đồng nguyên tắc của yêu cầu gốc chưa đầy đủ.");
            }

            if (requestId == rootId)
            {
                if (!FrameworkAgreementRules.IsCurrentlyValid(
                    agreement.Status,
                    agreement.EffectiveFrom,
                    agreement.EffectiveTo,
                    decisionNow))
                {
                    throw new ContractUnavailableException("Hợp đồng nguyên tắc không còn hiệu lực để tạo chuyến ban đầu.");
                }
            }
            else if (agreement.Status == FrameworkAgreementStatus.Draft)
            {
                throw new ContractUnavailableException("Hợp đồng nguyên tắc ở trạng thái nháp không thể bảo đảm chuyến giao bổ sung.");
            }

            return;
        }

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

    internal static async Task<(HashSet<long> StandardPaid, HashSet<long> ActiveFramework, HashSet<long> FrozenFramework)>
        AuthorizedDispatchRootIdsAsync(LogisticsDbContext db, DateTimeOffset decisionNow, CancellationToken ct)
    {
        var standard = (await PaidRequestIds(db).ToArrayAsync(ct)).ToHashSet();
        var frameworkRows = await (
            from req in db.TransportRequests.AsNoTracking()
            join fa in db.CustomerFrameworkAgreements.AsNoTracking() on req.FrameworkAgreementId equals (long?)fa.Id
            where req.DeletedAt == null
                && req.RequestType == TransportRequestType.Normal
                && req.ParentRequestId == null
                && req.ApprovedAt != null
                && req.AgreedTotalAmount != null
                && req.AgreedTotalAmount > 0
                && fa.CustomerId == req.CustomerId
                && fa.Status != FrameworkAgreementStatus.Draft
            select new { req.Id, fa.Status, fa.EffectiveFrom, fa.EffectiveTo }
        ).ToArrayAsync(ct);

        var activeFramework = new HashSet<long>();
        var frozenFramework = new HashSet<long>();
        foreach (var row in frameworkRows)
        {
            frozenFramework.Add(row.Id);
            if (FrameworkAgreementRules.IsCurrentlyValid(row.Status, row.EffectiveFrom, row.EffectiveTo, decisionNow))
            {
                activeFramework.Add(row.Id);
            }
        }

        return (standard, activeFramework, frozenFramework);
    }

    internal static async Task<(HashSet<long> StandardPaid, HashSet<long> ActiveFramework, HashSet<long> FrozenFramework)>
        AuthorizedDispatchRootIdsAsync(
            LogisticsDbContext db,
            IReadOnlyCollection<long> rootIds,
            DateTimeOffset decisionNow,
            CancellationToken ct)
    {
        if (rootIds.Count == 0)
        {
            return (new HashSet<long>(), new HashSet<long>(), new HashSet<long>());
        }

        var standard = (await PaidRequestIds(db)
            .Where(id => rootIds.Contains(id))
            .ToArrayAsync(ct))
            .ToHashSet();

        var frameworkRows = await (
            from req in db.TransportRequests.AsNoTracking()
            join fa in db.CustomerFrameworkAgreements.AsNoTracking() on req.FrameworkAgreementId equals (long?)fa.Id
            where rootIds.Contains(req.Id)
                && req.DeletedAt == null
                && req.RequestType == TransportRequestType.Normal
                && req.ParentRequestId == null
                && req.ApprovedAt != null
                && req.AgreedTotalAmount != null
                && req.AgreedTotalAmount > 0
                && fa.CustomerId == req.CustomerId
                && fa.Status != FrameworkAgreementStatus.Draft
            select new { req.Id, fa.Status, fa.EffectiveFrom, fa.EffectiveTo }
        ).ToArrayAsync(ct);

        var activeFramework = new HashSet<long>();
        var frozenFramework = new HashSet<long>();
        foreach (var row in frameworkRows)
        {
            frozenFramework.Add(row.Id);
            if (FrameworkAgreementRules.IsCurrentlyValid(row.Status, row.EffectiveFrom, row.EffectiveTo, decisionNow))
            {
                activeFramework.Add(row.Id);
            }
        }

        return (standard, activeFramework, frozenFramework);
    }

    internal static async Task<bool> HasDispatchAuthorizationAsync(
        LogisticsDbContext db,
        long requestId,
        bool requireActiveAgreement,
        DateTimeOffset decisionNow,
        CancellationToken ct)
    {
        var seen = new HashSet<long>();
        long? next = requestId;
        long? customer = null;
        while (next is { } id && seen.Add(id))
        {
            var r = await db.TransportRequests.AsNoTracking()
                .Where(x => x.Id == id)
                .Select(x => new
                {
                    x.Id,
                    x.CustomerId,
                    x.ParentRequestId,
                    x.RequestType,
                    x.Status,
                    x.DeletedAt,
                    x.FrameworkAgreementId,
                    x.ApprovedAt,
                    x.AgreedTotalAmount
                })
                .SingleOrDefaultAsync(ct);
            if (r == null || r.DeletedAt != null || r.Status == TransportRequestStatus.Cancelled || customer != null && r.CustomerId != customer)
                return false;
            customer ??= r.CustomerId;
            if (r.RequestType == TransportRequestType.Normal && r.ParentRequestId == null)
            {
                if (r.FrameworkAgreementId is { } faId)
                {
                    if (r.ApprovedAt is null || r.AgreedTotalAmount is not > 0)
                        return false;
                    var agreement = await db.CustomerFrameworkAgreements.AsNoTracking()
                        .SingleOrDefaultAsync(a => a.Id == faId, ct);
                    if (agreement is null || agreement.CustomerId != r.CustomerId || agreement.Status == FrameworkAgreementStatus.Draft)
                        return false;
                    return !requireActiveAgreement
                        || FrameworkAgreementRules.IsCurrentlyValid(agreement.Status, agreement.EffectiveFrom, agreement.EffectiveTo, decisionNow);
                }

                return await PaidRequestIds(db).ContainsAsync(r.Id, ct);
            }

            if (r.RequestType != TransportRequestType.Redelivery)
                return false;
            next = r.ParentRequestId;
        }

        return false;
    }

    internal static Task<bool> HasPaidRootAsync(LogisticsDbContext db, long requestId, CancellationToken ct)
        => HasDispatchAuthorizationAsync(db, requestId, requireActiveAgreement: true, DateTimeOffset.UtcNow, ct);
}
