using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;

namespace Logistics.Application.Quotations;

// Only rules explicitly established by KAN-51 and the existing SQL guards.
// Eligibility extensions (customer/time), code/version allocation and send policies remain separate.
public sealed class QuotationDraftRules(TimeProvider clock)
{
    public static IReadOnlyDictionary<string,string[]> ValidateCustomer(Customer? customer)
        =>customer is { IsActive:true, EmailVerifiedAt:not null }?new Dictionary<string,string[]>():
            new Dictionary<string,string[]>{["Customer"]=["Customer phải đang hoạt động và đã xác minh email."]};
    // Used by the transactional publisher; database locks are owned by its adapter.
    public IReadOnlyDictionary<string, string[]> ValidatePublication(Quotation quote, IReadOnlyList<QuotationChargeItem> items,
        IEnumerable<Quotation> requestHistory)
    {
        var errors = ValidateSend(quote, items).ToDictionary(p => p.Key, p => p.Value);
        if (requestHistory.Any(q => q.RequestId == quote.RequestId && q.Status == QuotationStatus.Accepted))
            errors["RequestId"] = ["Yêu cầu đã có báo giá ACCEPTED; không thể phát hành báo giá khác."];
        return errors;
    }

    public IReadOnlyDictionary<string, string[]> ValidateResend(Quotation quote, EmailActionToken token, QuotationResponse? response)
    {
        var errors = new Dictionary<string, string[]>();
        if (quote.Status != QuotationStatus.Sent || response is not null || token.UsedAt.HasValue || token.SelectedAction.HasValue)
            errors["Status"] = ["Không gửi lại báo giá đã bị thay thế hoặc đã có phản hồi cuối."];
        if (quote.ValidUntil <= clock.GetUtcNow() || token.ExpiresAt <= clock.GetUtcNow())
            errors["ValidUntil"] = ["Báo giá hoặc token đã hết hạn; gửi lại không gia hạn."];
        if (token.Scope != EmailActionScope.Quotation || token.RelatedEntityId != quote.Id)
            errors["Token"] = ["Token không thuộc phiên bản báo giá này."];
        return errors;
    }
    public IReadOnlyDictionary<string, string[]> ValidateRequest(TransportRequest? request)
    {
        if (request is null) return new Dictionary<string, string[]> { ["RequestId"] = ["Không tìm thấy yêu cầu vận chuyển."] };
        if (request.RequestType != TransportRequestType.Normal || request.ParentRequestId.HasValue
            || request.Status != TransportRequestStatus.Approved || request.DeletedAt.HasValue)
            return new Dictionary<string, string[]> { ["RequestId"] = ["Chỉ lập báo giá cho yêu cầu NORMAL đã APPROVED và chưa bị xóa."] };
        return new Dictionary<string, string[]>();
    }

    public IReadOnlyDictionary<string, string[]> ValidateSend(Quotation quotation, IReadOnlyList<QuotationChargeItem> items)
    {
        var errors = new Dictionary<string, string[]>();
        if (quotation.Status != QuotationStatus.Draft)
            errors["Status"] = ["Chỉ gửi báo giá ở trạng thái DRAFT."];
        if (quotation.ValidUntil <= clock.GetUtcNow())
            errors["ValidUntil"] = ["Báo giá phải còn hạn hiệu lực tại thời điểm gửi."];
        if (items.Count == 0) errors["Items"] = ["Cần ít nhất một dòng phí hợp lệ trước khi gửi."];
        var input = new UpdateQuotationDraftRequest
        {
            RequestId = quotation.RequestId, PricingRuleId = quotation.PricingRuleId,
            ValidUntil = quotation.ValidUntil, RowVersion = quotation.RowVersion,
            DiscountAmount = quotation.DiscountAmount,
            Items = items.Select(i => new QuotationChargeInput
            {
                ClientKey = Guid.NewGuid(), Id = i.Id, SequenceNumber = i.SequenceNumber,
                ChargeType = i.ChargeType switch
                {
                    QuotationChargeType.OutsideArea => "OUTSIDE_AREA",
                    QuotationChargeType.ExtraStop => "EXTRA_STOP",
                    QuotationChargeType.TripFare => "TRIP_FARE",
                    QuotationChargeType.SpecialHandling => "SPECIAL_HANDLING",
                    _ => i.ChargeType.ToString().ToUpperInvariant()
                },
                Description = i.Description, Quantity = i.Quantity, UnitPrice = i.UnitPrice
            }).ToList()
        };
        var result = QuotationAmountCalculator.Calculate(input);
        foreach (var error in result.Errors) errors[error.Key] = error.Value;
        if (result.Total is <= 0) errors["Items"] = ["Tổng báo giá gửi khách phải lớn hơn 0."];
        return errors;
    }
}
