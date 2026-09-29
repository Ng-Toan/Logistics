using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class PaymentAdjustment
{
    public long Id { get; set; }
    public long PaymentTransactionId { get; set; }
    public PaymentAdjustmentType AdjustmentType { get; set; }
    public PaymentAdjustmentStatus Status { get; set; } = PaymentAdjustmentStatus.Pending;
    public decimal Amount { get; set; }
    public string Reason { get; set; } = string.Empty;
    public string? ResolutionNote { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public PaymentTransaction PaymentTransaction { get; set; } = null!;
}
