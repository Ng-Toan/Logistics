using System.ComponentModel.DataAnnotations;

namespace Logistics.Contracts.Quotations;

public sealed class QuotationDispatchRequest
{
    [Required, Range(typeof(long), "0", "9223372036854775807")]
    public long? RowVersion { get; init; }
    public bool ConfirmPossibleDuplicate { get; init; }
}
public sealed record QuotationDeliveryResponse(long QuotationId, string State, string? ErrorCode,
    DateTimeOffset? LastAttemptAt, DateTimeOffset? SentAt, bool CanResend);
public sealed record QuotationDispatchResponse(QuotationDetailResponse Detail, QuotationDeliveryResponse Delivery);
