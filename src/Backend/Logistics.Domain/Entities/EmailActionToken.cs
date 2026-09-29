using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class EmailActionToken
{
    public long Id { get; set; }
    public long EmailDeliveryLogId { get; set; }
    public EmailActionScope Scope { get; set; }
    public long RelatedEntityId { get; set; }
    public string RecipientEmail { get; set; } = string.Empty;
    public string TokenHash { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
    public CustomerResponseType? SelectedAction { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public EmailDeliveryLog EmailDeliveryLog { get; set; } = null!;
}
