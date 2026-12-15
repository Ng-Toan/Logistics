using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Quotations;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;

namespace Logistics.Application.Quotations;

public static class QuotationResubmissionRules
{
    public static void RequireSubmission(Quotation quote)
    {
        if (quote.InternalReviewStatus == InternalReviewStatus.Returned)
            throw new ConflictException("Báo giá đã được trả lại. Hãy chỉnh sửa và lưu thay đổi trước khi gửi duyệt lại.");
    }

    // Inputs have already passed draft validation and ownership/version checks.
    public static bool ApplySavedEdit(Quotation quote, IReadOnlyList<QuotationChargeItem> existing, UpdateQuotationDraftRequest input,
        IReadOnlyList<QuotationChargeInput>? savedItems = null, bool basisChanged = false)
    {
        if (quote.InternalReviewStatus != InternalReviewStatus.Returned || !basisChanged && !HasContentChanges(quote, existing, input, savedItems))
            return false;

        quote.InternalReviewStatus = InternalReviewStatus.NotSubmitted;
        quote.InternalReviewSubmittedBy = null;
        quote.InternalReviewSubmittedAt = null;
        quote.InternalReviewDecidedBy = null;
        quote.InternalReviewDecidedAt = null;
        // Previous decisions/reasons remain in the review audit log. Clear current-review fields
        // together to satisfy the existing database check for NOT_SUBMITTED.
        quote.InternalReviewReturnReason = null;
        return true;
    }

    public static bool HasContentChanges(Quotation quote, IReadOnlyList<QuotationChargeItem> existing, UpdateQuotationDraftRequest input,
        IReadOnlyList<QuotationChargeInput>? savedItems = null)
    {
        var items = savedItems ?? input.Items;
        if (quote.ValidUntil != input.ValidUntil || existing.Count != items.Count) return true;
        var before = Ordered(existing.Select(item => new Fee(item.ChargeType, item.Description.Trim(), item.Quantity, item.UnitPrice)));
        var after = Ordered(items.Select(item => new Fee(
            Enum.Parse<QuotationChargeType>(item.ChargeType.Replace("_", ""), true),
            item.Description.Trim(), item.Quantity!.Value, item.UnitPrice!.Value)));
        // IDs, client keys, row versions, row ordering and calculated totals are technical data;
        // recreating/reordering identical lines must not unlock resubmission.
        return !before.SequenceEqual(after);
    }

    private sealed record Fee(QuotationChargeType Type, string Description, decimal Quantity, decimal UnitPrice);
    private static IEnumerable<Fee> Ordered(IEnumerable<Fee> fees) => fees.OrderBy(f => f.Type)
        .ThenBy(f => f.Description, StringComparer.Ordinal).ThenBy(f => f.Quantity).ThenBy(f => f.UnitPrice);
}
