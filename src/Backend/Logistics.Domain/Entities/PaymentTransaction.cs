using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class PaymentTransaction
{
    public long Id { get; set; }
    public long? ConfirmedByAccountId { get; set; }
    public long? CollectionRequestedBy { get; set; }
    public Guid? CommandId { get; set; }
    public long? ContractId { get; set; }
    public long? RequestId { get; set; }
    public PaymentPurpose Purpose { get; set; }
    public string Provider { get; set; } = string.Empty;
    public PaymentStatus Status { get; set; } = PaymentStatus.Pending;
    public AmountComparisonStatus? AmountComparisonStatus { get; set; }
    public decimal ExpectedAmount { get; set; }
    public decimal? PaidAmount { get; set; }
    public string? ProviderReference { get; set; }
    public string? MerchantReference { get; set; }
    public DateTimeOffset? GatewayCreatedAt { get; set; }
    public DateTimeOffset? GatewayExpiresAt { get; set; }
    public string? GatewayIp { get; set; }
    public string? PaymentUrl { get; set; }
    public string? FailureCode { get; set; }
    public string? FailureMessage { get; set; }
    public DateTimeOffset? PaidAt { get; set; }
    public long RowVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public Contract? Contract { get; set; }
    public TransportRequest? Request { get; set; }
}
