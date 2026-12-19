using System.ComponentModel.DataAnnotations;

namespace Logistics.Contracts.Quotations;

public sealed class QuotationListQuery
{
    [Range(1, int.MaxValue)] public int Page { get; init; } = 1;
    [Range(1, 100)] public int PageSize { get; init; } = 25;
    public string? Search { get; init; }
    public string? Status { get; init; }
    [Range(typeof(long), "1", "9223372036854775807")] public long? RequestId { get; init; }
}
public sealed record QuotationPageResponse(IReadOnlyList<QuotationSummaryResponse> Items, long TotalCount, int Page, int PageSize);
public sealed record QuotationEligibleRequest(long Id, string RequestCode, string CustomerName, string Email, string Phone)
{
    public string Label => $"{RequestCode} · {CustomerName}";
}
public sealed record QuotationEligibleRequestPage(IReadOnlyList<QuotationEligibleRequest> Items, long TotalCount, int Page);
public sealed record QuotationSummaryResponse(long Id, string QuotationNumber, long RequestId, string RequestCode,
    string CustomerName, int VersionNumber, string Status, decimal SubtotalAmount, decimal DiscountAmount,
    decimal TotalAmount, DateTimeOffset ValidUntil, DateTimeOffset? SentAt, long RowVersion)
{
    public Logistics.Contracts.Staff.InternalReviewInfo? InternalReview { get; init; }
}
public sealed record QuotationChargeResponse(long Id, string ChargeType, string Description, decimal Quantity,
    decimal UnitPrice, decimal Amount, int SequenceNumber);
public sealed record QuotationCustomerDecisionResponse(string ResponseType, string? CustomerComment,
    string RespondedEmail, DateTimeOffset RespondedAt);
public sealed record QuotationDetailResponse(QuotationSummaryResponse Quotation, long? PricingRuleId, string? PricingRuleCode,
    string CustomerEmail, string CustomerPhone, bool CustomerIsActive, bool CustomerIsEmailVerified,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, IReadOnlyList<QuotationChargeResponse> Items,
    QuotationCustomerDecisionResponse? CustomerResponse)
{
    public Logistics.Contracts.Settings.DocumentBranding? Branding { get; init; }
    public QuotationRouteBasis? Route { get; init; }
}
