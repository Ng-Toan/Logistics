using System.ComponentModel.DataAnnotations;
using Logistics.Contracts.Quotations;

namespace Logistics.Contracts.TransportRequests;

public sealed class CreateTransportRequestFromTemplateRequest
{
    [Required(ErrorMessage = "Vui lòng chọn khách hàng.")]
    [Range(typeof(long), "1", "9223372036854775807")]
    public long? CustomerId { get; init; }

    [Required(ErrorMessage = "Vui lòng chọn mẫu vận chuyển.")]
    [Range(typeof(long), "1", "9223372036854775807")]
    public long? TemplateId { get; init; }

    public DateTimeOffset? RequestedPickupAt { get; init; }

    public DateTimeOffset? RequestedDeliveryAt { get; init; }

    public bool? UseFrameworkAgreement { get; init; }

    [StringLength(1000, ErrorMessage = "Ghi chú tối đa 1000 ký tự.")]
    public string? Note { get; init; }

    public Guid? CommandId { get; init; }
}

public sealed class CloneTransportRequestRequest
{
    public DateTimeOffset? RequestedPickupAt { get; init; }

    public DateTimeOffset? RequestedDeliveryAt { get; init; }

    public bool? UseFrameworkAgreement { get; init; }

    [StringLength(1000, ErrorMessage = "Ghi chú tối đa 1000 ký tự.")]
    public string? Note { get; init; }

    public Guid? CommandId { get; init; }
}

public sealed record FastTrackPricingPreviewResponse(
    long RequestId,
    long FrameworkAgreementId,
    string FrameworkAgreementNumber,
    long VehicleTypeId,
    string VehicleTypeName,
    decimal TotalAmount,
    QuotationRouteBasis RouteBasis,
    string RoutePricingReceipt,
    DateTimeOffset ExpiresAt);
