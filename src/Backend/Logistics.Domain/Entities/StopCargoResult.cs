using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class StopCargoResult
{
    public long Id { get; set; }
    public long TripStopId { get; set; }
    public long CargoLotId { get; set; }
    public decimal ExpectedQuantity { get; set; }
    public decimal? ActualQuantity { get; set; }
    public decimal ExpectedWeightKg { get; set; }
    public decimal? ActualWeightKg { get; set; }
    public StopCargoResultStatus ResultStatus { get; set; } = StopCargoResultStatus.Pending;
    public string? Note { get; set; }

    public TripStop TripStop { get; set; } = null!;
    public CargoLot CargoLot { get; set; } = null!;
}
