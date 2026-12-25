using Logistics.Application.Common.Exceptions;
using Logistics.Application.Contracts;
using Logistics.Application.Notifications;
using Logistics.Application.Quotations;
using Logistics.Application.Staff;
using Logistics.Contracts.Contracts;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Notifications;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Logistics.Infrastructure.Staff;

internal sealed class InternalReviewService(
    LogisticsDbContext db,
    IStaffWorkflowActor actor,
    IOptions<StaffWorkflowOptions> workflow,
    TimeProvider clock,
    IQuotationReadService quotes,
    IContractService contracts,
    ICurrentContractReader current,
    INotificationWriter? notifications = null) : IInternalReviewService
{
    public async Task<QuotationDetailResponse> ReviewQuotationAsync(long id, long version,
        InternalReviewAction action, string? reason, CancellationToken ct)
    {
        var accountId = await RequireActor(action, ct);
        var requestId = await db.Quotations.Where(q => q.Id == id).Select(q => (long?)q.RequestId)
            .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("Không tìm thấy báo giá.");
        await LockRequest(requestId, ct);
        var document = await db.Quotations.FromSqlInterpolated(
            $"SELECT * FROM public.quotations WHERE quotation_id={id} FOR UPDATE").SingleAsync(ct);
        if (document.Status != QuotationStatus.Draft)
            throw new ConflictException("Chỉ duyệt nội bộ báo giá nháp.");
        await Apply(document, version, action, reason, accountId, "QUOTATION", ct);
        return await quotes.GetByIdAsync(id, ct);
    }

    public async Task<ContractDetail> ReviewContractAsync(long id, long version,
        InternalReviewAction action, string? reason, CancellationToken ct)
    {
        var accountId = await RequireActor(action, ct);
        if(action==InternalReviewAction.Return && ContractReviewValidation.ReasonError(reason) is { } error)
            throw new ValidationException(new Dictionary<string,string[]> { ["Reason"]=[error] });
        var requestId = await db.Contracts.Where(c => c.Id == id).Select(c => (long?)c.RequestId)
            .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("Không tìm thấy hợp đồng.");
        await LockRequest(requestId, ct);
        var document = await db.Contracts.FromSqlInterpolated(
            $"SELECT * FROM public.contracts WHERE contract_id={id} FOR UPDATE").SingleAsync(ct);
        var selection = await current.ReadAsync(requestId, ct);
        if (document.Status != ContractStatus.Draft || selection.State != CurrentContractState.Resolved
            || selection.ContractId != id)
            throw new ConflictException("Chỉ duyệt nội bộ hợp đồng nháp hiện hành.");
        if (action == InternalReviewAction.Approve)
        {
            var snapshot = await db.ContractSnapshotRecords.AsNoTracking().SingleOrDefaultAsync(s => s.ContractId == id, ct)
                ?? throw new ConflictException("Thiếu snapshot hợp đồng; cần đối soát.");
            if (snapshot.FrozenAt.HasValue || snapshot.SchemaVersion != ContractSnapshotValidator.CurrentSchemaVersion)
                throw new ConflictException("Snapshot đã cố định hoặc cần đối soát phiên bản.");
            Logistics.Infrastructure.Contracts.ContractService.RequireIssuable(
                Logistics.Infrastructure.Contracts.ContractService.Decode(snapshot));
        }
        await Apply(document, version, action, reason, accountId, "CONTRACT", ct);
        return await contracts.ReadAsync(id, ct);
    }

    private async Task<long> RequireActor(InternalReviewAction action, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Duyệt nội bộ cần transaction của idempotency runner.");
        if (!workflow.Value.Enabled || actor.AccountId is not { } id || actor.Role is not { } role
            || role is not (AccountRole.Admin or AccountRole.Staff)
            || (action != InternalReviewAction.Submit && role != AccountRole.Admin)
            || !await db.Accounts.AnyAsync(a => a.Id == id && a.Role == role
                && a.Status == AccountStatus.Active && !a.MustChangePassword, ct))
            throw new ForbiddenException("Tài khoản không có quyền duyệt nội bộ.");
        return id;
    }

    private async Task LockRequest(long requestId, CancellationToken ct)
    {
        var request = await db.TransportRequests.FromSqlInterpolated(
            $"SELECT * FROM public.transport_requests WHERE request_id={requestId} FOR UPDATE")
            .AsNoTracking().SingleOrDefaultAsync(ct);
        actor.RequireRequest(request);
        if (request is null || request.DeletedAt is not null || request.Status != TransportRequestStatus.Approved)
            throw new ConflictException("Yêu cầu không còn ở trạng thái đã duyệt.");
    }

    private async Task Apply(IInternalReviewDocument document, long version, InternalReviewAction action,
        string? reason, long accountId, string entity, CancellationToken ct)
    {
        if (action == InternalReviewAction.Submit) actor.RequireAuthor(document.CreatedByAccountId);
        if (version != document.RowVersion)
            throw new ConflictException("Phiên bản đã thay đổi. Hãy tải lại dữ liệu.");
        if (action == InternalReviewAction.Submit && document is Quotation quote)
            QuotationResubmissionRules.RequireSubmission(quote);

        var before = document.InternalReviewStatus;
        var now = clock.GetUtcNow();
        switch (action)
        {
            case InternalReviewAction.Submit when before is InternalReviewStatus.NotSubmitted or InternalReviewStatus.Returned:
                document.InternalReviewStatus = InternalReviewStatus.PendingReview;
                document.InternalReviewSubmittedBy = accountId;
                document.InternalReviewSubmittedAt = now;
                document.InternalReviewDecidedBy = null;
                document.InternalReviewDecidedAt = null;
                document.InternalReviewReturnReason = null;
                break;
            case InternalReviewAction.Approve or InternalReviewAction.Return when before == InternalReviewStatus.PendingReview:
                reason = action == InternalReviewAction.Return ? reason?.Trim() : null;
                if (action == InternalReviewAction.Return && (string.IsNullOrEmpty(reason) || reason.Length > 4000))
                    throw new BadRequestException("Khi trả lại cần lý do dài từ 1 đến 4000 ký tự.");
                document.InternalReviewStatus = action == InternalReviewAction.Approve
                    ? InternalReviewStatus.Approved : InternalReviewStatus.Returned;
                document.InternalReviewDecidedBy = accountId;
                document.InternalReviewDecidedAt = now;
                document.InternalReviewReturnReason = reason;
                break;
            default:
                throw new ConflictException("Trạng thái hiện tại không cho phép thao tác duyệt nội bộ này.");
        }

        await db.SaveChangesAsync(ct);
        StaffScope.Audit(db, actor, now, entity, document.Id,
            $"{entity}_INTERNAL_REVIEW_{action.ToString().ToUpperInvariant()}",
            new { document.VersionNumber, beforeVersion = version, afterVersion = document.RowVersion,
                beforeStatus = InternalReviewRules.Code(before), afterStatus = InternalReviewRules.Code(document.InternalReviewStatus) },
            reason);

        if (action == InternalReviewAction.Submit)
        {
            var documentCode = document switch
            {
                Quotation q => q.QuotationNumber,
                Contract c => c.ContractNumber,
                _ => $"#{document.Id}"
            };
            var documentLabel = entity == "QUOTATION" ? "Báo giá" : "Hợp đồng";
            var writer = notifications ?? new NotificationWriter(db, clock);
            await writer.AddForActiveAdminsAsync(
                NotificationType.System,
                $"{documentLabel} chờ duyệt nội bộ: {documentCode}",
                $"{documentLabel} {documentCode} vừa được gửi và đang chờ quản trị viên duyệt nội bộ.",
                entity,
                document.Id,
                ct);
        }

        await db.SaveChangesAsync(ct);
    }
}
