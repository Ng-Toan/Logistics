using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class Quotation
{
    public long Id { get; set; }
    public string QuotationNumber { get; set; } = string.Empty;
    public long RequestId { get; set; }
    public long PricingRuleId { get; set; }
    public int VersionNumber { get; set; }
    public QuotationStatus Status { get; set; } = QuotationStatus.Draft;
    public decimal SubtotalAmount { get; set; }
    public decimal DiscountAmount { get; set; }
    public decimal TotalAmount { get; set; }
    public DateTimeOffset ValidUntil { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    public long RowVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public TransportRequest Request { get; set; } = null!;
    public PricingRule PricingRule { get; set; } = null!;
}
