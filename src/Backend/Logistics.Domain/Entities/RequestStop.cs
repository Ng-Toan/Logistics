using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class RequestStop
{
    public string? HandlingProvider { get; set; }
    public DateTimeOffset? LocationConfirmedAt { get; set; }
    // 1. request_stop_id
    public long Id { get; set; }

    // 2. request_id
    public long RequestId { get; set; }

    // 3. supplier_id
    public long? SupplierId { get; set; }

    // 4. stop_type
    public StopType StopType { get; set; }

    // 5. sequence_number
    public int SequenceNumber { get; set; }

    // 6. contact_name
    public string ContactName { get; set; } = string.Empty;

    // 7. contact_phone
    public string ContactPhone { get; set; } = string.Empty;

    // 8. address
    public string Address { get; set; } = string.Empty;

    // 9. latitude
    public decimal Latitude { get; set; }

    // 10. longitude
    public decimal Longitude { get; set; }

    // 11. window_start_at
    public DateTimeOffset? WindowStartAt { get; set; }

    // 12. window_end_at
    public DateTimeOffset? WindowEndAt { get; set; }

    // 13. note
    public string? Note { get; set; }

    // 14. created_at
    public DateTimeOffset CreatedAt { get; set; }

    // Navigation properties
    public TransportRequest Request { get; set; } = null!;

    public Supplier? Supplier { get; set; }

    public ICollection<CargoLot> PickupCargoLots { get; set; }
        = new List<CargoLot>();

    public ICollection<CargoLot> DeliveryCargoLots { get; set; }
        = new List<CargoLot>();
}
