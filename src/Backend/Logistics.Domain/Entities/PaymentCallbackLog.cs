using System.Text.Json;
using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class PaymentCallbackLog
{
    public long Id { get; set; }
    public long? PaymentTransactionId { get; set; }
    public PaymentCallbackType CallbackType { get; set; }
    public string ProviderEventKey { get; set; } = string.Empty;
    public JsonDocument RawPayload { get; set; } = null!;
    public bool IsSignatureValid { get; set; }
    public bool IsDuplicate { get; set; } = false;
    public PaymentCallbackProcessingStatus ProcessingStatus { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public DateTimeOffset? ProcessedAt { get; set; }

    public PaymentTransaction? PaymentTransaction { get; set; }
}
