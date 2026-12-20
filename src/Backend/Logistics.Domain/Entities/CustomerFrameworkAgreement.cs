using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class CustomerFrameworkAgreement
{
    public long Id { get; set; }

    public string AgreementNumber { get; set; } = string.Empty;

    public long CustomerId { get; set; }

    public FrameworkAgreementStatus Status { get; set; }
        = FrameworkAgreementStatus.Draft;

    public DateTimeOffset EffectiveFrom { get; set; }

    public DateTimeOffset EffectiveTo { get; set; }

    public long? DefaultVehicleTypeId { get; set; }

    public string? TermsSummary { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    public long? ActivatedByAccountId { get; set; }

    public string? StatusReason { get; set; }

    public long? CreatedByAccountId { get; set; }

    public long RowVersion { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Customer Customer { get; set; } = null!;

    public VehicleType? DefaultVehicleType { get; set; }
}
