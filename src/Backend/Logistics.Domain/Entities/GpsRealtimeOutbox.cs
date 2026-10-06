namespace Logistics.Domain.Entities;

// One durable delivery record per immutable GPS sample.
public sealed class GpsRealtimeOutbox
{
    public long GpsLocationId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public int AttemptCount { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public GpsLocation GpsLocation { get; set; } = null!;
}
