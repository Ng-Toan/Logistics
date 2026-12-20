using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class TransportRequest
{
    // 1. request_id
    public long Id { get; set; }
    public long? CreatedByAccountId { get; set; }

    // 2. request_code
    public string RequestCode { get; set; } = string.Empty;

    // 3. customer_id
    public long CustomerId { get; set; }

    // 4. parent_request_id
    public long? ParentRequestId { get; set; }

    // 5. request_type
    public TransportRequestType RequestType { get; set; }
        = TransportRequestType.Normal;

    // 6. source_type
    public TransportRequestSourceType SourceType { get; set; }

    // 7. status
    public TransportRequestStatus Status { get; set; }
        = TransportRequestStatus.Draft;

    // 8. total_weight_kg
    public decimal TotalWeightKg { get; set; }

    // Legacy archive only; new records use schema-compatible zero, not a measured business total.
    public decimal TotalVolumeM3 { get; set; }

    // 10. geographic_status
    public GeographicStatus GeographicStatus { get; set; }
        = GeographicStatus.InArea;

    // 11. geographic_override_reason
    public string? GeographicOverrideReason { get; set; }

    // 12. requested_pickup_at
    public DateTimeOffset? RequestedPickupAt { get; set; }

    // 13. requested_delivery_at
    public DateTimeOffset? RequestedDeliveryAt { get; set; }

    // 14. approved_at
    public DateTimeOffset? ApprovedAt { get; set; }

    // 15. cancelled_at
    public DateTimeOffset? CancelledAt { get; set; }

    // 16. cancellation_reason
    public string? CancellationReason { get; set; }

    // 17. row_version
    public long RowVersion { get; set; }

    // 18. created_at
    public DateTimeOffset CreatedAt { get; set; }

    // 19. updated_at
    public DateTimeOffset UpdatedAt { get; set; }

    public long? ApprovedByAccountId { get; set; }
    public DateTimeOffset? RejectedAt { get; set; }
    public long? RejectedByAccountId { get; set; }
    public string? RejectionReason { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public long? DeletedByAccountId { get; set; }

    public long? FrameworkAgreementId { get; set; }

    public long? SourceTemplateId { get; set; }

    public decimal? AgreedTotalAmount { get; set; }

    public long? PricingVehicleTypeId { get; set; }

    public string? FrameworkPriceBasisJson { get; set; }

    public DateTimeOffset? FrameworkPricedAt { get; set; }

    // Navigation properties
    public Customer Customer { get; set; } = null!;

    public CustomerFrameworkAgreement? FrameworkAgreement { get; set; }

    public CustomerOrderTemplate? SourceTemplate { get; set; }

    public VehicleType? PricingVehicleType { get; set; }

    public TransportRequest? ParentRequest { get; set; }

    public ICollection<TransportRequest> ChildRequests { get; set; }
        = new List<TransportRequest>();

    public ICollection<RequestStop> Stops { get; set; }
        = new List<RequestStop>();

    public ICollection<CargoLot> CargoLots { get; set; }
        = new List<CargoLot>();
}
