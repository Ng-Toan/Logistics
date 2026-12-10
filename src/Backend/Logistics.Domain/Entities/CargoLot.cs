using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class CargoLot
{
    // 1. cargo_lot_id
    public long Id { get; set; }

    // 2. request_id
    public long RequestId { get; set; }

    // 3. pickup_stop_id
    public long PickupStopId { get; set; }

    // 4. delivery_stop_id
    public long DeliveryStopId { get; set; }

    // 5. origin_cargo_lot_id
    public long? OriginCargoLotId { get; set; }

    // 6. cargo_code
    public string CargoCode { get; set; } = string.Empty;

    // 7. cargo_name
    public string CargoName { get; set; } = string.Empty;

    // 8. quantity
    public decimal Quantity { get; set; }

    // 9. unit
    public string Unit { get; set; } = string.Empty;

    // 10. weight_kg
    public decimal WeightKg { get; set; }

    // Legacy archive only. Current business writes preserve existing values and never require volume.
    public decimal? VolumeM3 { get; set; }

    // 12. declared_value
    public decimal? DeclaredValue { get; set; }

    // 13. handling_note
    public string? HandlingNote { get; set; }

    // 14. created_at
    public DateTimeOffset CreatedAt { get; set; }

    public SupplementSource? SupplementSource { get; set; }

    public DateTimeOffset? SupplierStockConfirmedAt { get; set; }

    // Navigation properties
    public TransportRequest Request { get; set; } = null!;

    public RequestStop PickupStop { get; set; } = null!;

    public RequestStop DeliveryStop { get; set; } = null!;

    public CargoLot? OriginCargoLot { get; set; }

    public ICollection<CargoLot> DerivedCargoLots { get; set; }
        = new List<CargoLot>();
}
