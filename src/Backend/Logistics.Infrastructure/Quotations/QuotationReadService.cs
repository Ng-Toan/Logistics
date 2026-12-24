using System.ComponentModel.DataAnnotations;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Staff;
using Logistics.Infrastructure.Staff;
using Logistics.Application.Quotations;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Logistics.Infrastructure.Quotations;

public sealed class QuotationReadService(LogisticsDbContext db, IStaffWorkflowActor? actor = null) : IQuotationReadService
{
    public async Task<QuotationEligibleRequestPage> GetEligibleRequestsAsync(string? search, int page, CancellationToken ct = default)
    {
        if (page < 1) throw new BadRequestException("Trang không hợp lệ.");
        var source = db.TransportRequests.AsNoTracking().ForStaff(actor).Where(r => r.Status == TransportRequestStatus.Approved
            && r.RequestType == TransportRequestType.Normal && r.ParentRequestId == null && r.DeletedAt == null
            && r.Customer.IsActive && r.Customer.EmailVerifiedAt != null
            && !db.Contracts.Any(c => c.RequestId == r.Id
                && (c.Status == ContractStatus.Active || c.AcceptedAt != null
                    || db.ContractSigningRecordRecords.Any(s => s.ContractId == c.Id))));
        var text = search?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(text))
            source = db.Database.IsNpgsql()
                ? source.Where(r => EF.Functions.Collate(r.RequestCode, "pg_c_utf8").ToLower().Contains(text)
                    || EF.Functions.Collate(r.Customer.CustomerName, "pg_c_utf8").ToLower().Contains(text))
                : source.Where(r => r.RequestCode.ToLower().Contains(text) || r.Customer.CustomerName.ToLower().Contains(text));
        var total = await source.LongCountAsync(ct);
        var skip = (long)(page - 1) * 25;
        if (skip > int.MaxValue) return new([], total, page);
        var items = await source.OrderByDescending(r => r.Id).Skip((int)skip).Take(25)
            .Select(r => new QuotationEligibleRequest(r.Id, r.RequestCode, r.Customer.CustomerName, r.Customer.Email, r.Customer.Phone)).ToArrayAsync(ct);
        return new(items, total, page);
    }

    public async Task<QuotationPageResponse> GetPageAsync(QuotationListQuery query, CancellationToken cancellationToken = default)
    {
        if (!Validator.TryValidateObject(query, new(query), [], true))
            throw new BadRequestException("Phân trang hoặc mã yêu cầu không hợp lệ.");
        var source = ScopedQuotations();
        if (query.Status?.StartsWith("REVIEW_", StringComparison.Ordinal) == true)
        {
            if (!Enum.TryParse<InternalReviewStatus>(query.Status[7..], out var review) || !Enum.IsDefined(review))
                throw new BadRequestException("Trạng thái duyệt nội bộ không hợp lệ.");
            source = source.Where(q => q.InternalReviewStatus == review);
        }
        else if (!string.IsNullOrWhiteSpace(query.Status))
        {
            if (!Enum.TryParse<QuotationStatus>(query.Status, out var status) || !Enum.IsDefined(status))
                throw new BadRequestException("Trạng thái báo giá không hợp lệ.");
            source = source.Where(q => q.Status == status);
        }
        if (query.RequestId.HasValue) source = source.Where(q => q.RequestId == query.RequestId.Value);
        var search = query.Search?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(search))
            source = db.Database.IsNpgsql()
                ? source.Where(q => EF.Functions.Collate(q.QuotationNumber, "pg_c_utf8").ToLower().Contains(search)
                    || EF.Functions.Collate(q.Request.RequestCode, "pg_c_utf8").ToLower().Contains(search)
                    || EF.Functions.Collate(q.Request.Customer.CustomerName, "pg_c_utf8").ToLower().Contains(search))
                : source.Where(q => q.QuotationNumber.ToLower().Contains(search)
                    || q.Request.RequestCode.ToLower().Contains(search) || q.Request.Customer.CustomerName.ToLower().Contains(search));
        var count = await source.LongCountAsync(cancellationToken);
        var skip = (long)(query.Page - 1) * query.PageSize;
        if (skip > int.MaxValue) return new([], count, query.Page, query.PageSize);
        var rows = await source.OrderByDescending(q => q.CreatedAt).ThenByDescending(q => q.Id)
            .Skip((int)skip).Take(query.PageSize).Select(q => new { Quote = q,
                q.Request.RequestCode, q.Request.Customer.CustomerName }).ToArrayAsync(cancellationToken);
        return new(rows.Select(q => Summary(q.Quote, q.RequestCode, q.CustomerName)).ToArray(), count, query.Page, query.PageSize);
    }

    public async Task<QuotationDetailResponse> GetByIdAsync(long id, CancellationToken cancellationToken = default)
    {
        var quote = await ScopedQuotations().Include(q => q.Request).ThenInclude(r => r.Customer)
            .Include(q => q.PricingRule).SingleOrDefaultAsync(q => q.Id == id, cancellationToken)
            ?? throw new NotFoundException("Không tìm thấy báo giá.");
        var items = await db.QuotationChargeItems.AsNoTracking().Where(i => i.QuotationId == id)
            .OrderBy(i => i.SequenceNumber).ThenBy(i => i.Id).Select(i => new QuotationChargeResponse(i.Id,
                i.ChargeType.ToString(), i.Description, i.Quantity, i.UnitPrice, i.Amount, i.SequenceNumber))
            .ToArrayAsync(cancellationToken);
        var decision = await db.QuotationResponses.AsNoTracking().SingleOrDefaultAsync(r => r.QuotationId == id, cancellationToken);
        return new QuotationDetailResponse(Summary(quote, quote.Request.RequestCode, quote.Request.Customer.CustomerName), quote.PricingRuleId,
            quote.PricingRule?.RuleCode, quote.Request.Customer.Email, quote.Request.Customer.Phone,
            quote.Request.Customer.IsActive, quote.Request.Customer.EmailVerifiedAt.HasValue,
            quote.CreatedAt, quote.UpdatedAt, items, decision is null ? null : new(decision.ResponseType.ToString(),
                decision.CustomerComment, decision.RespondedEmail, decision.RespondedAt))
            { Route = QuotationPricingService.ReadBasis(quote.RoutePriceBasisJson), Branding = ReadBranding(quote.DocumentBrandingJson) };
    }
    private IQueryable<Quotation> ScopedQuotations()
    {
        var source = db.Quotations.AsNoTracking();
        if (!actor.IsStaff()) return source;
        var requestIds = db.TransportRequests.ForStaff(actor).Select(r => r.Id);
        return source.Where(q => requestIds.Contains(q.RequestId));
    }
    internal static Logistics.Contracts.Settings.DocumentBranding? ReadBranding(string? json) =>
        string.IsNullOrEmpty(json) ? null : System.Text.Json.JsonSerializer.Deserialize<Logistics.Contracts.Settings.DocumentBranding>(json);

    private static QuotationSummaryResponse Summary(Quotation q, string code, string customer) => new(q.Id,
        q.QuotationNumber, q.RequestId, code, customer, q.VersionNumber, q.Status.ToString(),
        q.SubtotalAmount, q.DiscountAmount, q.TotalAmount, q.ValidUntil, q.SentAt, q.RowVersion)
        { InternalReview = InternalReviewRules.Summary(q) };
}
