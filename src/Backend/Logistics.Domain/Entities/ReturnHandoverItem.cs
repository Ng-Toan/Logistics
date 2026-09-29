using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class ReturnHandoverItem
{
    public long Id { get; set; }
    public long ReturnHandoverId { get; set; }
    public long CargoLotId { get; set; }
    public decimal Quantity { get; set; }
    public ReturnItemCondition Condition { get; set; }
    public string Reason { get; set; } = string.Empty;
    public string? Note { get; set; }

    public ReturnHandover ReturnHandover { get; set; } = null!;
    public CargoLot CargoLot { get; set; } = null!;
}
