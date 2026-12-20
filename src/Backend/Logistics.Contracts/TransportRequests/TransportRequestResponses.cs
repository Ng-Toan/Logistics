namespace Logistics.Contracts.TransportRequests;

// VolumeM3/TotalVolumeM3 in these read contracts are legacy archive values only.
// They are never a measured current total or an eligibility/capacity input.

public sealed record TransportRequestSummaryResponse(
    long Id, string RequestCode, long CustomerId, string CustomerName,
    string Status, string SourceType, string RequestType,
    decimal TotalWeightKg, decimal TotalVolumeM3, int PickupCount,
    int DeliveryCount, int CargoLotCount, long RowVersion,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public DateTimeOffset? ApprovedAt { get; init; }
    public DateTimeOffset? RejectedAt { get; init; }
    public string? RejectionReason { get; init; }
    public RequestFulfillment? Fulfillment { get; init; }
    public long? FrameworkAgreementId { get; init; }
    public string? FrameworkAgreementNumber { get; init; }
    public long? SourceTemplateId { get; init; }
    public decimal? AgreedTotalAmount { get; init; }
    public long? PricingVehicleTypeId { get; init; }
    public DateTimeOffset? FrameworkPricedAt { get; init; }
    public bool IsFastTrack => FrameworkAgreementId.HasValue;
}

public sealed record TransportRequestDetailResponse(
    TransportRequestSummaryResponse Request, string CustomerEmail,
    bool CustomerIsActive, bool CustomerIsEmailVerified,
    long? ParentRequestId, string GeographicStatus, string? GeographicOverrideReason,
    DateTimeOffset? RequestedPickupAt, DateTimeOffset? RequestedDeliveryAt,
    IReadOnlyList<RequestStopResponse> Stops, IReadOnlyList<CargoLotResponse> CargoLots)
{
    public IReadOnlyList<TransportRequestReviewWarning> ReviewWarnings { get; init; } = [];
    public string? FrameworkPriceBasisJson { get; init; }
    public Logistics.Contracts.Quotations.QuotationRouteBasis? FrameworkRouteBasis { get; init; }
}

public sealed record RequestStopResponse(
    long Id, long? SupplierId, string StopType, int SequenceNumber,
    string ContactName, string ContactPhone, string Address,
    decimal Latitude, decimal Longitude, DateTimeOffset? WindowStartAt,
    DateTimeOffset? WindowEndAt, string? Note, DateTimeOffset? LocationConfirmedAt = null,
    Guid? ClientKey = null, string? HandlingProvider = null)
{ public string HandlingLabel => Logistics.Contracts.Quotations.HandlingProviderLabels.Describe(HandlingProvider); }

public sealed record CargoLotResponse(
    long Id, string CargoCode, string CargoName, long PickupStopId,
    long DeliveryStopId, decimal Quantity, string Unit, decimal WeightKg,
    decimal? VolumeM3, decimal? DeclaredValue, string? HandlingNote, Guid? ClientKey = null);
