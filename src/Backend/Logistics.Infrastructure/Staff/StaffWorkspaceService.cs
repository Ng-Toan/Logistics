using Logistics.Application.Common.Exceptions;
using Logistics.Application.Staff;
using Logistics.Contracts.Staff;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Logistics.Infrastructure.Staff;

internal sealed class StaffWorkspaceService(LogisticsDbContext db, IStaffWorkflowActor actor,
    IOptions<StaffWorkflowOptions> options, TimeProvider clock) : IStaffWorkspaceService
{
    private IQueryable<TransportRequest> Requests => db.TransportRequests.AsNoTracking().ForStaff(actor);

    private async Task<Account> CurrentAsync(CancellationToken ct)
    {
        if (!options.Value.Enabled || actor.Role != AccountRole.Staff || actor.AccountId is not { } id)
            throw new ForbiddenException("Cần phiên nhân viên đang hoạt động.");
        return await db.Accounts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id
            && a.Role == AccountRole.Staff && a.Status == AccountStatus.Active && !a.MustChangePassword, ct)
            ?? throw new ForbiddenException("Phiên nhân viên đã hết quyền truy cập.");
    }

    public async Task<StaffProfileResponse> ProfileAsync(CancellationToken ct)
    {
        var account = await CurrentAsync(ct);
        var profile = await db.StaffProfiles.AsNoTracking().SingleOrDefaultAsync(p => p.AccountId == account.Id, ct);
        return new(account.Username, profile?.StaffCode, profile?.FullName, profile?.Phone,
            profile?.Email, profile?.Department, profile?.JobTitle);
    }

    public async Task<StaffDashboardResponse> DashboardAsync(CancellationToken ct)
    {
        var account = await CurrentAsync(ct);
        var requestIds = Requests.Select(r => r.Id);
        var requests = await Requests.ToListAsync(ct);
        var quotes = await db.Quotations.AsNoTracking().Where(q => requestIds.Contains(q.RequestId)).ToListAsync(ct);
        var contracts = await db.Contracts.AsNoTracking().Where(c => requestIds.Contains(c.RequestId)).ToListAsync(ct);
        var actions = new List<StaffWorkspaceItem>();
        actions.AddRange(requests.Where(r => r.Status == TransportRequestStatus.Rejected)
            .Select(r => new StaffWorkspaceItem($"request:{r.Id}", "request", r.Id, r.RequestCode,
                "Yêu cầu bị từ chối", r.RejectionReason, r.RejectedAt ?? r.UpdatedAt, true)));
        actions.AddRange(quotes.Where(q => q.Status == QuotationStatus.Draft && q.InternalReviewStatus == InternalReviewStatus.Returned)
            .Select(q => new StaffWorkspaceItem($"quote:{q.Id}", "quote", q.Id, q.QuotationNumber,
                "Báo giá bị trả lại", q.InternalReviewReturnReason, q.InternalReviewDecidedAt ?? q.UpdatedAt,
                q.CreatedByAccountId == account.Id)));
        actions.AddRange(contracts.Where(c => c.Status == ContractStatus.Draft && c.InternalReviewStatus == InternalReviewStatus.Returned)
            .Select(c => new StaffWorkspaceItem($"contract:{c.Id}", "contract", c.Id, c.ContractNumber,
                "Hợp đồng bị trả lại", c.InternalReviewReturnReason, c.InternalReviewDecidedAt ?? c.UpdatedAt,
                c.CreatedByAccountId == account.Id)));
        var pending = requests.Count(r => r.Status == TransportRequestStatus.PendingReview)
            + quotes.Count(q => q.InternalReviewStatus == InternalReviewStatus.PendingReview)
            + contracts.Count(c => c.InternalReviewStatus == InternalReviewStatus.PendingReview);
        var drafts = requests.Count(r => r.Status == TransportRequestStatus.Draft)
            + quotes.Count(q => q.Status == QuotationStatus.Draft && q.InternalReviewStatus == InternalReviewStatus.NotSubmitted)
            + contracts.Count(c => c.Status == ContractStatus.Draft && c.InternalReviewStatus == InternalReviewStatus.NotSubmitted);
        var transit = await db.Trips.AsNoTracking().Where(t => requestIds.Contains(t.RequestId)
            && t.ActualStartAt != null && t.WorkCompletedAt == null).Select(t => t.RequestId).Distinct().CountAsync(ct);
        var recent = (await EventsAsync(ct)).OrderByDescending(e => e.OccurredAt).Take(20).ToArray();
        return new(actions.Count, pending, drafts, transit, actions.OrderByDescending(x => x.OccurredAt).ToArray(), recent);
    }

    private async Task<List<StaffWorkspaceItem>> EventsAsync(CancellationToken ct)
    {
        var requestIds = Requests.Select(r => r.Id);
        var result = new List<StaffWorkspaceItem>();
        void Event(string kind, long id, string code, string action, string title, string? reason, DateTimeOffset? at)
        {
            if (at is not { } time) return;
            result.Add(new($"{kind}:{id}:{action}:{time.UtcTicks}", kind, id, code, title, reason, time));
        }
        var quotes = db.Quotations.AsNoTracking().Where(q => requestIds.Contains(q.RequestId));
        var contracts = db.Contracts.AsNoTracking().Where(c => requestIds.Contains(c.RequestId));
        var audit = await db.AuditLogs.AsNoTracking().Where(a =>
            (a.EntityType == "TRANSPORT_REQUEST" && a.EntityId != null && requestIds.Contains(a.EntityId.Value)
                && (a.Action == "REQUEST_APPROVED" || a.Action == "REQUEST_REJECTED"))
            || (a.EntityType == "QUOTATION" && a.EntityId != null && quotes.Select(q => q.Id).Contains(a.EntityId.Value)
                && (a.Action == "QUOTATION_INTERNAL_REVIEW_APPROVE" || a.Action == "QUOTATION_INTERNAL_REVIEW_RETURN"))
            || (a.EntityType == "CONTRACT" && a.EntityId != null && contracts.Select(c => c.Id).Contains(a.EntityId.Value)
                && (a.Action == "CONTRACT_INTERNAL_REVIEW_APPROVE" || a.Action == "CONTRACT_INTERNAL_REVIEW_RETURN")))
            .Select(a => new { a.Id, a.EntityType, a.EntityId, a.Action, a.CreatedAt, a.Reason }).ToListAsync(ct);
        var requestCodes = await Requests.ToDictionaryAsync(r => r.Id, r => r.RequestCode, ct);
        var quoteCodes = await quotes.ToDictionaryAsync(q => q.Id, q => q.QuotationNumber, ct);
        var contractCodes = await contracts.ToDictionaryAsync(c => c.Id, c => c.ContractNumber, ct);
        foreach (var a in audit)
        {
            var kind = a.EntityType switch { "QUOTATION" => "quote", "CONTRACT" => "contract", _ => "request" };
            var codes = kind switch { "quote" => quoteCodes, "contract" => contractCodes, _ => requestCodes };
            var title = a.Action switch
            {
                "REQUEST_APPROVED" => "Yêu cầu đã được Admin duyệt",
                "REQUEST_REJECTED" => "Yêu cầu bị từ chối",
                "QUOTATION_INTERNAL_REVIEW_APPROVE" => "Báo giá đã được duyệt",
                "QUOTATION_INTERNAL_REVIEW_RETURN" => "Báo giá bị trả lại",
                "CONTRACT_INTERNAL_REVIEW_APPROVE" => "Hợp đồng đã được duyệt",
                _ => "Hợp đồng bị trả lại"
            };
            Event(kind, a.EntityId!.Value, codes[a.EntityId.Value], $"audit:{a.Id}", title, a.Reason, a.CreatedAt);
        }
        foreach (var reply in await db.QuotationResponses.AsNoTracking().Where(r => quotes.Select(q => q.Id).Contains(r.QuotationId))
                     .Select(r => new { r.Id, r.QuotationId, r.Quotation.QuotationNumber, r.ResponseType, r.RespondedAt }).ToListAsync(ct))
            Event("quote", reply.QuotationId, reply.QuotationNumber, $"reply:{reply.Id}",
                reply.ResponseType switch { CustomerResponseType.Accepted => "Khách đã chấp nhận báo giá", CustomerResponseType.Rejected => "Khách đã từ chối báo giá", _ => "Khách đề nghị chỉnh sửa báo giá" }, null, reply.RespondedAt);
        foreach (var p in await db.PaymentTransactions.AsNoTracking().Where(p => p.ContractId.HasValue && contracts.Select(c => c.Id).Contains(p.ContractId.Value)
                     && p.Purpose == PaymentPurpose.Deposit && p.Status == PaymentStatus.Success
                     && p.AmountComparisonStatus == AmountComparisonStatus.Exact && p.ExpectedAmount == p.PaidAmount && p.PaidAt != null)
                     .Select(p => new { p.Id, ContractId = p.ContractId!.Value, p.PaidAt }).ToListAsync(ct))
        {
            var code = await contracts.Where(c => c.Id == p.ContractId).Select(c => c.ContractNumber).SingleAsync(ct);
            Event("contract", p.ContractId, code, $"deposit:{p.Id}", "Hợp đồng đã nhận cọc", null, p.PaidAt);
        }
        var trips = db.Trips.AsNoTracking().Where(t => requestIds.Contains(t.RequestId));
        foreach (var t in await trips.ToListAsync(ct))
        {
            Event("trip", t.Id, t.TripCode, "start", "Chuyến đã bắt đầu", null, t.ActualStartAt);
            Event("trip", t.Id, t.TripCode, "completed", "Chuyến đã hoàn tất vận hành", null, t.CompletedAt);
        }
        foreach (var i in await db.Incidents.AsNoTracking().Where(i => trips.Select(t => t.Id).Contains(i.TripId))
                     .Select(i => new { i.Id, i.TripId, i.Trip.TripCode, i.Description, i.ReportedAt }).ToListAsync(ct))
            Event("incident", i.Id, i.TripCode, "reported", "Chuyến phát sinh sự cố", i.Description, i.ReportedAt);
        return result;
    }

    public async Task<StaffNotificationResponse> NotificationsAsync(CancellationToken ct)
    {
        var account = await CurrentAsync(ct);
        var events = await EventsAsync(ct);
        var read = (await db.StaffNotificationReads.AsNoTracking().Where(r => r.AccountId == account.Id)
            .Select(r => r.NotificationKey).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var items = events.OrderByDescending(x => x.OccurredAt).ThenBy(x => x.Key)
            .Select(e => e with { IsRead = read.Contains(e.Key) }).ToArray();
        return new(items.Count(e => !e.IsRead), items);
    }

    public async Task<StaffNotificationResponse> MarkReadAsync(StaffNotificationReadRequest input, CancellationToken ct)
    {
        var account = await CurrentAsync(ct);
        if (input.All == (input.Key is not null)) throw new BadRequestException("Chọn một thông báo hoặc tất cả.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Accounts.FromSqlInterpolated($"SELECT * FROM public.accounts WHERE account_id={account.Id} FOR UPDATE")
            .AsNoTracking().SingleAsync(ct);
        await CurrentAsync(ct);
        var feed = await NotificationsAsync(ct);
        var selected = input.All ? feed.Items : feed.Items.Where(i => i.Key == input.Key).ToArray();
        if (!input.All && !selected.Any()) throw new NotFoundException("Không tìm thấy thông báo trong phạm vi.");
        db.StaffNotificationReads.AddRange(selected.Where(i => !i.IsRead).Select(i => new StaffNotificationRead
            { AccountId = account.Id, NotificationKey = i.Key, ReadAt = clock.GetUtcNow() }));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await NotificationsAsync(ct);
    }
}
