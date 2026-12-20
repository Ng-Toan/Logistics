using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class CustomerOrderTemplateLot
{
    public long Id { get; set; }

    public long TemplateId { get; set; }

    public long PickupTemplateStopId { get; set; }

    public StopType PickupStopType { get; set; } = StopType.Pickup;

    public long DeliveryTemplateStopId { get; set; }

    public StopType DeliveryStopType { get; set; } = StopType.Delivery;

    public string CargoName { get; set; } = string.Empty;

    public string Unit { get; set; } = string.Empty;

    public decimal Quantity { get; set; }

    public decimal WeightKg { get; set; }

    public string? Note { get; set; }

    public CustomerOrderTemplate Template { get; set; } = null!;

    public CustomerOrderTemplateStop PickupStop { get; set; } = null!;

    public CustomerOrderTemplateStop DeliveryStop { get; set; } = null!;
}
