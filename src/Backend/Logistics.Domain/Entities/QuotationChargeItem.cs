using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class QuotationChargeItem
{
    public long Id { get; set; }
    public long QuotationId { get; set; }
    public QuotationChargeType ChargeType { get; set; }
    public string Description { get; set; } = string.Empty;
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal Amount { get; set; }
    public int SequenceNumber { get; set; }

    public Quotation Quotation { get; set; } = null!;
}
