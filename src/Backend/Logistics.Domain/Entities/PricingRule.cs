namespace Logistics.Domain.Entities;

public class PricingRule
{
    public long Id { get; set; }
    public string RuleCode { get; set; } = string.Empty;
    public decimal PricePerKg { get; set; }
    public decimal MinimumCharge { get; set; }
    public decimal OutsideAreaSurcharge { get; set; }
    public decimal ExtraStopCharge { get; set; }
    public DateTimeOffset EffectiveFrom { get; set; }
    public DateTimeOffset? EffectiveTo { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }

}
