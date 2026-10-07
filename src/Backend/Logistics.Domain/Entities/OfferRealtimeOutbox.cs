namespace Logistics.Domain.Entities;

public sealed class OfferRealtimeOutbox
{
    public long AssignmentOfferId { get; set; }
    public string EventKind { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public int AttemptCount { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public AssignmentOffer AssignmentOffer { get; set; } = null!;
}
