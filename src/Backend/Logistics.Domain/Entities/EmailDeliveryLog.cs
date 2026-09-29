using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class EmailDeliveryLog
{
    public long Id { get; set; }
    public long? CustomerId { get; set; }
    public EmailType EmailType { get; set; }
    public string RecipientEmail { get; set; } = string.Empty;
    public string TemplateName { get; set; } = string.Empty;
    public string? RelatedEntityType { get; set; }
    public long? RelatedEntityId { get; set; }
    public EmailDeliveryStatus Status { get; set; } = EmailDeliveryStatus.Pending;
    public int AttemptCount { get; set; }
    public string? ProviderMessageId { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public Customer? Customer { get; set; }
}
