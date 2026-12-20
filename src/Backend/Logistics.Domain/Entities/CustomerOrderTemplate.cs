namespace Logistics.Domain.Entities;

public class CustomerOrderTemplate
{
    public long Id { get; set; }

    public long CustomerId { get; set; }

    public string TemplateCode { get; set; } = string.Empty;

    public string TemplateName { get; set; } = string.Empty;

    public long? DefaultVehicleTypeId { get; set; }

    public bool UseFrameworkAgreementByDefault { get; set; } = true;

    public string? Note { get; set; }

    public bool IsActive { get; set; } = true;

    public long? CreatedByAccountId { get; set; }

    public long RowVersion { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Customer Customer { get; set; } = null!;

    public VehicleType? DefaultVehicleType { get; set; }

    public ICollection<CustomerOrderTemplateStop> Stops { get; set; }
        = new List<CustomerOrderTemplateStop>();

    public ICollection<CustomerOrderTemplateLot> Lots { get; set; }
        = new List<CustomerOrderTemplateLot>();
}
