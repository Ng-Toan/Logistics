using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class PayrollItem
{
    public long Id { get; set; }
    public long PayrollPeriodId { get; set; }
    public long DriverId { get; set; }
    public decimal TotalApprovedDistanceKm { get; set; }
    public decimal RatePerKm { get; set; }
    public decimal GrossAmount { get; set; }
    public decimal AdjustmentAmount { get; set; }
    public decimal NetAmount { get; set; }
    public PayrollItemStatus Status { get; set; } = PayrollItemStatus.Draft;
    public DateTimeOffset? PaidAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public PayrollPeriod PayrollPeriod { get; set; } = null!;
    public Driver Driver { get; set; } = null!;
}
